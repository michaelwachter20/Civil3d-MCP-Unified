// Command-line text and a short command history for every open drawing.
// JSON-RPC method (CommandDispatcher): getCommandLine, called by src/tools/domains/drawingRuntimeDomain.ts
// (civil3d_drawing action=command_line). Also used inside the plugin: CivilExecution names the active command in its
// CIVIL3D.HOST_BUSY message, and UndoGuard asks whether a command is running. (The undo guard itself, which keeps the
// AI's own undo steps, is UndoGuard.cs.)
// It never touches the drawing and does not use the host queue: command events are recorded from document events,
// and getCommandLine reads the main thread directly with a 3 s timeout, so it answers even while a request is stuck.
using Autodesk.AutoCAD.ApplicationServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// Lets the AI see what the user sees on the command line: the last command-line lines, the
/// commands running right now, and a short history of commands started/ended/cancelled in every
/// open drawing. Read without the request queue, so it works even when a request is stuck.
/// </summary>
internal static class CommandLineMonitor
{
  private const int MaxHistory = 100;
  private static readonly object Sync = new();
  private static readonly LinkedList<CommandEvent> History = new();
  private static readonly Dictionary<string, int> Active = new(StringComparer.OrdinalIgnoreCase);
  private static bool _initialized;

  internal sealed record CommandEvent(DateTime Utc, string Drawing, string Command, string Event);

  /// <summary>Call on the AutoCAD main thread at plugin load.</summary>
  public static void Initialize()
  {
    if (_initialized)
    {
      return;
    }

    _initialized = true;
    foreach (Document document in App.DocumentManager)
    {
      Attach(document);
    }

    App.DocumentManager.DocumentCreated += (_, e) => Attach(e.Document);
  }

  /// <summary>Subscribes to a document's command start/end/cancel/fail events so they are recorded in the history.</summary>
  private static void Attach(Document? document)
  {
    if (document == null)
    {
      return;
    }

    // Read the name when the event fires: a document's name changes when a drawing is opened into it.
    string Name() => Path.GetFileName(document.Name);
    document.CommandWillStart += (_, e) => Record(Name(), e.GlobalCommandName, "started", +1);
    document.CommandEnded += (_, e) => Record(Name(), e.GlobalCommandName, "ended", -1);
    document.CommandCancelled += (_, e) => Record(Name(), e.GlobalCommandName, "cancelled", -1);
    document.CommandFailed += (_, e) => Record(Name(), e.GlobalCommandName, "failed", -1);
  }


  /// <summary>
  /// Appends one command event (history capped at <see cref="MaxHistory"/>) and adjusts that command's running count
  /// by <paramref name="delta"/>. Thread-safe.
  /// </summary>
  private static void Record(string drawing, string command, string what, int delta)
  {
    lock (Sync)
    {
      History.AddLast(new CommandEvent(DateTime.UtcNow, drawing, command, what));
      while (History.Count > MaxHistory)
      {
        History.RemoveFirst();
      }

      Active.TryGetValue(command, out var count);
      count += delta;
      if (count > 0) Active[command] = count; else Active.Remove(command);
    }
  }

  /// <summary>Commands running now, from command events (safe on any thread).</summary>
  public static string ActiveCommandNames()
  {
    lock (Sync)
    {
      return string.Join(", ", Active.Keys);
    }
  }

  /// <summary>The last <paramref name="count"/> command events across all drawings, oldest first (safe on any thread).</summary>
  public static IReadOnlyList<CommandEvent> RecentCommands(int count)
  {
    lock (Sync)
    {
      return History.Skip(Math.Max(0, History.Count - count)).ToList();
    }
  }

  /// <summary>
  /// The commands started since <paramref name="since"/>, in order, each with how it ended: "ended", "cancelled", "failed"
  /// or "running". Without the plugin's own command-context wrapper. Safe on any thread.
  /// </summary>
  public static IReadOnlyList<(string Command, string Outcome)> OutcomesSince(DateTime since)
  {
    lock (Sync)
    {
      var outcomes = new List<(string Command, string Outcome)>();
      foreach (var e in History.Where(e => e.Utc >= since && !e.Command.Equals("EXECUTEFUNCTION", StringComparison.OrdinalIgnoreCase)))
      {
        if (e.Event == "started")
        {
          outcomes.Add((e.Command, "running"));
          continue;
        }

        var open = outcomes.FindLastIndex(one => one.Outcome == "running" && one.Command.Equals(e.Command, StringComparison.OrdinalIgnoreCase));
        if (open >= 0) outcomes[open] = (outcomes[open].Command, e.Event);
      }

      return outcomes;
    }
  }

  /// <summary>Last command-line lines. Main thread only.</summary>
  public static IReadOnlyList<string> LastLines(int count)
  {
    // AutoCAD returns the newest line first; return them oldest first, like the F2 history.
    var lines = Autodesk.AutoCAD.Internal.Utils.GetLastCommandLines(count, true);
    return lines == null ? Array.Empty<string>() : lines.Cast<string>().Reverse().ToList();
  }

  /// <summary>
  /// getCommandLine: the last <c>lines</c> command-line lines (optional, default 30, clamped 1-200), whether a command
  /// is active, the active command names (CMDNAMES, else from events), the last 20 command events, and a note when the
  /// main thread didn't answer within 3 s or Civil 3D is waiting on one of its windows. Read only; never throws for a
  /// busy host (lines and commandActive are then null).
  /// </summary>
  public static async Task<object?> GetCommandLineAsync(System.Text.Json.Nodes.JsonObject? parameters)
  {
    var lineCount = Math.Clamp(PluginRuntime.GetOptionalInt(parameters, "lines") ?? 30, 1, 200);
    IReadOnlyList<string>? lines = null;
    string? cmdNames = null;
    bool? commandActive = null;
    string? note = null;
    try
    {
      (lines, cmdNames, commandActive) = await CivilExecution.OnMainThreadAsync(() =>
        (LastLines(lineCount), Convert.ToString(App.GetSystemVariable("CMDNAMES")), Convert.ToInt32(App.GetSystemVariable("CMDACTIVE")) != 0),
        TimeSpan.FromSeconds(3));
    }
    catch (TimeoutException)
    {
      note = "Civil 3D's main thread didn't respond within 3 s (a modal dialog may be open, or Civil 3D is busy). Showing command events only.";
    }

    var dialog = WaitingDialog.ModalBlocker() ?? (WaitingDialog.Title() is { } title ? $"the '{title}' window" : null);
    if (dialog != null)
    {
      note = $"Civil 3D is waiting for someone to answer {dialog}.";
    }

    // CMDACTIVE reads 0 here while a command waits at a prompt (live 2026-12-31: CIRCLE, AeccCreateGrading), so a command
    // the events say is running counts too.
    var activeCommands = string.IsNullOrWhiteSpace(cmdNames) ? ActiveCommandNames() : cmdNames;
    return new Dictionary<string, object?>
    {
      ["lines"] = lines,
      ["commandActive"] = commandActive == false && !string.IsNullOrWhiteSpace(activeCommands) ? true : commandActive,
      ["activeCommands"] = activeCommands,
      ["recentCommands"] = RecentCommands(20).Select(e => new Dictionary<string, object?>
      {
        ["utc"] = e.Utc.ToString("HH:mm:ss"),
        ["drawing"] = e.Drawing,
        ["command"] = e.Command,
        ["event"] = e.Event,
      }).ToList(),
      ["note"] = note,
    };
  }
}
