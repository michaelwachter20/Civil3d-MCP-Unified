// MarkPicker.cs - runs one of Civil 3D's commands that wants an object clicked by its mark in a section or profile view
// (Remove from ... View, Add Projection Label), with a spot computed on the mark instead of a click. Such a pick needs the
// spot on screen and must not hit another object's mark, so it zooms in close and looks at what is there first. Also reads
// what an object draws, to find those spots. Opens nothing for write. Used by SectionMarks and ProfileMarks.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using App = Autodesk.AutoCAD.ApplicationServices.Application;
using DBObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

internal static class MarkPicker
{
  private const int MostTries = 6;
  /// <summary>Where on each line of a mark to try a pick. Not the middle: a mark sits on the view's own line there.</summary>
  private static readonly double[] Parts = { 0.25, 0.75, 0.12, 0.88, 0.35, 0.65 };

  /// <summary>
  /// Runs <paramref name="command"/> with a pick at one of the spots until <paramref name="done"/> says it worked.
  /// <paramref name="judge"/> says of each object under the pick whether it is a mark that is meant (true), a mark that
  /// isn't (false: that spot is never used) or no mark at all (null: these commands pass over it, but spots without any go
  /// first). <paramref name="size"/> is how much of the drawing to have around the spot. Leaves the view zoomed in.
  /// </summary>
  public static bool Run(Document document, string command, double size, IReadOnlyList<Point3d> spots, Func<SelectedObject, bool?> judge, Func<bool> done)
  {
    var editor = document.Editor;
    var toUser = editor.CurrentUserCoordinateSystem.Inverse();
    var tries = 0;
    foreach (var alone in new[] { true, false })
    {
      foreach (var spot in spots)
      {
        var half = Zoom(editor, spot, size);
        var at = spot.TransformBy(toUser);
        var there = editor.SelectCrossingWindow(new Point3d(at.X - half, at.Y - half, at.Z), new Point3d(at.X + half, at.Y + half, at.Z));
        if (there.Status != PromptStatus.OK) continue;
        var hits = there.Value.Cast<SelectedObject>().Select(judge).ToList();
        if (hits.Contains(false) || !hits.Contains(true) || hits.Contains(null) == alone) continue;
        editor.Command(command, at);
        if (done()) return true;
        if (++tries == MostTries) return false;
      }
    }

    return false;
  }

  /// <summary>The number Civil 3D's graphics give an object's mark at these spots: the same object has another one in every
  /// view (seen live). Zero when no pick there hits it. Leaves the view zoomed in.</summary>
  public static IntPtr MarkerAt(Editor editor, ObjectId id, double size, IReadOnlyList<Point3d> spots)
  {
    var toUser = editor.CurrentUserCoordinateSystem.Inverse();
    foreach (var spot in spots)
    {
      var half = Zoom(editor, spot, size);
      var at = spot.TransformBy(toUser);
      var there = editor.SelectCrossingWindow(new Point3d(at.X - half, at.Y - half, at.Z), new Point3d(at.X + half, at.Y + half, at.Z));
      if (there.Status != PromptStatus.OK) continue;
      if (there.Value.Cast<SelectedObject>().FirstOrDefault(one => one.ObjectId == id) is { } hit && hit.GraphicsSystemMarkerPtr != IntPtr.Zero) return hit.GraphicsSystemMarkerPtr;
    }

    return IntPtr.Zero;
  }

  /// <summary>Does work that zooms, and shows the user's view again afterwards.</summary>
  public static void KeepView(Editor editor, Action work)
  {
    using var before = editor.GetCurrentView();
    try
    {
      work();
    }
    finally
    {
      editor.SetCurrentView(before);
    }
  }

  /// <summary>What an object draws, from copies in memory. Call it in a transaction that is never kept: taking a Civil 3D
  /// object apart leaves hidden blocks in the drawing.</summary>
  public static List<Entity> Pieces(Entity entity)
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

  /// <summary>Points on the lines of a piece, to pick at.</summary>
  public static void AddSpots(Entity piece, List<Point3d> spots, int depth = 0)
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
        foreach (var part in Parts) spots.Add(curve.GetPointAtParameter(curve.StartParam + (curve.EndParam - curve.StartParam) * part));
        break;
      case DBPoint point:
        spots.Add(point.Position);
        break;
      default:
        if (piece.Bounds is { } box) spots.Add(Middle(box));
        break;
    }
  }

  public static Point3d Middle(Extents3d box) => box.MinPoint + (box.MaxPoint - box.MinPoint) / 2;

  /// <summary>Puts a spot in the middle of the screen; returns a little more than half of what a pick covers there.</summary>
  private static double Zoom(Editor editor, Point3d spot, double size)
  {
    using var view = editor.GetCurrentView();
    var shape = view.Width / view.Height;
    view.CenterPoint = LabelCheckWindow.ToView(view, spot);
    view.Height = Math.Max(size, 1e-3) / Math.Min(1, shape);
    view.Width = view.Height * shape;
    editor.SetCurrentView(view);
    editor.UpdateScreen();
    var screen = (Point2d)App.GetSystemVariable("SCREENSIZE");
    return (Convert.ToInt32(App.GetSystemVariable("PICKBOX")) + 2) * view.Height / Math.Max(screen.Y, 1);
  }
}
