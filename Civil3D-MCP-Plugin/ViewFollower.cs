// ViewFollower.cs - moves the view to what an AI write changed, so the user sees it. CivilExecution (WriteAsync,
// WithDocumentLockAsync) and ScriptEngine (write runs) call Track before the work and Follow after the commit;
// PluginEntry's C3DMCPFOLLOW toggles Enabled, and getScriptingStatus reports it. It only changes the view (no drawing
// objects, no undo step); reading bounds uses its own open-close transaction after the request's transaction has
// ended. It never throws into the operation that triggered it.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin;

/// <summary>
/// Keeps MCP work on screen: after a committed write, pans (and zooms out only
/// if needed) so the created or modified model-space entities are visible.
/// Never zooms in (except to a script's FocusOn area) and never fails the operation that triggered it.
/// Toggle with C3DMCPFOLLOW or CIVIL3D_FOLLOW_VIEW=false.
/// </summary>
internal static class ViewFollower
{
  private const int MaxTrackedObjects = 20000;
  private const double MarginFraction = 0.15;

  /// <summary>No drawing reaches this far; coordinates past it are an object's "nothing yet".</summary>
  private const double Farthest = 1e12;

  /// <summary>On unless CIVIL3D_FOLLOW_VIEW=false; C3DMCPFOLLOW flips it for the session.</summary>
  public static bool Enabled { get; set; } =
    !string.Equals(Environment.GetEnvironmentVariable("CIVIL3D_FOLLOW_VIEW"), "false", StringComparison.OrdinalIgnoreCase);

  /// <summary>Starts recording appended/modified objects; dispose once the transaction has ended.</summary>
  public static ChangeTracker Track(Database database) => new(database, Enabled);

  /// <summary>
  /// After a committed write: zoom to <paramref name="focus"/> when the script named the area it
  /// worked on (FocusOn), otherwise pan/zoom out just enough to show the changed entities.
  /// </summary>
  public static void Follow(Document document, ChangeTracker tracker, Extents3d? focus = null)
  {
    if (!Enabled || (focus == null && tracker.Ids.Count == 0))
    {
      return;
    }

    try
    {
      var database = document.Database;
      if (!database.TileMode)
      {
        return; // A layout tab is active; leave paper space views alone.
      }

      if (focus != null)
      {
        ZoomTo(document, focus.Value);
        PluginLog.Info("ViewFollower", $"Zoomed to the script's focus area {Describe(focus.Value)}.");
        return;
      }

      var extents = GetModelSpaceExtents(database, tracker.Ids);
      if (extents == null)
      {
        return;
      }

      PluginLog.Info("ViewFollower", $"Showing {tracker.Ids.Count} changed objects, extents {Describe(extents.Value)}.");
      MoveViewToShow(document, extents.Value);
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("ViewFollower", $"Could not move the view to the changed objects: {exception.Message}");
    }
  }

  /// <summary>The combined bounds of the tracked ids that are live model-space entities (objects Civil 3D hides at the
  /// origin are skipped), read in an open-close transaction; null when none have bounds.</summary>
  private static Extents3d? GetModelSpaceExtents(Database database, IReadOnlyCollection<ObjectId> ids)
  {
    var modelSpaceId = SymbolUtilityServices.GetBlockModelSpaceId(database);
    Extents3d? extents = null;
    using var transaction = database.TransactionManager.StartOpenCloseTransaction();
    foreach (var id in ids.Where(id => !CivilObjectUtils.IsHiddenAtOrigin(id)))
    {
      if (id.IsNull || id.IsErased || !id.IsValid || id.Database != database)
      {
        continue;
      }

      if (transaction.GetObject(id, OpenMode.ForRead, false) is not Entity entity || entity.BlockId != modelSpaceId)
      {
        continue;
      }

      var bounds = entity.Bounds;
      if (bounds is not { } box || !IsRealBox(box))
      {
        continue;
      }

      if (extents == null)
      {
        extents = bounds;
      }
      else
      {
        var combined = extents.Value;
        combined.AddExtents(bounds.Value);
        extents = combined;
      }
    }

    transaction.Commit();
    return extents;
  }

  /// <summary>Whether bounds are a place in a drawing. An object that has nothing to draw yet can answer 1e20 to -1e20
  /// (or that turned round); zooming to it left the view 5e20 wide, an empty screen (seen live 2026-12-31).</summary>
  internal static bool IsRealBox(Extents3d box) =>
    new[] { box.MinPoint.X, box.MinPoint.Y, box.MinPoint.Z, box.MaxPoint.X, box.MaxPoint.Y, box.MaxPoint.Z }.All(value => Math.Abs(value) < Farthest)
    && box.MaxPoint.X >= box.MinPoint.X && box.MaxPoint.Y >= box.MinPoint.Y;

  private static string Describe(Extents3d e) =>
    $"{Math.Round(e.MinPoint.X)},{Math.Round(e.MinPoint.Y)} .. {Math.Round(e.MaxPoint.X)},{Math.Round(e.MaxPoint.Y)}";

  /// <summary>Centers on the extents and sets the zoom so they fill the view with a margin (in or out).</summary>
  private static void ZoomTo(Document document, Extents3d extents)
  {
    var editor = document.Editor;
    using var view = editor.GetCurrentView();
    var (minX, minY, maxX, maxY) = ToDisplay(view, extents);
    var aspect = view.Width / view.Height;
    var neededWidth = Math.Max(maxX - minX, 1) * (1 + 2 * MarginFraction);
    var neededHeight = Math.Max(maxY - minY, 1) * (1 + 2 * MarginFraction);
    var width = Math.Max(neededWidth, neededHeight * aspect);
    view.CenterPoint = new Point2d((minX + maxX) / 2, (minY + maxY) / 2);
    view.Width = width;
    view.Height = width / aspect;
    editor.SetCurrentView(view);
  }

  /// <summary>The extents' eight corners in the view's display coordinates (handles view direction and twist), as a
  /// 2D box.</summary>
  private static (double MinX, double MinY, double MaxX, double MaxY) ToDisplay(ViewTableRecord view, Extents3d extents)
  {
    var displayToWorld =
      Matrix3d.Rotation(-view.ViewTwist, view.ViewDirection, view.Target) *
      Matrix3d.Displacement(view.Target - Point3d.Origin) *
      Matrix3d.PlaneToWorld(view.ViewDirection);
    var worldToDisplay = displayToWorld.Inverse();
    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
    foreach (var x in new[] { extents.MinPoint.X, extents.MaxPoint.X })
    foreach (var y in new[] { extents.MinPoint.Y, extents.MaxPoint.Y })
    foreach (var z in new[] { extents.MinPoint.Z, extents.MaxPoint.Z })
    {
      var point = new Point3d(x, y, z).TransformBy(worldToDisplay);
      minX = Math.Min(minX, point.X);
      minY = Math.Min(minY, point.Y);
      maxX = Math.Max(maxX, point.X);
      maxY = Math.Max(maxY, point.Y);
    }

    return (minX, minY, maxX, maxY);
  }

  /// <summary>Does nothing when the extents are already in view; otherwise centers on them, keeping the zoom unless
  /// they need more room (then zooms out just enough, with a margin).</summary>
  private static void MoveViewToShow(Document document, Extents3d extents)
  {
    var editor = document.Editor;
    using var view = editor.GetCurrentView();
    if (!(view.Width < Farthest && view.Height < Farthest))
    {
      ZoomTo(document, extents); // lost far outside any drawing: everything counts as visible there
      return;
    }

    // World -> display coordinates for the current view (handles UCS views and twist).
    var displayToWorld =
      Matrix3d.Rotation(-view.ViewTwist, view.ViewDirection, view.Target) *
      Matrix3d.Displacement(view.Target - Point3d.Origin) *
      Matrix3d.PlaneToWorld(view.ViewDirection);
    var worldToDisplay = displayToWorld.Inverse();

    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
    var min = extents.MinPoint;
    var max = extents.MaxPoint;
    foreach (var x in new[] { min.X, max.X })
    foreach (var y in new[] { min.Y, max.Y })
    foreach (var z in new[] { min.Z, max.Z })
    {
      var point = new Point3d(x, y, z).TransformBy(worldToDisplay);
      minX = Math.Min(minX, point.X);
      minY = Math.Min(minY, point.Y);
      maxX = Math.Max(maxX, point.X);
      maxY = Math.Max(maxY, point.Y);
    }

    var center = view.CenterPoint;
    var halfWidth = view.Width / 2;
    var halfHeight = view.Height / 2;
    if (minX >= center.X - halfWidth && maxX <= center.X + halfWidth &&
        minY >= center.Y - halfHeight && maxY <= center.Y + halfHeight)
    {
      return; // Already fully visible.
    }

    // Keep the current zoom when the change fits; otherwise zoom out just enough.
    var aspect = view.Width / view.Height;
    var neededWidth = (maxX - minX) * (1 + 2 * MarginFraction);
    var neededHeight = (maxY - minY) * (1 + 2 * MarginFraction);
    var width = Math.Max(view.Width, Math.Max(neededWidth, neededHeight * aspect));

    view.CenterPoint = new Point2d((minX + maxX) / 2, (minY + maxY) / 2);
    view.Width = width;
    view.Height = width / aspect;
    editor.SetCurrentView(view);
  }

  /// <summary>Records the ids of objects appended or modified in a database (up to 20,000) while it is subscribed;
  /// disposing unsubscribes. Does nothing when following is off.</summary>
  internal sealed class ChangeTracker : IDisposable
  {
    private readonly Database _database;
    private readonly HashSet<ObjectId> _ids = new();
    private bool _subscribed;

    internal ChangeTracker(Database database, bool enabled)
    {
      _database = database;
      if (enabled)
      {
        _database.ObjectAppended += OnObjectChanged;
        _database.ObjectModified += OnObjectChanged;
        _subscribed = true;
      }
    }

    /// <summary>The changed object ids seen so far.</summary>
    public IReadOnlyCollection<ObjectId> Ids => _ids;

    private void OnObjectChanged(object sender, ObjectEventArgs e)
    {
      if (_ids.Count < MaxTrackedObjects)
      {
        _ids.Add(e.DBObject.ObjectId);
      }
    }

    public void Dispose()
    {
      if (_subscribed)
      {
        _database.ObjectAppended -= OnObjectChanged;
        _database.ObjectModified -= OnObjectChanged;
        _subscribed = false;
      }
    }
  }
}
