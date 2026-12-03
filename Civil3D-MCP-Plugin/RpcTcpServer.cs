// RpcTcpServer.cs - the plugin end of the wire between the TypeScript MCP server (src/utils/SocketClient.ts) and
// Civil 3D. PluginRuntime.StartServer creates it on C3DMCPSTART (or the ribbon toggle) with
// PluginRuntime.HandleRawRequestAsync as the handler; that handler parses the JSON-RPC envelope and calls
// CommandDispatcher, whose handlers queue their drawing work on the one serialized host gate (CivilExecution).
// Rules it keeps: loopback 127.0.0.1 only and an exclusive port (one listener per port; each Civil 3D window with the
// connection on takes the first free port of 8080-8089, PluginRuntime.StartServer); exactly one JSON-RPC
// request per TCP connection, read within 30 s, at most 1 MiB, strict UTF-8; a client that disconnects cancels its
// request so queued work never starts. It never touches a drawing itself.
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Civil3DMcpPlugin;

/// <summary>
/// The plugin's TCP listener for the TypeScript server. It binds to 127.0.0.1 only, with an exclusive port, so
/// nothing off this PC can connect and no two listeners share a port (each Civil 3D window with the AI connection on
/// has its own, 8080-8089). The protocol is one
/// JSON-RPC request per connection: the client writes one JSON object (at most 1 MiB, within 30 s, strict UTF-8),
/// the server answers and closes. While the request runs, the connection is watched, and if the client goes away
/// the request's cancellation token is cancelled, so queued work never starts (work already running finishes).
/// </summary>
public sealed class RpcTcpServer
{
  private const int MaxRequestBytes = 1024 * 1024;
  private static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(30);

  private readonly int _port;
  private readonly Func<string, CancellationToken, Task<string>> _handler;
  private readonly CancellationTokenSource _cts = new();
  private TcpListener? _listener;
  private Task? _acceptLoop;

  /// <summary>Creates the listener without binding it; <see cref="Start"/> binds.</summary>
  /// <param name="port">TCP port on 127.0.0.1 (8080 by default, set by PluginRuntime).</param>
  /// <param name="handler">Takes the raw request text and a cancellation token, returns the serialized JSON-RPC
  /// response (PluginRuntime.HandleRawRequestAsync).</param>
  public RpcTcpServer(int port, Func<string, CancellationToken, Task<string>> handler)
  {
    _port = port;
    _handler = handler;
  }

  /// <summary>Binds and starts accepting; throws when the port is taken (another Civil 3D window has it).</summary>
  public void Start()
  {
    // Exclusive: no other process (or second Civil 3D window) can bind or share this port while we hold it.
    _listener = new TcpListener(IPAddress.Loopback, _port) { ExclusiveAddressUse = true };
    _listener.Start();
    _acceptLoop = Task.Run(AcceptLoopAsync, _cts.Token);
  }

  /// <summary>Stops accepting and cancels in-flight reads; waits up to a second for the accept loop.</summary>
  public void Stop()
  {
    try
    {
      _cts.Cancel();
      _listener?.Stop();
      _acceptLoop?.Wait(TimeSpan.FromSeconds(1));
    }
    catch
    {
    }
  }

  /// <summary>Accepts connections until stopped and hands each one to its own <see cref="ProcessClientAsync"/> task.
  /// Requests are not serialized here: ordering and one-at-a-time drawing access come from the host gate
  /// (CivilExecution) that every handler goes through.</summary>
  private async Task AcceptLoopAsync()
  {
    while (!_cts.IsCancellationRequested)
    {
      TcpClient? client = null;
      try
      {
        client = await _listener!.AcceptTcpClientAsync(_cts.Token);
        _ = Task.Run(() => ProcessClientAsync(client, _cts.Token), _cts.Token);
      }
      catch (OperationCanceledException)
      {
        break;
      }
      catch
      {
        client?.Dispose();
      }
    }
  }

  /// <summary>Reads one request, runs the handler while watching for disconnect, and writes the answer unless the
  /// client has left. Errors are logged; a malformed request gets a JSON-RPC error, never an exception.</summary>
  private async Task ProcessClientAsync(TcpClient client, CancellationToken cancellationToken)
  {
    try
    {
      using (client)
      await using (var stream = client.GetStream())
      {
        string request;
        try
        {
          request = await ReadSingleJsonObjectAsync(stream, cancellationToken);
        }
        catch (DecoderFallbackException)
        {
          // Reject instead of silently replacing bytes with U+FFFD (e.g. a Windows-1252 degree sign).
          PluginLog.Warn("RpcTcpServer", "Rejected a request that is not valid UTF-8.");
          var error = JsonRpcProtocol.SerializeError(
            null,
            -32700,
            "CIVIL3D.INVALID_REQUEST",
            "Request is not valid UTF-8. Send the JSON-RPC request encoded as UTF-8 (characters such as ° ± ² Ø are supported).");
          await stream.WriteAsync(Encoding.UTF8.GetBytes(error), cancellationToken);
          await stream.FlushAsync(cancellationToken);
          return;
        }

        if (string.IsNullOrWhiteSpace(request))
        {
          return;
        }

        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var disconnectMonitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var disconnectMonitor = MonitorClientDisconnectAsync(
          stream,
          requestCancellation,
          disconnectMonitorCancellation.Token);

        var response = await _handler(request, requestCancellation.Token);
        disconnectMonitorCancellation.Cancel();
        var clientDisconnected = await disconnectMonitor;
        if (clientDisconnected)
        {
          PluginLog.Debug("RpcTcpServer", "Skipped response write because the client disconnected.");
          return;
        }

        var responseBytes = Encoding.UTF8.GetBytes(response);
        await stream.WriteAsync(responseBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      // Normal plugin shutdown.
    }
    catch (TimeoutException)
    {
      PluginLog.Warn("RpcTcpServer", $"Closed a client that did not send a complete request within {RequestReadTimeout.TotalSeconds:0} seconds.");
    }
    catch (OperationCanceledException)
    {
      PluginLog.Debug("RpcTcpServer", "Client disconnected and its queued request was cancelled.");
    }
    catch (InvalidDataException ex)
    {
      PluginLog.Warn("RpcTcpServer", ex.Message);
    }
    catch (Exception ex)
    {
      PluginLog.Error("RpcTcpServer", "Client request processing failed.", ex);
    }
  }

  // Throws DecoderFallbackException on invalid UTF-8 instead of substituting U+FFFD.
  private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  /// <summary>
  /// Reads until the bytes received so far parse as one JSON document (there is no length prefix or delimiter; the
  /// client doesn't close its side until it has the answer). Over the size limit is InvalidDataException; no complete
  /// request within the read timeout is TimeoutException.
  /// </summary>
  private static async Task<string> ReadSingleJsonObjectAsync(NetworkStream stream, CancellationToken cancellationToken)
  {
    var buffer = new byte[8192];
    using var requestBuffer = new MemoryStream();
    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    readTimeout.CancelAfter(RequestReadTimeout);

    try
    {
      while (!readTimeout.IsCancellationRequested)
      {
        var bytesRead = await stream.ReadAsync(buffer, readTimeout.Token);
        if (bytesRead <= 0)
        {
          break;
        }

        if (requestBuffer.Length + bytesRead > MaxRequestBytes)
        {
          throw new InvalidDataException($"RPC request exceeds the {MaxRequestBytes}-byte limit.");
        }

        await requestBuffer.WriteAsync(buffer.AsMemory(0, bytesRead), readTimeout.Token);
        var requestBytes = requestBuffer.GetBuffer();
        var requestLength = checked((int)requestBuffer.Length);

        try
        {
          using var _ = JsonDocument.Parse(
            new ReadOnlyMemory<byte>(requestBytes, 0, requestLength));
          return StrictUtf8.GetString(requestBytes, 0, requestLength);
        }
        catch (JsonException)
        {
        }
      }
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && readTimeout.IsCancellationRequested)
    {
      throw new TimeoutException("RPC request read timed out.");
    }

    return StrictUtf8.GetString(
      requestBuffer.GetBuffer(),
      0,
      checked((int)requestBuffer.Length));
  }

  /// <summary>Watches the connection during a request; on end of stream or a socket error it cancels the request and
  /// returns true (the response is then not written).</summary>
  private static async Task<bool> MonitorClientDisconnectAsync(
    NetworkStream stream,
    CancellationTokenSource requestCancellation,
    CancellationToken monitorCancellation)
  {
    var probe = new byte[1];
    try
    {
      while (!monitorCancellation.IsCancellationRequested)
      {
        var bytesRead = await stream.ReadAsync(probe, monitorCancellation);
        if (bytesRead == 0)
        {
          requestCancellation.Cancel();
          return true;
        }

        // The protocol permits one JSON request per connection. Ignore any
        // trailing bytes while continuing to watch for the peer's FIN.
      }
    }
    catch (OperationCanceledException) when (monitorCancellation.IsCancellationRequested)
    {
      return false;
    }
    catch (IOException)
    {
      requestCancellation.Cancel();
      return true;
    }
    catch (SocketException)
    {
      requestCancellation.Cancel();
      return true;
    }

    return false;
  }
}
