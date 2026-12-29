// ExtrasWindow.cs - "What's in here": every tool on the Civil 3D Extras tab with what it does, its command and a Run
// button, built from ExtrasCatalog. It stays open beside the drawing, so it never blocks Civil 3D or a request from the
// AI. Plain WPF in code, as AboutWindow. Main thread only.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin.Extras;

/// <summary>The list of extras.</summary>
internal static class ExtrasWindow
{
  private static Window? _open;

  public static void Show()
  {
    if (_open != null)
    {
      _open.Activate();
      return;
    }

    var panel = new StackPanel { Margin = new Thickness(16) };
    var top = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
    top.Inlines.Add(new Bold(new Run(ExtrasCatalog.TabTitle)));
    top.Inlines.Add(new LineBreak());
    top.Inlines.Add(new Run(ExtrasCatalog.About));
    panel.Children.Add(top);

    foreach (var tool in ExtrasCatalog.Tools.Where(tool => tool.Command != "C3DEXTRAS"))
    {
      var run = new Button { Content = "Run", Width = 60, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 2, 0, 0) };
      run.Click += (_, _) => ExtrasRibbon.Type(tool.Command);
      DockPanel.SetDock(run, Dock.Right);
      var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
      text.Inlines.Add(new Bold(new Run(tool.Text.Replace('\n', ' '))));
      text.Inlines.Add(new Run($"   {tool.Command}") { Foreground = Brushes.Gray });
      text.Inlines.Add(new LineBreak());
      text.Inlines.Add(new Run(tool.Description));
      var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
      row.Children.Add(run);
      row.Children.Add(text);
      panel.Children.Add(row);
    }

    var scripts = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray };
    scripts.Inlines.Add(new Bold(new Run("For scripts and other plug-ins: ")));
    scripts.Inlines.Add(new Run("point.GetLabelExtents() and label.GetLabelExtents(viewportId) return the same measurements."));
    panel.Children.Add(scripts);

    // The list is longer than a small screen is high.
    var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = SystemParameters.WorkArea.Height * 0.85 };
    _open = Create("What's in Civil 3D Extras", scroll, 560);
    _open.SizeToContent = SizeToContent.Height;
    _open.ResizeMode = ResizeMode.NoResize;
    _open.Closed += (_, _) => _open = null;
    App.ShowModelessWindow(_open);
  }

  /// <summary>A window that stays beside the drawing and closes with Esc.</summary>
  internal static Window Create(string title, UIElement content, double width)
  {
    var window = new Window
    {
      Title = title,
      Content = content,
      Width = width,
      WindowStartupLocation = WindowStartupLocation.CenterOwner,
      ShowInTaskbar = false,
    };
    window.PreviewKeyDown += (_, e) =>
    {
      if (e.Key == System.Windows.Input.Key.Escape) window.Close();
    };
    return window;
  }
}
