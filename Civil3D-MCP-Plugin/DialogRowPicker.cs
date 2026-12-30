// DialogRowPicker.cs - answers the "pick one from the list" windows a Civil 3D command opens one after the other: picks the
// wanted row in each and presses OK, with the windows hidden. Used by PressureNetworkCommands for Civil 3D's Merge Pressure
// Networks, which has no .NET call and asks for both networks in windows. DialogButtonPresser is the simpler sibling for
// windows that only need a button.
// A window is known by its list and the row in it, not by its title: Civil 3D 2027 opens this one as "Select Surface" and
// renames it a moment later (seen 2026-12-29), and titles are translated. It also shows the window before its list exists, so
// every dialog of AutoCAD's main thread that opens during that one command is hidden at once and looked at after. One
// without a list or the wanted row is cancelled, so nobody waits for a hidden one.
// Never touches the drawing.
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace Civil3DMcpPlugin;

/// <summary>
/// Start it on the main thread just before the command, dispose it when the command has ended, then read
/// <see cref="Picked"/> and <see cref="Missing"/>. The command's windows are answered in the order they open, one row each.
/// </summary>
internal sealed class DialogRowPicker : IDisposable
{
  private const uint CommandMessage = 0x0111;    // WM_COMMAND
  private const uint CloseMessage = 0x0010;      // WM_CLOSE: a dialog takes it as Cancel
  private const uint DestroyMessage = 0x0002;    // WM_DESTROY
  private const uint ShowWindowMessage = 0x0018; // WM_SHOWWINDOW: sent just before a window is shown
  private const uint RootWindow = 2;             // GA_ROOT
  private const int CallWindowProcedure = 4;     // WH_CALLWNDPROC
  private const int Cloak = 13;                  // DWMWA_CLOAK
  private const int OkButton = 1;                // IDOK
  private const uint ItemCount = 0x1004;         // LVM_GETITEMCOUNT
  private const uint SetItemState = 0x102B;      // LVM_SETITEMSTATE
  private const uint GetItemText = 0x1073;       // LVM_GETITEMTEXTW
  private const uint SelectedAndFocused = 3;     // LVIS_FOCUSED | LVIS_SELECTED
  private const int Columns = 3;                 // the name is in one of the first columns
  private static readonly TimeSpan FillsWithin = TimeSpan.FromSeconds(3);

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

  [DllImport("user32.dll")]
  private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll")]
  private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

  [DllImport("user32.dll", EntryPoint = "SendMessageW")]
  private static extern IntPtr SendItem(IntPtr window, uint message, IntPtr wParam, ref ListItem item);

  [DllImport("dwmapi.dll")]
  private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

  private readonly Queue<string> _wanted;
  private readonly Dictionary<IntPtr, DateTime> _open = new(); // hidden windows not answered yet, and since when
  private readonly HashSet<IntPtr> _answered = new();
  private readonly HookCallback _callback; // kept here: Windows holds only a pointer to it
  private readonly IntPtr _hook;
  private readonly DispatcherTimer _timer;

  private DialogRowPicker(IEnumerable<string> rows)
  {
    _wanted = new Queue<string>(rows);
    _callback = OnMessage;
    // A dialog the user already had open isn't the command's.
    EnumThreadWindows(CivilExecution.MainWindowsThreadId, (window, _) =>
    {
      if (IsWindowVisible(window) && ClassOf(window) == "#32770") _answered.Add(window);
      return true;
    }, IntPtr.Zero);
    _hook = SetWindowsHookEx(CallWindowProcedure, _callback, IntPtr.Zero, CivilExecution.MainWindowsThreadId);
    // A window's own message loop runs this timer too, so a list that fills after the window opens is still answered, and
    // everything stays on the main thread.
    _timer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(50) };
    _timer.Tick += (_, _) => Answer();
    _timer.Start();
  }

  /// <summary>The rows picked, in order.</summary>
  public List<string> Picked { get; } = new();

  /// <summary>Set when a window was cancelled: the row it lacked, with the rows it had; or that it was one window too many.</summary>
  public string? Missing { get; private set; }

  /// <summary>Whether Windows let the windows be watched. When false, don't run the command: they would wait for the user.</summary>
  public bool Watching => _hook != IntPtr.Zero;

  /// <summary>Starts answering: the first window with a list gets the first of <paramref name="rows"/>, and so on.</summary>
  public static DialogRowPicker Start(params string[] rows) => new(rows);

  public void Dispose()
  {
    _timer.Stop();
    if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    foreach (var window in _open.Keys.Where(IsWindow)) SetCloak(window, false);
  }

  /// <summary>On the main thread, before a window gets a message: a dialog that is about to be shown is hidden.</summary>
  private IntPtr OnMessage(int code, IntPtr wParam, IntPtr lParam)
  {
    try
    {
      if (code >= 0)
      {
        var sent = Marshal.PtrToStructure<SentMessage>(lParam);
        if (sent.Message == ShowWindowMessage && sent.WParam != IntPtr.Zero)
        {
          Hide(sent.Window);
        }
        else if (sent.Message == DestroyMessage)
        {
          _open.Remove(sent.Window); // the next window can get the same handle
          _answered.Remove(sent.Window);
        }
      }
    }
    catch
    {
      // An exception must not reach Windows; the window then simply shows and the user answers it.
    }

    return CallNextHookEx(_hook, code, wParam, lParam);
  }

  /// <summary>Hides a dialog of the command that hasn't been answered yet, and waits for its list.</summary>
  private void Hide(IntPtr window)
  {
    if (_open.ContainsKey(window) || _answered.Contains(window) || ClassOf(window) != "#32770" || GetAncestor(window, RootWindow) != window) return;
    SetCloak(window, true);
    _open[window] = DateTime.UtcNow;
  }

  /// <summary>Picks the row in each hidden window, or cancels it once its list has had time to fill.</summary>
  private void Answer()
  {
    // Second chance, for a dialog that was shown without the message the hook looks for.
    EnumThreadWindows(CivilExecution.MainWindowsThreadId, (window, _) =>
    {
      if (IsWindowVisible(window)) Hide(window);
      return true;
    }, IntPtr.Zero);

    foreach (var (window, since) in _open.ToList())
    {
      if (!IsWindow(window))
      {
        _open.Remove(window);
        continue;
      }

      var list = ListIn(window);
      var rows = list == IntPtr.Zero ? new List<string[]>() : Rows(list);
      var row = _wanted.Count > 0 ? rows.FindIndex(cells => cells.Contains(_wanted.Peek(), StringComparer.Ordinal)) : -1;
      if (row >= 0)
      {
        var item = new ListItem { State = SelectedAndFocused, StateMask = SelectedAndFocused };
        SendItem(list, SetItemState, row, ref item);
        PostMessage(window, CommandMessage, OkButton, IntPtr.Zero);
        Picked.Add(_wanted.Dequeue());
      }
      else if (_wanted.Count == 0 || DateTime.UtcNow - since > FillsWithin)
      {
        Missing ??= _wanted.Count == 0
          ? "Civil 3D opened another window than expected"
          : $"'{_wanted.Peek()}' wasn't in Civil 3D's list ({string.Join(", ", rows.Select(cells => cells.FirstOrDefault(cell => cell.Length > 0) ?? "-"))})";
        PostMessage(window, CloseMessage, IntPtr.Zero, IntPtr.Zero);
      }
      else
      {
        continue;
      }

      _open.Remove(window);
      _answered.Add(window);
    }
  }

  private static bool SetCloak(IntPtr window, bool on)
  {
    var value = on ? 1 : 0;
    return DwmSetWindowAttribute(window, Cloak, ref value, sizeof(int)) == 0;
  }

  private static string ClassOf(IntPtr window)
  {
    var text = new StringBuilder(64);
    GetClassName(window, text, text.Capacity);
    return text.ToString();
  }

  private static IntPtr ListIn(IntPtr window)
  {
    var found = IntPtr.Zero;
    EnumChildWindows(window, (child, _) =>
    {
      if (ClassOf(child) != "SysListView32") return true;
      found = child;
      return false;
    }, IntPtr.Zero);
    return found;
  }

  /// <summary>The texts of a list's rows, first columns only.</summary>
  private static List<string[]> Rows(IntPtr list)
  {
    const int Longest = 512;
    var rows = new List<string[]>();
    var buffer = Marshal.AllocHGlobal((Longest + 1) * sizeof(char));
    try
    {
      var count = (int)SendMessage(list, ItemCount, IntPtr.Zero, IntPtr.Zero);
      for (var row = 0; row < count; row++)
      {
        var cells = new string[Columns];
        for (var column = 0; column < Columns; column++)
        {
          Marshal.WriteInt16(buffer, 0);
          var item = new ListItem { SubItem = column, Text = buffer, TextLength = Longest };
          SendItem(list, GetItemText, row, ref item);
          cells[column] = (Marshal.PtrToStringUni(item.Text == IntPtr.Zero ? buffer : item.Text) ?? string.Empty).Trim();
        }

        rows.Add(cells);
      }
    }
    finally
    {
      Marshal.FreeHGlobal(buffer);
    }

    return rows;
  }
}
