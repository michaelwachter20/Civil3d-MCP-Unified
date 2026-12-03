// The "Civil 3D MCP" ribbon tab: the user's on/off switch for the AI connection and a status light.
// Built by PluginEntry.Initialize; the toggle calls PluginEntry.ToggleConnection (the same TurnOn/TurnOff as
// C3DMCPSTART/C3DMCPSTOP, which start or stop PluginRuntime's TCP listener) and Details calls PluginEntry.ShowStatus.
// PluginEntry calls Refresh after every change so the button and the light match PluginRuntime.GetStatus().
// A second panel holds the optional connection password (SessionPassword): a text box (type, Enter: it is set and the
// box empties), "Password: ****" with Show/Hide, and Clear. A third, AI Permissions (AiPermissions), sets what the
// AI may do: Read only / Edit / Edit + C# (radio-style), and Pause AI.
// The ribbon is optional: if it can't be built the commands still work, and a warning goes to PluginLog.
// No drawing access; runs on the main (UI) thread only.
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Windows;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// "Civil 3D MCP" ribbon tab. One panel, three rows:
///   [AI Connection: ON/OFF]   toggle that turns the connection on/off for this session
///   (green/red dot) Running / Off   status line, readable at a glance
///   [Details]                 writes queue/activity details to the command line
/// The connection is off until the user turns it on.
/// </summary>
internal static class McpRibbon
{
  private const string TabId = "Civil3DMcp.Tab";
  private static readonly Color OnColor = Color.FromRgb(46, 158, 68);
  private static readonly Color OffColor = Color.FromRgb(198, 40, 40);
  private static readonly Lazy<ImageSource> OnDot = new(() => Dot(OnColor));
  private static readonly Lazy<ImageSource> OffDot = new(() => Dot(OffColor));

  private static RibbonToggleButton? _toggle;
  private static RibbonLabel? _status;
  private static RibbonTextBox? _passwordBox;
  private static RibbonLabel? _passwordLabel;
  private static RibbonButton? _showButton;
  private static RibbonToggleButton? _readOnlyButton;
  private static RibbonToggleButton? _editButton;
  private static RibbonToggleButton? _fullButton;
  private static RibbonToggleButton? _pauseButton;
  private static RibbonLabel? _permissionLabel;
  private static bool _passwordShown;
  private static bool _subscribed;

  /// <summary>Adds the tab now if the ribbon exists, and (once per session) subscribes to ribbon initialization and
  /// workspace changes (WSCURRENT) so the tab is added again whenever the ribbon is rebuilt.</summary>
  public static void Initialize()
  {
    if (!_subscribed)
    {
      _subscribed = true;
      // The ribbon may not exist yet at startup, and switching workspaces rebuilds it.
      ComponentManager.ItemInitialized += (_, _) => EnsureTab();
      App.SystemVariableChanged += (_, e) =>
      {
        if (string.Equals(e.Name, "WSCURRENT", StringComparison.OrdinalIgnoreCase))
        {
          EnsureTab();
        }
      };
    }

    EnsureTab();
  }

  /// <summary>Updates the toggle and the status line to match the listener state; does nothing before the tab is
  /// built.</summary>
  public static void Refresh()
  {
    if (_toggle == null || _status == null)
    {
      return;
    }

    var running = PluginRuntime.GetStatus().IsRunning;
    _toggle.IsChecked = running;
    _toggle.Text = running ? "AI Connection: ON" : "AI Connection: OFF";
    _toggle.ToolTip = running
      ? $"AI assistants can work in this Civil 3D session (session {SessionAccess.SessionNumber}, port {PluginRuntime.Port}). Click to turn off."
      : "AI assistants can't reach this Civil 3D session. Click to turn on.";
    // The session number is how the user tells the AI which Civil 3D window to work in when several are on.
    _status.Text = running ? $"Session {SessionAccess.SessionNumber} - port {PluginRuntime.Port}" : "Off";
    _status.Image = running ? OnDot.Value : OffDot.Value;

    if (_passwordLabel != null && _showButton != null)
    {
      var password = SessionPassword.Reveal();
      _passwordLabel.Text = password == null
        ? "Password: none"
        : "Password: " + (_passwordShown ? password : new string('\u2022', Math.Min(password.Length, 12)));
      _showButton.Text = _passwordShown ? "Hide" : "Show";
      _showButton.IsEnabled = password != null;
    }

    if (_readOnlyButton != null && _editButton != null && _fullButton != null && _pauseButton != null && _permissionLabel != null)
    {
      var level = AiPermissions.Level;
      var paused = AiPermissions.Paused;
      _readOnlyButton.IsChecked = level == AiPermissionLevel.ReadOnly;
      _editButton.IsChecked = level == AiPermissionLevel.Edit;
      _fullButton.IsChecked = level == AiPermissionLevel.Full;
      _pauseButton.IsChecked = paused;
      _pauseButton.Text = paused ? "Resume AI" : "Pause AI";
      _permissionLabel.Text = paused ? "AI: paused" : "AI may: " + AiPermissions.LevelName(level);
      _permissionLabel.Image = paused || level == AiPermissionLevel.ReadOnly ? OffDot.Value : OnDot.Value;
    }
  }

  /// <summary>One of the three level buttons: sets the level (radio-style) and says so on the command line.</summary>
  private static void SetPermissionLevel(AiPermissionLevel level)
  {
    PluginEntry.Say(AiPermissions.SetLevel(level));
    Refresh();
  }

  /// <summary>Pause / Resume: stops or restarts everything the AI asks for except its health check.</summary>
  private static void TogglePause()
  {
    PluginEntry.Say(AiPermissions.SetPaused(!AiPermissions.Paused));
    Refresh();
  }

  private static RibbonToggleButton LevelButton(string text, string tip, AiPermissionLevel level) => new()
  {
    Text = text,
    ShowText = true,
    ShowImage = false,
    Size = RibbonItemSize.Standard,
    ToolTip = tip,
    CommandHandler = new ActionCommand(() => SetPermissionLevel(level)),
  };

  /// <summary>The password box's Enter: sets the typed password (blank clears it), empties the box at once so the
  /// password doesn't stay on the ribbon, and says on the command line what happened.</summary>
  private static void SetPasswordFromBox(object? parameter)
  {
    var box = parameter as RibbonTextBox ?? _passwordBox;
    var typed = box?.TextValue;
    if (box != null) box.TextValue = string.Empty;
    _passwordShown = false;
    PluginEntry.Say(SessionPassword.Set(typed));
    Refresh();
  }

  /// <summary>Show/Hide: switches the password line between dots and the password itself.</summary>
  private static void TogglePasswordShown()
  {
    _passwordShown = !_passwordShown;
    Refresh();
  }

  /// <summary>Clear: removes the password, so the connection needs the session key alone again.</summary>
  private static void ClearPassword()
  {
    _passwordShown = false;
    PluginEntry.Say(SessionPassword.Clear());
    Refresh();
  }

  /// <summary>Builds the tab (toggle, status label, Details button) if the ribbon exists and doesn't have it yet;
  /// otherwise just refreshes it. Never throws.</summary>
  private static void EnsureTab()
  {
    try
    {
      var ribbon = ComponentManager.Ribbon;
      if (ribbon == null)
      {
        return;
      }

      if (ribbon.FindTab(TabId) != null)
      {
        Refresh();
        return;
      }

      var source = new RibbonPanelSource { Title = "AI Connection" };
      _toggle = new RibbonToggleButton
      {
        ShowText = true,
        ShowImage = false,
        Size = RibbonItemSize.Standard,
        CommandHandler = new ActionCommand(PluginEntry.ToggleConnection),
      };
      _status = new RibbonLabel { ShowText = true, ShowImage = true };
      var details = new RibbonButton
      {
        Text = "Details",
        ShowText = true,
        ShowImage = false,
        Size = RibbonItemSize.Standard,
        ToolTip = "Show what the AI connection is doing (queue and current request) on the command line.",
        CommandHandler = new ActionCommand(PluginEntry.ShowStatus),
      };
      source.Items.Add(_toggle);
      source.Items.Add(new RibbonRowBreak());
      source.Items.Add(_status);
      source.Items.Add(new RibbonRowBreak());
      source.Items.Add(details);

      // Password panel: [ text box ] / Password: **** [Show] / [Clear]
      var passwordSource = new RibbonPanelSource { Title = "Password (optional)" };
      _passwordBox = new RibbonTextBox
      {
        Width = 150,
        IsEmptyTextValid = true,
        AcceptTextOnLostFocus = false,
        InvokesCommand = true,
        ToolTip = "Type a password for the AI connection and press Enter. An AI then needs it (you give it to the AI) " +
          "before it can work in this Civil 3D. Leave it unset to connect as before.",
        CommandHandler = new ParameterCommand(SetPasswordFromBox),
      };
      _passwordLabel = new RibbonLabel { ShowText = true };
      _showButton = new RibbonButton
      {
        ShowText = true,
        ShowImage = false,
        Size = RibbonItemSize.Standard,
        ToolTip = "Show or hide the password.",
        CommandHandler = new ActionCommand(TogglePasswordShown),
      };
      var clearButton = new RibbonButton
      {
        Text = "Clear",
        ShowText = true,
        ShowImage = false,
        Size = RibbonItemSize.Standard,
        ToolTip = "Remove the password; AIs connect with the session key alone again.",
        CommandHandler = new ActionCommand(ClearPassword),
      };
      passwordSource.Items.Add(_passwordBox);
      passwordSource.Items.Add(new RibbonRowBreak());
      passwordSource.Items.Add(_passwordLabel);
      passwordSource.Items.Add(_showButton);
      passwordSource.Items.Add(new RibbonRowBreak());
      passwordSource.Items.Add(clearButton);

      // Permissions panel: AI may: <level> / [Read only] [Edit] [Edit + C#] / [Pause AI]
      var permissionSource = new RibbonPanelSource { Title = "AI Permissions" };
      _permissionLabel = new RibbonLabel { ShowText = true, ShowImage = true };
      _readOnlyButton = LevelButton("Read only", "The AI may read drawings but change nothing, whatever it asks for.", AiPermissionLevel.ReadOnly);
      _editButton = LevelButton("Edit", "The AI may change drawings with its dedicated tools, but may not run C# that writes or AutoCAD commands.", AiPermissionLevel.Edit);
      _fullButton = LevelButton("Edit + C#", "The AI may change drawings with its tools, C# code and AutoCAD commands (each change still needs its approval).", AiPermissionLevel.Full);
      _pauseButton = new RibbonToggleButton
      {
        ShowText = true,
        ShowImage = false,
        Size = RibbonItemSize.Standard,
        ToolTip = "Pause the AI: nothing it asks for runs (only its health check answers) until you resume it.",
        CommandHandler = new ActionCommand(TogglePause),
      };
      permissionSource.Items.Add(_permissionLabel);
      permissionSource.Items.Add(new RibbonRowBreak());
      permissionSource.Items.Add(_readOnlyButton);
      permissionSource.Items.Add(_editButton);
      permissionSource.Items.Add(_fullButton);
      permissionSource.Items.Add(new RibbonRowBreak());
      permissionSource.Items.Add(_pauseButton);

      var tab = new RibbonTab { Title = "Civil 3D MCP", Id = TabId };
      tab.Panels.Add(new RibbonPanel { Source = source });
      tab.Panels.Add(new RibbonPanel { Source = passwordSource });
      tab.Panels.Add(new RibbonPanel { Source = permissionSource });
      ribbon.Tabs.Add(tab);
      Refresh();
    }
    catch (System.Exception ex)
    {
      // The ribbon is a convenience; commands keep working without it.
      PluginLog.Warn("Ribbon", $"Could not create the Civil 3D MCP ribbon tab: {ex.Message}");
    }
  }

  // Dots are drawn in code so no image files ship with the plugin.
  private static ImageSource Dot(Color color)
  {
    const int size = 16;
    var visual = new DrawingVisual();
    using (var context = visual.RenderOpen())
    {
      var edge = new Pen(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), 1);
      context.DrawEllipse(new SolidColorBrush(color), edge, new System.Windows.Point(size / 2.0, size / 2.0), 6, 6);
    }

    var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
    bitmap.Render(visual);
    bitmap.Freeze();
    return bitmap;
  }

  /// <summary>Minimal WPF <see cref="ICommand"/> that passes its parameter (the ribbon text box) on; always enabled.</summary>
  private sealed class ParameterCommand : ICommand
  {
    private readonly Action<object?> _action;

    public ParameterCommand(Action<object?> action) => _action = action;

    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _action(parameter);
  }

  /// <summary>Minimal WPF <see cref="ICommand"/> that runs an action; always enabled.</summary>
  private sealed class ActionCommand : ICommand
  {
    private readonly Action _action;

    public ActionCommand(Action action) => _action = action;

    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => _action();
  }
}
