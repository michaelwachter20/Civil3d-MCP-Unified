// SheetView.cs - one view that labels are looked at through: a viewport on a sheet, or the model tab as it is on screen.
// It turns drawing coordinates into the view's own flat coordinates (as LabelMath wants them) and those into the
// sheet's, and knows the view's edge and which layers it hides. ViewportVisit steps into a sheet's viewports one after
// the other and puts the user back where they were: Civil 3D draws a label (Explode, see LabelPieces) for the ACTIVE
// viewport's rotation and annotation scale only. It never switches tabs, which can freeze Civil 3D (LayoutTabs).
using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin.Extras;

/// <summary>The active sheet viewport, or the model tab's view.</summary>
internal sealed class SheetView
{
  private Matrix3d _toWorld;
  private Matrix3d _toView;
  private P2 _viewCenter;
  private P2 _paperCenter;
  private double _paperScale;

  /// <summary>The viewport, or null for the model tab.</summary>
  public ObjectId ViewportId { get; private init; }

  /// <summary>CVPORT number of the viewport; 0 for the model tab.</summary>
  public int Number { get; private init; }

  /// <summary>The tab's name ("Model" or the sheet's).</summary>
  public string Tab { get; private init; } = string.Empty;

  public string AnnotationScale { get; private init; } = string.Empty;

  public bool IsModelTab => ViewportId.IsNull;

  /// <summary>What can be seen: the viewport's edge (its clip shape when it has one), or the model tab's screen, in view
  /// coordinates.</summary>
  public IReadOnlyList<P2> Edge { get; private set; } = Array.Empty<P2>();

  public Box2 EdgeBox { get; private set; }

  /// <summary>Layers that are off, frozen, or frozen in this viewport.</summary>
  public HashSet<string> HiddenLayers { get; } = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>"in" or "mm": the sheet's units.</summary>
  public string PaperUnit { get; private set; } = "in";

  /// <summary>Drawing coordinates to view coordinates (height dropped).</summary>
  public P2 FromWorld(Point3d world)
  {
    var p = world.TransformBy(_toView);
    return new P2(p.X, p.Y);
  }

  /// <summary>View coordinates back to the drawing, at the given elevation.</summary>
  public Point3d ToWorld(P2 view, double elevation)
  {
    var p = new Point3d(view.X, view.Y, 0).TransformBy(_toWorld);
    return new Point3d(p.X, p.Y, elevation);
  }

  /// <summary>View coordinates to the sheet's paper coordinates. On the model tab: sizes at the annotation scale only.</summary>
  public P2 ToPaper(P2 view) => _paperCenter + (view - _viewCenter) * _paperScale;

  /// <summary>Something drawn on the sheet itself, in this viewport's view coordinates.</summary>
  public P2 FromPaper(Point3d paper) => _viewCenter + (new P2(paper.X, paper.Y) - _paperCenter) * (1 / _paperScale);

  /// <summary>A length in view coordinates as it measures on the printed sheet.</summary>
  public double OnPaper(double length) => length * _paperScale;

  /// <summary>
  /// The view that is active now. Throws when the user is on the sheet itself (outside every viewport), when the view
  /// isn't a plan view, or when the viewport's annotation scale isn't the current one (labels would measure wrong).
  /// </summary>
  public static SheetView Current(Document document, Transaction transaction)
  {
    var database = document.Database;
    SheetView view;
    if (database.TileMode)
    {
      using var current = document.Editor.GetCurrentView();
      RequirePlan(current.ViewDirection, "The model tab");
      var scale = database.ObjectContextManager.GetContextCollection("ACDB_ANNOTATIONSCALES").GetContext(Text("CANNOSCALE")) as AnnotationScale;
      view = new SheetView { Tab = "Model", AnnotationScale = Text("CANNOSCALE") };
      view.SetTransform(current.ViewDirection, current.ViewTwist, current.Target);
      view._viewCenter = view._paperCenter = new P2(current.CenterPoint.X, current.CenterPoint.Y);
      view._paperScale = scale?.Scale ?? 1;
      view.SetEdge(Rectangle(view._viewCenter, current.Width, current.Height));
      view.PaperUnit = Setting("MEASUREMENT") == 1 ? "mm" : "in";
    }
    else
    {
      if (Setting("CVPORT") <= 1) throw new InvalidOperationException("Double-click inside a viewport first: labels are drawn for one viewport at a time.");
      var viewport = (Viewport)transaction.GetObject(document.Editor.CurrentViewportObjectId, OpenMode.ForRead);
      RequirePlan(viewport.ViewDirection, "This viewport");
      var annotationScale = viewport.AnnotationScale?.Name ?? string.Empty;
      // Seen live: the current scale can be the sheet's 1:1 while a viewport is active, and every label measures wrong.
      if (!string.Equals(annotationScale, Text("CANNOSCALE"), StringComparison.OrdinalIgnoreCase))
      {
        throw new InvalidOperationException($"The current annotation scale ({Text("CANNOSCALE")}) isn't this viewport's ({annotationScale}). Click in the viewport and try again.");
      }

      var layout = (Layout)transaction.GetObject(LayoutManager.Current.GetLayoutId(LayoutManager.Current.CurrentLayout), OpenMode.ForRead);
      view = new SheetView { ViewportId = viewport.ObjectId, Number = viewport.Number, Tab = layout.LayoutName, AnnotationScale = annotationScale };
      view.SetTransform(viewport.ViewDirection, viewport.TwistAngle, viewport.ViewTarget);
      view._viewCenter = new P2(viewport.ViewCenter.X, viewport.ViewCenter.Y);
      view._paperCenter = new P2(viewport.CenterPoint.X, viewport.CenterPoint.Y);
      view._paperScale = viewport.CustomScale;
      view.PaperUnit = layout.PlotPaperUnits == PlotPaperUnit.Millimeters ? "mm" : "in";
      var edge = Rectangle(view._viewCenter, viewport.Width / viewport.CustomScale, viewport.Height / viewport.CustomScale);
      if (viewport.NonRectClipOn && !viewport.NonRectClipEntityId.IsNull && transaction.GetObject(viewport.NonRectClipEntityId, OpenMode.ForRead) is Curve clip)
      {
        var outline = LabelPieces.Path(clip).Select(view.FromPaper).ToArray();
        if (outline.Length >= 3) edge = outline;
      }

      view.SetEdge(edge);
      foreach (ObjectId id in viewport.GetFrozenLayers()) view.HiddenLayers.Add(((LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead)).Name);
    }

    foreach (var id in (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead))
    {
      var layer = (LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead);
      if (layer.IsOff || layer.IsFrozen) view.HiddenLayers.Add(layer.Name);
    }

    return view;
  }

  /// <summary>Whether something with this annotation is drawn at this view's scale: an annotative object without the
  /// scale is hidden (unless ANNOALLVISIBLE shows them all).</summary>
  public bool ShowsScale(Autodesk.AutoCAD.DatabaseServices.Entity entity)
  {
    if (entity.Annotative != AnnotativeStates.True || Setting("ANNOALLVISIBLE") == 1) return true;
    var scale = entity.Database.ObjectContextManager.GetContextCollection("ACDB_ANNOTATIONSCALES").GetContext(AnnotationScale);
    return scale == null || entity.HasContext(scale);
  }

  private void SetTransform(Vector3d direction, double twist, Point3d target)
  {
    _toWorld = Matrix3d.Rotation(-twist, direction, target) * Matrix3d.Displacement(target - Point3d.Origin) * Matrix3d.PlaneToWorld(direction);
    _toView = _toWorld.Inverse();
  }

  private void SetEdge(IReadOnlyList<P2> edge)
  {
    Edge = edge;
    EdgeBox = Box2.Of(edge);
  }

  private static P2[] Rectangle(P2 center, double width, double height) => new[]
  {
    new P2(center.X - width / 2, center.Y - height / 2), new P2(center.X + width / 2, center.Y - height / 2),
    new P2(center.X + width / 2, center.Y + height / 2), new P2(center.X - width / 2, center.Y + height / 2),
  };

  private static void RequirePlan(Vector3d direction, string what)
  {
    if (direction.GetNormal().Z < 0.9999) throw new InvalidOperationException($"{what} isn't a plan view (looking straight down), so its labels can't be checked.");
  }

  internal static string Text(string variable) => Convert.ToString(App.GetSystemVariable(variable), CultureInfo.InvariantCulture) ?? string.Empty;

  internal static int Setting(string variable) => Convert.ToInt32(App.GetSystemVariable(variable), CultureInfo.InvariantCulture);
}

/// <summary>Steps into viewports of the current sheet and, when disposed, back to where the user was.</summary>
internal sealed class ViewportVisit : IDisposable
{
  private readonly Document _document;
  private readonly int _start;

  public ViewportVisit(Document document)
  {
    _document = document;
    _start = document.Database.TileMode ? 0 : SheetView.Setting("CVPORT");
  }

  /// <summary>Whether the user is on the sheet itself, outside every viewport.</summary>
  public bool StartedOnSheet => _start == 1;

  /// <summary>
  /// The viewports to look through: just the active view (the model tab, or the viewport the user is in), or from the
  /// sheet itself every viewport that is on. <paramref name="skipped"/> says which ones can't be entered and why.
  /// </summary>
  public List<int> Numbers(List<string> skipped)
  {
    if (!StartedOnSheet) return new List<int> { _start };
    var numbers = new List<int>();
    using var transaction = _document.TransactionManager.StartTransaction();
    var layout = (Layout)transaction.GetObject(LayoutManager.Current.GetLayoutId(LayoutManager.Current.CurrentLayout), OpenMode.ForRead);
    var paper = (BlockTableRecord)transaction.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);
    foreach (var id in paper)
    {
      if (transaction.GetObject(id, OpenMode.ForRead) is not Viewport viewport || viewport.Number == 1) continue;
      if (viewport.Number > 1 && viewport.On) numbers.Add(viewport.Number);
      // Number -1: off, or outside the part of the sheet that is on screen; Civil 3D can't step into it.
      else if (viewport.On) skipped.Add("A viewport is outside the part of the sheet on screen: zoom to the whole sheet and check again.");
    }

    transaction.Commit();
    numbers.Sort();
    return numbers;
  }

  /// <summary>Makes a viewport the active one. Nothing to do on the model tab or when it already is.</summary>
  public void Enter(int number)
  {
    if (number == 0 || SheetView.Setting("CVPORT") == number) return;
    if (SheetView.Setting("CVPORT") <= 1) _document.Editor.SwitchToModelSpace();
    if (SheetView.Setting("CVPORT") != number) App.SetSystemVariable("CVPORT", (short)number);
    if (SheetView.Setting("CVPORT") != number) throw new InvalidOperationException("Civil 3D didn't step into the viewport.");
  }

  public void Dispose()
  {
    try
    {
      if (_start == 1) _document.Editor.SwitchToPaperSpace();
      else Enter(_start);
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("Extras", $"Could not go back to the viewport that was active: {exception.Message}");
    }
  }
}
