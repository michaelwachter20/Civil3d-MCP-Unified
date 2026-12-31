// UndoGuard.cs - keeps, per open drawing, the AI's own undo steps on top of Civil 3D's undo history, so
// civil3d_drawing action=undo (DrawingCommands.UndoDrawingAsync) takes back only the AI's changes and never the
// user's. CivilExecution.RunInCommandContextAsync reports every AI run in command context (each is one undo step
// in Civil 3D, a failed one too); anything else that changes the drawing ends the AI's list, because UNDO could no
// longer reach the AI's steps without undoing that too: a command the user runs (Ctrl+Z included), and an edit made
// without a command (Properties palette, grips, the layer palette: entity or table-record changes while neither a
// command nor an AI request runs). A run that itself ran AutoCAD commands has an unknown undo effect and is never
// undone by the AI. Reads add nothing (they run outside command context). Each AI run also records the objects it
// added and erased; when the AI's queued UNDO ends, they are checked (added ones gone, erased ones back) and the result
// kept for getUndoCheck (idea from meococ/765T-Forge, MIT, written fresh, 2026-12-10). Objects it only changed are
// counted, not checked: the answer says so instead of "ok". A step that changed a surface that was already there is
// undone only when the caller says so (undoSurfaceEdits): Civil 3D's own undo of one ended Civil 3D 2025 or left the
// change in place (nezolder/civil3d-mcp-roslyn, MIT, live 2025.2.6; written fresh, 2026-12-29). In
// 2027 it worked each time it was tried (2026-12-30: points, a boundary, a raise, three at once on 20,000 points), so the
// question stays for the kinds of edit that weren't.
// The approach follows ctrlxbruce/Autocad-Civil3D-MCP (MIT, Util/UndoTracker.cs); written for this plugin's host gate.
// Main thread only (document and database events, and the calls from CivilExecution).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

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
    /// <summary>The run only closed the undo group of the run before it, which adds nothing to Civil 3D's undo list.</summary>
    public bool OnlyClosed { get; set; }
    /// <summary>Why a step kept nothing: a measurement (MeasureAsync, never committed) or a failure.</summary>
    public string? KeptNothingBecause { get; set; }
    /// <summary>Objects the run added and erased (up to <see cref="TrackedPerStep"/> each), so an undo of it can be
    /// checked afterwards: the added ones must be gone and the erased ones back.</summary>
    public List<ObjectId> Added { get; } = new();
    public List<ObjectId> Erased { get; } = new();
    /// <summary>Everything the run made, without a limit: what separates a new object from one that was already there.</summary>
    public HashSet<ObjectId> Created { get; } = new();
    /// <summary>Objects that were there before and that the run changed (up to <see cref="TrackedPerStep"/>), and the
    /// surfaces among them (all of them). An undo can't be checked on these.</summary>
    public HashSet<ObjectId> Changed { get; } = new();
    public HashSet<ObjectId> ChangedSurfaces { get; } = new();
  }

  /// <summary>How many added, erased and changed objects each step remembers for the check after an undo (a sample is
  /// enough to tell an undo that didn't take).</summary>
  private const int TrackedPerStep = 500;

  /// <summary>The check of one queued AI undo: what it should take back, and once the UNDO command ended, the result.</summary>
  private sealed class UndoCheck
  {
    public required int Id { get; init; }
    public required List<ObjectId> Added { get; init; }
    public required List<ObjectId> Erased { get; init; }
    /// <summary>How many objects that were already there the undone steps changed: whether those are back isn't known.</summary>
    public required int Changed { get; init; }
    /// <summary>The oldest undone change, whether an empty step may be in the way of it, and the areas of the lots it changed
    /// as they were before the undo (only for a lot line slide undone on its own: that always changes them).</summary>
    public Step? Oldest { get; init; }
    public bool EmptyStepPossible { get; set; }
    public Dictionary<ObjectId, double> Areas { get; init; } = new();
    public bool Lots { get; init; }
    public bool Done { get; set; }
    public Dictionary<string, object?>? Result { get; set; }
  }

  private static readonly Autodesk.AutoCAD.Runtime.RXClass LotClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Autodesk.Civil.DatabaseServices.Parcel));
  private static readonly Autodesk.AutoCAD.Runtime.RXClass LotLineClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Autodesk.Civil.DatabaseServices.ParcelSegment));
  private static int _nextCheckId;

  private sealed class State
  {
    public readonly List<Step> Steps = new(); // oldest first
    public Step? Running;                     // the AI run in progress in this drawing
    public string? EndedBy;                   // why the list was last emptied
    public int OurQueuedUndos;                // UNDO commands we queued that haven't started yet
    public DateTime LastAiEndUtc;             // when the last AI run or queued UNDO ended
    public long UserEdits;                    // the user's own changes to drawing content (UserEditCount)
    public Database? Watched;                 // the database whose events are hooked, held so it isn't collected
    public UndoCheck? Check;                  // the last queued AI undo's check
    public bool CheckArmed;                   // our queued UNDO has started; check it when it ends
    public bool EmptyStep;                    // the last AI undo took back lots, and Civil 3D added an empty step of its own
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
      document.CommandEnded += (_, e) => OnCommandEnd(document, state, e.GlobalCommandName);
      document.CommandCancelled += (_, e) => OnCommandEnd(document, state, e.GlobalCommandName);
      document.CommandFailed += (_, e) => OnCommandEnd(document, state, e.GlobalCommandName);
      var database = document.Database;
      // Held for as long as the drawing is open: the events below are subscribed on this managed object, and if it
      // were collected they could stop firing, so user edits would no longer be counted and approval tokens would
      // again survive them (2026-12-04, from the review of bimwright/dwg-mcp).
      state.Watched = database;
      database.ObjectAppended += (_, e) => { RecordAiChange(state, e.DBObject, erased: false); OnDatabaseChange(state, e.DBObject); };
      database.ObjectModified += (_, e) => { RecordAiEdit(state, e.DBObject); OnDatabaseChange(state, e.DBObject); };
      database.ObjectErased += (_, e) => { if (e.Erased) RecordAiChange(state, e.DBObject, erased: true); OnDatabaseChange(state, e.DBObject); };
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
      state.CheckArmed = state.Check is { Done: false };
      return;
    }

    if (OwnOrHarmless.Contains(name)) return;
    End(state, name is "U" or "UNDO" or "REDO" or "MREDO" ? "an undo or redo in Civil 3D" : $"the {name} command");
  }

  private static void OnCommandEnd(Document document, State state, string command)
  {
    if (state.Running == null && Bare(command) == "UNDO")
    {
      state.LastAiEndUtc = DateTime.UtcNow;
      if (state.CheckArmed && state.Check is { Done: false } check)
      {
        state.CheckArmed = false;
        if (check.EmptyStepPossible && NothingTakenBack(state, check))
        {
          // The step Civil 3D added was undone in place of the AI's oldest one, which is next.
          check.EmptyStepPossible = false;
          state.OurQueuedUndos++;
          document.SendStringToExecute("_.UNDO 1 ", true, false, false);
          return;
        }

        // Still there when this undo took back only what came after it.
        state.EmptyStep = check.Lots || check.EmptyStepPossible;
        RunCheck(check);
      }
    }
  }

  /// <summary>
  /// Whether the oldest of the undone changes is still all there. After an undo that takes back lots or lot lines, Civil 3D
  /// adds one empty undo step (seen live 2026-12-29, every time, for lots only), so the next undo stops one short. Undoing
  /// one more is safe only with this proof that the AI's own step is still to come.
  /// </summary>
  private static bool NothingTakenBack(State state, UndoCheck check)
  {
    try
    {
      if (check.Oldest is not { } step) return false;
      if (step.Added.Count + step.Erased.Count > 0)
        return step.Added.All(id => id.IsValid && !id.IsErased) && step.Erased.All(id => id.IsValid && id.IsErased);
      return check.Areas.Count > 0 && LotAreas(state.Watched!, check.Areas.Keys) is var now && check.Areas.All(one => now.TryGetValue(one.Key, out var area) && Math.Abs(area - one.Value) <= Math.Abs(one.Value) * 1e-9);
    }
    catch (Exception)
    {
      return false;
    }
  }

  private static Dictionary<ObjectId, double> LotAreas(Database database, IEnumerable<ObjectId> ids)
  {
    var areas = new Dictionary<ObjectId, double>();
    using var reader = database.TransactionManager.StartOpenCloseTransaction();
    foreach (var id in ids.Where(id => id.IsValid && !id.IsErased && IsLot(id)))
      if (reader.GetObject(id, OpenMode.ForRead) is Autodesk.Civil.DatabaseServices.Parcel lot) areas[id] = lot.Area;
    reader.Commit();
    return areas;
  }

  private static bool IsLot(ObjectId id) =>
    id.IsValid && (id.ObjectClass.IsDerivedFrom(LotClass) || id.ObjectClass.IsDerivedFrom(LotLineClass));

  /// <summary>Remembers an object an AI run added or erased (Entities and table entries; up to TrackedPerStep each).
  /// An object the same run added and then erased is neither.</summary>
  private static void RecordAiChange(State state, DBObject? changed, bool erased)
  {
    try
    {
      if (state.Running is not { } step || changed == null) return;
      var id = changed.ObjectId;
      if (id.IsNull) return;
      // The parts of a block or an attribute list go with their owner and are never marked erased themselves, and the
      // font list only grows: an undo that took everything back was said not to have (seen live 2026-12-31).
      if (changed is BlockBegin or BlockEnd or SequenceEnd || id.ObjectClass.Name == "AcDbFontTableRecord") return;
      if (!erased) step.Created.Add(id);
      if (erased)
      {
        // Created too: Civil 3D can report one object erased twice.
        if (step.Added.Remove(id) || step.Created.Contains(id)) return;
        if (step.Erased.Count < TrackedPerStep) step.Erased.Add(id);
      }
      else if (step.Added.Count < TrackedPerStep)
      {
        step.Added.Add(id);
      }
    }
    catch (Exception)
    {
      // Never throw inside Civil 3D's notifications.
    }
  }

  /// <summary>Remembers an object that was there before and that an AI run changed (tables and dictionaries, which change
  /// whenever something is put into them, left out). Called for every notification, so it only looks at ids and types.</summary>
  private static void RecordAiEdit(State state, DBObject? changed)
  {
    try
    {
      if (state.Running is not { } step || changed is not (Entity or SymbolTableRecord)) return;
      if (changed is BlockTableRecord) return; // changes whenever an entity is added to it
      var surface = changed is CivilSurface;
      if (!surface && step.Changed.Count >= TrackedPerStep) return;
      var id = changed.ObjectId;
      if (id.IsNull || step.Changed.Contains(id) || step.Created.Contains(id)) return;
      if (step.Changed.Count < TrackedPerStep) step.Changed.Add(id);
      if (surface) step.ChangedSurfaces.Add(id);
    }
    catch (Exception)
    {
      // Never throw inside Civil 3D's notifications.
    }
  }

  /// <summary>
  /// After the AI's queued UNDO ended: every object its undone steps added should be gone (erased) and every object
  /// they erased back. Idea from meococ/765T-Forge (MIT, UndoVerifier.cs; written fresh, 2026-12-10). The undo answered
  /// before UNDO ran, so the result is kept for <see cref="CheckResult"/>. <c>ok</c> is null when the steps only changed
  /// objects that were already there: nothing could be checked, which used to be answered as ok (2026-12-29).
  /// </summary>
  private static void RunCheck(UndoCheck check)
  {
    var stillThere = check.Added.Where(id => id.IsValid && !id.IsErased).Select(id => id.Handle.ToString()).ToList();
    var notBack = check.Erased.Where(id => id.IsValid && id.IsErased).Select(id => id.Handle.ToString()).ToList();
    var looked = check.Added.Count + check.Erased.Count;
    bool? ok = stillThere.Count > 0 || notBack.Count > 0 ? false : looked > 0 ? true : null;
    var changedNote = check.Changed > 0
      ? " They also changed objects that were already there; whether those are back wasn't checked: read them before building on them."
      : string.Empty;
    check.Result = new Dictionary<string, object?>
    {
      ["done"] = true,
      ["ok"] = ok,
      ["checked"] = looked,
      ["changedNotChecked"] = check.Changed > 0 ? check.Changed : null,
      ["addedStillThere"] = stillThere.Count > 0 ? stillThere.Take(20).ToList() : null,
      ["erasedNotBack"] = notBack.Count > 0 ? notBack.Take(20).ToList() : null,
      ["note"] = ok switch
      {
        true => "Checked: what the AI's changes added is gone, and what they erased is back." + changedNote,
        false => "The undo didn't take everything back: some objects the AI added are still there, or some it erased aren't back. Tell the user; check the drawing (Ctrl+Z history, civil3d_query) before going on.",
        null => "NOT checked: the undone changes added or erased nothing, they only changed objects that were already there. Read those objects to see that the change is gone before building on it.",
      },
    };
    check.Done = true;
    PluginLog.Info("UndoGuard", $"Undo check {check.Id}: {(ok switch { true => "ok", null => "nothing to check", _ => $"{stillThere.Count} added still there, {notBack.Count} erased not back" })}.");
  }

  /// <summary>The result of undo check <paramref name="checkId"/> in <paramref name="document"/>: done with ok and what
  /// didn't come back, or not done yet (the queued UNDO hasn't ended), or null for an unknown check.</summary>
  public static Dictionary<string, object?>? CheckResult(Document document, int checkId)
  {
    var check = For(document).Check;
    if (check == null || check.Id != checkId) return null;
    return check.Done ? check.Result : new Dictionary<string, object?> { ["done"] = false };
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
    state.EmptyStep = false;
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

  /// <summary>
  /// The AI's newest change ran its commands inside an undo group that is closed now, so undoing it takes back exactly that
  /// change, as for any other. Call it once the group's UNDO End worked and nothing was taken back: in the run itself, or in
  /// the step after it (GradingCreator), which Civil 3D doesn't count as a step of its own: counted as one, undoing a grading
  /// took the change before it back too (seen live 2026-12-31).
  /// </summary>
  public static void MadeOneStep(Document document)
  {
    try
    {
      var state = For(document);
      if (state.Running is not { } running) return;
      if (running.RanCommands)
      {
        running.RanCommands = false;
      }
      else if (state.Steps.Count > 0 && state.Steps[^1].Method == running.Method)
      {
        state.Steps[^1].RanCommands = false;
        running.OnlyClosed = true;
      }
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
      if (step == null || step.OnlyClosed) return;
      step.Edit = succeeded && !keptNothing;
      if (!step.Edit) step.KeptNothingBecause = succeeded ? "a measurement, nothing kept"
        : step.RanCommands ? "stopped by an error; what its commands had already done stays" : "failed, nothing kept";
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
  /// undo effect, there aren't that many AI changes left, or one of them changed a surface that was already there and
  /// <paramref name="surfaceEditsToo"/> isn't given.
  /// </summary>
  public static (int Groups, IReadOnlyList<string> Runs, int Left) Plan(Document document, int changes, bool surfaceEditsToo)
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
      var reason = state.Steps.LastOrDefault(step => step.RanCommands) is { } blocking
        ? $"the AI's last change ({blocking.Method}) ran AutoCAD commands, whose undo effect isn't known"
        : state.EndedBy != null
          ? $"after the AI's last change came {state.EndedBy}, and undoing past it would undo that too"
          : "there is no change of the AI's in this drawing since Civil 3D started";
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
        $"Not undoing: {reason}. Ask the user to use Ctrl+Z in Civil 3D, or pass force=true only if they agree.");
    }

    if (changes > edits)
    {
      var before = state.Steps.LastOrDefault(step => step.RanCommands) is { } ranCommands
        ? $"{ranCommands.Method}, which ran AutoCAD commands whose undo effect isn't known"
        : state.EndedBy;
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
        $"Only {edits} of the AI's changes can be undone safely here" +
        (before != null ? $" (before them came {before})" : string.Empty) + ". Nothing was undone.");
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

    // A surface that one of the undone steps made goes with them, so it wasn't "already there".
    var undone = state.Steps.Skip(state.Steps.Count - groups).Where(step => step.Edit).ToList();
    var surfaces = SurfaceNames(undone.SelectMany(step => step.ChangedSurfaces).Except(undone.SelectMany(step => step.Created)));
    if (surfaces.Count > 0 && !surfaceEditsToo)
    {
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
        $"Not undone yet: this would undo a change to a surface that was already there ({string.Join(", ", surfaces)}). Civil 3D's own undo of such a change " +
        "closed Civil 3D 2025, or left the change in place (Ctrl+Z does the same); in 2027 it has worked each time it was tried. Safest: put the surface back by hand (remove the operation or edit it added). " +
        "To undo anyway, tell the user, let them save first if they want to, and call again with undoSurfaceEdits=true.");
    }

    return (groups, runs, edits - changes);
  }

  /// <summary>
  /// The AI's own undo steps, newest first, and what came before them (getUndoHistory): each step's request, whether it kept
  /// a change, and whether it ran commands, whose undo effect isn't known.
  /// </summary>
  public static Dictionary<string, object?> History(Document document)
  {
    var state = For(document);
    return new Dictionary<string, object?>
    {
      ["aiSteps"] = Enumerable.Reverse(state.Steps).Select(step => new Dictionary<string, object?>
      {
        ["request"] = step.Method,
        ["keptAChange"] = step.Edit,
        ["emptyBecause"] = step.Edit ? null : step.KeptNothingBecause,
        ["ranCommands"] = step.RanCommands ? true : null,
      }).ToList(),
      ["before"] = state.EndedBy,
    };
  }

  /// <summary>The names of the surfaces that are still in the drawing (their handles when they can't be read).</summary>
  private static List<string> SurfaceNames(IEnumerable<ObjectId> ids)
  {
    var names = new List<string>();
    foreach (var id in ids.Where(id => id.IsValid && !id.IsErased).Take(10))
    {
      try
      {
        using var reader = id.Database.TransactionManager.StartOpenCloseTransaction();
        names.Add(((CivilSurface)reader.GetObject(id, OpenMode.ForRead)).Name);
        reader.Commit();
      }
      catch (Exception)
      {
        names.Add($"handle {id.Handle}");
      }
    }

    return names;
  }

  /// <summary>Queues UNDO for <paramref name="groups"/> steps and drops them from the AI's list (main thread). Returns the
  /// id of the check run when that UNDO ends (<see cref="CheckResult"/>).</summary>
  public static int StartUndo(Document document, int groups)
  {
    var state = For(document);
    var undone = state.Steps.Skip(state.Steps.Count - groups).Where(step => step.Edit).ToList();
    state.Check = new UndoCheck
    {
      Id = Interlocked.Increment(ref _nextCheckId),
      Added = undone.SelectMany(step => step.Added).Distinct().ToList(),
      Erased = undone.SelectMany(step => step.Erased).Distinct().ToList(),
      Changed = undone.SelectMany(step => step.Changed).Except(undone.SelectMany(step => step.Created)).Count(),
      Oldest = undone.FirstOrDefault(),
      EmptyStepPossible = state.EmptyStep,
      Areas = undone is [{ Method: "adjustParcelLotLine" } slide] ? LotAreas(document.Database, slide.Changed) : new(),
      Lots = undone.Any(step => step.Created.Concat(step.Changed).Concat(step.Erased).Any(IsLot)),
    };
    state.CheckArmed = false;
    state.Steps.RemoveRange(state.Steps.Count - groups, groups);
    state.OurQueuedUndos++;
    document.SendStringToExecute($"_.UNDO {groups} ", true, false, false);
    return state.Check.Id;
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
