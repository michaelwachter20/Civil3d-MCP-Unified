// WindowHider.cs - keeps one modeless Civil 3D window out of sight while the plugin needs it open for a moment, then closes
// it (GradingCreator: Create Grading only works after the Grading Creation Tools toolbar has been opened). It hides the
// window as it is about to be shown, the way DialogButtonPresser does (DWM cloak: it works as usual but isn't drawn), and
// only touches windows of exactly that title that appear while it watches: one the user already has open is left alone
// (see IsOpen). Main thread only; never touches the drawing.
using System.Runtime.InteropServices;
using System.Text;

namespace Civil3DMcpPlugin;

/// <summary>Hides every window with one title from the moment it opens until it is closed or this is disposed.</summary>
internal sealed class WindowHider : IDisposable
{
  private const uint ShowWindowMessage = 0x0018; // WM_SHOWWINDOW: sent just before a window is shown
  private const uint CloseMessage = 0x0010;      // WM_CLOSE: what its X sends
  private const int CallWindowProcedure = 4;     // WH_CALLWNDPROC
  private const int Cloak = 13;                  // DWMWA_CLOAK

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

  [DllImport("user32.dll", SetLastError = true)]
  private static extern IntPtr SetWindowsHookEx(int hook, HookCallback callback, IntPtr module, uint threadId);

  [DllImport("user32.dll")]
  private static extern bool UnhookWindowsHookEx(IntPtr hook);

  [DllImport("user32.dll")]
  private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll")]
  private static extern bool IsWindow(IntPtr window);

  [DllImport("user32.dll")]
  private static extern bool IsWindowVisible(IntPtr window);

  [DllImport("user32.dll")]
  private static extern bool EnumThreadWindows(uint threadId, WindowCallback callback, IntPtr parameter);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetWindowText(IntPtr window, StringBuilder text, int size);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

  [DllImport("dwmapi.dll")]
  private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

  private readonly string _title;
  private readonly HookCallback _callback; // kept here: Windows holds only a pointer to it
  private readonly IntPtr _hook;
  private readonly HashSet<IntPtr> _before;
  private readonly HashSet<IntPtr> _hidden = new();

  /// <summary>Starts watching for windows titled exactly <paramref name="title"/> on AutoCAD's main thread.</summary>
  public WindowHider(string title)
  {
    _title = title;
    _before = Visible(title);
    _callback = OnMessage;
    // Zero when Windows refuses it: then the window shows for a moment, and is still closed.
    _hook = SetWindowsHookEx(CallWindowProcedure, _callback, IntPtr.Zero, CivilExecution.MainWindowsThreadId);
  }

  /// <summary>Whether a window with this title is on screen now.</summary>
  public static bool IsOpen(string title) => Visible(title).Count > 0;

  /// <summary>Closes the windows that opened since, as their X does. Returns how many there were.</summary>
  public int CloseOpened()
  {
    var opened = Visible(_title).Where(window => !_before.Contains(window)).ToList();
    foreach (var window in opened) SendMessage(window, CloseMessage, IntPtr.Zero, IntPtr.Zero);
    ShowAgain();
    return opened.Count;
  }

  /// <summary>Stops watching; a window that is still there can be seen again.</summary>
  public void Dispose()
  {
    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    ShowAgain();
  }

  // A closed toolbar can be kept and shown again later by Civil 3D: it must not stay invisible for the user.
  private void ShowAgain()
  {
    foreach (var window in _hidden.Where(IsWindow)) SetCloak(window, false);
    _hidden.Clear();
  }

  private IntPtr OnMessage(int code, IntPtr wParam, IntPtr lParam)
  {
    try
    {
      if (code >= 0)
      {
        var sent = Marshal.PtrToStructure<SentMessage>(lParam);
        if (sent.Message == ShowWindowMessage && sent.WParam != IntPtr.Zero && !_before.Contains(sent.Window)
          && HasTitle(sent.Window, _title) && SetCloak(sent.Window, true))
        {
          _hidden.Add(sent.Window);
        }
      }
    }
    catch
    {
      // An exception must not reach Windows; the window just shows.
    }

    return CallNextHookEx(_hook, code, wParam, lParam);
  }

  private static bool SetCloak(IntPtr window, bool on)
  {
    var value = on ? 1 : 0;
    return DwmSetWindowAttribute(window, Cloak, ref value, sizeof(int)) == 0;
  }

  private static bool HasTitle(IntPtr window, string title)
  {
    var text = new StringBuilder(512);
    GetWindowText(window, text, text.Capacity);
    return string.Equals(text.ToString().Trim(), title, StringComparison.OrdinalIgnoreCase);
  }

  private static HashSet<IntPtr> Visible(string title)
  {
    var found = new HashSet<IntPtr>();
    EnumThreadWindows(CivilExecution.MainWindowsThreadId, (window, _) =>
    {
      if (IsWindowVisible(window) && HasTitle(window, title)) found.Add(window);
      return true;
    }, IntPtr.Zero);
    return found;
  }
}
