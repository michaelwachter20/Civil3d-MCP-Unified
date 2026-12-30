// EventWindow.cs - keeps Civil 3D's event window (Panorama, Event Viewer) from popping up over the user's work when an AI
// change makes Civil 3D log a warning, and gives the AI those warnings instead (`civil3dWarnings` in the answer,
// PluginRuntime.NoteCivilWarnings). CivilExecution.RunInCommandContextAsync starts one before every AI run and ends it after.
// Civil 3D opens the window during the change itself (seen live 2026-12-29), so a hook on the main thread hides it (DWM
// cloak) as it is about to be shown; when the run ends its new rows are read from its list and it is closed the way its X
// does. Opened without a new event (the AI ran a command for another of its tabs, such as the volumes dashboard), it is
// shown again. The events stay in Civil 3D's list: View tab, Event Viewer. A window that was open before the run stays open. One the
// user has docked is a part of the main window: its rows are read too, but it is never hidden or closed. The drawing's own Show Event Viewer setting would do too, but
// changing it changes the drawing, and a save in between would keep it. Never touches the drawing; main thread only.
using System.Runtime.InteropServices;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>One warning or error Civil 3D logged: its type (Warning, Error, ...) and its text.</summary>
internal sealed record CivilEvent(string Type, string Text);

/// <summary>Start it on the main thread when an AI run starts, and call <see cref="End"/> when it ends. Never throws.</summary>
internal sealed class EventWindow : IDisposable
{
  private const string Title = "Panorama";       // Civil 3D 2027 English, the release the plugin is tested on
  private const string EventsPage = "Events";    // its page with the event list
  private const string DockedClass = "AfxWnd";   // what holds the palette's pages when it is docked
  private const string PaletteClass = "Afx:";    // a floating palette's class starts so; dialogs (#32770) aren't touched
  private const string DialogClass = "#32770";
  private const string ListClass = "SysListView32";
  private const uint CloseMessage = 0x0010;      // WM_CLOSE: what a palette's X sends
  private const uint ShowWindowMessage = 0x0018; // WM_SHOWWINDOW: sent just before a window is shown
  private const uint MovingMessage = 0x0046;     // WM_WINDOWPOSCHANGING: also shows a window, with the flag below
  private const uint ShowFlag = 0x0040;          // SWP_SHOWWINDOW
  private const int CallWindowProcedure = 4;     // WH_CALLWNDPROC
  private const int Cloak = 13;                  // DWMWA_CLOAK
  private const uint RootWindow = 2;             // GA_ROOT
  private const uint ItemCount = 0x1004;         // LVM_GETITEMCOUNT
  private const uint GetItemText = 0x1073;       // LVM_GETITEMTEXTW
  private const int Columns = 10;
  private const int LongestText = 1024;
  private const int MostEvents = 20;

  private delegate IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam);

  private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

  /// <summary>CWPSTRUCT: the message a WH_CALLWNDPROC hook is told about.</summary>
  [StructLayout(LayoutKind.Sequential)]
  private struct SentMessage
  {
    public IntPtr LParam;
    public IntPtr WParam;
    public uint Message;
    public IntPtr Window;
  }

  /// <summary>WINDOWPOS.</summary>
  [StructLayout(LayoutKind.Sequential)]
  private struct WindowPosition
  {
    public IntPtr Window;
    public IntPtr After;
    public int X;
    public int Y;
    public int Width;
    public int Height;
    public uint Flags;
  }

  /// <summary>LVITEMW.</summary>
  [StructLayout(LayoutKind.Sequential)]
  private struct ListItem
  {
    public uint Mask;
    public int Item;
    public int SubItem;
    public uint State;
    public uint StateMask;
    public IntPtr Text;
    public int TextLength;
    public int Image;
    public IntPtr Parameter;
    public int Indent;
    public int GroupId;
    public uint ColumnCount;
    public IntPtr ColumnOrder;
    public IntPtr ColumnFormats;
    public int Group;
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
  private static extern IntPtr GetAncestor(IntPtr window, uint which);

  [DllImport("user32.dll")]
  private static extern bool EnumThreadWindows(uint threadId, WindowCallback callback, IntPtr parameter);

  [DllImport("user32.dll")]
  private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr parameter);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetClassName(IntPtr window, StringBuilder text, int size);

  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern int GetWindowText(IntPtr window, StringBuilder text, int size);

  [DllImport("user32.dll", EntryPoint = "SendMessageW")]
  private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll", EntryPoint = "SendMessageW")]
  private static extern IntPtr SendItem(IntPtr window, uint message, IntPtr wParam, ref ListItem item);

  [DllImport("dwmapi.dll")]
  private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

  private readonly HashSet<IntPtr> _cloaked = new();
  private readonly HashSet<IntPtr> _openedByRun = new(); // of those, the ones shown while the run's drawing was in front
  private readonly Document? _drawing;
  private readonly HookCallback _callback; // kept here: Windows holds only a pointer to it
  private readonly bool _wasOpen;
  private readonly int _count;
  private readonly string _first = string.Empty;
  private readonly DateTime _started = DateTime.Now;
  private IntPtr _hook;
  private int _looks;
  private int _lastCount = -1;

  private EventWindow(Document? drawing)
  {
    _drawing = drawing;
    _callback = OnMessage;
    var window = Find();
    _wasOpen = window != IntPtr.Zero && IsWindowVisible(window);
    var list = ListIn(window);
    _count = CountOf(list);
    if (_count > 0) _first = string.Join("|", Row(list, 0));
    if (!_wasOpen) _hook = SetWindowsHookEx(CallWindowProcedure, _callback, IntPtr.Zero, CivilExecution.MainWindowsThreadId);
  }

  /// <summary>Starts keeping the event window closed; null when that fails (the window then shows as it always did).</summary>
  public static EventWindow? Start(Document? drawing)
  {
    try
    {
      return new EventWindow(drawing);
    }
    catch (Exception exception)
    {
      PluginLog.Warn("EventWindow", $"Could not watch the event window: {exception.Message}");
      return null;
    }
  }

  /// <summary>
  /// After the run: whether Civil 3D may still be adding rows to the list. Only when the run was about to open the window
  /// (a new event does that) or it was open already; until the count has grown and settled, or enough looks.
  /// </summary>
  public bool RowsStillComing()
  {
    try
    {
      var window = Find();
      if (!_wasOpen && !IsWindowVisible(window)) return false;
      var count = CountOf(ListIn(window));
      if (count > _count && count == _lastCount) return false;
      _lastCount = count;
      return ++_looks < (_wasOpen ? 4 : 16);
    }
    catch (Exception)
    {
      return false;
    }
  }

  /// <summary>
  /// Closes the event window if the run opened it, and gives the events logged since <see cref="Start"/> (at most
  /// <see cref="MostEvents"/>; <paramref name="more"/> says how many were left out). With <paramref name="read"/> false
  /// nothing is read or closed: another drawing is in front, with its own events, and Civil 3D has put this one's window
  /// away until its drawing is back (seen live 2026-12-30). That is said instead, so the warnings aren't lost.
  /// </summary>
  public List<CivilEvent> End(bool read, out int more)
  {
    more = 0;
    var events = new List<CivilEvent>();
    try
    {
      var window = Find();
      if (!read)
      {
        if (_openedByRun.Contains(window))
          events.Add(new CivilEvent("Note", $"Civil 3D logged something in {Path.GetFileName(_drawing?.Name)}, but another drawing came to the front before it could be read. Its event window opens when the user goes back to that drawing."));
        return events;
      }

      var list = ListIn(window);
      var count = CountOf(list);
      var logged = false;
      if (count > _count)
      {
        // New rows are at the end, or at the start when the user lists the newest first.
        var added = count - _count;
        var from = _count == 0 || string.Join("|", Row(list, 0)) == _first ? _count : 0;
        for (var row = from; row < from + added; row++)
        {
          var cells = Row(list, row);
          if (LoggedBefore(cells, _started)) continue;
          logged = true;
          if (events.Count == MostEvents)
          {
            more++;
            continue;
          }

          // The columns can be moved and taken out by the user; the description is by far the longest.
          events.Add(new CivilEvent(cells[0], cells.Skip(1).MaxBy(cell => cell.Length) ?? string.Empty));
        }
      }

      if (logged && !_wasOpen && window != IntPtr.Zero && IsWindowVisible(window) && !IsDocked(window))
      {
        SendMessage(window, CloseMessage, IntPtr.Zero, IntPtr.Zero);
      }
    }
    catch (Exception exception)
    {
      PluginLog.Warn("EventWindow", $"Could not read or close the event window: {exception.Message}");
    }

    return events;
  }

  /// <summary>Stops watching and lets every window it hid be seen again (the event window is closed by then).</summary>
  public void Dispose()
  {
    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    _hook = IntPtr.Zero;
    foreach (var window in _cloaked.Where(IsWindow)) SetCloak(window, false);
    _cloaked.Clear();
  }

  /// <summary>On the main thread, before a window gets a message: the event window that is about to be shown is hidden.</summary>
  private IntPtr OnMessage(int code, IntPtr wParam, IntPtr lParam)
  {
    try
    {
      if (code >= 0)
      {
        var sent = Marshal.PtrToStructure<SentMessage>(lParam);
        var shows = sent.Message == ShowWindowMessage ? sent.WParam != IntPtr.Zero
          : sent.Message == MovingMessage && (Marshal.PtrToStructure<WindowPosition>(sent.LParam).Flags & ShowFlag) != 0;
        // Any floating palette: the first time, the window has no title yet when it is shown. The others are shown again
        // when the run ends.
        if (shows && !_cloaked.Contains(sent.Window) && GetAncestor(sent.Window, RootWindow) == sent.Window
          && TextOf(sent.Window, GetClassName).StartsWith(PaletteClass, StringComparison.Ordinal) && SetCloak(sent.Window, true))
        {
          _cloaked.Add(sent.Window);
          if (App.DocumentManager.MdiActiveDocument == _drawing) _openedByRun.Add(sent.Window);
        }
      }
    }
    catch
    {
      // An exception must not reach Windows; the window then simply shows and is closed when the run ends.
    }

    return CallNextHookEx(_hook, code, wParam, lParam);
  }

  private static bool IsDocked(IntPtr window) => GetAncestor(window, RootWindow) != window;

  /// <summary>The event window, shown or not, floating or docked; zero until Civil 3D has made it.</summary>
  private static IntPtr Find()
  {
    var found = IntPtr.Zero;
    EnumThreadWindows(CivilExecution.MainWindowsThreadId, (window, _) =>
    {
      if (TextOf(window, GetWindowText) != Title || !TextOf(window, GetClassName).StartsWith(PaletteClass, StringComparison.Ordinal)) return true;
      found = window;
      return false;
    }, IntPtr.Zero);
    // Docked. Not by the bar around it: that can keep the title after the window has been undocked (seen live 2026-12-30).
    return found != IntPtr.Zero ? found : ChildOf(App.MainWindow.Handle, DockedClass, Title);
  }

  /// <summary>The list on the event page: Panorama's other pages (volumes, alignment entities) have lists of their own.</summary>
  private static IntPtr ListIn(IntPtr window) => ChildOf(ChildOf(window, DialogClass, EventsPage), ListClass, null);

  /// <summary>The first window inside <paramref name="parent"/>, however deep, whose class starts so and, when given, has that title.</summary>
  private static IntPtr ChildOf(IntPtr parent, string className, string? title)
  {
    var found = IntPtr.Zero;
    if (parent == IntPtr.Zero) return found;
    EnumChildWindows(parent, (child, _) =>
    {
      if (!TextOf(child, GetClassName).StartsWith(className, StringComparison.Ordinal)) return true;
      if (title != null && TextOf(child, GetWindowText) != title) return true;
      found = child;
      return false;
    }, IntPtr.Zero);
    return found;
  }

  private static int CountOf(IntPtr list) => list == IntPtr.Zero ? 0 : (int)SendMessage(list, ItemCount, IntPtr.Zero, IntPtr.Zero);

  private static string[] Row(IntPtr list, int row)
  {
    var cells = new string[Columns];
    var buffer = Marshal.AllocHGlobal((LongestText + 1) * sizeof(char));
    try
    {
      for (var column = 0; column < Columns; column++)
      {
        Marshal.WriteInt16(buffer, 0);
        var item = new ListItem { SubItem = column, Text = buffer, TextLength = LongestText };
        SendItem(list, GetItemText, row, ref item);
        cells[column] = (Marshal.PtrToStringUni(item.Text == IntPtr.Zero ? buffer : item.Text) ?? string.Empty).Trim();
      }
    }
    finally
    {
      Marshal.FreeHGlobal(buffer);
    }

    return cells;
  }

  /// <summary>
  /// Whether a row's date and time columns say it was logged before <paramref name="start"/>: Civil 3D fills the whole list
  /// again when it makes the window anew, old events too. A row without readable ones counts as new.
  /// </summary>
  private static bool LoggedBefore(string[] cells, DateTime start)
  {
    DateTime? day = null;
    TimeSpan? time = null;
    foreach (var cell in cells.Where(cell => cell.Length is > 0 and < 30))
    {
      if (!DateTime.TryParse(cell, out var value)) continue;
      if (cell.Contains(':')) time ??= value.TimeOfDay;
      else day ??= value.Date;
    }

    // The list shows whole seconds.
    return day != null && time != null && day.Value + time.Value < start.AddSeconds(-1);
  }

  private static string TextOf(IntPtr window, Func<IntPtr, StringBuilder, int, int> read)
  {
    var text = new StringBuilder(128);
    read(window, text, text.Capacity);
    return text.ToString();
  }

  private static bool SetCloak(IntPtr window, bool on)
  {
    var value = on ? 1 : 0;
    return DwmSetWindowAttribute(window, Cloak, ref value, sizeof(int)) == 0;
  }
}
