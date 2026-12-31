// ConsentWindow.cs - the "Allow / Don't allow" window the user answers in Civil 3D, which the AI can't answer for them
// (unlike an approval token, which it requests itself). Shared by PointCreationGate (COGO points) and FileWriteGate
// (commands that write files). Modal, "Don't allow" is the default button, and no answer within the time limit counts
// as no. Call it on the main thread (CivilExecution.OnMainThreadAsync); no drawing access here.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>The user's yes or no, asked in a window in Civil 3D.</summary>
internal static class ConsentWindow
{
  /// <summary>
  /// Shows <paramref name="heading"/> and <paramref name="what"/>, with <paramref name="details"/> in a collapsed
  /// "Details" section, and "Allow" / "Don't allow" (the default); closes as no after <paramref name="timeoutSeconds"/>.
  /// True only for an explicit "Allow". <paramref name="logSource"/> names the asker in the plugin log.
  /// </summary>
  public static bool Ask(string title, string heading, string what, string details, int timeoutSeconds, string logSource)
  {
    var remaining = timeoutSeconds;
    var countdown = new TextBlock { Margin = new Thickness(0, 8, 0, 0), Opacity = 0.7 };
    // Off for the first second: several windows in a row open at one spot, and a quick click on one could allow the next
    // unread (seen live 2026-12-31: a yes 0.6 s after the window opened).
    var allow = new Button { Content = "Allow", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
    var deny = new Button { Content = "Don't allow", MinWidth = 90, IsDefault = true, IsCancel = true };
    var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
      Margin = new Thickness(0, 14, 0, 0) };
    buttons.Children.Add(allow);
    buttons.Children.Add(deny);
    var body = new StackPanel { Margin = new Thickness(16) };
    body.Children.Add(new TextBlock { Text = heading, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
    body.Children.Add(new TextBlock { Text = what, TextWrapping = TextWrapping.Wrap, MaxWidth = 480, Margin = new Thickness(0, 6, 0, 0) });
    body.Children.Add(new Expander
    {
      Header = "Details: what the AI is doing",
      IsExpanded = false,
      Margin = new Thickness(0, 8, 0, 0),
      MaxWidth = 560,
      Content = new ScrollViewer
      {
        MaxHeight = 320,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        Content = new TextBox
        {
          Text = details,
          IsReadOnly = true,
          BorderThickness = new Thickness(0),
          FontFamily = new System.Windows.Media.FontFamily("Consolas"),
          TextWrapping = TextWrapping.NoWrap,
          Margin = new Thickness(0, 4, 0, 0),
        },
      },
    });
    body.Children.Add(countdown);
    body.Children.Add(buttons);
    var window = new Window
    {
      Title = title,
      Content = body,
      SizeToContent = SizeToContent.WidthAndHeight,
      ResizeMode = ResizeMode.NoResize,
      WindowStartupLocation = WindowStartupLocation.CenterScreen,
      Topmost = true,
      ShowInTaskbar = false,
    };

    void Tick() => countdown.Text = $"Counts as \"Don't allow\" in {remaining} s.";

    Tick();
    var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    timer.Tick += (_, _) =>
    {
      remaining--;
      allow.IsEnabled = true;
      Tick();
      if (remaining <= 0)
      {
        timer.Stop();
        window.DialogResult = false;
      }
    };
    allow.Click += (_, _) => window.DialogResult = true;
    window.Closed += (_, _) => timer.Stop();
    timer.Start();
    PluginLog.Info(logSource, $"Asking the user: {what}");
    var answer = App.ShowModalWindow(window) == true;
    PluginLog.Info(logSource, answer ? "Allowed by the user." : "Not allowed (no, or no answer).");
    return answer;
  }
}