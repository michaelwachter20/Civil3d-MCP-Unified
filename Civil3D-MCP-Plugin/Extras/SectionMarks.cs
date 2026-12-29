// SectionMarks.cs - COGO points, feature lines and survey figures shown in section views. Civil 3D keeps these inside the
// object itself: there is no SectionProjection to list or erase, as there is for points, blocks and 3D polylines (seen live
// on 2027). So their marks are found by what the object draws inside a section view, and taken away with Civil 3D's own
// Remove from Section View, at a spot computed on the mark (MarkPicker). The object is never opened for write.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using CogoPoint = Autodesk.Civil.DatabaseServices.CogoPoint;
using DBObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

/// <summary>An object's mark in one section view: how big it is drawn and points on its lines.</summary>
internal sealed record SectionMark(ObjectId Source, ObjectId View, Extents3d Box, IReadOnlyList<Point3d> Spots)
{
  /// <summary>How much of the drawing to have around a pick on it.</summary>
  public double Size => Math.Max(Box.MaxPoint.X - Box.MinPoint.X, Box.MaxPoint.Y - Box.MinPoint.Y) * 1.6;
}

internal static class SectionMarks
{
  private const string RemoveCommand = "_.AECCREMOVEFROMSECTIONVIEW";
  private static readonly RXClass ProjectionClass = RXObject.GetClass(typeof(SectionProjection));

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
    var frames = views.Select(id => (View: id, Grid: GridOf((SectionView)rolledBack.GetObject(id, OpenMode.ForRead)))).ToList();
    var grids = SectionObjects.Views(document.Database, rolledBack).Select(id => GridOf((SectionView)rolledBack.GetObject(id, OpenMode.ForRead))).ToList();
    foreach (var source in sources)
    {
      if (HostApplicationServices.Current.UserBreak()) throw new OperationCanceledException();
      foreach (var piece in MarkPicker.Pieces((Entity)rolledBack.GetObject(source, OpenMode.ForRead)))
      {
        using (piece)
        {
          if (piece.Bounds is not { } box) continue;
          var middle = MarkPicker.Middle(box);
          var spot = new P2(middle.X, middle.Y);
          foreach (var (view, grid) in frames)
          {
            if (!Near(grid).Contains(spot) || !SectionMath.IsNearest(spot, grid, grids) || IsShown(document.Database, view, source) == false) continue;
            var spots = new List<Point3d>();
            MarkPicker.AddSpots(piece, spots);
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
    MarkPicker.KeepView(document.Editor, () =>
    {
      foreach (var mark in marks)
      {
        // Marks drawn on top of each other can come out when all of them are to go.
        var wanted = marks.Where(other => other.View == mark.View).Select(other => other.Source).ToHashSet();
        bool Gone() => IsShown(document.Database, mark.View, mark.Source) != true;
        if (IsShown(document.Database, mark.View, mark.Source) == false) continue; // gone with a pick for one under it
        if (!MarkPicker.Run(document, RemoveCommand, mark.Size, mark.Spots, one => Judge(one, wanted), Gone)) left.Add(mark);
      }
    });
    return left;
  }

  /// <summary>Whether a selected object was picked by its mark in a section view, not in plan.</summary>
  public static bool IsMark(SelectedObject selected) =>
    selected.GraphicsSystemMarkerPtr != IntPtr.Zero && ProjectionUtil.IsSectionProjectionObject(selected.ObjectId, selected.GraphicsSystemMarkerPtr);

  /// <summary>For MarkPicker: a mark that is to go, one that isn't, or neither (the view, its section lines).</summary>
  private static bool? Judge(SelectedObject one, HashSet<ObjectId> wanted) =>
    IsMark(one) ? wanted.Contains(one.ObjectId) : one.ObjectId.ObjectClass.IsDerivedFrom(ProjectionClass) ? false : null;

  /// <summary>A section view's grid with some room above and below it.</summary>
  private static Box2 Near(Box2 grid) => grid with { MinY = grid.MinY - (grid.MaxY - grid.MinY) * 0.1, MaxY = grid.MaxY + (grid.MaxY - grid.MinY) * 0.1 };

  private static Box2 GridOf(SectionView view)
  {
    double left = 0, bottom = 0, right = 0, top = 0;
    view.FindXYAtOffsetAndElevation(view.OffsetLeft, view.ElevationMin, ref left, ref bottom);
    view.FindXYAtOffsetAndElevation(view.OffsetRight, view.ElevationMax, ref right, ref top);
    return Box2.Of(new[] { new P2(left - 1e-6, bottom), new P2(right + 1e-6, top) });
  }
}
