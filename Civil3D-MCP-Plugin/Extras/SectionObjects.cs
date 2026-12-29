// SectionObjects.cs - objects shown in section views: finding, adding, removing and labeling them (C3DSECTIONADD,
// C3DSECTIONREMOVE, C3DSECTIONLABELS). Civil 3D has no .NET call to add one, so adding runs its own command per section
// view, with its window hidden and answered (DialogButtonPresser). For points, blocks, 3D polylines and solids the command
// adds an ordinary object to model space (SectionProjection, seen live on 2027), so listing, removing and labeling them
// needs no command and no exact click on the mark. COGO points, feature lines and survey figures are different: see
// SectionMarks. The source objects are only read: COGO points in particular never change.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using CogoPoint = Autodesk.Civil.DatabaseServices.CogoPoint;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

/// <summary>An object shown in a section view. <paramref name="Id"/> is what shows it there: a SectionProjection, or for an
/// object that keeps its own marks (<paramref name="Mark"/> then says where) the object itself, never to be erased.</summary>
internal sealed record ShownObject(ObjectId Id, ObjectId Source, ObjectId View, SectionMark? Mark = null);

internal static class SectionObjects
{
  private const string Command = "_.PROJECTOBJECTSTOSECT";
  private const string WindowTitle = "Project Objects To Section View";

  /// <summary>Every section view in the drawing, or those of <paramref name="chosen"/> that are section views.</summary>
  public static List<ObjectId> Views(Database database, Transaction transaction, IEnumerable<ObjectId>? chosen = null) =>
    (chosen ?? ViewObjects.ModelSpace(database, transaction)).Where(id => !id.IsErased && transaction.GetObject(id, OpenMode.ForRead) is SectionView).ToList();

  /// <summary>Every object in the drawing that keeps its own marks in section views (<see cref="SectionMarks"/>).</summary>
  public static List<ObjectId> KeepingTheirOwn(Database database, Transaction transaction) =>
    ViewObjects.ModelSpace(database, transaction).Where(id => !id.IsErased && SectionMarks.KeepsItsOwn(transaction.GetObject(id, OpenMode.ForRead))).ToList();

  /// <summary>What the given views show, except the objects that keep their own marks.</summary>
  public static List<ShownObject> Shown(Transaction transaction, IEnumerable<ObjectId> views)
  {
    var shown = new List<ShownObject>();
    foreach (var id in views)
    {
      // The view's own list, as in its properties. A sample line's views (split ones too) list the same objects.
      foreach (SectionOverride entry in ((SectionView)transaction.GetObject(id, OpenMode.ForRead)).GraphOverrides)
      {
        if (entry.SectionId.IsNull || entry.SectionId.IsErased) continue;
        if (transaction.GetObject(entry.SectionId, OpenMode.ForRead) is SectionProjection projection) shown.Add(new ShownObject(projection.ObjectId, projection.SourceId, id));
      }
    }

    return shown;
  }

  /// <summary>
  /// Which of the objects go in which views: a point or block within <paramref name="reach"/> of the view's sample line and
  /// beside it, a line that crosses it, inside the view's offsets. Leaves out what a view already shows, and counts in
  /// <paramref name="outside"/> what is above or below a view whose elevations are fixed: Civil 3D asks about those in a
  /// window of its own. A view with automatic elevations grows to fit what is added (seen live).
  /// </summary>
  public static List<ViewPlan> Plan(Transaction transaction, IEnumerable<ObjectId> views, IReadOnlyCollection<ObjectId> objects, double reach, out int outside)
  {
    outside = 0;
    var plans = new List<ViewPlan>();
    foreach (var id in views)
    {
      var view = (SectionView)transaction.GetObject(id, OpenMode.ForRead);
      var line = (SampleLine)transaction.GetObject(view.SampleLineId, OpenMode.ForRead);
      var path = new List<P2>();
      var center = 0;
      foreach (SampleLineVertex vertex in line.Vertices)
      {
        if (vertex.Side == SampleLineVertexSideType.Center) center = path.Count;
        path.Add(new P2(vertex.Location.X, vertex.Location.Y));
      }

      if (path.Count < 2) continue;
      var there = Shown(transaction, new[] { id }).Select(shown => shown.Source).ToHashSet();
      var fits = new List<ObjectId>();
      foreach (var source in objects)
      {
        if (there.Contains(source)) continue;
        var entity = (Entity)transaction.GetObject(source, OpenMode.ForRead);
        var beside = Spots(entity, path, center, reach).Where(spot => spot.Offset >= view.OffsetLeft - 1e-6 && spot.Offset <= view.OffsetRight + 1e-6).ToList();
        if (beside.Count == 0 || SectionMarks.KeepsItsOwn(entity) && SectionMarks.IsShown(view.Database, id, source) == true) continue;
        if (view.IsElevationRangeAutomatic || beside.Any(spot => spot.Elevation >= view.ElevationMin - 1e-6 && spot.Elevation <= view.ElevationMax + 1e-6)) fits.Add(source);
        else outside++;
      }

      if (fits.Count > 0) plans.Add(new ViewPlan(id, view.Name, fits.ToArray()));
    }

    return plans;
  }

  /// <summary>Runs Civil 3D's command for one view and says how many objects the view gained.</summary>
  public static int Add(Document document, ViewPlan plan)
  {
    var before = Count();
    ViewObjects.Add(document, Command, WindowTitle, plan);
    return Count() - before;

    int Count()
    {
      using var transaction = document.TransactionManager.StartTransaction();
      // The plan has only objects the view didn't show yet, so those that keep their own marks count from none.
      return Shown(transaction, new[] { plan.View }).Count +
        plan.Objects.Count(id => SectionMarks.KeepsItsOwn(transaction.GetObject(id, OpenMode.ForRead)) && SectionMarks.IsShown(document.Database, plan.View, id) == true);
    }
  }

  /// <summary>Takes objects out of the views they are in, except those that keep their own marks (SectionMarks.Remove does
  /// those). Civil 3D erases their labels with them; the sources stay.</summary>
  public static (int Removed, int Locked) Remove(Transaction transaction, IEnumerable<ShownObject> shown) =>
    Erase(transaction, shown.Where(one => one.Mark == null).Select(one => one.Id));

  /// <summary>Adds a label to every shown object that has none, in the given style. Returns how many it added and couldn't.</summary>
  public static (int Added, int Had, int Failed) AddLabels(Transaction transaction, IReadOnlyCollection<ShownObject> shown, ObjectId style)
  {
    int added = 0, had = 0, failed = 0;
    foreach (var group in shown.GroupBy(one => one.View))
    {
      // A label names what shows the object: its SectionProjection, or the COGO point or feature line itself (seen live).
      var labeled = Labels(transaction, group.Key).Select(label => label.Feature).ToHashSet();
      foreach (var one in group)
      {
        if (labeled.Contains(one.Id))
        {
          had++;
          continue;
        }

        try
        {
          SectionProjectionLabel.Create(one.View, one.Id, style);
          added++;
        }
        catch (System.Exception exception) when (exception is ArgumentException or InvalidOperationException or Autodesk.Civil.CivilException)
        {
          failed++;
          PluginLog.Warn("Extras", $"No label for {one.Id.ObjectClass.Name} {one.Id.Handle}: {exception.Message}");
        }
      }
    }

    return (added, had, failed);
  }

  /// <summary>Changes the style of the added labels. Civil 3D's own crossing labels take other styles and stay as they are.</summary>
  public static (int Changed, int Others, int Locked) RestyleLabels(Transaction transaction, IReadOnlyCollection<ShownObject> shown, ObjectId style)
  {
    int changed = 0, others = 0, locked = 0;
    foreach (var id in LabelsOf(transaction, shown))
    {
      if (transaction.GetObject(id, OpenMode.ForRead) is not SectionProjectionLabel label)
      {
        others++;
        continue;
      }

      if (label.StyleId == style) continue;
      if (ViewObjects.OnLockedLayer(transaction, label))
      {
        locked++;
        continue;
      }

      label.UpgradeOpen();
      label.StyleId = style;
      changed++;
    }

    return (changed, others, locked);
  }

  /// <summary>Takes the labels of the shown objects away, the ones Civil 3D adds by itself on the sample line included.
  /// The objects stay in the views.</summary>
  public static (int Removed, int Locked) RemoveLabels(Transaction transaction, IReadOnlyCollection<ShownObject> shown) =>
    Erase(transaction, LabelsOf(transaction, shown));

  /// <summary>The drawing's styles for these labels, by name.</summary>
  public static List<(string Name, ObjectId Id)> LabelStyles(Database database, Transaction transaction) =>
    Autodesk.Civil.ApplicationServices.CivilDocument.GetCivilDocument(database).Styles.LabelStyles.ProjectionLabelStyles.SectionViewProjectionLabelStyles
      .Cast<ObjectId>().Select(id => (((Autodesk.Civil.DatabaseServices.Styles.LabelStyle)transaction.GetObject(id, OpenMode.ForRead)).Name, id))
      .OrderBy(style => style.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

  /// <summary>What the labels among these objects belong to, each in its own view.</summary>
  public static HashSet<(ObjectId View, ObjectId Shows)> LabeledBy(Transaction transaction, IEnumerable<ObjectId> views, IEnumerable<ObjectId> objects)
  {
    var labels = objects.Where(id => transaction.GetObject(id, OpenMode.ForRead) is Autodesk.Civil.DatabaseServices.Label).ToHashSet();
    if (labels.Count == 0) return new();
    return views.SelectMany(view => Labels(transaction, view).Where(label => labels.Contains(label.Id) && !label.Feature.IsNull && !label.Feature.IsErased).Select(label => (view, label.Feature))).ToHashSet();
  }

  private static List<ObjectId> LabelsOf(Transaction transaction, IReadOnlyCollection<ShownObject> shown)
  {
    var found = new List<ObjectId>();
    foreach (var group in shown.GroupBy(one => one.View))
    {
      var features = group.Select(one => one.Id).ToHashSet();
      found.AddRange(Labels(transaction, group.Key).Where(label => features.Contains(label.Feature)).Select(label => label.Id));
    }

    return found;
  }

  private static IEnumerable<(ObjectId Id, ObjectId Feature)> Labels(Transaction transaction, ObjectId viewId)
  {
    var view = (SectionView)transaction.GetObject(viewId, OpenMode.ForRead);
    foreach (var ids in new[] { view.GetSectionProjectionLabelIds(), view.GetSectionCrossingLabelIds() })
    {
      foreach (ObjectId id in ids)
      {
        if (!id.IsErased && transaction.GetObject(id, OpenMode.ForRead) is Autodesk.Civil.DatabaseServices.Label label) yield return (id, label.FeatureId);
      }
    }
  }

  private static (int Erased, int Locked) Erase(Transaction transaction, IEnumerable<ObjectId> ids)
  {
    int erased = 0, locked = 0;
    foreach (var id in ids.Distinct())
    {
      if (id.IsErased) continue;
      var entity = (Entity)transaction.GetObject(id, OpenMode.ForRead);
      // Whatever goes wrong before this: a real object, a COGO point above all, is never erased here.
      if (entity is not (SectionProjection or Autodesk.Civil.DatabaseServices.Label)) throw new InvalidOperationException($"{id.ObjectClass.Name} {id.Handle} isn't a mark or label in a section view. Nothing was removed.");
      if (ViewObjects.OnLockedLayer(transaction, entity))
      {
        locked++;
        continue;
      }

      entity.UpgradeOpen();
      entity.Erase();
      erased++;
    }

    return (erased, locked);
  }

  /// <summary>Where an object meets a sample line; empty when it is nowhere near.</summary>
  private static IEnumerable<(double Offset, double Elevation)> Spots(Entity entity, List<P2> path, int center, double reach)
  {
    var spots = entity switch
    {
      CogoPoint point => new[] { point.Location },
      DBPoint point => new[] { point.Position },
      BlockReference block => new[] { block.Position },
      Autodesk.AutoCAD.DatabaseServices.Curve curve => Crossings(curve, path),
      _ => Middle(entity),
    };
    // A crossing is on the line; only single spots may be a little way off it.
    var most = entity is Autodesk.AutoCAD.DatabaseServices.Curve ? 1e-3 : reach;
    foreach (var spot in spots)
    {
      if (SectionMath.Along(path, center, new P2(spot.X, spot.Y)) is { } near && near.Distance <= most) yield return (near.Offset, spot.Z);
    }
  }

  private static Point3d[] Crossings(Autodesk.AutoCAD.DatabaseServices.Curve curve, List<P2> path)
  {
    using var line = new Polyline();
    for (var i = 0; i < path.Count; i++) line.AddVertexAt(i, new Point2d(path[i].X, path[i].Y), 0, 0, 0);
    var points = new Point3dCollection();
    using var plan = new Plane(Point3d.Origin, Vector3d.ZAxis);
    curve.IntersectWith(line, Intersect.OnBothOperands, plan, points, IntPtr.Zero, IntPtr.Zero);
    // These lie on the plane; the curve itself has the elevation.
    return points.Cast<Point3d>().Select(point => curve.GetClosestPointTo(point, Vector3d.ZAxis, false)).ToArray();
  }

  private static Point3d[] Middle(Entity entity) => entity.Bounds is { } box ? new[] { MarkPicker.Middle(box) } : Array.Empty<Point3d>();
}
