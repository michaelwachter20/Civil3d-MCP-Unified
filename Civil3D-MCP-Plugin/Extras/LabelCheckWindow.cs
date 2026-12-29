// LabelCheckWindow.cs - the results of C3DLABELCHECK and C3DLABELFIX: one line per overlap. Clicking a line zooms to it.
// The window stays open beside the drawing; its buttons type the commands, so all measuring and moving happens inside a
// command. Zooming on a sheet always zooms the sheet, never inside a viewport, whose scale would change. It says when
// labels changed since the check (LabelWatch).
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin.Extras;

/// <summary>The list of overlaps.</summary>
internal static class LabelCheckWindow
{
  private static Window? _open;
  private static TextBlock? _summary;
  private static TextBlock? _notes;
  private static ListView? _list;
  private static LabelResult? _result;
  private static LabelWatch? _watch;

  public static bool IsOpen => _open != null;

  /// <summary>Shows a run's results, in the window that is open or a new one.</summary>
  public static void Show(LabelResult result)
  {
    if (_open == null) Build();
    _result = result;
    _summary!.Text = result.Summary;
    _summary.Foreground = result.Clashes.Count == 0 && result.Labels > 0 ? Brushes.Green : Brushes.Black;
    Note(string.Join("\n", result.Notes.Distinct()), Brushes.DimGray);
    _list!.ItemsSource = result.Clashes;
    _watch?.Dispose();
    _watch = new LabelWatch(result.Document);
    _watch.Changed += (_, change) =>
    {
      // The check and fix commands report their own results; anything else makes the list old.
      if (!change.Command.StartsWith("C3DLABEL", StringComparison.OrdinalIgnoreCase)) Note("Labels have changed since this check. Click Check Again.", Brushes.Firebrick);
    };
  }

  private static void Build()
  {
    _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.Bold };
    _notes = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    var grid = new GridView();
    grid.Columns.Add(new GridViewColumn { Header = "Label", Width = 200, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(ClashRow.Label)) });
    grid.Columns.Add(new GridViewColumn { Header = "Problem", Width = 170, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(ClashRow.Problem)) });
    grid.Columns.Add(new GridViewColumn { Header = "With", Width = 220, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(ClashRow.Other)) });
    _list = new ListView { View = grid, Margin = new Thickness(0, 10, 0, 10) };
    _list.SelectionChanged += (_, _) =>
    {
      if (_list?.SelectedItem is ClashRow row) ZoomTo(row);
    };

    var linework = new CheckBox { Content = "Also check lines, alignments and feature lines", IsChecked = LabelRun.IncludeLinework };
    linework.Click += (_, _) => LabelRun.IncludeLinework = linework.IsChecked == true;
    // On their own row, so a narrow window doesn't cut them off.
    var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
    foreach (var (text, command) in new[] { ("Check Again", "C3DLABELCHECK"), ("Fix Labels", "C3DLABELFIX"), ("Show Boxes", "C3DLABELBOXES") })
    {
      var button = new Button { Content = text, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0) };
      button.Click += (_, _) => ExtrasRibbon.Type(command);
      buttons.Children.Add(button);
    }

    var bottom = new StackPanel();
    bottom.Children.Add(linework);
    bottom.Children.Add(buttons);
    var top = new StackPanel();
    top.Children.Add(_summary);
    top.Children.Add(_notes);
    var panel = new DockPanel { Margin = new Thickness(12) };
    DockPanel.SetDock(top, Dock.Top);
    DockPanel.SetDock(bottom, Dock.Bottom);
    panel.Children.Add(top);
    panel.Children.Add(bottom);
    panel.Children.Add(_list);

    _open = ExtrasWindow.Create("Label Check", panel, 660);
    _open.Height = 380;
    _open.MinWidth = 420;
    _open.MinHeight = 260;
    _open.Closed += (_, _) =>
    {
      _watch?.Dispose();
      _watch = null;
      _result = null;
      _open = null;
    };
    App.ShowModelessWindow(_open);
  }

  private static void Note(string text, Brush color)
  {
    if (_notes == null) return;
    _notes.Text = text;
    _notes.Foreground = color;
    _notes.Visibility = text.Length == 0 ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
  }

  /// <summary>Zooms the sheet (or the model tab) to an overlap. It doesn't open another tab or drawing for the user.</summary>
  private static void ZoomTo(ClashRow row)
  {
    try
    {
      var document = _result?.Document;
      if (document == null || document.IsDisposed || App.DocumentManager.MdiActiveDocument != document)
      {
        Note("This list is for another drawing. Go back to it, or click Check Again.", Brushes.Firebrick);
        return;
      }

      var model = document.Database.TileMode;
      if ((model ? "Model" : LayoutManager.Current.CurrentLayout) != _result!.Tab)
      {
        Note($"This list is for {_result.Tab}. Open that tab, or click Check Again.", Brushes.Firebrick);
        return;
      }

      using var locked = document.LockDocument();
      var editor = document.Editor;
      if (!model) LayoutTabs.LeaveViewport(document);
      using var view = editor.GetCurrentView();
      var width = model ? row.WorldWidth : row.PaperWidth;
      var center = model
        ? ToView(view, row.World)
        : new Point2d(row.Paper.X, row.Paper.Y);
      view.Height = width * view.Height / view.Width;
      view.Width = width;
      view.CenterPoint = center;
      editor.SetCurrentView(view);
      editor.UpdateScreen();
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("Extras", $"Could not zoom to an overlap: {exception.Message}");
      Note($"Couldn't zoom there: {exception.Message}", Brushes.Firebrick);
    }
  }

  /// <summary>A point in the drawing as the view's own coordinates, for centering a turned view on it.</summary>
  internal static Point2d ToView(ViewTableRecord view, Point3d world)
  {
    var toWorld = Matrix3d.Rotation(-view.ViewTwist, view.ViewDirection, view.Target) *
      Matrix3d.Displacement(view.Target - Point3d.Origin) * Matrix3d.PlaneToWorld(view.ViewDirection);
    var p = world.TransformBy(toWorld.Inverse());
    return new Point2d(p.X, p.Y);
  }
}
