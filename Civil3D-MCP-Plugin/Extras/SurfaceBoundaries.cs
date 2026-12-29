// SurfaceBoundaries.cs - what Civil 3D won't do with a TIN surface's boundaries: change one's type, shape or place in the
// surface's definition, and say which outline it was made from. Civil 3D lets nothing but the name of a boundary be changed,
// so a changed boundary is added again and moved to where the old one was. A boundary added from an outline reads it again
// whenever the surface is rebuilt, but the surface isn't rebuilt or marked out of date when the outline changes, even with
// automatic rebuild on; one added from points is a fixed shape (both seen in Civil 3D 2027). So boundaries are added from
// their outline wherever it is known. The link (which outline, and its shape when last read) is kept in the drawing, on the
// surface itself. Outlines are only read. Used by the Extras tab's Surfaces panel (BoundaryCommands) and by civil3d_surface (SurfaceEditCommands). The
// callers commit, and rebuild the surface. An expected refusal is an InvalidOperationException with a message for the user.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin.Extras;

/// <summary>One boundary of a surface: its number for the user (from 1, in the order Civil 3D applies them), its place among
/// all the operations of the definition, and the outline it is linked to (null for none).</summary>
internal sealed record SurfaceBoundaryInfo(int Number, int Place, SurfaceOperationAddBoundary Operation, ObjectId LinkedTo)
{
  public string TypeName => SurfaceBoundaries.NameOf(Operation.BoundaryType);

  public string Text => $"{Number}. {(string.IsNullOrWhiteSpace(Operation.Name) ? "(no name)" : Operation.Name)}, {TypeName}{(LinkedTo.IsNull ? string.Empty : ", linked to an outline")}";
}

/// <summary>Where a changed boundary goes in the surface's definition. Later operations win.</summary>
internal enum BoundaryPlace
{
  Same,
  First,
  Last,
}

/// <summary>Civil 3D won't take the outline as a boundary. Thrown before anything is changed.</summary>
internal sealed class OutlineRefusedException : InvalidOperationException
{
  public OutlineRefusedException() : base("Civil 3D can't use that outline as a boundary: it crosses, touches or doubles back on itself. Fix the outline first.")
  {
  }
}

/// <summary>What updating a surface's linked boundaries did.</summary>
internal sealed record BoundaryUpdate(int Updated, int Unchanged, List<string> Problems);

internal static class SurfaceBoundaries
{
  private const string LinksKey = "C3D_EXTRAS_BOUNDARY_LINKS";

  /// <summary>How close a corner of an outline must be to a boundary's to be the same one (drawing units).</summary>
  private const double SameSpot = 1e-4;

  private const double DefaultMidOrdinate = 0.1;

  private static readonly RXClass[] OutlineClasses =
    new[] { typeof(Polyline), typeof(Polyline2d), typeof(Polyline3d), typeof(FeatureLine) }.Select(RXObject.GetClass).ToArray();

  private sealed record Link(Guid Boundary, string Name, ObjectId Outline, string Shape);

  public static string NameOf(SurfaceBoundaryType type) => type switch
  {
    SurfaceBoundaryType.DataClip => "data clip",
    _ => type.ToString().ToLowerInvariant(),
  };

  /// <summary>The surface's boundaries, in the order Civil 3D applies them.</summary>
  public static List<SurfaceBoundaryInfo> Of(TinSurface surface, Transaction transaction)
  {
    var links = ReadLinks(surface, transaction);
    var found = new List<SurfaceBoundaryInfo>();
    var operations = surface.Operations;
    for (var place = 0; place < operations.Count; place++)
    {
      if (operations[place] is not SurfaceOperationAddBoundary boundary) continue;
      found.Add(new SurfaceBoundaryInfo(found.Count + 1, place, boundary, links.FirstOrDefault(link => link.Boundary == boundary.Guid)?.Outline ?? ObjectId.Null));
    }

    return found;
  }

  /// <summary>The TIN surface open for a change to its definition, or why it can't have one.</summary>
  public static TinSurface OpenForChange(Transaction transaction, ObjectId id)
  {
    var surface = transaction.GetObject(id, OpenMode.ForRead) as TinSurface ?? throw new InvalidOperationException("That isn't a TIN surface.");
    if (surface.IsReferenceObject) throw new InvalidOperationException($"'{surface.Name}' is a data shortcut reference: change it in its own drawing.");
    if (ViewObjects.OnLockedLayer(transaction, surface)) throw new InvalidOperationException($"'{surface.Name}' is on a locked layer.");
    surface.UpgradeOpen();
    return surface;
  }

  /// <summary>
  /// Adds a closed outline as a boundary at the end of the definition and links it. When the surface already has a boundary
  /// of exactly this shape, that one is linked instead, whatever its type.
  /// </summary>
  public static (SurfaceOperationAddBoundary Boundary, bool Existed) AddLinked(
    TinSurface surface, Transaction transaction, ObjectId outline, SurfaceBoundaryType type, bool nonDestructive, double? midOrdinate = null)
  {
    var curve = Outline(transaction, outline);
    var boundary = Existing(surface, transaction, outline);
    var existed = boundary != null;
    boundary ??= Add(() => surface.BoundariesDefinition.AddBoundaries(new ObjectIdCollection { outline }, midOrdinate ?? DefaultMidOrdinate, type, nonDestructive));
    var links = ReadLinks(surface, transaction).Where(link => link.Boundary != boundary.Guid).ToList();
    links.Add(new Link(boundary.Guid, boundary.Name, outline, ShapeOf(curve)));
    WriteLinks(surface, transaction, links);
    return (boundary, existed);
  }

  /// <summary>The surface's boundary that has exactly an outline's corners; null for none.</summary>
  public static SurfaceOperationAddBoundary? Existing(TinSurface surface, Transaction transaction, ObjectId outline)
  {
    var curve = Outline(transaction, outline);
    return Of(surface, transaction).Select(one => one.Operation).LastOrDefault(boundary => boundary.Count == 1 && Fits(Vertices(boundary), curve));
  }

  /// <summary>Whether a boundary with these vertices has exactly the outline's corners.</summary>
  private static bool Fits(Point3dCollection vertices, Curve curve)
  {
    var corners = Corners(curve);
    // A curved side has more vertices in the boundary than corners in the outline, a straight one the same.
    return vertices.Count >= corners.Count && corners.All(corner => vertices.Cast<Point3d>().Any(vertex => Same(vertex, corner)))
      && (vertices.Count == corners.Count || HasCurves(curve));
  }

  private static bool Same(Point3d a, Point3d b) => Math.Abs(a.X - b.X) <= SameSpot && Math.Abs(a.Y - b.Y) <= SameSpot;

  /// <summary>
  /// The outline a boundary was made from: Civil 3D doesn't say, so it is the one closed polyline or feature line, in the
  /// surface's own space, that has exactly its corners. Null for none, or for several alike.
  /// </summary>
  private static ObjectId OutlineOf(TinSurface surface, Transaction transaction, SurfaceOperationAddBoundary boundary)
  {
    var vertices = Vertices(boundary);
    var found = ObjectId.Null;
    foreach (ObjectId id in (BlockTableRecord)transaction.GetObject(surface.BlockId, OpenMode.ForRead))
    {
      if (!OutlineClasses.Any(id.ObjectClass.IsDerivedFrom)) continue;
      try
      {
        var curve = (Curve)transaction.GetObject(id, OpenMode.ForRead);
        if (!IsClosed(curve) || !vertices.Cast<Point3d>().Any(vertex => Same(vertex, curve.StartPoint)) || !Fits(vertices, curve)) continue;
      }
      catch (Autodesk.AutoCAD.Runtime.Exception)
      {
        continue; // a broken line (no length, no points) is nobody's boundary
      }

      if (!found.IsNull) return ObjectId.Null;
      found = id;
    }

    return found;
  }

  /// <summary>Adds a boundary; what Civil 3D says to an outline it can't use (IllegalBoundary) becomes a plain refusal.</summary>
  private static SurfaceOperationAddBoundary Add(Func<SurfaceOperationAddBoundary> add)
  {
    try { return add(); }
    catch (SurfaceException refused) when (refused.Message.Contains("IllegalBoundary", StringComparison.Ordinal)) { throw new OutlineRefusedException(); }
  }

  /// <summary>
  /// Changes a boundary: its type, its place, its name and, with <paramref name="outline"/>, its shape (and the link then goes
  /// to that outline). What isn't given stays as it is. The boundary is added again, from its outline when that is known (so it
  /// goes on reading it), and the old one removed.
  /// </summary>
  public static SurfaceOperationAddBoundary Change(TinSurface surface, Transaction transaction, SurfaceBoundaryInfo boundary,
    SurfaceBoundaryType? type = null, BoundaryPlace place = BoundaryPlace.Same, string? name = null, ObjectId outline = default)
  {
    var old = boundary.Operation;
    var links = ReadLinks(surface, transaction);
    var link = links.FirstOrDefault(one => one.Boundary == old.Guid);
    var changed = old;
    if (!outline.IsNull || (type is { } wanted && wanted != old.BoundaryType))
    {
      if (old.Count != 1) throw new InvalidOperationException($"'{old.Name}' holds {old.Count} outlines in one: Civil 3D has to add them again one at a time. Remove it and add each outline.");
      var (oldGuid, oldName, enabled, nonDestructive) = (old.Guid, old.Name, old.Enabled, old.IsTrimmed);
      var midOrdinate = old.MidOrdinateDistance > 0 ? old.MidOrdinateDistance : DefaultMidOrdinate;
      if (outline.IsNull)
      {
        outline = link is { Outline: { IsNull: false, IsErased: false } known } && IsClosed((Curve)transaction.GetObject(known, OpenMode.ForRead))
          ? known : OutlineOf(surface, transaction, old);
      }

      if (outline.IsNull)
      {
        changed = Add(() => surface.BoundariesDefinition.AddBoundaries(Vertices(old), midOrdinate, type ?? old.BoundaryType, nonDestructive));
      }
      else
      {
        link = new Link(Guid.Empty, oldName, outline, ShapeOf(Outline(transaction, outline)));
        changed = Add(() => surface.BoundariesDefinition.AddBoundaries(new ObjectIdCollection { outline }, midOrdinate, type ?? old.BoundaryType, nonDestructive));
      }

      // An operation object remembers its place, not its operation: after the removal it has to be fetched again.
      var added = changed.Guid;
      surface.Operations.Remove(oldGuid);
      changed = Of(surface, transaction).First(one => one.Operation.Guid == added).Operation;
      if (!string.IsNullOrWhiteSpace(oldName)) changed.Name = oldName; // free only now
      if (!enabled) changed.Enabled = false;
      if (place == BoundaryPlace.Same) MoveBack(surface, changed, boundary.Place);
      links.RemoveAll(one => one.Boundary == oldGuid);
      if (link != null) links.Add(link with { Boundary = changed.Guid });
    }

    if (place == BoundaryPlace.First) changed.MoveToTop();
    if (place == BoundaryPlace.Last) changed.MoveToBottom();
    if (!string.IsNullOrWhiteSpace(name)) changed.Name = name;
    if (link != null) links = links.Select(one => one.Boundary == changed.Guid ? one with { Name = changed.Name } : one).ToList();
    WriteLinks(surface, transaction, links);
    return changed;
  }

  /// <summary>
  /// Reads the linked outlines again, gives the boundaries whose outline has another shape that shape, and rebuilds the surface,
  /// also when nothing changed: a surface can lag behind its outline without saying so. An outline that is gone, open or crosses
  /// itself leaves its boundary as it is and is named among the problems; when that is all there is, the surface isn't
  /// rebuilt, since Civil 3D would then drop the boundary.
  /// </summary>
  public static BoundaryUpdate Update(ObjectId surfaceId, Transaction transaction)
  {
    var surface = (TinSurface)transaction.GetObject(surfaceId, OpenMode.ForRead);
    var (updated, unchanged, problems) = (0, 0, new List<string>());
    foreach (var link in ReadLinks(surface, transaction))
    {
      // By name when Civil 3D has given the boundary another id; a boundary the user removed has nothing to update.
      var all = Of(surface, transaction);
      var named = all.Where(one => one.LinkedTo.IsNull && link.Name.Length > 0 && one.Operation.Name == link.Name).ToList();
      if ((all.FirstOrDefault(one => one.Operation.Guid == link.Boundary) ?? (named.Count == 1 ? named[0] : null)) is not { } boundary) continue;
      string Problem(string what) => $"'{surface.Name}', boundary '{boundary.Operation.Name}': {what}";
      if (link.Outline.IsNull || link.Outline.IsErased)
      {
        problems.Add(Problem("its outline was deleted, so it stays as it is"));
        continue;
      }

      var curve = (Curve)transaction.GetObject(link.Outline, OpenMode.ForRead);
      if (!IsClosed(curve))
      {
        problems.Add(Problem("its outline isn't closed any more, so it stays as it is"));
        continue;
      }

      // The boundary itself too: the outline may be back to the shape last read while the boundary isn't.
      if (ShapeOf(curve) == link.Shape && boundary.Operation.Count == 1 && Fits(Vertices(boundary.Operation), curve))
      {
        unchanged++;
        continue;
      }

      if (!surface.IsWriteEnabled)
      {
        try { surface = OpenForChange(transaction, surfaceId); }
        catch (InvalidOperationException refused) { problems.Add(refused.Message); return new BoundaryUpdate(0, unchanged, problems); }
        boundary = Of(surface, transaction).First(one => one.Operation.Guid == boundary.Operation.Guid);
      }

      try
      {
        Change(surface, transaction, boundary, outline: link.Outline);
        updated++;
      }
      catch (OutlineRefusedException)
      {
        problems.Add(Problem("Civil 3D can't use its outline as it is now (it crosses, touches or doubles back on itself). Fix the outline and update again: until then a rebuild of the surface leaves this boundary out"));
      }
    }

    if (updated > 0 || (unchanged > 0 && problems.Count == 0))
    {
      if (!surface.IsWriteEnabled)
      {
        try { surface = OpenForChange(transaction, surfaceId); }
        catch (InvalidOperationException) { return new BoundaryUpdate(updated, unchanged, problems); } // nothing to change in it anyway
      }

      surface.Rebuild();
    }

    return new BoundaryUpdate(updated, unchanged, problems);
  }

  /// <summary>Whether the surface has linked boundaries.</summary>
  public static bool HasLinks(TinSurface surface, Transaction transaction) => ReadLinks(surface, transaction).Count > 0;

  /// <summary>Moves an operation from the end of the definition up to a place in it.</summary>
  private static void MoveBack(TinSurface surface, SurfaceOperation operation, int place)
  {
    for (var at = surface.Operations.Count - 1; at > place; at--) operation.MoveUp();
    if (surface.Operations[place].Guid != operation.Guid) throw new InvalidOperationException("Civil 3D didn't put the boundary back in its place, so nothing was changed.");
  }

  /// <summary>The closed outline, or why it can't be a boundary.</summary>
  private static Curve Outline(Transaction transaction, ObjectId id)
  {
    if (transaction.GetObject(id, OpenMode.ForRead) is not Curve curve || curve is not (Polyline or Polyline2d or Polyline3d or FeatureLine))
      throw new InvalidOperationException("A boundary's outline must be a closed polyline, 3D polyline or feature line.");
    if (!IsClosed(curve)) throw new InvalidOperationException("That outline is open. Close it first: Civil 3D would close it with a straight line.");
    return curve;
  }

  private static bool IsClosed(Curve curve) => curve.Closed || curve.StartPoint.DistanceTo(curve.EndPoint) <= 1e-6;

  /// <summary>A boundary's vertices without the closing one.</summary>
  private static Point3dCollection Vertices(SurfaceOperationAddBoundary boundary)
  {
    var vertices = boundary[0].Vertices;
    if (vertices.Count > 1 && vertices[0].DistanceTo(vertices[vertices.Count - 1]) <= 1e-9) vertices.RemoveAt(vertices.Count - 1);
    return vertices;
  }

  /// <summary>An outline's corners, the closing one left out.</summary>
  private static List<Point3d> Corners(Curve curve)
  {
    var corners = curve is FeatureLine line
      ? line.GetPoints(FeatureLinePointType.AllPoints).Cast<Point3d>().ToList()
      : Enumerable.Range(0, (int)Math.Round(curve.EndParam - curve.StartParam) + 1).Select(i => curve.GetPointAtParameter(Math.Min(curve.StartParam + i, curve.EndParam))).ToList();
    if (corners.Count > 1 && corners[0].DistanceTo(corners[^1]) <= 1e-6) corners.RemoveAt(corners.Count - 1);
    return corners;
  }

  /// <summary>Whether the outline is longer than straight lines between its corners.</summary>
  private static bool HasCurves(Curve curve)
  {
    var corners = Corners(curve);
    var straight = corners.Select((corner, i) => Flat(corner).GetDistanceTo(Flat(corners[(i + 1) % corners.Count]))).Sum();
    return LengthOf(curve) > straight * (1 + 1e-9) + 1e-6;
    static Point2d Flat(Point3d point) => new(point.X, point.Y);
  }

  private static double LengthOf(Curve curve) => curve.GetDistanceAtParameter(curve.EndParam) - curve.GetDistanceAtParameter(curve.StartParam);

  /// <summary>An outline's shape as a short text that changes when a corner or a curve does.</summary>
  private static string ShapeOf(Curve curve)
  {
    var text = new StringBuilder();
    void Add(double number) => text.Append(Math.Round(number, 6).ToString("R", CultureInfo.InvariantCulture)).Append(';');
    foreach (var corner in Corners(curve))
    {
      Add(corner.X);
      Add(corner.Y);
    }

    // A side's curve: how far it bulges out of its straight line, and to which side.
    if (curve is Polyline polyline) for (var i = 0; i < polyline.NumberOfVertices; i++) Add(polyline.GetBulgeAt(i));
    else Add(LengthOf(curve));
    return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(text.ToString())))[..32];
  }

  private static List<Link> ReadLinks(TinSurface surface, Transaction transaction)
  {
    var links = new List<Link>();
    if (surface.ExtensionDictionary.IsNull) return links;
    var dictionary = (DBDictionary)transaction.GetObject(surface.ExtensionDictionary, OpenMode.ForRead);
    if (!dictionary.Contains(LinksKey) || transaction.GetObject(dictionary.GetAt(LinksKey), OpenMode.ForRead) is not Xrecord { Data: { } data }) return links;
    var values = data.AsArray();
    for (var i = 0; i + 3 < values.Length; i += 4)
    {
      if (Guid.TryParse(values[i].Value as string, out var boundary) && values[i + 2].Value is ObjectId outline)
        links.Add(new Link(boundary, values[i + 1].Value as string ?? string.Empty, outline, values[i + 3].Value as string ?? string.Empty));
    }

    return links;
  }

  /// <summary>Keeps the links whose boundary is still there. The surface must be open for write.</summary>
  private static void WriteLinks(TinSurface surface, Transaction transaction, List<Link> links)
  {
    var there = new HashSet<Guid>();
    for (var i = 0; i < surface.Operations.Count; i++) if (surface.Operations[i] is SurfaceOperationAddBoundary boundary) there.Add(boundary.Guid);
    links = links.Where(link => there.Contains(link.Boundary)).ToList();
    if (links.Count == 0 && surface.ExtensionDictionary.IsNull) return;
    if (surface.ExtensionDictionary.IsNull) surface.CreateExtensionDictionary();
    var dictionary = (DBDictionary)transaction.GetObject(surface.ExtensionDictionary, OpenMode.ForWrite);
    if (links.Count == 0)
    {
      if (dictionary.Contains(LinksKey)) transaction.GetObject(dictionary.GetAt(LinksKey), OpenMode.ForWrite).Erase();
      return;
    }

    var data = new ResultBuffer(links.SelectMany(link => new[]
    {
      new TypedValue((int)DxfCode.Text, link.Boundary.ToString()),
      new TypedValue((int)DxfCode.Text, link.Name),
      new TypedValue((int)DxfCode.SoftPointerId, link.Outline), // follows the outline into another drawing, and doesn't hold it
      new TypedValue((int)DxfCode.Text, link.Shape),
    }).ToArray());
    if (dictionary.Contains(LinksKey))
    {
      ((Xrecord)transaction.GetObject(dictionary.GetAt(LinksKey), OpenMode.ForWrite)).Data = data;
      return;
    }

    var record = new Xrecord { Data = data };
    dictionary.SetAt(LinksKey, record);
    transaction.AddNewlyCreatedDBObject(record, true);
  }
}
