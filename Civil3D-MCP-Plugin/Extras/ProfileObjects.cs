// ProfileObjects.cs - adding objects to profile views, taking them out, and their labels (C3DPROFILEADD, C3DPROFILEREMOVE,
// C3DPROFILELABELS). The section view tools' sister (SectionObjects): the same steps, but Civil 3D keeps things differently
// here, see ProfileMarks. The source objects are only read: COGO points in particular never change.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;
using CogoPoint = Autodesk.Civil.DatabaseServices.CogoPoint;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

/// <summary>What Civil 3D doesn't show, counted per view. <paramref name="Outside"/>: left out, above or below the view.
/// <paramref name="Through"/>: left out, a line of which nothing or only dots would be drawn. <paramref name="Cut"/>: added, but a part of
/// the line that leads past an end of the alignment isn't drawn.</summary>
internal sealed record NotShown(int Outside, int Through, int Cut);

internal static class ProfileObjects
{
  private const string Command = "_.PROJECTOBJECTSTOPROF";
  private const string WindowTitle = "Project Objects To Profile View";
  private const string LabelCommand = "_.AECCADDPROJECTIONLABEL";
  private static readonly RXClass LabelClass = RXObject.GetClass(typeof(ProfileProjectionLabel));
  private static readonly RXClass ProjectionClass = RXObject.GetClass(typeof(ProfileProjection));
  private static readonly RXClass PointClass = RXObject.GetClass(typeof(CogoPoint));

  /// <summary>Every profile view in the drawing, or those of <paramref name="chosen"/> that are profile views.</summary>
  public static List<ObjectId> Views(Database database, Transaction transaction, IEnumerable<ObjectId>? chosen = null) =>
    (chosen ?? ViewObjects.ModelSpace(database, transaction)).Where(id => !id.IsErased && transaction.GetObject(id, OpenMode.ForRead) is ProfileView).ToList();

  /// <summary>
  /// Which of the objects go in which views: any part of it within <paramref name="reach"/> of the view's alignment, inside
  /// the view's stations. Leaves out what a view already shows (<paramref name="there"/>), and counts in
  /// <paramref name="missing"/> what is above or below a view whose elevations are fixed: Civil 3D asks about those in a
  /// window of its own, and leaves a label at 0,0 behind for a point past either end. A view with automatic elevations
  /// grows to fit what is added. A line is drawn only from a corner inside the view, to corners beside the alignment: one
  /// that runs right through without a corner is refused, and isn't drawn even when the view was wider while it was added
  /// (all seen live).
  /// </summary>
  public static List<ViewPlan> Plan(Transaction transaction, IEnumerable<ObjectId> views, IReadOnlyCollection<ObjectId> objects, IEnumerable<ProfileMark> there, double reach, out NotShown missing)
  {
    int outside = 0, through = 0, cut = 0;
    var plans = new List<ViewPlan>();
    var shown = there.Select(mark => (mark.View, mark.Source)).ToHashSet();
    var paths = objects.Select(id => (Entity)transaction.GetObject(id, OpenMode.ForRead)).Select(entity => (Id: entity.ObjectId, Path: Path(entity), Corners: Corners(entity))).ToList();
    // The views of an alignment share the stations: working one out goes through all its curves.
    var stations = new Dictionary<(ObjectId Alignment, ObjectId Source), (List<(double Station, double Elevation)> Near, List<double?> Corners)>();
    foreach (var id in views)
    {
      var view = (ProfileView)transaction.GetObject(id, OpenMode.ForRead);
      var alignment = (Alignment)transaction.GetObject(view.AlignmentId, OpenMode.ForRead);
      var grows = view.ElevationRangeMode == ElevationRangeType.Automatic;
      var fits = new List<ObjectId>();
      foreach (var (source, path, corners) in paths)
      {
        if (HostApplicationServices.Current.UserBreak()) throw new OperationCanceledException();
        if (shown.Contains((id, source))) continue;
        if (!stations.TryGetValue((alignment.ObjectId, source), out var along))
        {
          var near = path.Select(point => (At: ProfileMarks.Along(alignment, point), point.Z)).Where(one => one.At is { } at && Math.Abs(at.Offset) <= reach)
            .Select(one => (one.At!.Value.Station, one.Z)).ToList();
          along = (near, corners.Select(point => ProfileMarks.Along(alignment, point)?.Station).ToList());
          stations[(alignment.ObjectId, source)] = along;
        }

        var beside = along.Near.Where(one => one.Station >= view.StationStart - 1e-6 && one.Station <= view.StationEnd + 1e-6).ToList();
        if (beside.Count == 0) continue;
        var inside = along.Corners.Select(station => station >= view.StationStart && station <= view.StationEnd).ToList();
        var pieces = Enumerable.Range(0, Math.Max(inside.Count - 1, 0)).Where(i => inside[i] || inside[i + 1]).ToList();
        if (inside.Count > 0 && !pieces.Any(Whole))
        {
          through++;
          continue;
        }

        if (grows || beside.Any(one => one.Elevation >= view.ElevationMin - 1e-6 && one.Elevation <= view.ElevationMax + 1e-6)) fits.Add(source);
        else outside++;
        if (fits.Contains(source) && !pieces.All(Whole)) cut++;

        bool Whole(int i) => along.Corners[i] != null && along.Corners[i + 1] != null;
      }

      if (fits.Count > 0) plans.Add(new ViewPlan(id, view.Name, fits.ToArray()));
    }

    missing = new NotShown(outside, through, cut);
    return plans;
  }

  /// <summary>Runs Civil 3D's command for one view and says how many objects the view gained.</summary>
  public static int Add(Document document, ViewPlan plan)
  {
    var before = Added(document);
    ViewObjects.Add(document, Command, WindowTitle, plan);
    RemoveUnseen(document, Added(document).Except(before).ToList());
    // The plan has only objects the view didn't show yet.
    return ProfileMarks.Find(document, plan.Objects, new[] { plan.View }).Select(mark => mark.Source).Distinct().Count();
  }

  /// <summary>The ProfileProjections and labels in the drawing.</summary>
  private static HashSet<ObjectId> Added(Document document)
  {
    using var transaction = document.TransactionManager.StartOpenCloseTransaction();
    return ViewObjects.ModelSpace(document.Database, transaction)
      .Where(id => !id.IsErased && (id.ObjectClass.IsDerivedFrom(ProjectionClass) || id.ObjectClass.IsDerivedFrom(LabelClass))).ToHashSet();
  }

  /// <summary>Erases what the command just made that no view shows. For an object drawn outside the view (a block whose
  /// insertion point is inside) it leaves a ProfileProjection and a label at 0,0 behind (seen live).</summary>
  private static void RemoveUnseen(Document document, IReadOnlyCollection<ObjectId> made)
  {
    if (made.Count == 0) return;
    using var transaction = document.TransactionManager.StartTransaction();
    var projections = made.Where(id => id.ObjectClass.IsDerivedFrom(ProjectionClass)).ToList();
    var seen = ProfileMarks.Find(document, projections, Views(document.Database, transaction)).Select(mark => mark.Shows).ToHashSet();
    var unseen = projections.Where(id => !seen.Contains(id)).ToHashSet();
    foreach (var id in made.Where(id => id.ObjectClass.IsDerivedFrom(LabelClass)))
    {
      var label = (ProfileProjectionLabel)transaction.GetObject(id, OpenMode.ForRead);
      if (unseen.Contains(label.FeatureId) || label.AnchorInfo.Location == Point3d.Origin) Erase(transaction, id);
    }

    foreach (var id in unseen) Erase(transaction, id);
    transaction.Commit();
  }

  /// <summary>Takes marks out of their views. A ProfileProjection that is to go from every view it is in is erased; the rest
  /// go one by one. The sources stay.</summary>
  public static (int Removed, int Locked, int Left) Remove(Document document, IReadOnlyCollection<ProfileMark> marks)
  {
    var going = marks.Where(mark => !mark.KeepsItsOwn).GroupBy(mark => mark.Shows).ToDictionary(group => group.Key, group => group.Select(mark => mark.View).ToHashSet());
    int locked = 0;
    var gone = new HashSet<ObjectId>();
    List<ObjectId> views;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      views = Views(document.Database, transaction);
      transaction.Commit();
    }

    var everywhere = ProfileMarks.Find(document, going.Keys, views).GroupBy(mark => mark.Shows).ToDictionary(group => group.Key, group => group.Select(mark => mark.View).ToHashSet());
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      foreach (var (id, from) in going)
      {
        if (!everywhere.TryGetValue(id, out var all) || !all.IsSubsetOf(from)) continue;
        gone.Add(id);
        if (!Erase(transaction, id)) locked += from.Count;
      }

      transaction.Commit();
    }

    var rest = marks.Where(mark => !gone.Contains(mark.Shows)).ToList();
    var left = ProfileMarks.Remove(document, rest).Count;
    return (marks.Count - locked - left, locked, left);
  }

  /// <summary>Adds a label to every shown object that has none, in the given style. Call it with no transaction open: for
  /// COGO points only Civil 3D's own command can. It has none for feature lines and survey figures (Autodesk's support
  /// article says so, and a pick on one adds nothing): those are counted in <c>Lines</c>.</summary>
  public static (int Added, int Had, int Failed, int Lines) AddLabels(Document document, IReadOnlyCollection<ProfileMark> marks, ObjectId style)
  {
    int added = 0, had = 0, failed = 0, lines = 0;
    var byCommand = new List<ProfileMark>();
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      var labeled = Labels(document.Database, transaction).Select(label => (label.View, label.Shows)).ToHashSet();
      foreach (var mark in marks)
      {
        if (labeled.Contains((mark.View, mark.Shows))) had++;
        else if (mark.KeepsItsOwn && !mark.Source.ObjectClass.IsDerivedFrom(PointClass)) lines++;
        else if (mark.KeepsItsOwn) byCommand.Add(mark);
        else
        {
          ProfileProjectionLabel.Create(mark.View, mark.Shows, style);
          added++;
        }
      }

      transaction.Commit();
    }

    if (byCommand.Count == 0) return (added, had, failed, lines);
    MarkPicker.KeepView(document.Editor, () =>
    {
      foreach (var mark in byCommand)
      {
        if (HostApplicationServices.Current.UserBreak()) break;
        ProfileMarks.Pick(document, LabelCommand, mark, new HashSet<ObjectId> { mark.Shows }, () => LabelOf(document, mark) != null);
      }
    });
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      foreach (var mark in byCommand)
      {
        if (Labels(document.Database, transaction).FirstOrDefault(label => label.View == mark.View && label.Shows == mark.Shows) is not { Id.IsNull: false } made)
        {
          failed++;
          continue;
        }

        // The command uses the drawing's own default style.
        Restyle(transaction, made.Id, style);
        added++;
      }

      transaction.Commit();
    }

    return (added, had, failed, lines);
  }

  /// <summary>Changes the style of the marks' labels.</summary>
  public static (int Changed, int Locked) RestyleLabels(Database database, Transaction transaction, IReadOnlyCollection<ProfileMark> marks, ObjectId style)
  {
    var results = LabelsOf(database, transaction, marks).Select(id => Restyle(transaction, id, style)).ToList();
    return (results.Count(one => one == true), results.Count(one => one == null));
  }

  /// <summary>Takes the marks' labels away. The objects stay in the views.</summary>
  public static (int Removed, int Locked) RemoveLabels(Database database, Transaction transaction, IReadOnlyCollection<ProfileMark> marks)
  {
    var results = LabelsOf(database, transaction, marks).Select(id => Erase(transaction, id)).ToList();
    return (results.Count(one => one), results.Count(one => !one));
  }

  /// <summary>The drawing's styles for these labels, by name.</summary>
  public static List<(string Name, ObjectId Id)> LabelStyles(Database database, Transaction transaction) =>
    Autodesk.Civil.ApplicationServices.CivilDocument.GetCivilDocument(database).Styles.LabelStyles.ProjectionLabelStyles.ProfileViewProjectionLabelStyles
      .Cast<ObjectId>().Select(id => (((Autodesk.Civil.DatabaseServices.Styles.LabelStyle)transaction.GetObject(id, OpenMode.ForRead)).Name, id))
      .OrderBy(style => style.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

  /// <summary>What the labels among these objects belong to, each in its own view.</summary>
  public static HashSet<(ObjectId View, ObjectId Shows)> LabeledBy(Document document, HashSet<ObjectId> objects)
  {
    if (!objects.Any(id => id.ObjectClass.IsDerivedFrom(LabelClass))) return new();
    using var transaction = document.TransactionManager.StartOpenCloseTransaction();
    return Labels(document.Database, transaction).Where(label => objects.Contains(label.Id)).Select(label => (label.View, label.Shows)).ToHashSet();
  }

  private static ObjectId? LabelOf(Document document, ProfileMark mark)
  {
    using var transaction = document.TransactionManager.StartOpenCloseTransaction();
    return LabelsOf(document.Database, transaction, new[] { mark }) is [var id, ..] ? id : null;
  }

  private static List<ObjectId> LabelsOf(Database database, Transaction transaction, IReadOnlyCollection<ProfileMark> marks)
  {
    var meant = marks.Select(mark => (mark.View, mark.Shows)).ToHashSet();
    return Labels(database, transaction).Where(label => meant.Contains((label.View, label.Shows))).Select(label => label.Id).ToList();
  }

  /// <summary>Every such label in the drawing: a profile view doesn't list its own (seen live).</summary>
  private static List<(ObjectId Id, ObjectId View, ObjectId Shows)> Labels(Database database, Transaction transaction) =>
    ViewObjects.ModelSpace(database, transaction).Where(id => !id.IsErased && id.ObjectClass.IsDerivedFrom(LabelClass))
      .Select(id => (ProfileProjectionLabel)transaction.GetObject(id, OpenMode.ForRead)).Select(label => (label.ObjectId, label.ViewId, label.FeatureId)).ToList();

  /// <summary>False when it is on a locked layer.</summary>
  private static bool Erase(Transaction transaction, ObjectId id)
  {
    if (id.IsErased) return true;
    var entity = (Entity)transaction.GetObject(id, OpenMode.ForRead);
    // Whatever goes wrong before this: a real object, a COGO point above all, is never erased here.
    if (entity is not (ProfileProjection or ProfileProjectionLabel)) throw new InvalidOperationException($"{id.ObjectClass.Name} {id.Handle} isn't a mark or label in a profile view. Nothing was removed.");
    if (ViewObjects.OnLockedLayer(transaction, entity)) return false;
    entity.UpgradeOpen();
    entity.Erase();
    return true;
  }

  /// <summary>True when changed, false when it had the style already, null on a locked layer.</summary>
  private static bool? Restyle(Transaction transaction, ObjectId id, ObjectId style)
  {
    var label = (ProfileProjectionLabel)transaction.GetObject(id, OpenMode.ForRead);
    if (label.StyleId == style) return false;
    if (ViewObjects.OnLockedLayer(transaction, label)) return null;
    label.UpgradeOpen();
    label.StyleId = style;
    return true;
  }

  /// <summary>A line's corners and elevation points in order; none for anything that isn't a line.</summary>
  private static List<Point3d> Corners(Entity entity) => entity switch
  {
    Polyline3d line => Enumerable.Range(0, (int)Math.Round(line.EndParam) + 1).Select(i => line.GetPointAtParameter(i)).ToList(),
    FeatureLine line => line.GetPoints(Autodesk.Civil.FeatureLinePointType.AllPoints).Cast<Point3d>().ToList(),
    _ => new List<Point3d>(),
  };

  /// <summary>Points along an object, to see where it is beside an alignment.</summary>
  private static List<Point3d> Path(Entity entity)
  {
    const int Steps = 400;
    return entity switch
    {
      CogoPoint point => new List<Point3d> { point.Location },
      DBPoint point => new List<Point3d> { point.Position },
      BlockReference block => new List<Point3d> { block.Position },
      Autodesk.AutoCAD.DatabaseServices.Curve curve => Enumerable.Range(0, Steps + 1).Select(i => curve.GetPointAtParameter(curve.StartParam + (curve.EndParam - curve.StartParam) * i / Steps)).ToList(),
      _ => entity.Bounds is { } box ? new List<Point3d> { MarkPicker.Middle(box) } : new List<Point3d>(),
    };
  }
}
