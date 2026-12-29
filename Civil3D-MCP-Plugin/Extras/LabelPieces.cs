// LabelPieces.cs - what Civil 3D really draws for a label or other annotation, piece by piece: texts, lines (borders,
// ticks), leader and, for a point, its marker. It asks for an exploded copy in memory (Entity.Explode): the object in the
// drawing is only read, never exploded or changed. Civil 3D draws that copy for the active viewport's rotation and
// annotation scale, and only while a command runs (or civil3d_execute); from a window's button or civil3d_query it
// comes back empty. Each copy also adds a few hidden blocks to the drawing's block table (324,000 after one big fix, seen
// live), so read inside a transaction that is NOT committed: rolling back removes them. An object on a locked layer comes
// back empty too, so UnlockLayers comes first in that same transaction. Used by LabelExtents and LabelCheck.
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using CadEntity = Autodesk.AutoCAD.DatabaseServices.Entity;
using DBObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin.Extras;

/// <summary>The drawn pieces of one object, in drawing coordinates.</summary>
internal sealed class LabelPieces
{
  private const int MaxDepth = 6;

  /// <summary>Each text's four corners.</summary>
  public List<Point3d[]> Texts { get; } = new();

  /// <summary>Borders, ticks and other lines that belong to the label.</summary>
  public List<(Point3d A, Point3d B)> Lines { get; } = new();

  public List<(Point3d A, Point3d B)> Leaders { get; } = new();

  /// <summary>The point's (or anchor's) marker, which isn't part of the label.</summary>
  public List<(Point3d A, Point3d B)> Marker { get; } = new();

  /// <summary>What the texts say, for naming the label.</summary>
  public List<string> Words { get; } = new();

  /// <summary>Height of the smallest text, or 0 without text.</summary>
  public double TextHeight { get; private set; }

  /// <summary>False when nothing at all came back: the object is hidden here, or no command is running.</summary>
  public bool DrewAnything { get; private set; }

  /// <summary>
  /// Unlocks every locked layer for as long as <paramref name="rolledBack"/> lasts: Civil 3D gives no pieces for a label on
  /// a locked layer (seen live), and it would be missed as if nothing were drawn there. The transaction must never be
  /// committed; the layers in the drawing stay locked.
  /// </summary>
  public static void UnlockLayers(Database database, Transaction rolledBack)
  {
    foreach (var id in (LayerTable)rolledBack.GetObject(database.LayerTableId, OpenMode.ForRead))
    {
      // An xref's layers (dependent) hold nothing that is measured.
      var layer = (LayerTableRecord)rolledBack.GetObject(id, OpenMode.ForRead);
      if (layer.IsLocked && !layer.IsDependent) ((LayerTableRecord)rolledBack.GetObject(id, OpenMode.ForWrite)).IsLocked = false;
    }
  }

  /// <summary>
  /// Reads the pieces of <paramref name="entity"/>, leaving out those on a hidden layer. With an
  /// <paramref name="anchor"/> (a point's location, a label's anchor), the part drawn there without any text or leader is
  /// the marker.
  /// </summary>
  public static LabelPieces Read(CadEntity entity, ISet<string> hiddenLayers, Point3d? anchor = null)
  {
    var pieces = new LabelPieces();
    var parts = Exploded(entity);
    try
    {
      // A point is one block holding [marker][label]: open the wrapper to tell them apart.
      while (parts.Count == 1 && parts[0] is BlockReference wrapper && Shown(wrapper, hiddenLayers))
      {
        var inner = Exploded(wrapper);
        Dispose(parts);
        parts = inner;
      }

      foreach (var part in parts)
      {
        var own = new LabelPieces();
        own.Add(part, hiddenLayers, 0);
        pieces.DrewAnything |= own.DrewAnything;
        if (anchor != null && own.Texts.Count == 0 && own.Leaders.Count == 0 && SitsOn(own.Lines, anchor.Value)) pieces.Marker.AddRange(own.Lines);
        else pieces.Take(own);
      }
    }
    finally
    {
      Dispose(parts);
    }

    return pieces;
  }

  /// <summary>The pieces of a text or an old-style leader, which are what they draw.</summary>
  public static LabelPieces Of(CadEntity entity, ISet<string> hiddenLayers)
  {
    var pieces = new LabelPieces();
    pieces.Add(entity, hiddenLayers, 0);
    return pieces;
  }

  /// <summary>A curve as points close enough together to draw it: corners for straight pieces, steps along arcs.</summary>
  public static List<Point3d> Path(Curve curve)
  {
    var path = new List<Point3d>();
    switch (curve)
    {
      case Line line:
        path.Add(line.StartPoint);
        path.Add(line.EndPoint);
        break;
      case Autodesk.AutoCAD.DatabaseServices.Polyline polyline:
        var segments = polyline.Closed ? polyline.NumberOfVertices : polyline.NumberOfVertices - 1;
        for (var i = 0; i < segments; i++)
        {
          var steps = polyline.GetSegmentType(i) == SegmentType.Arc ? 12 : 1;
          for (var k = 0; k < steps; k++) path.Add(polyline.GetPointAtParameter(i + (double)k / steps));
        }

        if (polyline.NumberOfVertices > 0) path.Add(polyline.GetPoint3dAt(polyline.Closed ? 0 : polyline.NumberOfVertices - 1));
        break;
      default:
        // Polylines with their own vertex objects count one parameter per vertex, so whole steps land on the corners.
        double from = curve.StartParam, to = curve.EndParam;
        var perVertex = curve is Polyline2d or Polyline3d;
        var count = perVertex ? Math.Clamp((int)Math.Ceiling(to - from) * (curve is Polyline2d ? 4 : 1), 1, 20000) : curve is Leader ? 0 : 48;
        for (var i = 0; count > 0 && i <= count; i++) path.Add(curve.GetPointAtParameter(from + (to - from) * i / count));
        break;
    }

    return path;
  }

  private void Add(DBObject part, ISet<string> hiddenLayers, int depth)
  {
    if (part is not CadEntity entity || !Shown(entity, hiddenLayers)) return;
    DrewAnything = true;
    switch (entity)
    {
      case MText text:
        if (!string.IsNullOrWhiteSpace(text.Text)) AddText(text.GetBoundingPoints().Cast<Point3d>().ToArray(), text.Text, text.TextHeight);
        break;
      case AttributeDefinition { Constant: false }:
        break; // a placeholder in a block's definition: never drawn
      case DBText text:
        if (!string.IsNullOrWhiteSpace(text.TextString)) AddText(Corners(text), text.TextString, text.Height);
        break;
      case Leader leader:
        for (var i = 0; i + 1 < leader.NumVertices; i++) Leaders.Add((leader.VertexAt(i), leader.VertexAt(i + 1)));
        break;
      case Solid solid:
        // An arrowhead or a filled shape; its corners come in a Z order.
        var corners = new[] { 0, 1, 3, 2 }.Select(i => solid.GetPointAt((short)i)).ToArray();
        for (var i = 0; i < 4; i++) Lines.Add((corners[i], corners[(i + 1) % 4]));
        break;
      case Curve curve:
        try
        {
          var path = Path(curve);
          for (var i = 0; i + 1 < path.Count; i++) Lines.Add((path[i], path[i + 1]));
        }
        catch (Autodesk.AutoCAD.Runtime.Exception)
        {
          // A curve without a usable shape (zero length): nothing visible.
        }

        break;
      case Hatch or Wipeout:
        break; // the mask behind a label: not something to read
      default:
        if (depth >= MaxDepth) break;
        var inner = Exploded(entity);
        foreach (var piece in inner) Add(piece, hiddenLayers, depth + 1);
        Dispose(inner);
        break;
    }
  }

  private void AddText(Point3d[] corners, string words, double height)
  {
    if (corners.Length < 4) return;
    Texts.Add(corners);
    Words.Add(words.Replace("\r", string.Empty).Replace('\n', ' ').Trim());
    if (height > 0) TextHeight = TextHeight > 0 ? Math.Min(TextHeight, height) : height;
  }

  /// <summary>The corners of a single-line text along its own direction: turned level, boxed, turned back.</summary>
  private static Point3d[] Corners(DBText text)
  {
    var turn = Matrix3d.Rotation(-text.Rotation, text.Normal, text.Position);
    using var level = (DBText)text.Clone();
    level.TransformBy(turn);
    var box = level.GeometricExtents;
    var back = turn.Inverse();
    var z = text.Position.Z;
    return new[]
    {
      new Point3d(box.MinPoint.X, box.MinPoint.Y, z), new Point3d(box.MaxPoint.X, box.MinPoint.Y, z),
      new Point3d(box.MaxPoint.X, box.MaxPoint.Y, z), new Point3d(box.MinPoint.X, box.MaxPoint.Y, z),
    }.Select(p => p.TransformBy(back)).ToArray();
  }

  private void Take(LabelPieces other)
  {
    Texts.AddRange(other.Texts);
    Lines.AddRange(other.Lines);
    Leaders.AddRange(other.Leaders);
    Words.AddRange(other.Words);
    if (other.TextHeight > 0) TextHeight = TextHeight > 0 ? Math.Min(TextHeight, other.TextHeight) : other.TextHeight;
  }

  private static bool SitsOn(List<(Point3d A, Point3d B)> lines, Point3d anchor)
  {
    if (lines.Count == 0) return false;
    var box = Box2.Of(lines.SelectMany(line => new[] { new P2(line.A.X, line.A.Y), new P2(line.B.X, line.B.Y) }));
    return box.Grown(1e-6 + 0.05 * Math.Max(box.MaxX - box.MinX, box.MaxY - box.MinY)).Contains(new P2(anchor.X, anchor.Y));
  }

  /// <summary>Layer 0 inside a block takes the block's layer, which was checked before opening it.</summary>
  private static bool Shown(CadEntity entity, ISet<string> hiddenLayers) => entity.Visible && (entity.Layer == "0" || !hiddenLayers.Contains(entity.Layer));

  private static List<DBObject> Exploded(CadEntity entity)
  {
    using var copies = new DBObjectCollection();
    try
    {
      entity.Explode(copies);
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      // Something that can't be exploded draws nothing we can measure.
    }

    return copies.Cast<DBObject>().ToList();
  }

  private static void Dispose(List<DBObject> parts)
  {
    foreach (var part in parts) part.Dispose();
  }
}
