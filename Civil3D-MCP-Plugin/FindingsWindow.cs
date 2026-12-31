// FindingsWindow.cs - a list the user can click through: civil3d_drawing show_findings (JSON-RPC showFindings) puts what the
// AI found, one line each, in a small window beside the drawing, and clicking a line zooms to it. Only when the user asks
// for such a list: nothing opens windows by itself. It never blocks Civil 3D and changes nothing. Built like the label
// check's window (Extras/LabelCheckWindow.cs). Main thread only.
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Civil3DMcpPlugin.Extras;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>The window with a list of places in the drawing.</summary>
public static class FindingsWindow
{
  private const int MostRows = 500;

  /// <summary>One line; internal properties can't be bound to, so they are public.</summary>
  private sealed record Finding(int Number, string Title, string Note, ObjectId Id, Point3d? Place)
  {
    public int Number { get; } = Number;
    public string Title { get; } = Title;
    public string Note { get; } = Note;
  }

  private static Window? _open;
  private static TextBlock? _notes;
  private static ListView? _list;
  private static Document? _document;
  private static double _width;

  /// <summary>
  /// showFindings (changes nothing in the drawing): opens the list, or fills the one already open. <c>findings</c>
  /// (required, 1 to 500): each a <c>title</c>, an optional <c>note</c>, and where it is: an object's <c>handle</c>, or
  /// <c>x</c> and <c>y</c> in model space. <c>title</c> heads the window; <c>viewWidth</c> is how much of the drawing a click
  /// on a point shows (default 100). CIVIL3D.INVALID_INPUT names the rows without a place; handles that lead nowhere are
  /// listed in the answer and still shown.
  /// </summary>
  public static Task<object?> ShowAsync(JsonObject? parameters)
  {
    if (PluginRuntime.GetParameter(parameters, "findings") is not JsonArray { Count: > 0 } rows) throw Invalid("Give findings: a list of {title, note, handle} or {title, note, x, y}.");
    if (rows.Count > MostRows) throw Invalid($"At most {MostRows} findings fit in the window, not {rows.Count}.");
    var title = PluginRuntime.GetOptionalString(parameters, "title")?.Trim() is { Length: > 0 } text ? text : "Findings";
    var width = PluginRuntime.GetOptionalDouble(parameters, "viewWidth") ?? 100;
    if (!(width > 0) || !double.IsFinite(width)) throw Invalid("viewWidth must be above 0.");

    return CivilExecution.ReadAsync<object?>((document, _, database, _) =>
    {
      var findings = new List<Finding>();
      var gone = new List<string>();
      for (var index = 0; index < rows.Count; index++)
      {
        var row = rows[index] as JsonObject;
        var name = PluginRuntime.GetOptionalString(row, "title");
        if (string.IsNullOrWhiteSpace(name)) throw Invalid($"Finding {index + 1} has no title.");
        var handle = PluginRuntime.GetOptionalString(row, "handle");
        var (x, y) = (PluginRuntime.GetOptionalDouble(row, "x"), PluginRuntime.GetOptionalDouble(row, "y"));
        var place = x is { } east && y is { } north && double.IsFinite(east) && double.IsFinite(north) ? new Point3d(east, north, 0) : (Point3d?)null;
        if (string.IsNullOrWhiteSpace(handle) && place == null) throw Invalid($"Finding {index + 1} ('{name}') has no place: give handle, or x and y.");
        var id = ObjectId.Null;
        if (!string.IsNullOrWhiteSpace(handle) && !(long.TryParse(handle, System.Globalization.NumberStyles.HexNumber, null, out var value) && database.TryGetObjectId(new Handle(value), out id) && !id.IsErased)) gone.Add(handle);
        findings.Add(new Finding(index + 1, name.Trim(), PluginRuntime.GetOptionalString(row, "note") ?? string.Empty, id, place));
      }

      if (_open == null) Build();
      _document = document;
      _width = width;
      _open!.Title = title;
      _list!.ItemsSource = findings;
      Note($"{findings.Count} in {System.IO.Path.GetFileName(document.Name)}. Click a line to go there.", Brushes.DimGray);
      return new Dictionary<string, object?>
      {
        ["shown"] = findings.Count,
        ["handlesNotFound"] = gone.Count > 0 ? gone : null,
        ["note"] = "The list is open beside the drawing; the user clicks a line to zoom there. It closes with Esc.",
      };
    });
  }

  private static void Build()
  {
    _notes = new TextBlock { TextWrapping = TextWrapping.Wrap };
    var grid = new GridView();
    grid.Columns.Add(new GridViewColumn { Header = "#", Width = 40, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Finding.Number)) });
    grid.Columns.Add(new GridViewColumn { Header = "What", Width = 220, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Finding.Title)) });
    grid.Columns.Add(new GridViewColumn { Header = "Note", Width = 330, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(Finding.Note)) });
    _list = new ListView { View = grid, Margin = new Thickness(0, 10, 0, 0) };
    _list.SelectionChanged += (_, _) =>
    {
      if (_list?.SelectedItem is Finding finding) GoTo(finding);
    };
    // A click on the line already chosen changes no selection, but the user wants to go there again.
    _list.PreviewMouseLeftButtonDown += (_, click) =>
    {
      if (click.OriginalSource is DependencyObject clicked && ItemsControl.ContainerFromElement(_list, clicked) is ListViewItem { IsSelected: true, Content: Finding same }) GoTo(same);
    };
    var panel = new DockPanel { Margin = new Thickness(12) };
    DockPanel.SetDock(_notes, Dock.Top);
    panel.Children.Add(_notes);
    panel.Children.Add(_list);
    _open = ExtrasWindow.Create("Findings", panel, 660);
    _open.Height = 380;
    _open.MinWidth = 360;
    _open.MinHeight = 200;
    _open.Closed += (_, _) =>
    {
      _open = null;
      _document = null;
    };
    App.ShowModelessWindow(_open);
  }

  private static void Note(string text, Brush color)
  {
    if (_notes == null) return;
    _notes.Text = text;
    _notes.Foreground = color;
  }

  /// <summary>Zooms the model tab to a finding. It doesn't open another drawing or tab for the user.</summary>
  private static void GoTo(Finding finding)
  {
    try
    {
      var document = _document;
      if (document == null || document.IsDisposed || App.DocumentManager.MdiActiveDocument != document)
      {
        Note("This list is for another drawing. Go back to it, then click again.", Brushes.Firebrick);
        return;
      }

      if (!document.Database.TileMode)
      {
        Note("Go to the Model tab, then click again.", Brushes.Firebrick);
        return;
      }

      using var locked = document.LockDocument();
      using var transaction = document.TransactionManager.StartOpenCloseTransaction();
      Extents3d? box = null;
      if (!finding.Id.IsNull && !finding.Id.IsErased && transaction.GetObject(finding.Id, OpenMode.ForRead) is Entity entity) box = entity.Bounds;
      if (box is { } far && !ViewFollower.IsRealBox(far)) box = null;
      if (box == null && finding.Place == null)
      {
        Note($"'{finding.Title}' isn't in the drawing any more, or has nothing drawn to zoom to.", Brushes.Firebrick);
        return;
      }

      var center = finding.Place ?? new Point3d((box!.Value.MinPoint.X + box.Value.MaxPoint.X) / 2, (box.Value.MinPoint.Y + box.Value.MaxPoint.Y) / 2, 0);
      using var view = document.Editor.GetCurrentView();
      var size = finding.Place != null || box is not { } found ? _width
        : Math.Max(Math.Max(found.MaxPoint.X - found.MinPoint.X, (found.MaxPoint.Y - found.MinPoint.Y) * view.Width / view.Height) * 1.3, 1e-3);
      view.Height = size * view.Height / view.Width;
      view.Width = size;
      view.CenterPoint = LabelCheckWindow.ToView(view, center);
      document.Editor.SetCurrentView(view);
      document.Editor.UpdateScreen();
      transaction.Commit();
      Note($"At '{finding.Title}'.", Brushes.DimGray);
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("Findings", $"Could not zoom to a finding: {exception.Message}");
      Note($"Couldn't zoom there: {exception.Message}", Brushes.Firebrick);
    }
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
