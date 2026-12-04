// UndoGuard.cs - keeps, per open drawing, the AI's own undo steps on top of Civil 3D's undo history, so
// civil3d_drawing action=undo (DrawingCommands.UndoDrawingAsync) takes back only the AI's changes and never the
// user's. CivilExecution.RunInCommandContextAsync reports every AI run in command context (each is one undo step
// in Civil 3D, a failed one too); anything else that changes the drawing ends the AI's list, because UNDO could no
// longer reach the AI's steps without undoing that too: a command the user runs (Ctrl+Z included), and an edit made
// without a command (Properties palette, grips, the layer palette: entity or table-record changes while neither a
// command nor an AI request runs). A run that itself ran AutoCAD commands has an unknown undo effect and is never
// undone by the AI. Reads add nothing (they run outside command context).
// The approach follows ctrlxbruce/Autocad-Civil3D-MCP (MIT, Util/UndoTracker.cs); written for this plugin's host gate.
// Main thread only (document and database events, and the calls from CivilExecution).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>The AI's undo steps per drawing, and the check before an AI undo.</summary>
internal static class UndoGuard
{
  /// <summary>One undo step the AI made: the request method, and whether it kept a change or ran commands.</summary>
  private sealed class Step
  {
    public required string Method { get; init; }
    public bool Edit { get; set; }
    public bool RanCommands { get; set; }
    /// <summary>Why a step kept nothing: a measurement (MeasureAsync, never committed) or a failure.</summary>
    public string? KeptNothingBecause { get; set; }
  }

  private sealed class State
  {
    public readonly List<Step> Steps = new(); // oldest first
    public Step? Running;                     // the AI run in progress in this drawing
    public string? EndedBy;                   // why the list was last emptied
    public int OurQueuedUndos;                // UNDO commands we queued that haven't started yet
    public DateTime LastAiEndUtc;             // when the last AI run or queued UNDO ended
    public long UserEdits;                    // the user's own changes to drawing content (UserEditCount)
    public Database? Watched;                 // the database whose events are hooked, held so it isn't collected
  }

  // Commands that are part of the AI's own runs (command context itself, undo grouping) or not drawing work.
  private static readonly HashSet<string> OwnOrHarmless = new(StringComparer.OrdinalIgnoreCase)
  {
    "EXECUTEFUNCTION", "COMMANDLINE", "QSAVE", "SAVE", "SAVEAS",
  };

  private static readonly Dictionary<IntPtr, State> States = new();
  private static bool _initialized;

  /// <summary>Hooks every open drawing and the ones opened later. Main thread, at plugin load.</summary>
  public static void Initialize()
  {
    if (_initialized) return;
    _initialized = true;
    foreach (Document document in App.DocumentManager) Hook(document);
    App.DocumentManager.DocumentCreated += (_, e) => Hook(e.Document);
    App.DocumentManager.DocumentToBeDestroyed += (_, e) => States.Remove(e.Document.UnmanagedObject);
  }

  private static State For(Document document)
  {
    if (!States.TryGetValue(document.UnmanagedObject, out var state))
    {
      States[document.UnmanagedObject] = state = new State();
    }

    return state;
  }

  private static void Hook(Document? document)
  {
    if (document == null) return;
    try
    {
      var state = For(document);
      document.CommandWillStart += (_, e) => OnCommandStart(state, e.GlobalCommandName);
      document.CommandEnded += (_, e) => OnCommandEnd(state, e.GlobalCommandName);
      document.CommandCancelled += (_, e) => OnCommandEnd(state, e.GlobalCommandName);
      document.CommandFailed += (_, e) => OnCommandEnd(state, e.GlobalCommandName);
      var database = document.Database;
      // Held for as long as the drawing is open: the events below are subscribed on this managed object, and if it
      // were collected they could stop firing, so user edits would no longer be counted and approval tokens would
      // again survive them (2026-12-04, from the review of bimwright/dwg-mcp).
      state.Watched = database;
      database.ObjectAppended += (_, e) => OnDatabaseChange(state, e.DBObject);
      database.ObjectModified += (_, e) => OnDatabaseChange(state, e.DBObject);
      database.ObjectErased += (_, e) => OnDatabaseChange(state, e.DBObject);
    }
    catch (Exception exception)
    {
      PluginLog.Warn("UndoGuard", $"Could not watch a drawing for the undo guard: {exception.Message}");
    }
  }

  private static string Bare(string command) => command.Trim().TrimStart('_', '.', '-').ToUpperInvariant();

  private static void OnCommandStart(State state, string command)
  {
    var name = Bare(command);
    if (state.Running != null)
    {
      // Inside an AI run: command context itself and undo grouping are the run's own; anything else makes its undo
      // effect unknown (acad_command, a sync, an import dialog).
      if (!OwnOrHarmless.Contains(name) && name != "UNDO") state.Running.RanCommands = true;
      return;
    }

    if (name == "UNDO" && state.OurQueuedUndos > 0)
    {
      state.OurQueuedUndos--;
      return;
    }

    if (OwnOrHarmless.Contains(name)) return;
    End(state, name is "U" or "UNDO" or "REDO" or "MREDO" ? "an undo or redo in Civil 3D" : $"the {name} command");
  }

  private static void OnCommandEnd(State state, string command)
  {
    if (state.Running == null && Bare(command) == "UNDO") state.LastAiEndUtc = DateTime.UtcNow;
  }

  private static void OnDatabaseChange(State state, DBObject? changed)
  {
    try
    {
      if (state.Running != null) return;
      // Civil 3D updates objects of its own just after a command or an AI run ends, and an AI read or preview edits
      // objects inside a transaction it rolls back; none of that is the user's.
      if (DateTime.UtcNow - state.LastAiEndUtc < TimeSpan.FromSeconds(2)) return;
      if (PluginRuntime.AiActiveWithin(TimeSpan.FromSeconds(2))) return;
      if (IsDrawingContent(changed)) state.UserEdits++;
      if (state.Steps.Count == 0) return;
      if (!string.IsNullOrEmpty(CommandLineMonitor.ActiveCommandNames())) return; // a command: seen by OnCommandStart
      if (changed is not (Entity or SymbolTableRecord)) return;
      End(state, $"a change made outside a command (to a {changed.GetType().Name}, for example in the Properties palette or with grips)");
    }
    catch (Exception)
    {
      // Never throw inside Civil 3D's notifications.
    }
  }

  /// <summary>
  /// Whether a change is to the drawing's content, for <see cref="UserEditCount"/>: entities and table entries (layers,
  /// styles, blocks), but not viewports, view records or layouts, which change when the user only switches tabs or
  /// zooms.
  /// </summary>
  private static bool IsDrawingContent(DBObject? changed) => changed switch
  {
    Viewport => false,
    AbstractViewTableRecord => false,
    Entity or SymbolTableRecord => true,
    _ => false,
  };

  /// <summary>
  /// How many changes the user has made to the drawing's content (not the AI, not tab switches or zooms) since Civil 3D
  /// opened it. getDrawingInfo reports it, so the approval fingerprint (approvalPolicy.ts) changes when the user edits
  /// between an approval and its call: before, it held only the file, units, the unsaved flag and object counts, so in
  /// a drawing that already had unsaved changes a move or a property change left an approval valid (2026-12-04, from
  /// LuiccianDev/autocad-mcp's review; seen live: a viewport scale change left the fingerprint as it was).
  /// </summary>
  public static long UserEditCount(Document document)
  {
    try { return For(document).UserEdits; }
    catch (Exception) { return 0; }
  }

  private static void End(State state, string why)
  {
    if (state.Steps.Count > 0 || state.EndedBy == null) state.EndedBy = why;
    state.Steps.Clear();
  }

  /// <summary>An AI run in command context is about to start in <paramref name="document"/> (main thread).</summary>
  public static void RunStarting(Document document, string method)
  {
    try
    {
      var state = For(document);
      state.Running = new Step { Method = method };
    }
    catch (Exception)
    {
      // The guard must never stop a write.
    }
  }

  /// <summary>The AI run ended: one undo step in Civil 3D whatever happened. <paramref name="succeeded"/> says whether it
  /// ran to the end, <paramref name="keptNothing"/> whether it was a measurement that is never committed; either way
  /// short of a kept change leaves an empty step. 2026-12-04: measurements used to be listed as "failed".</summary>
  public static void RunEnded(Document document, bool succeeded, bool keptNothing = false)
  {
    try
    {
      var state = For(document);
      var step = state.Running;
      state.Running = null;
      state.LastAiEndUtc = DateTime.UtcNow;
      if (step == null) return;
      step.Edit = succeeded && !keptNothing;
      if (!step.Edit) step.KeptNothingBecause = succeeded ? "a measurement, nothing kept" : "failed, nothing kept";
      state.Steps.Add(step);
    }
    catch (Exception)
    {
      // The guard must never stop a write.
    }
  }

  /// <summary>
  /// How many of Civil 3D's undo steps undoing the AI's last <paramref name="changes"/> changes takes, and which runs
  /// they were. Throws CIVIL3D.CONFLICT, nothing undone, when that would undo the user's work or a run with an unknown
  /// undo effect, or there aren't that many AI changes left.
  /// </summary>
  public static (int Groups, IReadOnlyList<string> Runs, int Left) Plan(Document document, int changes)
  {
    var state = For(document);
    var edits = 0;
    foreach (var step in Enumerable.Reverse(state.Steps))
    {
      if (step.RanCommands) break;
      if (step.Edit) edits++;
    }

    if (edits == 0)
    {
      var reason = state.Steps.Count > 0 && state.Steps[^1].RanCommands
        ? $"the AI's last change ({state.Steps[^1].Method}) ran AutoCAD commands, whose undo effect isn't known"
        : state.EndedBy != null
          ? $"after the AI's last change came {state.EndedBy}, and undoing past it would undo that too"
          : "there is no change of the AI's in this drawing since Civil 3D started";
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
        $"Not undoing: {reason}. Ask the user to use Ctrl+Z in Civil 3D, or pass force=true only if they agree.");
    }

    if (changes > edits)
    {
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
        $"Only {edits} of the AI's changes can be undone safely here" +
        (state.EndedBy != null ? $" (before them came {state.EndedBy})" : string.Empty) + ". Nothing was undone.");
    }

    var groups = 0;
    var found = 0;
    var runs = new List<string>();
    for (var index = state.Steps.Count - 1; index >= 0 && found < changes; index--)
    {
      groups++;
      var step = state.Steps[index];
      runs.Add(step.Edit ? step.Method : $"{step.Method} ({step.KeptNothingBecause ?? "nothing kept"})");
      if (step.Edit) found++;
    }

    return (groups, runs, edits - changes);
  }

  /// <summary>Queues UNDO for <paramref name="groups"/> steps and drops them from the AI's list (main thread).</summary>
  public static void StartUndo(Document document, int groups)
  {
    var state = For(document);
    state.Steps.RemoveRange(state.Steps.Count - groups, groups);
    state.OurQueuedUndos++;
    document.SendStringToExecute($"_.UNDO {groups} ", true, false, false);
  }

  /// <summary>A forced UNDO the user agreed to: the AI's list no longer matches the history, so it ends.</summary>
  public static void ForcedUndo(Document document, int steps)
  {
    var state = For(document);
    End(state, "an undo the user agreed to");
    state.OurQueuedUndos++;
    document.SendStringToExecute($"_.UNDO {steps} ", true, false, false);
  }
}
