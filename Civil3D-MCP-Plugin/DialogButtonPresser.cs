// DialogButtonPresser.cs - presses one named button in one named dialog while acad_command runs a command that opens it
// (ScriptCommands.RunAcadCommandAsync, its `dialog` option). Civil 3D commands such as PROJECTOBJECTSTOSECT open a
// settings dialog after their prompts; without this the AI had to ask the user to click OK each time. It only ever
// touches a visible window on AutoCAD's main thread whose title is exactly the one given, and only the button whose
// caption is exactly the one given, for the length of that one command. Windows UI Automation first (WPF dialogs; it
// saw no buttons in Civil 3D's Win32 Project Objects To Section View), then a WM_COMMAND/BN_CLICKED from the matching
// Win32 child button to the dialog. Never touches the drawing; safe from a worker thread.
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

  private readonly string _title;
  private readonly string _button;
  private readonly int _times;
  private readonly CancellationTokenSource _stop = new();
  private readonly Task _loop;
  private readonly HashSet<IntPtr> _done = new();
  private int _pressed;

  private DialogButtonPresser(string title, string button, int times)
  {
    _title = title;
    _button = Caption(button);
    _times = times;
    _loop = Task.Run(WatchAsync);
  }

  /// <summary>How many times the button was pressed (one per dialog window that appeared).</summary>
  public int Pressed => Volatile.Read(ref _pressed);

  /// <summary>How it was pressed the last time ("ui-automation" or "win32"), or null when it wasn't.</summary>
  public string? Method { get; private set; }

  /// <summary>Starts watching for a window titled exactly <paramref name="title"/> and pressing its
  /// <paramref name="button"/> (caption compared without the '&amp;' accelerator, case-insensitive).</summary>
  public static DialogButtonPresser Start(string title, string button, int times) => new(title, button, times);

  /// <summary>Stops watching (waits briefly for the worker to finish its current look).</summary>
  public void Dispose()
  {
    _stop.Cancel();
    try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* the loop never throws out; a late cancel is fine */ }
    _stop.Dispose();
  }

  private async Task WatchAsync()
  {
    while (!_stop.IsCancellationRequested && Pressed < _times)
    {
      try
      {
        var window = FindDialog();
        if (window != IntPtr.Zero && !_done.Contains(window) && IsWindowEnabled(window) && Press(window))
        {
          _done.Add(window);
          Interlocked.Increment(ref _pressed);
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
      if (!IsWindowVisible(window)) return true;
      var text = new StringBuilder(512);
      GetWindowText(window, text, text.Capacity);
      if (!string.Equals(text.ToString().Trim(), _title, StringComparison.OrdinalIgnoreCase)) return true;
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

    // Win32 fallback: a child Button whose text matches.
    var target = IntPtr.Zero;
    EnumChildWindows(window, (child, _) =>
    {
      var cls = new StringBuilder(64);
      GetClassName(child, cls, cls.Capacity);
      if (!cls.ToString().Equals("Button", StringComparison.OrdinalIgnoreCase) || !IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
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
    var id = GetDlgCtrlID(target) & 0xFFFF;
    PostMessage(window, Command, (IntPtr)((ButtonClicked << 16) | id), target);
    Method = "win32";
    return true;
  }

  /// <summary>A button caption as compared: without '&amp;' accelerators, trimmed, upper case.</summary>
  private static string Caption(string? text) => (text ?? string.Empty).Replace("&", string.Empty).Trim().ToUpperInvariant();
}
