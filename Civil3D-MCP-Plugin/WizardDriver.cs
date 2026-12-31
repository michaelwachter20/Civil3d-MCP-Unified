// WizardDriver.cs - fills in and finishes one of Civil 3D's step-by-step windows out of sight, for things its API can't
// make: intersections (IntersectionCreator) and view frames (ViewFrameCreator). Worked out live on 2027 (2026-12-31):
// both are plain Win32 dialogs with the same frame (Back 12323, Next 12324, Finish 12325, Cancel 2) and a title that
// names the page ("Create View Frames - Sheets"); their fields have fixed control ids, take text with WM_SETTEXT, and an
// alignment or surface list steps with the Down key, its parent's text being what is chosen.
// The main thread sits in the window's own message loop meanwhile, so a worker thread does the pressing; every message
// to the window has a timeout. The window is hidden as it is about to be shown (DWM cloak: it works as usual but isn't
// drawn), as in DialogButtonPresser, and so is a question it opens itself, which is read, closed and reported as the
// reason. If the window is still there at the end it is cancelled, and shown when even that doesn't close it, so nobody
// waits for a hidden window. Only windows on AutoCAD's main thread that open while this watches are touched.
// WizardCommand below runs a whole such command as one undo step and takes it back when it went wrong.
using System.Runtime.InteropServices;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;

namespace Civil3DMcpPlugin;

/// <summary>Drives one Civil 3D wizard. Start it just before the command, dispose it when the command has ended, then read
/// <see cref="Opened"/> and <see cref="Problem"/>.</summary>
internal sealed class WizardDriver : IDisposable
{
  private const int NextButton = 12324, FinishButton = 12325, CancelButton = 2;
  private const uint GetTextMessage = 0x000D, SetTextMessage = 0x000C, CloseMessage = 0x0010, ShowWindowMessage = 0x0018, KeyDown = 0x0100, KeyUp = 0x0101,
    Command = 0x0111, ClickMessage = 0x00F5;
  private const int EditChanged = 0x0300, EditLeft = 0x0200; // EN_CHANGE, EN_KILLFOCUS
  private const int CallWindowProcedure = 4, Cloak = 13;
  private const uint Owner = 4; // GW_OWNER
  private const uint Down = 0x28;
  private static readonly TimeSpan OpensWithin = TimeSpan.FromSeconds(20);
  private static readonly TimeSpan FinishesWithin = TimeSpan.FromMinutes(4); // a corridor can take a while

  private delegate IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam);
  private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

  [StructLayout(LayoutKind.Sequential)]
  private struct SentMessage
  {
    public IntPtr LParam;
    public IntPtr WParam;
    public uint Message;
    public IntPtr Window;
  }

  [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int hook, HookCallback callback, IntPtr module, uint threadId);
  [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
  [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
  [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
  [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
  [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
  [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
  [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint which);
  [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, WindowCallback callback, IntPtr parameter);
  [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr parameter);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int size);
  [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr SendText(IntPtr window, uint message, IntPtr wParam, string text, uint flags, uint timeout, out IntPtr result);
  [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr ReadText(IntPtr window, uint message, IntPtr wParam, StringBuilder text, uint flags, uint timeout, out IntPtr result);
  [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr Send(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
  [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

  private readonly string _title;
  private readonly Action<WizardDriver> _steps;
  private readonly HookCallback _callback; // kept here: Windows holds only a pointer to it
  private readonly IntPtr _hook;
  private readonly CancellationTokenSource _stop = new();
  private readonly Task _work;
  private readonly List<IntPtr> _hidden = new();
  private readonly object _lock = new();
  private IntPtr _window;

  private WizardDriver(string title, Action<WizardDriver> steps)
  {
    _title = title;
    _steps = steps;
    _callback = OnMessage;
    _hook = SetWindowsHookEx(CallWindowProcedure, _callback, IntPtr.Zero, CivilExecution.MainWindowsThreadId);
    _work = Task.Run(Work);
  }

  /// <summary>Whether the window opened at all.</summary>
  public bool Opened { get; private set; }

  /// <summary>Why the window wasn't finished, or null when it was.</summary>
  public string? Problem { get; private set; }

  /// <summary>Waits for the window whose title starts with <paramref name="title"/>, does <paramref name="steps"/> on it
  /// (on a worker thread) and presses its last button.</summary>
  public static WizardDriver Start(string title, Action<WizardDriver> steps) => new(title, steps);

  /// <summary>Main thread, once the command has ended.</summary>
  public void Dispose()
  {
    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    _stop.Cancel();
    try { _work.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { /* Work reports in Problem */ }
    _stop.Dispose();
    ShowAll();
  }

  // ------ steps, on the worker thread ------

  /// <summary>Goes on to the next page, which must be the one named.</summary>
  public void Next(string page)
  {
    Post(NextButton);
    if (!Until(() => Question() != IntPtr.Zero || Text(_window).EndsWith(page, StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(10)) || Question() != IntPtr.Zero)
      throw new InvalidOperationException($"the '{page}' page didn't come after '{Text(_window)}'");
  }

  /// <summary>Presses a button or a choice on the page.</summary>
  public void Click(int id) => Send(Control(id, 0), ClickMessage, IntPtr.Zero, IntPtr.Zero, 2, 5000, out _);

  /// <summary>Writes into the <paramref name="nth"/> field with this id, as if it had been typed.</summary>
  public void Type(int id, int nth, string text)
  {
    var field = Control(id, nth);
    if (!IsWindowEnabled(field)) throw new InvalidOperationException($"a field on '{Text(_window)}' can't be filled in");
    SendText(field, SetTextMessage, IntPtr.Zero, text, 2, 5000, out _);
    Tell(field, EditChanged);
    Tell(field, EditLeft);
  }

  /// <summary>Chooses <paramref name="name"/> in a list of alignments or surfaces: steps down from the top (it opens on the
  /// first) until its parent says that name.</summary>
  public void Choose(int id, int nth, string name)
  {
    var list = Control(id, nth);
    var holder = GetParent(list);
    var seen = new List<string>();
    for (var step = 0; step < 5000; step++)
    {
      var now = Text(holder);
      if (string.Equals(now, name, StringComparison.OrdinalIgnoreCase)) return;
      seen.Add(now);
      PostMessage(list, KeyDown, (IntPtr)Down, (IntPtr)0x01500001);
      PostMessage(list, KeyUp, (IntPtr)Down, unchecked((IntPtr)0xC1500001));
      if (!Until(() => Text(holder) != now, TimeSpan.FromSeconds(1.5))) break; // the end of the list
    }

    throw new InvalidOperationException($"'{name}' isn't in the window's list (it has {string.Join(", ", seen.Take(15))})");
  }

  // ------ the work ------

  private void Work()
  {
    try
    {
      if (!Until(() => Find() != IntPtr.Zero, OpensWithin)) return;
      Opened = true;
      Thread.Sleep(250); // the first page fills itself in
      _steps(this);
      Post(FinishButton);
      if (!Until(() => !IsWindow(_window) || !IsWindowVisible(_window) || Question() != IntPtr.Zero, FinishesWithin)) Problem = "Civil 3D didn't finish in time";
      else if (Question() is var question && question != IntPtr.Zero) Problem = Answer(question);
    }
    catch (OperationCanceledException)
    {
      return; // the command ended by itself
    }
    catch (System.Exception exception)
    {
      Problem ??= exception.Message;
      if (Question() is var question && question != IntPtr.Zero) Problem = Answer(question);
    }

    try
    {
      if (!IsWindow(_window) || !IsWindowVisible(_window)) return;
      Problem ??= "Civil 3D kept the window open";
      Post(CancelButton);
      if (Until(() => !IsWindow(_window) || !IsWindowVisible(_window), TimeSpan.FromSeconds(5))) return;
      Problem += "; the window is still open, so the user has to close it";
    }
    catch (OperationCanceledException)
    {
      return;
    }

    ShowAll();
  }

  /// <summary>What a question the window opened says; it is closed as its X does.</summary>
  private string Answer(IntPtr question)
  {
    var words = new List<string>();
    EnumChildWindows(question, (child, _) =>
    {
      if (ClassOf(child) == "Static" && Text(child) is { Length: > 3 } text) words.Add(text);
      return true;
    }, IntPtr.Zero);
    PostMessage(question, CloseMessage, IntPtr.Zero, IntPtr.Zero);
    if (!Until(() => !IsWindow(question), TimeSpan.FromSeconds(2))) ShowAll(); // it wants a real answer
    return "Civil 3D said: " + (words.Count > 0 ? string.Join(" ", words) : Text(question));
  }

  /// <summary>A visible dialog with a button that this window opened and that isn't only showing progress.</summary>
  private IntPtr Question()
  {
    var found = IntPtr.Zero;
    EnumThreadWindows(CivilExecution.MainWindowsThreadId, (window, _) =>
    {
      if (window == _window || !IsWindowVisible(window) || ClassOf(window) != "#32770" || GetWindow(window, Owner) != _window) return true;
      bool button = false, progress = false;
      EnumChildWindows(window, (child, _) =>
      {
        var kind = ClassOf(child);
        if (kind == "Button" && IsWindowVisible(child)) button = true;
        if (kind == "msctls_progress32") progress = true;
        return true;
      }, IntPtr.Zero);
      if (!button || progress) return true;
      found = window;
      return false;
    }, IntPtr.Zero);
    return found;
  }

  private bool Until(Func<bool> done, TimeSpan within)
  {
    var watch = System.Diagnostics.Stopwatch.StartNew();
    while (true)
    {
      _stop.Token.ThrowIfCancellationRequested();
      if (done()) return true;
      if (watch.Elapsed > within) return false;
      Thread.Sleep(60);
    }
  }

  private void Post(int button) => PostMessage(_window, Command, (IntPtr)button, IntPtr.Zero);

  private static void Tell(IntPtr field, int what) =>
    Send(GetParent(field), Command, (IntPtr)((what << 16) | (GetDlgCtrlID(field) & 0xFFFF)), field, 2, 5000, out _);

  private IntPtr Control(int id, int nth)
  {
    var found = IntPtr.Zero;
    var count = 0;
    EnumChildWindows(_window, (child, _) =>
    {
      if (GetDlgCtrlID(child) != id || !IsWindowVisible(child) || count++ != nth) return true;
      found = child;
      return false;
    }, IntPtr.Zero);
    return found != IntPtr.Zero ? found : throw new InvalidOperationException($"'{Text(_window)}' doesn't look as in Civil 3D 2027 (field {id} is missing)");
  }

  /// <summary>The window, once it is there; hidden here when the hook missed it.</summary>
  private IntPtr Find()
  {
    if (_window != IntPtr.Zero && IsWindowVisible(_window)) return _window;
    var found = IntPtr.Zero;
    EnumThreadWindows(CivilExecution.MainWindowsThreadId, (window, _) =>
    {
      if (!IsWindowVisible(window) || !IsWizard(window)) return true;
      found = window;
      return false;
    }, IntPtr.Zero);
    if (found != IntPtr.Zero)
    {
      _window = found;
      Hide(found);
    }

    return found;
  }

  private bool IsWizard(IntPtr window)
  {
    var text = new StringBuilder(512);
    GetWindowText(window, text, text.Capacity);
    return ClassOf(window) == "#32770" && text.ToString().StartsWith(_title, StringComparison.OrdinalIgnoreCase);
  }

  private IntPtr OnMessage(int code, IntPtr wParam, IntPtr lParam)
  {
    try
    {
      if (code >= 0)
      {
        var sent = Marshal.PtrToStructure<SentMessage>(lParam);
        if (sent.Message == ShowWindowMessage && sent.WParam != IntPtr.Zero
          && (IsWizard(sent.Window) || _window != IntPtr.Zero && ClassOf(sent.Window) == "#32770" && GetWindow(sent.Window, Owner) == _window)) Hide(sent.Window);
      }
    }
    catch
    {
      // An exception must not reach Windows; the window then just shows.
    }

    return CallNextHookEx(_hook, code, wParam, lParam);
  }

  private void Hide(IntPtr window)
  {
    lock (_lock)
    {
      if (_hidden.Contains(window)) return;
      var on = 1;
      if (DwmSetWindowAttribute(window, Cloak, ref on, sizeof(int)) == 0) _hidden.Add(window);
    }
  }

  private void ShowAll()
  {
    lock (_lock)
    {
      var off = 0;
      foreach (var window in _hidden.Where(IsWindow)) DwmSetWindowAttribute(window, Cloak, ref off, sizeof(int));
      _hidden.Clear();
    }
  }

  private static string Text(IntPtr window)
  {
    var text = new StringBuilder(2048);
    ReadText(window, GetTextMessage, (IntPtr)text.Capacity, text, 2, 2000, out _);
    return text.ToString().Trim();
  }

  private static string ClassOf(IntPtr window)
  {
    var text = new StringBuilder(128);
    GetClassName(window, text, text.Capacity);
    return text.ToString();
  }
}

/// <summary>Runs a wizard command as one undo step.</summary>
internal static class WizardCommand
{
  /// <summary>
  /// Runs <paramref name="work"/> in command context with the document locked, inside an UNDO group. When it throws and
  /// something was made or erased (<paramref name="work"/> gets the callback that says so), the group is undone, so a
  /// failure leaves nothing behind.
  /// </summary>
  public static async Task<Dictionary<string, object?>> RunAsync(Func<Document, CivilDocument, Action, Task<Dictionary<string, object?>>> work)
  {
    await AiPermissions.RequireDrawingWriteAsync();
    Document? inGroup = null;
    JsonRpcDispatchException? failed = null;
    var changed = false;
    var takenBack = false;
    // In the run itself when the command has ended: a step queued right after it never started, and the group stayed open
    // for 30 s (seen live 2026-12-31). While a command is still at its prompt, UNDO End would be an answer to it: Esc then,
    // and the closing in a step of its own.
    async Task CloseGroupAsync()
    {
      if (inGroup is not { } document || !await ScriptEngine.TryRunUndoAsync(document, "_END")) return;
      inGroup = null;
      if (failed == null) UndoGuard.MadeOneStep(document);
      else if (changed) takenBack = await ScriptEngine.TryRunUndoAsync(document, "1");
    }

    var answer = await CivilExecution.ExecuteInCommandContextAsync(async () =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      var (document, civilDoc) = CivilExecution.GetVerifiedActiveDocuments();
      using var documentLock = document.LockDocument();
      if (!await ScriptEngine.TryRunUndoAsync(document, "_BEGIN"))
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", "Undo is turned off in this drawing, so a failure couldn't be taken back. Nothing was changed.");
      inGroup = document;
      var firstNew = document.Database.Handseed.Value;
      Dictionary<string, object?> made;
      try
      {
        made = await work(document, civilDoc, () => changed = true);
      }
      catch (System.Exception exception)
      {
        failed = exception as JsonRpcDispatchException ?? new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", exception.Message);
        changed |= document.Database.Handseed.Value != firstNew;
        made = new Dictionary<string, object?>();
        CivilExecution.MarkRunKeptNothing();
      }

      if (ScriptCommands.StillRunningCommands().Count > 0) document.SendStringToExecute("\x03\x03", true, false, false);
      else await CloseGroupAsync();
      // After a wizard that built a corridor, the next request's work stayed queued until something was typed, so it said
      // "busy" after 30 s (seen live 2026-12-31). Two Escs at the empty command line are enough to let it start.
      if (ScriptCommands.StillRunningCommands().Count == 0) document.SendStringToExecute("\x03\x03", true, false, false);
      return made;
    }, CloseGroupAsync, () => inGroup != null);

    if (failed != null)
    {
      throw new JsonRpcDispatchException(failed.Code, failed.Message.TrimEnd() + (!changed ? " Nothing was changed."
        : takenBack ? " Everything it had made was taken back." : " What it made couldn't be taken back: ask the user to undo it (Ctrl+Z)."));
    }

    if (inGroup != null) answer["undoGroupOpen"] = "The undo group around this couldn't be closed: ask the user to type UNDO, then End, or their next Ctrl+Z takes back more than one step.";
    return answer;
  }

  /// <summary>Runs the command with the wizard driven through <paramref name="steps"/>. Throws CIVIL3D.COMMAND_FAILED,
  /// starting with <paramref name="failure"/>, when the window never came or wasn't finished.</summary>
  public static async Task DriveAsync(Document document, string title, Action<WizardDriver> steps, string failure, params object[] command)
  {
    var linesBefore = CommandLineMonitor.LastLines(60);
    using var driver = WizardDriver.Start(title, steps);
    string? stopped = null;
    try
    {
      await document.Editor.CommandAsync(command);
    }
    catch (Autodesk.AutoCAD.Runtime.Exception exception)
    {
      stopped = exception.Message;
    }

    if (driver.Problem == null && driver.Opened && stopped == null) return;
    var printed = CommandLineText.New(linesBefore, CommandLineMonitor.LastLines(60));
    var why = driver.Problem ?? (driver.Opened ? stopped : $"its '{title}' window didn't open{(stopped != null ? $" ({stopped})" : string.Empty)}");
    throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"{failure}: {why}.{(printed.Count > 0 ? $" Civil 3D's command line: {string.Join(" | ", printed.TakeLast(5))}." : string.Empty)}");
  }

  /// <summary>Changes settings or erases in a transaction of its own.</summary>
  public static void Change(Database database, Action<Transaction> change)
  {
    using var transaction = database.TransactionManager.StartTransaction();
    change(transaction);
    transaction.Commit();
  }
}