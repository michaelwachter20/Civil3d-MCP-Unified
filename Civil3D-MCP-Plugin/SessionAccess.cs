// SessionAccess.cs - who may talk to this Civil 3D session. The listener (RpcTcpServer) answers on the loopback
// address, which every program and every signed-in Windows user on the computer can reach, and the MCP server's
// approval tokens are checked in the server, not here. So when the AI connection is turned on (PluginRuntime.
// StartServer), this makes a random session key and writes a session file into the Windows user's own profile
// (%LOCALAPPDATA%\Civil3DMcpPlugin\sessions\<process id>.json, through FileBoundary): session number, port, process id
// and the key. Every request must carry the key as the envelope's `auth` member (PluginRuntime.HandleRawRequestAsync);
// the MCP server reads the file by itself, so the user does nothing. A program that can't read the user's profile
// can't connect. Turning the connection off removes the file and forgets the key.
// It can't stop a program running as the same Windows user (it could read the file); nothing local can.
// CIVIL3D_MCP_REQUIRE_KEY=0 (in Civil 3D's environment) accepts requests without the key, for an old MCP server.
// The idea of a per-session token in the user's profile is common to several Civil 3D MCP servers reviewed (for
// example nezolder/civil3d-mcp-roslyn, MIT); this is written for this plugin.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

/// <summary>The session file and key of this Civil 3D's AI connection, and the check every request goes through.</summary>
internal static class SessionAccess
{
  /// <summary>Changes when the session file or the handshake changes, so the MCP server can tell what it talks to.</summary>
  public const int ProtocolVersion = 1;

  private static readonly object Sync = new();
  private static byte[]? _key;
  private static string? _fileName;
  private static int _port;
  private static int _sessionNumber;

  /// <summary>The folder of the session files, in the Windows user's own profile.</summary>
  public static string SessionsDirectory => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Civil3DMcpPlugin", "sessions");

  /// <summary>False only when CIVIL3D_MCP_REQUIRE_KEY=0 in Civil 3D's environment.</summary>
  public static bool KeyRequired =>
    !string.Equals(Environment.GetEnvironmentVariable("CIVIL3D_MCP_REQUIRE_KEY"), "0", StringComparison.Ordinal);

  /// <summary>This session's number (1 for port 8080, 2 for 8081, ...), or 0 while the connection is off.</summary>
  public static int SessionNumber { get { lock (Sync) return _key == null ? 0 : _sessionNumber; } }

  /// <summary>
  /// Makes a new key and writes the session file for <paramref name="port"/> / <paramref name="sessionNumber"/>; first
  /// removes session files of Civil 3D processes that are gone. Called once the listener is listening. Throws
  /// CIVIL3D.FILE_IO_ERROR when the file can't be written (the caller then stops the listener: a session nobody can
  /// connect to is no use).
  /// </summary>
  public static void Open(int port, int sessionNumber)
  {
    lock (Sync)
    {
      RemoveStaleFiles();
      var key = RandomNumberGenerator.GetBytes(32);
      var fileName = $"{Environment.ProcessId}.json";
      var content = SessionFileText(key, port, sessionNumber);
      FileBoundary.WriteFileWithinDirectoryAtomic(SessionsDirectory, fileName, content, overwrite: true);
      _key = key;
      _fileName = fileName;
      _port = port;
      _sessionNumber = sessionNumber;
      PluginLog.Info("SessionAccess", $"Session {sessionNumber} open on port {port}; session file {fileName}.");
    }
  }

  /// <summary>Writes the session file again with the same key and port, so `passwordRequired` follows the ribbon
  /// (SessionPassword.Changed). Does nothing while the connection is off. Never throws.</summary>
  public static void Refresh()
  {
    lock (Sync)
    {
      if (_key == null || _fileName == null) return;
      try
      {
        var content = SessionFileText(_key, _port, _sessionNumber);
        FileBoundary.WriteFileWithinDirectoryAtomic(SessionsDirectory, _fileName, content, overwrite: true);
      }
      catch (Exception exception)
      {
        PluginLog.Warn("SessionAccess", $"Could not update the session file: {exception.Message}");
      }
    }
  }

  /// <summary>Forgets the key and removes the session file (connection turned off, plugin unloading). Never throws.</summary>
  public static void Close()
  {
    lock (Sync)
    {
      var fileName = _fileName;
      _key = null;
      _fileName = null;
      if (fileName == null) return;
      try
      {
        FileBoundary.DeleteFileWithinDirectory(SessionsDirectory, fileName);
      }
      catch (Exception exception)
      {
        PluginLog.Warn("SessionAccess", $"Could not remove the session file {fileName}: {exception.Message}");
      }
    }
  }

  /// <summary>
  /// True when the request may run: it carries this session's key as its `auth` member (compared in constant time, so
  /// the answer time tells nothing about a guess), or the key isn't required. False while no session is open.
  /// </summary>
  public static bool IsAuthorized(JsonObject request)
  {
    if (!KeyRequired) return true;
    byte[]? key;
    lock (Sync) key = _key;
    if (key == null) return false;
    if (request["auth"] is not JsonValue value || !value.TryGetValue<string>(out var presented) || presented.Length != key.Length * 2)
    {
      return false;
    }

    byte[] presentedBytes;
    try
    {
      presentedBytes = Convert.FromHexString(presented);
    }
    catch (FormatException)
    {
      return false;
    }

    return CryptographicOperations.FixedTimeEquals(presentedBytes, key);
  }

  /// <summary>What a caller without the key learns: that a session is here, which, and how to connect. Nothing about
  /// the drawing or the work going on.</summary>
  public static object LimitedHealth()
  {
    lock (Sync)
    {
      return new Dictionary<string, object?>
      {
        ["connected"] = true,
        ["authorized"] = false,
        ["sessionNumber"] = _sessionNumber,
        ["port"] = _port,
        ["protocol"] = ProtocolVersion,
        ["passwordRequired"] = SessionPassword.IsSet,
        ["note"] = $"This Civil 3D session needs its session key. The MCP server reads it from {SessionsDirectory}; " +
          "update and restart the MCP server if it doesn't.",
      };
    }
  }

  /// <summary>The refusal for a request without the right key.</summary>
  public static JsonRpcDispatchException Refusal() => new(
    "CIVIL3D.AUTH_REQUIRED",
    "This Civil 3D session only accepts requests that carry its session key. The MCP server reads the key from the " +
    $"session file in {SessionsDirectory}; if this keeps happening, update and restart the MCP server, or turn the AI " +
    "connection off and on in Civil 3D.");

  /// <summary>The session file's JSON: protocol, session number, host, port, process id, key, start time, plugin
  /// version, and whether a key and a password are required.</summary>
  private static string SessionFileText(byte[] key, int port, int sessionNumber) => new JsonObject
  {
    ["protocol"] = ProtocolVersion,
    ["sessionNumber"] = sessionNumber,
    ["host"] = "127.0.0.1",
    ["port"] = port,
    ["processId"] = Environment.ProcessId,
    ["key"] = Convert.ToHexString(key).ToLowerInvariant(),
    ["startedAtUtc"] = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
    ["pluginVersion"] = typeof(SessionAccess).Assembly.GetName().Version?.ToString(),
    ["keyRequired"] = KeyRequired,
    ["passwordRequired"] = SessionPassword.IsSet,
  }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

  /// <summary>Removes session files whose Civil 3D process is gone (a crash or kill leaves them behind). Best effort.</summary>
  private static void RemoveStaleFiles()
  {
    try
    {
      if (!Directory.Exists(SessionsDirectory)) return;
      foreach (var path in Directory.EnumerateFiles(SessionsDirectory, "*.json"))
      {
        var name = Path.GetFileName(path);
        if (!int.TryParse(Path.GetFileNameWithoutExtension(name), out var processId) || IsCivil3DRunning(processId)) continue;
        try
        {
          FileBoundary.DeleteFileWithinDirectory(SessionsDirectory, name);
        }
        catch (Exception)
        {
          // Tried again next time.
        }
      }
    }
    catch (Exception exception)
    {
      PluginLog.Warn("SessionAccess", $"Could not tidy old session files: {exception.Message}");
    }
  }

  /// <summary>True when <paramref name="processId"/> is a running AutoCAD/Civil 3D process (not a reused id).</summary>
  private static bool IsCivil3DRunning(int processId)
  {
    if (processId == Environment.ProcessId) return true;
    try
    {
      using var process = Process.GetProcessById(processId);
      return !process.HasExited && process.ProcessName.Equals("acad", StringComparison.OrdinalIgnoreCase);
    }
    catch (Exception)
    {
      return false;
    }
  }
}
