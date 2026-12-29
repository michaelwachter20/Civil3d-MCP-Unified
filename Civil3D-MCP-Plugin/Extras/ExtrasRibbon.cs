// ExtrasRibbon.cs - the "Civil 3D Extras" ribbon tab, next to the "Civil 3D MCP" one (McpRibbon) and independent of it:
// one large button per tool in ExtrasCatalog, each of which types its command. PluginEntry.Initialize calls
// Initialize. Like the MCP tab it is optional: if it can't be built the commands still work.
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Windows;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin.Extras;

/// <summary>Builds the tab, and again whenever Civil 3D rebuilds its ribbon.</summary>
internal static class ExtrasRibbon
{
  private const string TabId = "Civil3DMcp.ExtrasTab";
  private static readonly Color Ink = Color.FromRgb(38, 98, 158);
  private static readonly Color Good = Color.FromRgb(46, 158, 68);
  private static readonly Color Bad = Color.FromRgb(198, 40, 40);
  private static bool _subscribed;

  /// <summary>Adds the tab now if the ribbon exists, and follows workspace changes, which rebuild it. Never throws.</summary>
  public static void Initialize()
  {
    if (!_subscribed)
    {
      _subscribed = true;
      ComponentManager.ItemInitialized += (_, _) => EnsureTab();
      App.SystemVariableChanged += (_, e) =>
      {
        if (string.Equals(e.Name, "WSCURRENT", StringComparison.OrdinalIgnoreCase)) EnsureTab();
      };
    }

    EnsureTab();
  }

  private static void EnsureTab()
  {
    try
    {
      var ribbon = ComponentManager.Ribbon;
      if (ribbon == null || ribbon.FindTab(TabId) != null) return;
      var tab = new RibbonTab { Title = ExtrasCatalog.TabTitle, Id = TabId };
      foreach (var group in ExtrasCatalog.Tools.GroupBy(tool => tool.Panel))
      {
        var source = new RibbonPanelSource { Title = group.Key };
        foreach (var tool in group) source.Items.Add(Button(tool));
        tab.Panels.Add(new RibbonPanel { Source = source });
      }

      ribbon.Tabs.Add(tab);
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("Extras", $"Could not create the {ExtrasCatalog.TabTitle} ribbon tab: {exception.Message}");
    }
  }

  private static RibbonButton Button(ExtrasTool tool) => new()
  {
    Text = tool.Text,
    ShowText = true,
    ShowImage = true,
    Size = RibbonItemSize.Large,
    Orientation = System.Windows.Controls.Orientation.Vertical,
    LargeImage = Icon(tool.Icon, 32),
    Image = Icon(tool.Icon, 16),
    ToolTip = $"{tool.Description}\n\nCommand: {tool.Command}",
    CommandHandler = new TypeCommand(tool.Command),
  };

  /// <summary>Types a command, cancelling whatever is running first, as Civil 3D's own buttons do.</summary>
  internal static void Type(string command)
  {
    var document = App.DocumentManager.MdiActiveDocument;
    document?.SendStringToExecute($"\u001b\u001b_{command} ", true, false, false);
  }

  /// <summary>Simple line drawings on a 32-unit square: labels as boxes, with what the tool does to them.</summary>
  private static ImageSource Icon(ExtrasIcon icon, int size)
  {
    var visual = new DrawingVisual();
    using (var draw = visual.RenderOpen())
    {
      draw.PushTransform(new ScaleTransform(size / 32.0, size / 32.0));
      Pen Line(Color color, double width) => new(new SolidColorBrush(color), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
      void Box(double x, double y, double w, double h, Color color) =>
        draw.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, color.R, color.G, color.B)), Line(color, 2), new Rect(x, y, w, h));
      switch (icon)
      {
        case ExtrasIcon.Check:
          Box(3, 5, 17, 9, Bad);
          Box(9, 10, 17, 9, Bad);
          draw.DrawEllipse(null, Line(Ink, 2.5), new Point(20, 20), 6, 6);
          draw.DrawLine(Line(Ink, 3), new Point(24.5, 24.5), new Point(29, 29));
          break;
        case ExtrasIcon.Fix:
          Box(3, 4, 17, 9, Good);
          Box(12, 19, 17, 9, Good);
          draw.DrawLine(Line(Ink, 2), new Point(8, 16), new Point(8, 24));
          draw.DrawLine(Line(Ink, 2), new Point(5, 21), new Point(8, 24));
          draw.DrawLine(Line(Ink, 2), new Point(11, 21), new Point(8, 24));
          break;
        case ExtrasIcon.Boxes:
          Box(4, 4, 24, 10, Good);
          Box(4, 18, 24, 10, Bad);
          break;
        case ExtrasIcon.Size:
          Box(4, 6, 24, 11, Ink);
          draw.DrawLine(Line(Ink, 2), new Point(4, 24), new Point(28, 24));
          draw.DrawLine(Line(Ink, 2), new Point(4, 21), new Point(4, 27));
          draw.DrawLine(Line(Ink, 2), new Point(28, 21), new Point(28, 27));
          break;
        case ExtrasIcon.SectionAdd:
        case ExtrasIcon.SectionRemove:
        case ExtrasIcon.SectionLabels:
        case ExtrasIcon.ProfileAdd:
        case ExtrasIcon.ProfileRemove:
        case ExtrasIcon.ProfileLabels:
          // A line on a view's axis (a section's crown, or a profile's steady climb), with a plus, a minus or a label above.
          var profile = icon is ExtrasIcon.ProfileAdd or ExtrasIcon.ProfileRemove or ExtrasIcon.ProfileLabels;
          draw.DrawLine(Line(Ink, 2), new Point(3, 4), new Point(3, 29));
          draw.DrawLine(Line(Ink, 2), new Point(3, 29), new Point(29, 29));
          draw.DrawLine(Line(Ink, 2), new Point(6, profile ? 26 : 24), new Point(16, profile ? 24 : 20));
          draw.DrawLine(Line(Ink, 2), new Point(16, profile ? 24 : 20), new Point(28, profile ? 17 : 24));
          if (icon is ExtrasIcon.SectionLabels or ExtrasIcon.ProfileLabels)
          {
            Box(9, 4, 18, 8, Good);
            draw.DrawLine(Line(Ink, 1.5), new Point(16, 12), new Point(16, 19));
            break;
          }

          var adds = icon is ExtrasIcon.SectionAdd or ExtrasIcon.ProfileAdd;
          var mark = adds ? Good : Bad;
          draw.DrawLine(Line(mark, 3.5), new Point(11, 10), new Point(23, 10));
          if (adds) draw.DrawLine(Line(mark, 3.5), new Point(17, 4), new Point(17, 16));
          break;
        case ExtrasIcon.BoundaryLink:
        case ExtrasIcon.BoundaryUpdate:
        case ExtrasIcon.BoundaryEdit:
          // A surface's triangles in an outline: linked (corner dots), read again (an arrow), or changed (red).
          var outline = Line(icon == ExtrasIcon.BoundaryEdit ? Bad : Good, 2.5);
          var corners = new[] { new Point(4, 25), new Point(8, 5), new Point(26, 7), new Point(28, 26) };
          foreach (var corner in corners) draw.DrawLine(Line(Ink, 1), new Point(16, 16), corner);
          for (var i = 0; i < corners.Length; i++) draw.DrawLine(outline, corners[i], corners[(i + 1) % corners.Length]);
          if (icon == ExtrasIcon.BoundaryLink) foreach (var corner in corners) draw.DrawEllipse(new SolidColorBrush(Ink), null, corner, 3, 3);
          if (icon != ExtrasIcon.BoundaryUpdate) break;
          draw.DrawLine(Line(Ink, 3), new Point(16, 9), new Point(16, 22));
          draw.DrawLine(Line(Ink, 3), new Point(11, 17), new Point(16, 22));
          draw.DrawLine(Line(Ink, 3), new Point(21, 17), new Point(16, 22));
          break;
        case ExtrasIcon.Attach:
        case ExtrasIcon.Unattached:
          // A dimension over a line: on its ends, or shifted off them.
          var on = icon == ExtrasIcon.Attach;
          var shift = on ? 0 : 5;
          draw.DrawLine(Line(Ink, 3), new Point(4, 27), new Point(on ? 28 : 23, 27));
          draw.DrawLine(Line(on ? Good : Bad, 2), new Point(4 + shift, 11), new Point(28, 11));
          draw.DrawLine(Line(on ? Good : Bad, 2), new Point(4 + shift, 6), new Point(4 + shift, on ? 25 : 20));
          draw.DrawLine(Line(on ? Good : Bad, 2), new Point(28, 6), new Point(28, on ? 25 : 20));
          break;
        default:
          foreach (var y in new[] { 7.0, 16.0, 25.0 })
          {
            draw.DrawEllipse(new SolidColorBrush(Ink), null, new Point(6, y), 2, 2);
            draw.DrawLine(Line(Ink, 2.5), new Point(12, y), new Point(27, y));
          }

          break;
      }

      draw.Pop();
    }

    var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
    bitmap.Render(visual);
    bitmap.Freeze();
    return bitmap;
  }

  private sealed class TypeCommand(string command) : ICommand
  {
    public event EventHandler? CanExecuteChanged { add { } remove { } }

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter)
    {
      try
      {
        Type(command);
      }
      catch (System.Exception exception)
      {
        PluginLog.Error("Extras", $"The {command} button failed.", exception);
        PluginEntry.Say($"{ExtrasCatalog.TabTitle}: that didn't work: {exception.Message}");
      }
    }
  }
}
