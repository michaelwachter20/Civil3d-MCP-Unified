// The "Civil 3D MCP" ribbon tab: the user's on/off switch for the AI connection and a status light.
// Built by PluginEntry.Initialize; the toggle calls PluginEntry.ToggleConnection (the same TurnOn/TurnOff as
// C3DMCPSTART/C3DMCPSTOP, which start or stop PluginRuntime's TCP listener) and Details calls PluginEntry.ShowStatus.
// PluginEntry calls Refresh after every change so the button and the light match PluginRuntime.GetStatus().
// A second panel holds the optional connection password (SessionPassword): a text box (type, Enter: it is set and the
// box empties), "Password: ****" with Show/Hide, and Clear. A third, AI Permissions (AiPermissions), sets what the
// AI may do: Read only / Edit / Edit + C# (radio-style), and Pause AI. A fourth, AI Limits, has Ask me first, Only this
// drawing and Hide text and pictures. Every row is centred in its panel by an empty
// label in front (the ribbon has no alignment setting); About opens AboutWindow (version, credits, MIT license).
// The ribbon is optional: if it can't be built the commands still work, and a warning goes to PluginLog.
// No drawing access; runs on the main (UI) thread only.
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Windows;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// "Civil 3D MCP" ribbon tab, every row centred in its panel (Center). AI Connection panel:
///   [AI Connection: ON/OFF]   toggle that turns the connection on/off for this session
///   (green/red dot) Session n - port p / Off   status line, readable at a glance
///   [Details] [About]         queue/activity details on the command line; the About window (version, credits, MIT)
/// then the Password, AI Permissions and AI Limits panels. The connection is off until the user turns it on.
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
  private static RibbonToggleButton? _askFirstButton;
  private static RibbonToggleButton? _onlyDrawingButton;
  private static RibbonToggleButton? _hideTextButton;
  private static bool _passwordShown;
  private static bool _subscribed;

  /// <summary>Every row of every panel: the empty label in front that centres it, and the row's items. The ribbon has
  /// no alignment setting and buttons ignore Width (both checked on 2027), so each row is pushed right by a spacer of
  /// half the panel's spare width, worked out again whenever a row's text changes (Center).</summary>
  private static readonly List<List<(RibbonLabel Spacer, RibbonItem[] Items)>> Panels = new();

  /// <summary>The ribbon's text: Segoe UI 12 (read from the live 2027 ribbon), for working out how wide a row is.</summary>
  private static readonly Typeface RibbonFont = new("Segoe UI");
  private const double RibbonFontSize = 12;

  /// <summary>Width of a status dot plus its 3-pixel gap to the label's text (measured on the 2027 ribbon).</summary>
  private const double DotWidth = 16 + 3;

  /// <summary>Spare pixels given to a label with a dot: its text wraps onto a second line when the width is even a
  /// pixel short (seen on the live ribbon with "AI may: Edit + C#").</summary>
  private const double DotLabelSlack = 4;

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

    if (_askFirstButton != null && _onlyDrawingButton != null && _hideTextButton != null)
    {
      var only = AiPermissions.OnlyDrawing;
      _askFirstButton.IsChecked = AiPermissions.AskFirst;
      _hideTextButton.IsChecked = AiPermissions.HideText;
      _onlyDrawingButton.IsChecked = only != null;
      _onlyDrawingButton.Text = only == null ? "Only this drawing" : "Only: " + (only.Length > 24 ? only[..23] + "\u2026" : only);
    }

    // The texts above may have changed length, so the rows are centred again.
    Center();
  }

  /// <summary>The width of <paramref name="text"/> in the ribbon's font, rounded up as WPF lays it out.</summary>
  private static double TextWidth(string? text) => string.IsNullOrEmpty(text)
    ? 0
    : Math.Ceiling(new FormattedText(text, System.Globalization.CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
        RibbonFont, RibbonFontSize, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace);

  /// <summary>
  /// How wide an item is drawn, measured on the live 2027 ribbon: a text box its Width; a button its text plus 4; a
  /// label with a dot the dot, its gap and its text, plus a little slack so the text never wraps (its Width is set to
  /// that, or the dot sits at the far left of a wider label); a plain label its text.
  /// </summary>
  private static double ItemWidth(RibbonItem item)
  {
    switch (item)
    {
      case RibbonTextBox box:
        return double.IsNaN(box.Width) ? 0 : box.Width;
      case RibbonButton button:
        return TextWidth(button.Text) + 4;
      case RibbonLabel label when label.ShowImage && label.Image != null:
        label.Width = DotWidth + TextWidth(label.Text) + DotLabelSlack;
        return label.Width;
      default:
        return TextWidth(item.Text);
    }
  }

  /// <summary>Centres every row in its panel: each row's spacer gets half the difference between the panel's widest
  /// row and this one (a spacer with nothing to do is hidden, as a zero-width label isn't drawn as zero).</summary>
  private static void Center()
  {
    try
    {
      foreach (var rows in Panels)
      {
        var widths = rows.Select(row => row.Items.Sum(ItemWidth)).ToList();
        var widest = widths.Count > 0 ? widths.Max() : 0;
        for (var index = 0; index < rows.Count; index++)
        {
          var pad = Math.Floor((widest - widths[index]) / 2);
          rows[index].Spacer.IsVisible = pad >= 1;
          if (pad >= 1) rows[index].Spacer.Width = pad;
        }
      }
    }
    catch (System.Exception ex)
    {
      // Centring is cosmetic: the buttons work left-aligned too.
      PluginLog.Warn("Ribbon", $"Could not centre the ribbon rows: {ex.Message}");
    }
  }

  /// <summary>Adds one centred row to a panel: a row break (after the first row), the spacer, then the items.</summary>
  private static void AddRow(RibbonPanelSource source, List<(RibbonLabel Spacer, RibbonItem[] Items)> rows, params RibbonItem[] items)
  {
    if (rows.Count > 0) source.Items.Add(new RibbonRowBreak());
    var spacer = new RibbonLabel { Text = string.Empty, ShowText = true, ShowImage = false, IsToolTipEnabled = false };
    source.Items.Add(spacer);
    foreach (var item in items) source.Items.Add(item);
    rows.Add((spacer, items));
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

  private static RibbonToggleButton LimitButton(string text, string tip, Func<string> click) => new()
  {
    Text = text,
    ShowText = true,
    ShowImage = false,
    Size = RibbonItemSize.Standard,
    ToolTip = tip,
    CommandHandler = new ActionCommand(() =>
    {
      PluginEntry.Say(click());
      Refresh();
    }),
  };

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
      var about = new RibbonButton
      {
        Text = "About",
        ShowText = true,
        ShowImage = false,
        Size = RibbonItemSize.Standard,
        ToolTip = "What Civil 3D MCP is, its version, who made it, and its MIT license.",
        CommandHandler = new ActionCommand(AboutWindow.Show),
      };
      Panels.Clear();
      var connectionRows = new List<(RibbonLabel Spacer, RibbonItem[] Items)>();
      AddRow(source, connectionRows, _toggle);
      AddRow(source, connectionRows, _status);
      AddRow(source, connectionRows, details, about);
      Panels.Add(connectionRows);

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
      var passwordRows = new List<(RibbonLabel Spacer, RibbonItem[] Items)>();
      AddRow(passwordSource, passwordRows, _passwordBox);
      AddRow(passwordSource, passwordRows, _passwordLabel, _showButton);
      AddRow(passwordSource, passwordRows, clearButton);
      Panels.Add(passwordRows);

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
      var permissionRows = new List<(RibbonLabel Spacer, RibbonItem[] Items)>();
      AddRow(permissionSource, permissionRows, _permissionLabel);
      AddRow(permissionSource, permissionRows, _readOnlyButton, _editButton, _fullButton);
      AddRow(permissionSource, permissionRows, _pauseButton);
      Panels.Add(permissionRows);

      // Limits panel: [Ask me first] / [Only this drawing] / [Hide text and pictures]
      var limitSource = new RibbonPanelSource { Title = "AI Limits" };
      _askFirstButton = LimitButton("Ask me first",
        "Before each change the AI makes, Civil 3D shows you what it is and waits for your Allow. No answer in 50 seconds means no. Reading and zooming don't ask.",
        () => AiPermissions.SetAskFirst(!AiPermissions.AskFirst));
      _onlyDrawingButton = LimitButton("Only this drawing",
        "Let the AI change only the drawing that is in front now. It can still read other drawings. Lasts until you click it again or close Civil 3D.",
        AiPermissions.ToggleOnlyDrawing);
      _hideTextButton = LimitButton("Hide text and pictures",
        "Keep the words in your drawings (text, title blocks, label text) and pictures of them from the AI. C# and AutoCAD commands are off meanwhile, as they could read anything. Names, layers, numbers and point codes still show.",
        () => AiPermissions.SetHideText(!AiPermissions.HideText));
      var limitRows = new List<(RibbonLabel Spacer, RibbonItem[] Items)>();
      AddRow(limitSource, limitRows, _askFirstButton);
      AddRow(limitSource, limitRows, _onlyDrawingButton);
      AddRow(limitSource, limitRows, _hideTextButton);
      Panels.Add(limitRows);

      var tab = new RibbonTab { Title = "Civil 3D MCP", Id = TabId };
      tab.Panels.Add(new RibbonPanel { Source = source });
      tab.Panels.Add(new RibbonPanel { Source = passwordSource });
      tab.Panels.Add(new RibbonPanel { Source = permissionSource });
      tab.Panels.Add(new RibbonPanel { Source = limitSource });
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

    public void Execute(object? parameter) => Guarded(() => _action(parameter));
  }

  /// <summary>
  /// Runs a ribbon button's action so an error can't escape into Civil 3D: it is logged, said on the command line and
  /// the ribbon redrawn from the real state (a permissions file that couldn't be written threw out of the handler and
  /// left the ribbon showing the old level; plugin audit 2026-12-10).
  /// </summary>
  private static void Guarded(Action action)
  {
    try
    {
      action();
    }
    catch (Exception exception)
    {
      PluginLog.Error("Ribbon", "A ribbon button failed.", exception);
      PluginEntry.Say($"Civil 3D MCP: that didn't work: {exception.Message}");
      try { Refresh(); } catch (Exception) { /* the ribbon itself is gone: nothing more to show */ }
    }
  }

  /// <summary>Minimal WPF <see cref="ICommand"/> that runs an action; always enabled.</summary>
  private sealed class ActionCommand : ICommand
  {
    private readonly Action _action;

    public ActionCommand(Action action) => _action = action;

    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => Guarded(_action);
  }
}
