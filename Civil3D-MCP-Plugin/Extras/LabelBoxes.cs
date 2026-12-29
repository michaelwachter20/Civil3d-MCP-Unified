// LabelBoxes.cs - draws the measured outline of every label on screen: red where it runs into something, green where it is
// clear. Temporary screen graphics only (they aren't in the drawing, don't plot and don't save). They are tied to
// viewport numbers, so they are taken off when the user goes to another tab or drawing.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using App = Autodesk.AutoCAD.ApplicationServices.Application;
using CadPolyline = Autodesk.AutoCAD.DatabaseServices.Polyline;

namespace Civil3DMcpPlugin.Extras;

/// <summary>The boxes around labels on screen.</summary>
internal static class LabelBoxes
{
  private const short Red = 1;
  private const short Green = 3;
  private static readonly List<CadPolyline> Outlines = new();
  private static bool _subscribed;

  /// <summary>Whether the user has the boxes on (they are redrawn after each check).</summary>
  public static bool On { get; private set; }

  public static void Show(LabelResult result)
  {
    Subscribe();
    Erase();
    On = true;
    foreach (var box in result.Boxes)
    {
      var outline = new CadPolyline { Closed = true, Color = Color.FromColorIndex(ColorMethod.ByAci, box.Clashes ? Red : Green) };
      for (var i = 0; i < box.Corners.Length; i++) outline.AddVertexAt(i, new Point2d(box.Corners[i].X, box.Corners[i].Y), 0, 0, 0);
      // No numbers means every viewport, which is right on the model tab.
      var viewports = box.Viewport == 0 ? new IntegerCollection() : new IntegerCollection(new[] { box.Viewport });
      TransientManager.CurrentTransientManager.AddTransient(outline, TransientDrawingMode.DirectTopmost, 128, viewports);
      Outlines.Add(outline);
    }
  }

  public static void Hide()
  {
    On = false;
    Erase();
  }

  private static void Erase()
  {
    var everywhere = new IntegerCollection();
    foreach (var outline in Outlines)
    {
      TransientManager.CurrentTransientManager.EraseTransient(outline, everywhere);
      outline.Dispose();
    }

    Outlines.Clear();
  }

  private static void Subscribe()
  {
    if (_subscribed) return;
    _subscribed = true;
    LayoutManager.Current.LayoutSwitched += (_, _) => HideQuietly();
    App.DocumentManager.DocumentToBeDeactivated += (_, _) => HideQuietly();
  }

  /// <summary>An error must not escape into Civil 3D from its own event.</summary>
  private static void HideQuietly()
  {
    try
    {
      if (On) Hide();
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("Extras", $"Could not take the label boxes off: {exception.Message}");
    }
  }
}
