// The host gate: the one way every handler (*Commands.cs) reaches the drawing. Every request is serialized through
// one SemaphoreSlim (PluginRuntime counts the queue and refuses beyond 64 waiting with CIVIL3D.HOST_BUSY), then:
// - ReadAsync runs on AutoCAD's main thread outside command context, no lock, an open-close transaction: no undo step.
// - WriteAsync waits until no command is active (CMDACTIVE), then runs in command context with a document lock and
//   one transaction committed on success: one undo step per request; ViewFollower then pans to what changed.
// - MeasureAsync / WithDocumentLockAsync / OnActiveDocumentAsync cover the few special cases (see each).
// Each request runs on the drawing active when its turn comes; a request bound to another drawing gets
// CIVIL3D.CONFLICT and changes nothing. Waiting past CIVIL3D_IDLE_WAIT_SECONDS gives CIVIL3D.HOST_BUSY, and work that
// never started is abandoned so it can't run late. Rule: handlers never open their own transaction or lock outside
// this class (CLAUDE.md rule 3).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// The serialized host gate for drawing reads and writes. Handlers call <see cref="ReadAsync{T}"/> or
/// <see cref="WriteAsync{T}"/> with a lambda that gets the active Document, CivilDocument, Database and Transaction.
/// </summary>
public static class CivilExecution
{
  /// <summary>One operation on the host at a time; every Read/Write/Measure call passes through it.</summary>
  private static readonly SemaphoreSlim HostExecutionGate = new(1, 1);

  // Main-thread context captured at plugin load. Read-only work is posted here so it
  // runs outside command context: every ExecuteInCommandContextAsync call is recorded
  // as an EXECUTEFUNCTION undo step, even when nothing changes.
  private static SynchronizationContext? _mainThreadContext;
  private static int _mainThreadId;

  /// <summary>The Windows id of AutoCAD's main thread, where its dialogs live (WaitingDialog).</summary>
  internal static uint MainWindowsThreadId { get; private set; }

  /// <summary>Civil 3D's main window, captured at startup, for WaitingDialog.ModalBlocker (zero when unknown).</summary>
  internal static IntPtr MainWindowHandle { get; private set; }

  /// <summary>How long a request waits before an open modal window is reported: long enough for a dialog that is
  /// just closing, short enough that the AI hears "busy" at once instead of after the idle wait.</summary>
  private static readonly TimeSpan ModalGrace = TimeSpan.FromSeconds(1.5);

  /// <summary>Throws CIVIL3D.HOST_BUSY, nothing run, when a modal window has blocked Civil 3D for longer than
  /// <see cref="ModalGrace"/> of <paramref name="waited"/>.</summary>
  private static void ThrowIfModalBlocked(System.Diagnostics.Stopwatch waited)
  {
    if (waited.Elapsed < ModalGrace) return;
    if (WaitingDialog.ModalBlocker() is { } blocker)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.HOST_BUSY",
        $"Civil 3D is waiting for someone to answer {blocker}. Nothing was run. Ask the user to answer or close it, then try again.");
    }
  }

  /// <summary>
  /// Set inside a command-context run that is known to keep no change (a measure, opening or switching drawings, a read
  /// in command context), so UndoGuard doesn't count its blank undo step as one of the AI's changes: "undo the AI's last
  /// change" then undid the blank step and left the real change (2026-12-03 review). A box per run, so every await
  /// inside the run sees the same one.
  /// </summary>
  private static readonly AsyncLocal<System.Runtime.CompilerServices.StrongBox<bool>?> RunKeptNothing = new();

  /// <summary>Marks the current command-context run as one that changes nothing (see <see cref="RunKeptNothing"/>).
  /// Internal for a write that only needs command context and keeps nothing (publishing a PDF).</summary>
  internal static void MarkRunKeptNothing()
  {
    if (RunKeptNothing.Value is { } box) box.Value = true;
  }

  /// <summary>
  /// Reads use command context only when CIVIL3D_READ_CONTEXT=command (the
  /// pre-2027-fork behavior, which adds an empty undo step per read).
  /// </summary>
  private static readonly bool ReadsUseCommandContext =
    string.Equals(Environment.GetEnvironmentVariable("CIVIL3D_READ_CONTEXT"), "command", StringComparison.OrdinalIgnoreCase);

  /// <summary>Call on the AutoCAD main thread (IExtensionApplication.Initialize).</summary>
  internal static void CaptureMainThreadContext()
  {
    // AutoCAD installs a plain SynchronizationContext here, whose Post runs on the
    // thread pool, so marshal through the main thread's WPF dispatcher instead.
    _mainThreadId = Environment.CurrentManagedThreadId;
    MainWindowsThreadId = WaitingDialog.CurrentThreadId();
    try
    {
      MainWindowHandle = App.MainWindow.Handle;
    }
    catch (Exception)
    {
      MainWindowHandle = IntPtr.Zero;
    }
    _mainThreadContext = new System.Windows.Threading.DispatcherSynchronizationContext(
      System.Windows.Threading.Dispatcher.CurrentDispatcher);
    PluginLog.Info("CivilExecution", $"Read-only requests run outside command context via {_mainThreadContext.GetType().Name}.");
  }

  /// <summary>
  /// Runs <paramref name="action"/> on the verified active drawing. <paramref name="write"/> true: command context,
  /// document lock, one transaction committed when the action returns (rolled back if it throws), then the view
  /// follows the changes unless <paramref name="followView"/> is false. <paramref name="write"/> false: main thread,
  /// no lock, an open-close transaction that is never committed. Throws CIVIL3D.NO_DRAWING (no drawing open),
  /// CIVIL3D.CONFLICT (active drawing changed while queued) and CIVIL3D.HOST_BUSY (a command kept running).
  /// </summary>
  public static async Task<T> ExecuteAsync<T>(Func<Document, CivilDocument, Database, Transaction, T> action, bool write, bool followView = true)
  {
    // The user's limits on the ribbon (AiPermissions): refused here, or the user asked first, before it takes a turn.
    if (write) await AiPermissions.RequireDrawingWriteAsync();

    Task<T> Run()
    {
      // Again once the work starts: the user may have lowered the level while it waited in the queue.
      if (write) AiPermissions.RequireDrawingWrite();
      var (doc, civilDoc) = GetVerifiedActiveDocuments();
      var database = doc.Database;
      T result;

      // Reads take no lock: opening objects for read doesn't need one, and a lock
      // taken outside command context is recorded as a blank undo step.
      using var documentLock = write ? doc.LockDocument() : null;
      using var changes = ViewFollower.Track(database);
      // A read uses an open-close transaction, which leaves the undo system alone: an ordinary one, aborted, emptied
      // the redo list, so redo found "Nothing to redo" after any read.
      if (write) PostCommitVerification.Begin();
      try
      {
        using (var transaction = write ? database.TransactionManager.StartTransaction() : database.TransactionManager.StartOpenCloseTransaction())
        {
          result = action(doc, civilDoc, database, transaction);

          if (write)
          {
            transaction.Commit();
          }
        }
      }
      catch
      {
        PostCommitVerification.Abandon();
        throw;
      }

      if (write)
      {
        // Re-read what the write promised, in a new transaction (PostCommitVerification.cs).
        result = PostCommitVerification.Finish(database, result);
      }

      if (write && followView)
      {
        ViewFollower.Follow(doc, changes);
      }

      return Task.FromResult(result);
    }

    return write ? await ExecuteInCommandContextAsync(Run) : await ExecuteReadOnlyAsync(Run);
  }

  /// <summary>How long a request waits for the user's (or an earlier) command to finish (CIVIL3D_IDLE_WAIT_SECONDS, default 30).</summary>
  private static TimeSpan IdleWait
  {
    get
    {
      var raw = Environment.GetEnvironmentVariable("CIVIL3D_IDLE_WAIT_SECONDS");
      return int.TryParse(raw, out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);
    }
  }

  /// <summary>
  /// Runs <paramref name="action"/> through the host gate in Autodesk command context (one undo step), after waiting
  /// until no command is active. Throws CIVIL3D.HOST_BUSY when Civil 3D stays busy longer than the idle wait or the
  /// queued work never starts. The action itself takes any lock or transaction it needs.
  /// </summary>
  public static Task<T> ExecuteInCommandContextAsync<T>(Func<Task<T>> action) => ExecuteInCommandContextAsync(action, null);

  /// <summary>The same, with a last step in a command context of its own.</summary>
  /// <param name="action">The work.</param>
  /// <param name="afterwards">Runs whether the work succeeded or not, in a command context of its own once Civil 3D is idle
  /// again and before any other request: for what can't be done while a command the work ran is still at its prompt
  /// (GradingCreator's UNDO End). A failure in it is logged, so it never hides the work's own result.</param>
  /// <param name="needed">Asked when the work has ended: whether <paramref name="afterwards"/> has to run (default yes).</param>
  public static async Task<T> ExecuteInCommandContextAsync<T>(Func<Task<T>> action, Func<Task>? afterwards, Func<bool>? needed = null)
  {
    return await ExecuteSerializedAsync(async () =>
    {
      // With no drawing open, command-context work never starts: say so now instead of after the idle wait.
      await RequireOpenDrawingAsync();
      // ExecuteInCommandContextAsync queued while another command is active can stay pending
      // forever and block every later request, so start only when Civil 3D is idle.
      await WaitForIdleAsync();
      if (afterwards == null) return await RunInCommandContextAsync(action);
      try
      {
        return await RunInCommandContextAsync(action);
      }
      finally
      {
        try
        {
          if (needed?.Invoke() ?? true)
          {
            await WaitForIdleAsync();
            await RunInCommandContextAsync(async () =>
            {
              MarkRunKeptNothing();
              await afterwards();
              return true;
            });
          }
        }
        catch (System.Exception exception)
        {
          PluginLog.Warn("Execution", $"The last step after a command didn't run: {exception.Message}");
        }
      }
    });
  }

  /// <summary>
  /// Work that locks the document but keeps nothing (a script preview, view_image): in command context, marked as
  /// keeping nothing. Under a lock outside command context Civil 3D still records a blank undo step that UndoGuard
  /// never saw, so the AI's next undo spent a step on it and left one real change in place (seen live 2026-12-10: a
  /// preview, then a view_image, between two changes). In command context the step is always there, once, and UndoGuard
  /// counts and skips it, as for MeasureAsync.
  /// </summary>
  public static Task<T> ExecuteKeepingNothingAsync<T>(Func<Task<T>> action)
  {
    return ExecuteInCommandContextAsync(() =>
    {
      MarkRunKeptNothing();
      return action();
    });
  }

  /// <summary>
  /// Opens, creates or switches drawings through the host gate. With no drawing open (Civil 3D's Start tab) there is
  /// no document for a command context to run in: queued work never starts, so the request waited the whole idle wait
  /// and then said "a command has been running" (Jjo37/new-acad found it live). Then the action runs directly on the
  /// main thread in application context, where the document manager works. With a drawing open it runs in command
  /// context as before.
  /// </summary>
  public static async Task<T> ExecuteDocumentOperationAsync<T>(Func<Task<T>> action)
  {
    return await ExecuteSerializedAsync(async () =>
    {
      var context = _mainThreadContext;
      if (context != null && await PostToMainThreadAsync(context, () => Task.FromResult(App.DocumentManager.MdiActiveDocument == null)))
      {
        PluginRuntime.SetOperationStage("running (no drawing open)");
        return await PostToMainThreadAsync(context, action);
      }

      await WaitForIdleAsync();
      return await RunInCommandContextAsync(() =>
      {
        // Opening, creating or switching drawings changes no drawing.
        MarkRunKeptNothing();
        return action();
      });
    });
  }

  /// <summary>Runs <paramref name="action"/> on AutoCAD's main thread, outside any command or transaction: where a
  /// window may be shown (PointCreationGate asks the user there). Runs it in place when already on that thread, or
  /// when the main thread's context was never captured.</summary>
  public static Task<T> OnMainThreadAsync<T>(Func<Task<T>> action)
  {
    var context = _mainThreadContext;
    if (context == null || Environment.CurrentManagedThreadId == _mainThreadId)
    {
      return action();
    }

    return PostToMainThreadAsync(context, action);
  }

  /// <summary>
  /// Runs work that must not modify the drawing on the AutoCAD main thread in
  /// application context, so it leaves no undo step. While a command is active it
  /// retries until the command ends (never queuing into command context, which can
  /// hang), and fails with CIVIL3D.HOST_BUSY after the idle wait. Falls back to command
  /// context when the main thread was never captured or CIVIL3D_READ_CONTEXT=command.
  /// </summary>
  public static async Task<T> ExecuteReadOnlyAsync<T>(Func<Task<T>> action)
  {
    return await ExecuteSerializedAsync(async () =>
    {
      var context = _mainThreadContext;
      if (context == null || ReadsUseCommandContext)
      {
        await WaitForIdleAsync();
        return await RunInCommandContextAsync(() =>
        {
          MarkRunKeptNothing();
          return action();
        });
      }

      var cancellationToken = PluginRuntime.GetCurrentRequestCancellationToken();
      var deadline = DateTime.UtcNow + IdleWait;
      var waited = System.Diagnostics.Stopwatch.StartNew();
      PluginRuntime.SetOperationStage("waiting for Civil 3D to be idle");
      while (true)
      {
        ThrowIfModalBlocked(waited);
        var (ran, value) = await PostToMainThreadAsync(context, async () =>
        {
          // A modal dialog with no command running used to be missed here: the read ran inside the dialog's message
          // loop. Waiting is right; past ModalGrace the loop refuses with the dialog's name (ThrowIfModalBlocked).
          if (Environment.CurrentManagedThreadId != _mainThreadId || IsCommandActive() || WaitingDialog.MainWindowBlocked())
          {
            return (false, default(T)!);
          }

          // The caller may have gone while this waited for the main thread: then don't spend its time on the read.
          cancellationToken.ThrowIfCancellationRequested();
          PluginRuntime.SetOperationStage("running");
          return (true, await action());
        });

        if (ran)
        {
          return value;
        }

        if (DateTime.UtcNow > deadline)
        {
          throw BusyError();
        }

        await Task.Delay(200, cancellationToken);
      }
    });
  }

  /// <summary>CIVIL3D.NO_DRAWING when Civil 3D has no drawing open (asked on the main thread).</summary>
  private static async Task RequireOpenDrawingAsync()
  {
    var context = _mainThreadContext;
    if (context != null && await PostToMainThreadAsync(context, () => Task.FromResult(App.DocumentManager.MdiActiveDocument == null)))
    {
      throw new JsonRpcDispatchException("CIVIL3D.NO_DRAWING",
        "No drawing is open in Civil 3D. Open one (civil3d_drawing action=open) or start one (action=new) first.");
    }
  }

  /// <summary>Waits (off the main thread) until no AutoCAD command is active.</summary>
  private static async Task WaitForIdleAsync()
  {
    var context = _mainThreadContext;
    if (context == null)
    {
      return;
    }

    var cancellationToken = PluginRuntime.GetCurrentRequestCancellationToken();
    var deadline = DateTime.UtcNow + IdleWait;
    var waited = System.Diagnostics.Stopwatch.StartNew();
    PluginRuntime.SetOperationStage("waiting for Civil 3D to be idle");
    while (await PostToMainThreadAsync(context, () => Task.FromResult(IsCommandActive())))
    {
      ThrowIfModalBlocked(waited);
      if (DateTime.UtcNow > deadline)
      {
        throw BusyError();
      }

      await Task.Delay(200, cancellationToken);
    }
  }

  /// <summary>
  /// The CIVIL3D.HOST_BUSY error for a request that waited too long: names the open Civil 3D window when one is
  /// waiting for an answer, otherwise the active command(s), and tells the AI what to do next.
  /// </summary>
  private static JsonRpcDispatchException BusyError()
  {
    var names = CommandLineMonitor.ActiveCommandNames();
    var dialog = WaitingDialog.Title();
    return new JsonRpcDispatchException(
      "CIVIL3D.HOST_BUSY",
      dialog != null
        ? $"Civil 3D is waiting for someone to answer its '{dialog}' window. Ask the user to answer it, then try again."
        : $"Civil 3D has had a command running for {IdleWait.TotalSeconds:0}s" + (names.Length > 0 ? $" ({names})" : string.Empty) +
          ". Finish or cancel it (Esc) and try again. Use civil3d_drawing action=command_line to see what it is waiting for.");
  }

  /// <summary>
  /// Queues <paramref name="action"/> with DocumentManager.ExecuteInCommandContextAsync and waits for its result. If
  /// the work hasn't started within the idle wait it is marked abandoned (so it never runs late) and
  /// CIVIL3D.HOST_BUSY is thrown.
  /// </summary>
  private static async Task<T> RunInCommandContextAsync<T>(Func<Task<T>> action)
  {
    var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    const int Pending = 0, Running = 1, Abandoned = 2;
    var state = Pending;
    // The request's context (which request, which drawing it expects, its cancellation): AutoCAD's command processor
    // calls Callback later without it, so inside a write the drawing check, the undo step's name and "is this the AI"
    // all read as no request (2026-12-03 review). Restored at the start of Callback.
    var requestContext = ExecutionContext.Capture();
    var cancellationToken = PluginRuntime.GetCurrentRequestCancellationToken();
    EventWindow? events = null;
    Document? drawing = null;

    async Task Callback(object? _)
    {
      // Never run late: whichever of "start" and "give up" happens first wins, atomically.
      if (Interlocked.CompareExchange(ref state, Running, Pending) != Pending)
      {
        PluginLog.Warn("CivilExecution", "Command-context work started after its request was abandoned; skipped.");
        return;
      }

      started.TrySetResult(true);
      if (requestContext != null) ExecutionContext.Restore(requestContext);

      // The user may have paused the AI, or the caller gone away, while this waited in the queue: run nothing then.
      if (AiPermissions.RequestRefusal(PluginRuntime.GetCurrentRequestOperation()) is { } paused && PluginRuntime.InAiRequest)
      {
        completion.TrySetException(paused);
        return;
      }

      if (cancellationToken.IsCancellationRequested)
      {
        completion.TrySetException(new OperationCanceledException(cancellationToken));
        return;
      }

      PluginRuntime.SetOperationStage("running");
      // Every run in command context is one undo step in Civil 3D: UndoGuard keeps the AI's own steps so an AI undo
      // never reaches the user's work.
      var document = App.DocumentManager.MdiActiveDocument;
      if (document != null) UndoGuard.RunStarting(document, PluginRuntime.GetCurrentRequestOperation());
      var keptNothing = new System.Runtime.CompilerServices.StrongBox<bool>(false);
      RunKeptNothing.Value = keptNothing;
      var succeeded = false;
      // A warning Civil 3D logs during an AI change goes into the answer, not into a window over the user's work.
      drawing = document;
      if (PluginRuntime.InAiRequest && _mainThreadContext != null) events = EventWindow.Start(document);
      T result = default!;
      Exception? failure = null;
      try
      {
        result = await action();
        succeeded = true;
      }
      catch (Exception ex)
      {
        failure = ex;
      }
      finally
      {
        if (document != null) UndoGuard.RunEnded(document, succeeded, keptNothing.Value);
      }

      // Last: the request goes on from here on another thread.
      if (failure != null) completion.TrySetException(failure);
      else completion.TrySetResult(result);
    }

    // DocumentManager.ExecuteInCommandContextAsync must be called on the main thread in
    // application context; from a background thread the work can stay queued forever.
    var context = _mainThreadContext;
    if (context != null)
    {
      await PostToMainThreadAsync(context, () =>
      {
        _ = App.DocumentManager.ExecuteInCommandContextAsync(Callback, null);
        return Task.FromResult(true);
      });
    }
    else
    {
      _ = App.DocumentManager.ExecuteInCommandContextAsync(Callback, null);
    }

    PluginLog.Debug("CivilExecution", "Queued command-context work.");
    PluginRuntime.SetOperationStage("waiting for Civil 3D to start the command");
    // Checked every quarter second: a modal window that blocks the start is reported after ModalGrace, not IdleWait.
    var queued = System.Diagnostics.Stopwatch.StartNew();
    while (!started.Task.IsCompleted && queued.Elapsed < IdleWait)
    {
      await Task.WhenAny(started.Task, Task.Delay(250));
      if (!started.Task.IsCompleted && queued.Elapsed >= ModalGrace && WaitingDialog.ModalBlocker() is { } blocker
          && Interlocked.CompareExchange(ref state, Abandoned, Pending) == Pending)
      {
        // Abandoned, so it must throw now whatever the window does next: the work will never start.
        PluginLog.Warn("CivilExecution", "Command-context work was blocked by a modal window; abandoned (it will not run).");
        throw new JsonRpcDispatchException(
          "CIVIL3D.HOST_BUSY",
          $"Civil 3D is waiting for someone to answer {blocker}. Nothing was run. Ask the user to answer or close it, then try again.");
      }
    }

    if (!started.Task.IsCompleted && Interlocked.CompareExchange(ref state, Abandoned, Pending) == Pending)
    {
      PluginLog.Warn("CivilExecution", $"Command-context work did not start within {IdleWait.TotalSeconds:0}s; abandoned (it will not run).");
      throw BusyError();
    }

    try
    {
      return await completion.Task;
    }
    finally
    {
      if (events != null) await FinishEventsAsync(events, drawing);
    }
  }

  /// <summary>
  /// Closes the event window a run opened and notes what was logged. After the run, not in it: Civil 3D adds the row to
  /// its list only once the command has ended (seen live 2026-12-29), so this waits for it, half a second at most, and
  /// only when the window was about to open or is open.
  /// </summary>
  private static async Task FinishEventsAsync(EventWindow events, Document? drawing)
  {
    var patience = TimeSpan.FromSeconds(2);
    try
    {
      while (await OnMainThreadAsync(events.RowsStillComing, patience)) await Task.Delay(30);
    }
    catch (TimeoutException)
    {
      // Civil 3D is busy; the end below runs once it is free.
    }

    try
    {
      await OnMainThreadAsync(() =>
      {
        using (events)
        {
          var logged = events.End(read: App.DocumentManager.MdiActiveDocument == drawing, out var more);
          PluginRuntime.NoteCivilWarnings(logged, more);
          return true;
        }
      }, patience);
    }
    catch (TimeoutException)
    {
      PluginLog.Warn("EventWindow", "Civil 3D is busy: the event window is closed once it is free, and this answer has no civil3dWarnings.");
    }
  }

  /// <summary>Runs a small read on the main thread outside the request queue, with a timeout.</summary>
  internal static async Task<T> OnMainThreadAsync<T>(Func<T> action, TimeSpan timeout)
  {
    var context = _mainThreadContext ?? throw new TimeoutException("No main-thread context.");
    var task = PostToMainThreadAsync(context, () => Task.FromResult(action()));
    if (await Task.WhenAny(task, Task.Delay(timeout)) != task)
    {
      throw new TimeoutException();
    }

    return await task;
  }

  /// <summary>
  /// Posts <paramref name="action"/> to the captured main-thread dispatcher and completes with its result or
  /// exception. Does not go through the host gate by itself.
  /// </summary>
  private static Task<T> PostToMainThreadAsync<T>(SynchronizationContext context, Func<Task<T>> action)
  {
    var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    // Flow the request's AsyncLocals (drawing identity, cancellation) explicitly.
    var executionContext = ExecutionContext.Capture();
    context.Post(_ =>
    {
      void Start(object? __)
      {
        _ = RunAsync();
      }

      async Task RunAsync()
      {
        try
        {
          completion.TrySetResult(await action());
        }
        catch (Exception ex)
        {
          completion.TrySetException(ex);
        }
      }

      if (executionContext != null)
      {
        ExecutionContext.Run(executionContext, Start, null);
      }
      else
      {
        Start(null);
      }
    }, null);
    return completion.Task;
  }

  /// <summary>True while an AutoCAD command is active (CMDACTIVE != 0). Main thread only; an unreadable value counts as busy.</summary>
  private static bool IsCommandActive()
  {
    try
    {
      return Convert.ToInt32(App.GetSystemVariable("CMDACTIVE")) != 0;
    }
    catch (Exception)
    {
      return true;
    }
  }

  /// <summary>
  /// Returns the active AutoCAD and Civil 3D documents, failing if no drawing is
  /// open or if the active drawing changed while the request was queued.
  /// Must be called on the AutoCAD main thread (inside command context).
  /// </summary>
  internal static (Document Document, CivilDocument CivilDocument) GetVerifiedActiveDocuments()
  {
    var doc = App.DocumentManager.MdiActiveDocument ?? throw new JsonRpcDispatchException("CIVIL3D.NO_DRAWING", "No active drawing is open in Civil 3D.");
    var expectedDrawingIdentity = PluginRuntime.GetExpectedDrawingIdentity();
    var activeDrawingIdentity = PluginRuntime.GetDrawingIdentity(doc);
    if (!string.IsNullOrWhiteSpace(expectedDrawingIdentity) &&
        !string.Equals(expectedDrawingIdentity, activeDrawingIdentity, StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.CONFLICT",
        $"The active drawing changed from '{expectedDrawingIdentity}' to '{activeDrawingIdentity}' while the operation was queued. No drawing changes were made.");
    }
    var civilDoc = CivilApplication.ActiveDocument ?? throw new JsonRpcDispatchException("CIVIL3D.NO_DRAWING", "No active Civil 3D document is available.");
    return (doc, civilDoc);
  }

  /// <summary>
  /// A read: main thread, no lock, an open-close transaction, no undo step. The action must not change the drawing.
  /// Errors as for <see cref="ExecuteAsync{T}"/>.
  /// </summary>
  public static Task<T> ReadAsync<T>(Func<Document, CivilDocument, Database, Transaction, T> action)
  {
    return ExecuteAsync(action, false);
  }

  /// <summary>Work on the main thread with no transaction at all, for sending redo to the command line.</summary>
  public static Task<T> OnActiveDocumentAsync<T>(Func<Document, T> action)
  {
    return ExecuteReadOnlyAsync(() => Task.FromResult(action(GetVerifiedActiveDocuments().Item1)));
  }

  /// <summary>
  /// A write in command context. <paramref name="followView"/> false leaves the view where it is: for writes the user
  /// has nothing to look at, such as a save, which touches objects all over the drawing.
  /// </summary>
  public static Task<T> WriteAsync<T>(Func<Document, CivilDocument, Database, Transaction, T> action, bool followView = true)
  {
    return ExecuteAsync(action, true, followView);
  }

  /// <summary>
  /// For a read that has to make a temporary object: a TIN volume surface is the only way to get exact volumes, and
  /// Civil 3D refuses to create one without a document lock ("Fail to create a surface"). Runs like a write, under the
  /// lock, but the transaction is never committed, so the object is gone and the view stays put. The lock leaves one
  /// blank undo step. Rolling the transaction back marks the drawing modified (seen live 2026-12-22: a saved drawing
  /// read as unsaved after a volume and a clearance check), so the mark is put back afterwards, also after a failure.
  /// </summary>
  public static Task<T> MeasureAsync<T>(Func<Document, CivilDocument, Database, Transaction, T> action)
  {
    Task<T> Run()
    {
      MarkRunKeptNothing();
      var (doc, civilDoc) = GetVerifiedActiveDocuments();
      using var documentLock = doc.LockDocument();
      var markGuard = ModifiedMarkGuard.Remember(doc.Database);
      try
      {
        // Closed before the mark is put back: it is the rollback that raises it.
        using var transaction = doc.Database.TransactionManager.StartTransaction();
        return Task.FromResult(action(doc, civilDoc, doc.Database, transaction));
      }
      finally
      {
        markGuard.RestoreIfNothingKept();
      }
    }

    return ExecuteInCommandContextAsync(Run);
  }

  /// <summary>
  /// A write through COM, which opens objects itself and can find them already open in a transaction: under the
  /// document lock with none, so the action starts its own only where it needs one.
  /// </summary>
  public static async Task<T> WithDocumentLockAsync<T>(Func<Document, CivilDocument, T> action)
  {
    await AiPermissions.RequireDrawingWriteAsync();
    Task<T> Run()
    {
      // Again once the work starts, as in ExecuteAsync.
      AiPermissions.RequireDrawingWrite();
      var (doc, civilDoc) = GetVerifiedActiveDocuments();
      using var documentLock = doc.LockDocument();
      using var changes = ViewFollower.Track(doc.Database);
      var result = action(doc, civilDoc);
      ViewFollower.Follow(doc, changes);
      return Task.FromResult(result);
    }

    return await ExecuteInCommandContextAsync(Run);
  }

  /// <summary>
  /// Runs <paramref name="action"/> once it holds the host gate, keeping PluginRuntime's queue counters (used by health)
  /// in step. Throws CIVIL3D.HOST_BUSY when the queue is full, and OperationCanceledException when the request is
  /// cancelled while waiting.
  /// </summary>
  private static async Task<T> ExecuteSerializedAsync<T>(Func<Task<T>> action)
  {
    var cancellationToken = PluginRuntime.GetCurrentRequestCancellationToken();
    PluginRuntime.QueueHostOperation();
    var started = false;

    try
    {
      await HostExecutionGate.WaitAsync(cancellationToken);
      started = true;
      PluginRuntime.StartHostOperation();
      cancellationToken.ThrowIfCancellationRequested();
      // Pause is checked when a request arrives; a request already waiting here when the user paused must not run.
      if (PluginRuntime.InAiRequest && AiPermissions.RequestRefusal(PluginRuntime.GetCurrentRequestOperation()) is { } paused) throw paused;
      return await action();
    }
    finally
    {
      if (started)
      {
        PluginRuntime.CompleteHostOperation();
        HostExecutionGate.Release();
      }
      else
      {
        PluginRuntime.CancelQueuedHostOperation();
      }
    }
  }
}
