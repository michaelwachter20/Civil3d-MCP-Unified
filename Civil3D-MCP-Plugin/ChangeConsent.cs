// ChangeConsent.cs - "Ask me first" on the ribbon's AI Limits panel: with it on, every change the AI asks for waits for
// the user's Allow in Civil 3D (ConsentWindow, which the AI can't answer). Asked once per request, before the change
// queues for Civil 3D, showing what would run and with what; a no, or no answer within 50 s, changes nothing. A yes in the
// points or file window (PointCreationGate, FileWriteGate) counts, so nobody is asked twice for one change. Every write
// checks again as it starts (AiPermissions.RequireDrawingWrite) and refuses when no yes was given, so a write that forgot
// to ask is stopped, not let through. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0: an owner's confirmation per
// change), written for this plugin's gate.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>The user's yes or no to one AI request, kept with that request.</summary>
internal static class ChangeConsent
{
  private const int TimeoutSeconds = 50;
  private const int DeclinedPauseSeconds = 30;
  private const int DetailLimit = 20_000;
  private static readonly AsyncLocal<Request?> Current = new();
  private static DateTime _lastDeclinedUtc = DateTime.MinValue;

  /// <summary>One request from the AI: what it asked for, and whether (and in which drawing) the user said yes.</summary>
  private sealed class Request(string method, JsonObject? parameters)
  {
    public string Method { get; } = method;

    public JsonObject? Parameters { get; } = parameters;

    public bool Given { get; set; }

    public string? Drawing { get; set; }
  }

  /// <summary>Starts a request with no yes yet (PluginRuntime). A job it starts shares it.</summary>
  public static void Begin(string method, JsonObject? parameters) => Current.Value = new Request(method, parameters);

  /// <summary>A yes the user gave in another window of this request (main thread).</summary>
  public static void Note()
  {
    if (Current.Value is not { } request) return;
    request.Given = true;
    request.Drawing = PluginRuntime.GetActiveDrawingIdentity();
  }

  /// <summary>Asks the user when "Ask me first" is on and this request has no yes yet. CIVIL3D.USER_DECLINED for a no, no
  /// answer, or a no less than 30 s ago.</summary>
  public static async Task RequireAsync()
  {
    if (!AiPermissions.AskFirst || Current.Value is not { Given: false } request) return;
    var sinceNo = DateTime.UtcNow - _lastDeclinedUtc;
    if (sinceNo < TimeSpan.FromSeconds(DeclinedPauseSeconds))
    {
      throw new JsonRpcDispatchException("CIVIL3D.USER_DECLINED",
        $"The user said no to a change {sinceNo.TotalSeconds:0} s ago, so Civil 3D didn't ask again. Nothing was changed. Ask the user in the chat; if they want it, try again after {DeclinedPauseSeconds} s from their no.");
    }

    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    var allowed = await CivilExecution.OnMainThreadAsync(() =>
    {
      // The caller may have hung up while Civil 3D was busy: don't ask for nobody.
      cancellation.ThrowIfCancellationRequested();
      var drawing = App.DocumentManager.MdiActiveDocument?.Name;
      var yes = ConsentWindow.Ask("Civil 3D MCP: allow this change?",
        "The AI (Civil 3D MCP) wants to make a change" + (string.IsNullOrWhiteSpace(drawing) ? ":" : $" in {Path.GetFileName(drawing)}:"),
        Summary(request), Details(request), TimeoutSeconds, "ChangeConsent");
      if (yes) Note();
      return Task.FromResult(yes);
    });
    if (allowed) return;
    _lastDeclinedUtc = DateTime.UtcNow;
    throw new JsonRpcDispatchException("CIVIL3D.USER_DECLINED",
      $"The user has \"Ask me first\" on and didn't allow this change in Civil 3D (said no, or didn't answer within {TimeoutSeconds} s). Nothing was changed.");
  }

  /// <summary>The check as a change starts (main thread): with "Ask me first" on, only with a yes given for the drawing it
  /// is about to change.</summary>
  public static void RequireGiven()
  {
    if (!AiPermissions.AskFirst || Current.Value is not { } request) return;
    if (!request.Given)
    {
      throw new JsonRpcDispatchException("CIVIL3D.USER_DECLINED",
        "The user has \"Ask me first\" on, and this change wasn't put to them (they may have turned it on while it waited). Nothing was changed. Send it once more, so they are asked.");
    }

    if (!string.Equals(request.Drawing, PluginRuntime.GetActiveDrawingIdentity(), StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", "The user allowed this change in another drawing than the one now in front. Nothing was changed.");
    }
  }

  /// <summary>The request in a line: the AI's own description when it gave one, else the method's name in words.</summary>
  private static string Summary(Request request)
  {
    var said = request.Parameters?["description"] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : string.Empty;
    var words = request.Method switch
    {
      "executeCode" => "run C# code it wrote",
      "runAcadCommand" => "run an AutoCAD command: " + request.Parameters?["command"]?.ToJsonString(),
      "scriptRun" => "run the saved script " + request.Parameters?["name"],
      _ => Words(request.Method) + Named(request.Parameters),
    };
    var line = said.Length == 0 ? words : $"{words} (it says: {said})";
    return line.Length > 400 ? line[..400] + "..." : line;
  }

  /// <summary>Which one it is about, so two questions in a row can be told apart: " 'C-101'" from a name the AI sent, the
  /// plain name before others such as layoutName; empty without one.</summary>
  internal static string Named(JsonObject? parameters)
  {
    var name = parameters?.Where(pair => pair.Key.EndsWith("name", StringComparison.OrdinalIgnoreCase))
      .OrderBy(pair => pair.Key.Equals("name", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
      .Select(pair => pair.Value is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "")
      .FirstOrDefault(text => text.Length > 0);
    return name == null ? "" : $" '{(name.Length > 80 ? name[..80] + "..." : name)}'";
  }

  /// <summary>"createSurfaceFromDem" as "create surface from dem".</summary>
  internal static string Words(string method)
  {
    var words = new StringBuilder();
    foreach (var letter in method)
    {
      if (char.IsUpper(letter) && words.Length > 0) words.Append(' ');
      words.Append(char.ToLowerInvariant(letter));
    }

    return words.ToString();
  }

  /// <summary>Everything the AI sent, one value a line, code as it is written.</summary>
  private static string Details(Request request)
  {
    if (request.Parameters is not { Count: > 0 } parameters) return "The AI sent no values with it.";
    var lines = parameters.Where(pair => pair.Value != null).Select(pair => pair.Value is JsonValue value && value.TryGetValue<string>(out var text)
      ? (text.Contains('\n') ? $"{pair.Key}:\n{text}\n" : $"{pair.Key} = {text}")
      : $"{pair.Key} = {pair.Value!.ToJsonString(new JsonSerializerOptions { WriteIndented = pair.Value is JsonObject or JsonArray { Count: > 3 } })}");
    var all = string.Join("\n", lines);
    return all.Length > DetailLimit ? all[..DetailLimit] + $"\n... and {all.Length - DetailLimit} more characters (too long to show)" : all;
  }
}