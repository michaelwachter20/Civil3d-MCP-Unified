// ProfileMarks.cs - what profile views show of other objects, and taking it out of one view. Seen live on 2027, and not the
// same as in section views: points, blocks, 3D polylines and solids get one ProfileProjection in model space that draws
// them in EVERY profile view of the alignment they were added to, so erasing it empties them all. It names neither its
// views nor its source; a label made for it does (never kept): its place is 0,0,0 in a view that doesn't show the object.
// COGO points, feature lines and survey figures keep their marks inside themselves, and no label can be made for those in
// .NET, so they are found by what they draw. The sources are never opened for write.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using CogoPoint = Autodesk.Civil.DatabaseServices.CogoPoint;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

/// <summary>An object shown in one profile view. <paramref name="Shows"/> is what draws it there: a ProfileProjection, or for
/// an object that keeps its own marks the object itself, never to be erased. <paramref name="Size"/> is how much of the
/// drawing to have around a pick on it.</summary>
internal sealed record ProfileMark(ObjectId Shows, ObjectId Source, ObjectId View, Extents3d Box, IReadOnlyList<Point3d> Spots, double Size)
{
  public bool KeepsItsOwn => Shows == Source;
}

internal static class ProfileMarks
{
  private const string RemoveCommand = "_.AECCREMOVEFROMPROFILEVIEW";
  private static readonly RXClass ProjectionClass = RXObject.GetClass(typeof(ProfileProjection));
  private static readonly RXClass[] OwnClasses = new[] { typeof(CogoPoint), typeof(FeatureLine), typeof(SurveyFigure) }.Select(RXObject.GetClass).ToArray();

  /// <summary>One view, and the part of the drawing its grid takes up.</summary>
  private sealed record Frame(ProfileView View, Alignment Alignment, Box2 Grid, IReadOnlyList<Box2> AllGrids)
  {
    public Box2 Room => Grid.Grown((Grid.MaxY - Grid.MinY) * 0.1);

    /// <summary>Whether a piece drawn there is this view's: in it or just outside, and no other view is nearer.</summary>
    public bool Owns(Extents3d piece) => Flat(MarkPicker.Middle(piece)) is var spot && Room.Contains(spot) && SectionMath.IsNearest(spot, Grid, AllGrids);
  }

  /// <summary>
  /// The marks in these views of the chosen objects (or of the ProfileProjections that show them), or of everything when
  /// <paramref name="chosen"/> is null. Read in a transaction that is never kept: looking leaves labels and hidden blocks.
  /// </summary>
  public static List<ProfileMark> Find(Document document, IReadOnlyCollection<ObjectId>? chosen, IReadOnlyCollection<ObjectId> views)
  {
    var marks = new List<ProfileMark>();
    if (views.Count == 0 || chosen is { Count: 0 }) return marks;
    var database = document.Database;
    using var rolledBack = document.TransactionManager.StartTransaction();
    LabelPieces.UnlockLayers(database, rolledBack);
    var style = AnyStyle(database, rolledBack);
    var grids = ProfileObjects.Views(database, rolledBack).Select(id => GridOf((ProfileView)rolledBack.GetObject(id, OpenMode.ForRead))).ToList();
    var frames = views.Select(id => FrameOf(rolledBack, id, grids)).ToList();
    // A copy of the list: the labels made while looking are added to model space too.
    foreach (var id in ViewObjects.ModelSpace(database, rolledBack).ToList())
    {
      if (id.IsErased) continue;
      var projection = id.ObjectClass.IsDerivedFrom(ProjectionClass);
      if (!projection && (!Own(id) || chosen != null && !chosen.Contains(id))) continue;
      if (HostApplicationServices.Current.UserBreak()) throw new OperationCanceledException();
      var entity = (Entity)rolledBack.GetObject(id, OpenMode.ForRead);
      marks.AddRange(projection ? Projected(database, rolledBack, entity, chosen, frames, style) : Kept(entity, frames));
    }

    return marks;
  }

  /// <summary>Whether a view still shows a mark found earlier.</summary>
  public static bool IsShown(Document document, ProfileMark mark)
  {
    if (mark.KeepsItsOwn) return Find(document, new[] { mark.Source }, new[] { mark.View }).Count > 0;
    if (mark.Shows.IsErased) return false;
    using var rolledBack = document.TransactionManager.StartTransaction();
    LabelPieces.UnlockLayers(document.Database, rolledBack);
    return Shown(document.Database, mark.View, mark.Shows, AnyStyle(document.Database, rolledBack)).At != null;
  }

  /// <summary>Takes marks out of their views, each out of that view only, and returns the ones it couldn't. Civil 3D takes
  /// their labels with them. Zooms while it works and back at the end; call it with no transaction open.</summary>
  public static List<ProfileMark> Remove(Document document, IReadOnlyCollection<ProfileMark> marks)
  {
    var left = new List<ProfileMark>();
    if (marks.Count == 0) return left;
    MarkPicker.KeepView(document.Editor, () =>
    {
      foreach (var mark in marks)
      {
        // Marks drawn on top of each other can come out when all of them are to go.
        var wanted = marks.Where(other => other.View == mark.View).Select(other => other.Shows).ToHashSet();
        if (!IsShown(document, mark)) continue; // gone with a pick for one under it
        if (!Pick(document, RemoveCommand, mark, wanted, () => !IsShown(document, mark))) left.Add(mark);
      }
    });
    return left;
  }

  /// <summary>Runs a command that wants a mark clicked, without the click (MarkPicker).</summary>
  public static bool Pick(Document document, string command, ProfileMark mark, HashSet<ObjectId> wanted, Func<bool> done) =>
    MarkPicker.Run(document, command, mark.Size, mark.Spots, one => IsMark(one) || Own(one.ObjectId) ? IsMark(one) && wanted.Contains(one.ObjectId) : null, done);

  /// <summary>Whether a selected object was picked by its mark in a profile view, not in plan.</summary>
  public static bool IsMark(SelectedObject selected) =>
    selected.ObjectId.ObjectClass.IsDerivedFrom(ProjectionClass)
    || selected.GraphicsSystemMarkerPtr != IntPtr.Zero && ProjectionUtil.IsProfileProjectionObject(selected.ObjectId, selected.GraphicsSystemMarkerPtr);

  /// <summary>The station and offset of a point, or null when it is beside no part of the alignment.</summary>
  public static (double Station, double Offset)? Along(Alignment alignment, Point3d point)
  {
    double station = 0, offset = 0;
    try
    {
      alignment.StationOffset(point.X, point.Y, ref station, ref offset);
      return (station, offset);
    }
    catch (System.Exception exception) when (exception is ArgumentException or CivilException)
    {
      return null;
    }
  }

  private static bool Own(ObjectId id) => OwnClasses.Any(id.ObjectClass.IsDerivedFrom);

  private static ObjectId AnyStyle(Database database, Transaction transaction) =>
    ProfileObjects.LabelStyles(database, transaction) is [var style, ..] ? style.Id
      : throw new InvalidOperationException("This drawing has no projection label style for profile views, and Civil 3D can't tell what a profile view shows without one. Make one on the Toolspace Settings tab, under Profile View > Label Styles > Projection.");

  /// <summary>What a ProfileProjection shows, and where in the view; no place when it isn't in that view.</summary>
  private static (ObjectId Source, Point3d? At) Shown(Database database, ObjectId view, ObjectId projection, ObjectId style)
  {
    using var rolledBack = database.TransactionManager.StartTransaction();
    var label = (ProfileProjectionLabel)rolledBack.GetObject(ProfileProjectionLabel.Create(view, projection, style), OpenMode.ForRead);
    var at = label.AnchorInfo.Location;
    return (label.ProjectionSourceId, at == Point3d.Origin ? null : at);
  }

  private static IEnumerable<ProfileMark> Projected(Database database, Transaction rolledBack, Entity projection, IReadOnlyCollection<ObjectId>? chosen, List<Frame> frames, ObjectId style)
  {
    // Labels are made one at a time and only for views it is drawn near: a drawing can have many of both.
    var near = projection.Bounds is { } all ? frames.Where(frame => frame.Room.Touches(BoxOf(all))).ToList() : frames;
    List<(Extents3d Box, List<Point3d> Spots)>? drawn = null;
    foreach (var frame in near)
    {
      var (source, at) = Shown(database, frame.View.ObjectId, projection.ObjectId, style);
      if (chosen != null && !chosen.Contains(projection.ObjectId) && !chosen.Contains(source)) yield break;
      if (at is not { } place) continue;
      // It draws one block with a piece or more per view inside.
      drawn ??= Drawn(MarkPicker.Pieces(projection).SelectMany(piece => piece is BlockReference ? MarkPicker.Pieces(piece) : new List<Entity> { piece }));
      yield return Mark(projection.ObjectId, source, frame, drawn.Where(piece => frame.Owns(piece.Box)).ToList())
        ?? Expected(rolledBack, projection.ObjectId, source, frame, place);
    }
  }

  private static IEnumerable<ProfileMark> Kept(Entity entity, List<Frame> frames)
  {
    // A feature line's plan line is a 3D polyline; its marks are flat.
    var drawn = Drawn(MarkPicker.Pieces(entity).Where(piece => piece is not Polyline3d));
    foreach (var frame in frames)
    {
      var inside = drawn.Where(piece => frame.Owns(piece.Box)).ToList();
      if (entity is CogoPoint point)
      {
        // Its plan mark and label could be drawn there too; its mark in the view is at its station.
        var x = Along(frame.Alignment, point.Location) is { } near ? At(frame.View, near.Station, frame.View.ElevationMin).X : double.NaN;
        inside = inside.Where(piece => Math.Abs(MarkPicker.Middle(piece.Box).X - x) <= Math.Max(piece.Box.MaxPoint.X - piece.Box.MinPoint.X, 1e-3)).ToList();
      }

      if (Mark(entity.ObjectId, entity.ObjectId, frame, inside) is { } mark) yield return mark;
    }
  }

  private static List<(Extents3d Box, List<Point3d> Spots)> Drawn(IEnumerable<Entity> pieces)
  {
    var drawn = new List<(Extents3d, List<Point3d>)>();
    foreach (var piece in pieces)
    {
      using (piece)
      {
        if (piece.Bounds is not { } box) continue;
        var spots = new List<Point3d>();
        MarkPicker.AddSpots(piece, spots);
        drawn.Add((box, spots));
      }
    }

    return drawn;
  }

  private static ProfileMark? Mark(ObjectId shows, ObjectId source, Frame frame, List<(Extents3d Box, List<Point3d> Spots)> pieces)
  {
    if (pieces.Count == 0) return null;
    var box = pieces[0].Box;
    foreach (var piece in pieces) box.AddExtents(piece.Box);
    return new ProfileMark(shows, source, frame.View.ObjectId, box, pieces.SelectMany(piece => piece.Spots).ToList(), SizeOf(box, frame));
  }

  /// <summary>A mark that can't be taken apart (a solid's gives the solid itself): where it should be, from the source's own
  /// size, with spots all over that place.</summary>
  private static ProfileMark Expected(Transaction rolledBack, ObjectId projection, ObjectId source, Frame frame, Point3d place)
  {
    var box = new Extents3d(place, place);
    if (!source.IsNull && !source.IsErased && ((Entity)rolledBack.GetObject(source, OpenMode.ForRead)).Bounds is { } real)
    {
      foreach (var x in new[] { real.MinPoint.X, real.MaxPoint.X })
      {
        foreach (var y in new[] { real.MinPoint.Y, real.MaxPoint.Y })
        {
          if (Along(frame.Alignment, new Point3d(x, y, 0)) is not { } near) continue;
          foreach (var z in new[] { real.MinPoint.Z, real.MaxPoint.Z }) box.AddPoint(At(frame.View, near.Station, z));
        }
      }
    }

    var spots = SectionMath.Sweep(BoxOf(box)).Select(spot => new Point3d(spot.X, spot.Y, 0)).ToList();
    return new ProfileMark(projection, source, frame.View.ObjectId, box, spots, SizeOf(box, frame));
  }

  /// <summary>Close in on a pick, but no closer than a mark that is only a dot needs.</summary>
  private static double SizeOf(Extents3d box, Frame frame)
  {
    var tall = frame.Grid.MaxY - frame.Grid.MinY;
    return Math.Clamp(Math.Max(box.MaxPoint.X - box.MinPoint.X, box.MaxPoint.Y - box.MinPoint.Y) * 1.6, tall * 0.05, tall * 0.5);
  }

  private static Frame FrameOf(Transaction transaction, ObjectId id, IReadOnlyList<Box2> grids)
  {
    var view = (ProfileView)transaction.GetObject(id, OpenMode.ForRead);
    return new Frame(view, (Alignment)transaction.GetObject(view.AlignmentId, OpenMode.ForRead), GridOf(view), grids);
  }

  /// <summary>All four corners: a split view's ends are drawn at different heights.</summary>
  private static Box2 GridOf(ProfileView view) =>
    Box2.Of(new[] { view.StationStart, view.StationEnd }.SelectMany(station => new[] { view.ElevationMin, view.ElevationMax }.Select(elevation => Flat(At(view, station, elevation)))));

  private static Point3d At(ProfileView view, double station, double elevation)
  {
    double x = 0, y = 0;
    view.FindXYAtStationAndElevation(station, elevation, ref x, ref y);
    return new Point3d(x, y, 0);
  }

  internal static Box2 BoxOf(Extents3d box) => new(box.MinPoint.X, box.MinPoint.Y, box.MaxPoint.X, box.MaxPoint.Y);

  private static P2 Flat(Point3d point) => new(point.X, point.Y);
}
