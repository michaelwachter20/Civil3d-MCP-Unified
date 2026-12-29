// SectionMarks.cs - COGO points, feature lines and survey figures shown in section views. Civil 3D keeps these inside the
// object itself: there is no SectionProjection to list or erase, as there is for points, blocks and 3D polylines (seen live
// on 2027). So their marks are found by what the object draws inside a section view, and taken away with Civil 3D's own
// Remove from Section View, picking a spot computed on the mark where nothing else is. The object is never opened for write.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;
using CogoPoint = Autodesk.Civil.DatabaseServices.CogoPoint;
using DBObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

/// <summary>An object's mark in one section view: how big it is drawn and points on its lines.</summary>
internal sealed record SectionMark(ObjectId Source, ObjectId View, Extents3d Box, IReadOnlyList<Point3d> Spots);

internal static class SectionMarks
{
  private const string RemoveCommand = "_.AECCREMOVEFROMSECTIONVIEW";
  /// <summary>Where on each line of a mark to try a pick. Not the middle: a mark sits on the section's own line there.</summary>
  private static readonly double[] Along = { 0.25, 0.75, 0.12, 0.88, 0.35, 0.65 };

  /// <summary>Whether Civil 3D keeps this object's marks inside the object itself.</summary>
  public static bool KeepsItsOwn(DBObject entity) => entity is CogoPoint or FeatureLine or SurveyFigure;

  /// <summary>Whether a view shows such an object: Civil 3D refuses a label for one it doesn't show. The label is never
  /// kept. Null when the drawing has no label style to try with.</summary>
  public static bool? IsShown(Database database, ObjectId view, ObjectId source)
  {
    using var rolledBack = database.TransactionManager.StartTransaction();
    if (SectionObjects.LabelStyles(database, rolledBack) is not [var style, ..]) return null;
    try
    {
      SectionProjectionLabel.Create(view, source, style.Id);
      return true;
    }
    catch (ArgumentException)
    {
      return false;
    }
  }

  /// <summary>The marks of these objects in these views. What they draw is read from exploded copies in memory, in a
  /// transaction that is never kept, because that leaves hidden blocks in the drawing.</summary>
  public static List<SectionMark> Find(Document document, IReadOnlyCollection<ObjectId> sources, IReadOnlyCollection<ObjectId> views)
  {
    var marks = new List<SectionMark>();
    if (sources.Count == 0 || views.Count == 0) return marks;
    using var rolledBack = document.TransactionManager.StartTransaction();
    LabelPieces.UnlockLayers(document.Database, rolledBack);
    var frames = views.Select(id => (View: id, Frame: Frame((SectionView)rolledBack.GetObject(id, OpenMode.ForRead)))).ToList();
    foreach (var source in sources)
    {
      if (HostApplicationServices.Current.UserBreak()) throw new OperationCanceledException();
      foreach (var piece in Pieces((Entity)rolledBack.GetObject(source, OpenMode.ForRead)))
      {
        using (piece)
        {
          if (piece.Bounds is not { } box) continue;
          var middle = Middle(box);
          foreach (var (view, frame) in frames)
          {
            if (!frame.Contains(new P2(middle.X, middle.Y)) || IsShown(document.Database, view, source) == false) continue;
            var spots = new List<Point3d>();
            AddSpots(piece, spots, 0);
            marks.Add(new SectionMark(source, view, box, spots));
          }
        }
      }
    }

    return marks;
  }

  /// <summary>Takes marks out of their views and returns the ones it couldn't. Zooms to each mark while it works, because a
  /// pick needs it on screen, and back at the end. Call it in a command, with no transaction open.</summary>
  public static List<SectionMark> Remove(Document document, IReadOnlyCollection<SectionMark> marks)
  {
    var left = new List<SectionMark>();
    if (marks.Count == 0) return left;
    var editor = document.Editor;
    using var before = editor.GetCurrentView();
    try
    {
      foreach (var mark in marks)
      {
        // Marks drawn on top of each other can come out when all of them are to go.
        if (!Remove(document, mark, marks.Where(other => other.View == mark.View).Select(other => other.Source).ToHashSet())) left.Add(mark);
      }
    }
    finally
    {
      editor.SetCurrentView(before);
    }

    return left;
  }

  private static bool Remove(Document document, SectionMark mark, HashSet<ObjectId> wanted)
  {
    if (IsShown(document.Database, mark.View, mark.Source) == false) return true; // gone with a pick for one under it
    var editor = document.Editor;
    var size = Math.Max(mark.Box.MaxPoint.X - mark.Box.MinPoint.X, mark.Box.MaxPoint.Y - mark.Box.MinPoint.Y);
    using var view = editor.GetCurrentView();
    var shape = view.Width / view.Height;
    view.CenterPoint = LabelCheckWindow.ToView(view, Middle(mark.Box));
    view.Height = Math.Max(size, 1e-3) * 1.6 / Math.Min(1, shape);
    view.Width = view.Height * shape;
    editor.SetCurrentView(view);
    editor.UpdateScreen();

    // A little more than what a pick covers.
    var screen = (Point2d)App.GetSystemVariable("SCREENSIZE");
    var half = (Convert.ToInt32(App.GetSystemVariable("PICKBOX")) + 2) * view.Height / Math.Max(screen.Y, 1);
    var toUser = editor.CurrentUserCoordinateSystem.Inverse();
    var tries = 0;
    foreach (var spot in mark.Spots)
    {
      var at = spot.TransformBy(toUser);
      if (!HitsOnly(editor, at, half, wanted)) continue;
      editor.Command(RemoveCommand, at);
      if (IsShown(document.Database, mark.View, mark.Source) != true) return true;
      if (++tries == 6) break;
    }

    return false;
  }

  /// <summary>Whether a pick there hits marks that are to go and nothing else, so it can't take another object's away.</summary>
  private static bool HitsOnly(Editor editor, Point3d at, double half, HashSet<ObjectId> wanted)
  {
    var there = editor.SelectCrossingWindow(new Point3d(at.X - half, at.Y - half, at.Z), new Point3d(at.X + half, at.Y + half, at.Z));
    return there.Status == PromptStatus.OK && there.Value.Count > 0 && there.Value.Cast<SelectedObject>().All(one => wanted.Contains(one.ObjectId) && IsMark(one));
  }

  /// <summary>Whether a selected object was picked by its mark in a section view, not in plan.</summary>
  public static bool IsMark(SelectedObject selected) =>
    selected.GraphicsSystemMarkerPtr != IntPtr.Zero && ProjectionUtil.IsSectionProjectionObject(selected.ObjectId, selected.GraphicsSystemMarkerPtr);

  /// <summary>The part of the drawing a section view takes up, with some room above and below its grid.</summary>
  private static Box2 Frame(SectionView view)
  {
    double left = 0, bottom = 0, right = 0, top = 0;
    view.FindXYAtOffsetAndElevation(view.OffsetLeft, view.ElevationMin, ref left, ref bottom);
    view.FindXYAtOffsetAndElevation(view.OffsetRight, view.ElevationMax, ref right, ref top);
    var room = Math.Abs(top - bottom) * 0.1;
    return Box2.Of(new[] { new P2(left - 1e-6, bottom - room), new P2(right + 1e-6, top + room) });
  }

  private static List<Entity> Pieces(Entity entity)
  {
    var pieces = new DBObjectCollection();
    try
    {
      entity.Explode(pieces);
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      // Nothing drawn, or something that can't be taken apart: then it has no pieces to look at.
    }

    var entities = new List<Entity>();
    foreach (DBObject piece in pieces)
    {
      if (piece is Entity drawn) entities.Add(drawn);
      else piece.Dispose();
    }

    return entities;
  }

  private static void AddSpots(Entity piece, List<Point3d> spots, int depth)
  {
    switch (piece)
    {
      case BlockReference when depth < 3:
        foreach (var inner in Pieces(piece))
        {
          using (inner) AddSpots(inner, spots, depth + 1);
        }

        break;
      case Autodesk.AutoCAD.DatabaseServices.Curve curve:
        foreach (var part in Along) spots.Add(curve.GetPointAtParameter(curve.StartParam + (curve.EndParam - curve.StartParam) * part));
        break;
      case DBPoint point:
        spots.Add(point.Position);
        break;
      default:
        if (piece.Bounds is { } box) spots.Add(Middle(box));
        break;
    }
  }

  private static Point3d Middle(Extents3d box) => box.MinPoint + (box.MaxPoint - box.MinPoint) / 2;
}