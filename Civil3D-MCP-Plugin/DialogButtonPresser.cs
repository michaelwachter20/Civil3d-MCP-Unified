// DialogButtonPresser.cs - presses one named button in one named dialog while acad_command runs a command that opens it
// (ScriptCommands.RunAcadCommandAsync, its `dialog` option). Civil 3D commands such as PROJECTOBJECTSTOSECT open a
// settings dialog after their prompts; without this the AI had to ask the user to click OK each time. It only ever
// touches a visible window on AutoCAD's main thread whose title is exactly the one given, and only the button whose
// caption is exactly the one given, for the length of that one command. Windows UI Automation first (WPF dialogs; it
// saw no buttons in Civil 3D's Win32 Project Objects To Section View), then a WM_COMMAND/BN_CLICKED from the matching
// Win32 child button to the dialog. Never touches the drawing; safe from a worker thread.
// The dialog is never seen: it can only be pressed once it exists, so a hook on the main thread catches it as it is about
// to be shown, hides it (DWM cloak: it works as usual but isn't drawn) and presses the button in the same moment. The
// worker is the second chance, and shows a dialog that is still there after a moment, so nobody waits for a hidden one.
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace Civil3DMcpPlugin;

/// <summary>
/// Watches for one dialog during one command and presses one of its buttons, up to <c>times</c> times (a command that
/// opens the same dialog more than once). Start it just before the command, dispose it when the command has ended, then
/// read <see cref="Pressed"/>. Polls every 150 ms from a worker thread, which is what lets it act while the main thread
/// sits in the dialog's modal loop.
/// </summary>
internal sealed class DialogButtonPresser : IDisposable
{
  private const uint Command = 0x0111;     // WM_COMMAND
  private const int ButtonClicked = 0;     // BN_CLICKED
  private const uint ButtonClick = 0x00F5; // BM_CLICK
  private const uint ShowWindowMessage = 0x0018; // WM_SHOWWINDOW: sent just before a window is shown
  private const int CallWindowProcedure = 4;     // WH_CALLWNDPROC
  private const int Cloak = 13;                  // DWMWA_CLOAK
  private static readonly TimeSpan HiddenAtMost = TimeSpan.FromSeconds(1.5);

  private delegate IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam);

  /// <summary>CWPSTRUCT: the message a WH_CALLWNDPROC hook is told about.</summary>
  [StructLayout(LayoutKind.Sequential)]
  private struct SentMessage
  {
    public IntPtr LParam;
    public IntPtr WParam;
    public uint Message;
    public IntPtr Window;
  }

  [DllImport("user32.dll", SetLastError = true)]
  private static extern IntPtr SetWindowsHookEx(int hook, HookCallback callback, IntPtr module, uint threadId);

  [DllImport("user32.dll")]
  private static extern bool UnhookWindowsHookEx(IntPtr hook);

  [DllImport("user32.dll")]
  private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll")]
  private static extern bool IsWindow(IntPtr window);

  [DllImport("dwmapi.dll")]
  private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

  private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

  [DllImport("user32.dll")]
  private static extern bool EnumThreadWindows(uint threadId, WindowCallback callback, IntPtr parameter);

  [DllImport("user32.dll")]
  private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr parameter);

  [DllImport("user32.dll")]
  private static extern bool IsWindowVisible(IntPtr window);

  [DllImport("user32.dll")]
  private static extern bool IsWindowEnabled(IntPtr window);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetWindowText(IntPtr window, StringBuilder text, int size);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetClassName(IntPtr window, StringBuilder text, int size);

  [DllImport("user32.dll")]
  private static extern IntPtr PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll")]
  private static extern int GetDlgCtrlID(IntPtr window);

  [DllImport("user32.dll")]
  private static extern IntPtr GetParent(IntPtr window);

  private readonly string _title;
  private readonly string _button;
  private readonly int _times;
  private readonly CancellationTokenSource _stop = new();
  private readonly Task _loop;
  private readonly HashSet<IntPtr> _done = new();
  private readonly Dictionary<IntPtr, DateTime> _hidden = new();
  private readonly object _lock = new();
  private readonly HookCallback _callback; // kept here: Windows holds only a pointer to it
  private readonly IntPtr _hook;
  private int _pressed;

  private DialogButtonPresser(string title, string button, int times)
  {
    _title = title;
    _button = Caption(button);
    _times = times;
    _callback = OnMessage;
    // Zero when Windows refuses it: then the worker presses the button, and the dialog shows for a moment.
    _hook = SetWindowsHookEx(CallWindowProcedure, _callback, IntPtr.Zero, CivilExecution.MainWindowsThreadId);
    _loop = Task.Run(WatchAsync);
  }

  /// <summary>How many times the button was pressed (one per dialog window that appeared).</summary>
  public int Pressed => Volatile.Read(ref _pressed);

  /// <summary>How it was pressed the last time ("ui-automation" or "win32"), or null when it wasn't.</summary>
  public string? Method { get; private set; }

  /// <summary>Starts watching for a window titled exactly <paramref name="title"/> and pressing its
  /// <paramref name="button"/> (caption compared without the '&amp;' accelerator, case-insensitive).</summary>
  public static DialogButtonPresser Start(string title, string button, int times) => new(title, button, times);

  /// <summary>Stops watching (waits briefly for the worker to finish its current look). Main thread.</summary>
  public void Dispose()
  {
    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    _stop.Cancel();
    try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* the loop never throws out; a late cancel is fine */ }
    _stop.Dispose();
    ShowAgain(TimeSpan.Zero);
  }

  /// <summary>On the main thread, before a window gets a message: the dialog about to be shown is hidden and pressed.</summary>
  private IntPtr OnMessage(int code, IntPtr wParam, IntPtr lParam)
  {
    try
    {
      if (code >= 0)
      {
        var sent = Marshal.PtrToStructure<SentMessage>(lParam);
        if (sent.Message == ShowWindowMessage && sent.WParam != IntPtr.Zero && Pressed < _times && HasTitle(sent.Window))
        {
          lock (_lock)
          {
            if (!_done.Contains(sent.Window))
            {
              if (SetCloak(sent.Window, true)) _hidden[sent.Window] = DateTime.UtcNow;
              if (PressChild(sent.Window, mustBeVisible: false)) Count(sent.Window);
            }
          }
        }
      }
    }
    catch
    {
      // An exception must not reach Windows; the worker still presses the button and shows the dialog.
    }

    return CallNextHookEx(_hook, code, wParam, lParam);
  }

  private static bool SetCloak(IntPtr window, bool on)
  {
    var value = on ? 1 : 0;
    return DwmSetWindowAttribute(window, Cloak, ref value, sizeof(int)) == 0;
  }

  /// <summary>Shows every dialog hidden longer than <paramref name="after"/> that is still there.</summary>
  private void ShowAgain(TimeSpan after)
  {
    lock (_lock)
    {
      foreach (var window in _hidden.Where(pair => DateTime.UtcNow - pair.Value >= after).Select(pair => pair.Key).ToList())
      {
        if (IsWindow(window)) SetCloak(window, false);
        _hidden.Remove(window);
      }
    }
  }

  private void Count(IntPtr window)
  {
    _done.Add(window);
    Interlocked.Increment(ref _pressed);
  }

  private bool HasTitle(IntPtr window)
  {
    var text = new StringBuilder(512);
    GetWindowText(window, text, text.Capacity);
    return string.Equals(text.ToString().Trim(), _title, StringComparison.OrdinalIgnoreCase);
  }

  private async Task WatchAsync()
  {
    while (!_stop.IsCancellationRequested)
    {
      try
      {
        ShowAgain(HiddenAtMost);
        var window = Pressed < _times ? FindDialog() : IntPtr.Zero;
        bool isNew;
        lock (_lock) isNew = window != IntPtr.Zero && !_done.Contains(window);
        // Not under the lock: UI Automation asks the main thread, which may be waiting for the lock in the hook.
        if (isNew && IsWindowEnabled(window) && Press(window))
        {
          lock (_lock) Count(window);
        }
      }
      catch
      {
        // A dialog closing while it is read can throw (ElementNotAvailable); look again on the next round.
      }

      try { await Task.Delay(150, _stop.Token); } catch (OperationCanceledException) { break; }
    }
  }

  /// <summary>The visible top-level window on AutoCAD's main thread whose title is exactly the one given.</summary>
  private IntPtr FindDialog()
  {
    var threadId = CivilExecution.MainWindowsThreadId;
    if (threadId == 0) return IntPtr.Zero;
    var found = IntPtr.Zero;
    EnumThreadWindows(threadId, (window, _) =>
    {
      if (!IsWindowVisible(window) || !HasTitle(window)) return true;
      found = window;
      return false;
    }, IntPtr.Zero);
    return found;
  }

  private bool Press(IntPtr window)
  {
    // UI Automation: works for WPF and Win32 dialogs alike.
    var dialog = AutomationElement.FromHandle(window);
    var buttons = dialog.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
    foreach (AutomationElement candidate in buttons)
    {
      if (Caption(candidate.Current.Name) != _button || !candidate.Current.IsEnabled) continue;
      if (candidate.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
      {
        ((InvokePattern)pattern).Invoke();
        Method = "ui-automation";
        return true;
      }
    }

    return PressChild(window, mustBeVisible: true);
  }

  /// <summary>Win32: presses the child Button whose text matches. Before the dialog is shown its buttons don't count as
  /// visible yet.</summary>
  private bool PressChild(IntPtr window, bool mustBeVisible)
  {
    var target = IntPtr.Zero;
    EnumChildWindows(window, (child, _) =>
    {
      var cls = new StringBuilder(64);
      GetClassName(child, cls, cls.Capacity);
      if (!cls.ToString().Equals("Button", StringComparison.OrdinalIgnoreCase) || mustBeVisible && !IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
      var text = new StringBuilder(256);
      GetWindowText(child, text, text.Capacity);
      if (Caption(text.ToString()) != _button) return true;
      target = child;
      return false;
    }, IntPtr.Zero);
    if (target == IntPtr.Zero) return false;
    // Tell the dialog its button was clicked (WM_COMMAND, BN_CLICKED), as the button itself does on a real click.
    // BM_CLICK to the button is ignored when the dialog isn't the active window, which it isn't while the user works
    // in the AI's window (Civil 3D 2027, Project Objects To Section View, 2026-12-04).
    // A question with large answer buttons (a Windows task dialog) keeps its buttons one level deeper and wants the click
    // on the button itself (Projected/Crossing Objects Outside of View Limits, 2026-12-29). Not before it is shown, when it
    // may not listen yet: it stays hidden and the worker presses it.
    var nested = GetParent(target) != window;
    if (nested && !mustBeVisible) return false;
    if (nested) PostMessage(target, ButtonClick, IntPtr.Zero, IntPtr.Zero);
    else PostMessage(window, Command, (IntPtr)((ButtonClicked << 16) | (GetDlgCtrlID(target) & 0xFFFF)), target);
    Method = "win32";
    return true;
  }

  /// <summary>A button caption as compared: without '&amp;' accelerators, trimmed, upper case.</summary>
  private static string Caption(string? text) => (text ?? string.Empty).Replace("&", string.Empty).Trim().ToUpperInvariant();
}
