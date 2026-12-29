// DimensionLinks.cs - attaches dimensions to the lines and polylines they measure, so they follow when those change
// (C3DDIMATTACH), and finds the ones that aren't attached (C3DDIMCHECK). .NET has no class for the attachment (DIMASSOC),
// so it is made from its documented DXF contents with AutoCAD's plain C functions, then stored and linked the way AutoCAD
// does it (compared live on 2027 with dimensions AutoCAD attached itself). It is AutoCAD's own attachment: it is saved in
// the drawing and works without this plugin. A dimension is attached only where its points sit exactly on a corner or an
// end already, so attaching never changes what it measures.
using System.Runtime.InteropServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

namespace Civil3DMcpPlugin.Extras;

/// <summary>A corner or an end a dimension can be attached to.</summary>
internal readonly record struct Corner(ObjectId Geometry, bool End, int Side, Point3d Point);

/// <summary>What came of one dimension: attached, or why not.</summary>
internal sealed record DimensionResult(ObjectId Id, string Name, string? Problem);

internal static class DimensionLinks
{
  private const string Entry = "ACAD_DIMASSOC";
  private const int Normal = 5100; // RTNORM
  /// <summary>How far apart two points may be and still be the same spot, in drawing units.</summary>
  private const double SameSpot = 1e-6;

  // An ads_name is two 64-bit integers. These are ObjectARX's documented C functions.
  [DllImport("accore.dll", CallingConvention = CallingConvention.Cdecl)]
  private static extern int acdbEntMakeX(IntPtr list, [In, Out] long[] made);

  [DllImport("accore.dll", CallingConvention = CallingConvention.Cdecl)]
  private static extern IntPtr acdbEntGet([In] long[] name);

  [DllImport("accore.dll", CallingConvention = CallingConvention.Cdecl)]
  private static extern int acdbEntMod(IntPtr list);

  [DllImport("accore.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
  private static extern int acdbDictAdd([In] long[] dictionary, string key, [In] long[] added);

  [DllImport("acdb26.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
  private static extern int acdbHandEnt(string handle, [In, Out] long[] name);

  /// <summary>The linear, aligned and ordinate dimensions among <paramref name="ids"/>.</summary>
  public static List<ObjectId> Dimensions(Transaction transaction, IEnumerable<ObjectId> ids) =>
    ids.Where(id => !id.IsErased && transaction.GetObject(id, OpenMode.ForRead) is AlignedDimension or RotatedDimension or OrdinateDimension).ToList();

  public static bool IsAttached(Transaction transaction, ObjectId id)
  {
    var dimension = transaction.GetObject(id, OpenMode.ForRead);
    if (dimension.ExtensionDictionary.IsNull) return false;
    var entries = (DBDictionary)transaction.GetObject(dimension.ExtensionDictionary, OpenMode.ForRead);
    return entries.Contains(Entry) && !entries.GetAt(Entry).IsErased;
  }

  /// <summary>Attaches each dimension whose points all sit on a corner or end in the same space. The database is the
  /// active drawing's: the C functions only work on that one.</summary>
  public static List<DimensionResult> Attach(Database database, IReadOnlyCollection<ObjectId> dimensions)
  {
    var results = new List<DimensionResult>();
    var ready = new List<(ObjectId Id, string Name, List<(int Flag, Corner Corner)> Points)>();
    using (var transaction = database.TransactionManager.StartTransaction())
    {
      var corners = new Dictionary<ObjectId, List<Corner>>();
      foreach (var id in dimensions)
      {
        var dimension = (Dimension)transaction.GetObject(id, OpenMode.ForRead);
        var name = Name(dimension);
        if (IsAttached(transaction, id)) continue;
        if (IsLocked(transaction, dimension))
        {
          results.Add(new DimensionResult(id, name, "its layer is locked"));
          continue;
        }

        if (!corners.TryGetValue(dimension.OwnerId, out var here)) corners[dimension.OwnerId] = here = Corners(transaction, dimension.OwnerId);
        var (points, problem) = Match(Points(dimension), here);
        if (points == null) results.Add(new DimensionResult(id, name, problem));
        else if (points.Any(point => IsLocked(transaction, (Entity)transaction.GetObject(point.Corner.Geometry, OpenMode.ForRead)))) results.Add(new DimensionResult(id, name, "the line it measures is on a locked layer"));
        else ready.Add((id, name, points));
      }

      transaction.Commit();
    }

    foreach (var (id, name, points) in ready)
    {
      try
      {
        Attach(database, id, points);
        results.Add(new DimensionResult(id, name, null));
      }
      catch (InvalidOperationException exception)
      {
        results.Add(new DimensionResult(id, name, exception.Message));
      }
    }

    return results;
  }

  /// <summary>What to call a dimension in a list: its kind and length in the drawing's units. Not its own
  /// FormatMeasurement, which opens the dimension for write: on a locked layer that stopped the whole command (seen
  /// live), and it adds text formatting codes.</summary>
  public static string Name(Dimension dimension) =>
    $"{(dimension switch { OrdinateDimension => "Ordinate", AlignedDimension => "Aligned", _ => "Linear" })} dimension {Converter.DistanceToString(dimension.Measurement)}";

  /// <summary>
  /// The corner for each of a dimension's points. Where several objects meet at a point, the one that also holds the
  /// dimension's other point is meant; when that doesn't settle it, nothing is guessed.
  /// </summary>
  internal static (List<(int Flag, Corner Corner)>? Points, string? Problem) Match(IReadOnlyList<(int Flag, Point3d Point)> points, IReadOnlyList<Corner> corners)
  {
    var found = points.Select(point => corners.Where(corner => corner.Point.DistanceTo(point.Point) <= SameSpot).ToList()).ToList();
    if (found.Any(list => list.Count == 0)) return (null, points.Count == 1 ? "it isn't exactly on an end or corner of a line or polyline" : "not both of its points are exactly on an end or corner of a line or polyline");
    var shared = found.Skip(1).Aggregate(found[0].Select(corner => corner.Geometry).ToHashSet(), (ids, list) => { ids.IntersectWith(list.Select(corner => corner.Geometry)); return ids; });
    if (shared.Count == 1) found = found.Select(list => list.Where(corner => shared.Contains(corner.Geometry)).ToList()).ToList();
    if (found.Any(list => list.Select(corner => corner.Geometry).Distinct().Count() > 1)) return (null, "several lines meet there, so it isn't clear which one it measures");
    return (points.Select((point, i) => (point.Flag, found[i][0])).ToList(), null);
  }

  /// <summary>A dimension's points with their number in the attachment: 1 the first, 2 the second (an ordinate's only one).</summary>
  private static List<(int Flag, Point3d Point)> Points(Dimension dimension) => dimension switch
  {
    AlignedDimension aligned => new() { (1, aligned.XLine1Point), (2, aligned.XLine2Point) },
    RotatedDimension linear => new() { (1, linear.XLine1Point), (2, linear.XLine2Point) },
    OrdinateDimension ordinate => new() { (2, ordinate.DefiningPoint) },
    _ => new(),
  };

  /// <summary>Every end and corner of the lines and polylines in one space. A polyline's sides count from 1, a line's from
  /// 0; a corner is the start of the side after it, the last end of an open polyline is the end of the side before it.</summary>
  private static List<Corner> Corners(Transaction transaction, ObjectId space)
  {
    var corners = new List<Corner>();
    foreach (ObjectId id in (BlockTableRecord)transaction.GetObject(space, OpenMode.ForRead))
    {
      switch (transaction.GetObject(id, OpenMode.ForRead))
      {
        case Line line:
          corners.Add(new Corner(id, false, 0, line.StartPoint));
          corners.Add(new Corner(id, true, 0, line.EndPoint));
          break;
        case Polyline polyline:
          var last = polyline.NumberOfVertices - 1;
          for (var i = 0; i <= last; i++) corners.Add(i == last && !polyline.Closed ? new Corner(id, true, i, polyline.GetPoint3dAt(i)) : new Corner(id, false, i + 1, polyline.GetPoint3dAt(i)));
          break;
      }
    }

    return corners;
  }

  private static bool IsLocked(Transaction transaction, Entity entity) =>
    ((LayerTableRecord)transaction.GetObject(entity.LayerId, OpenMode.ForRead)).IsLocked;

  private static void Attach(Database database, ObjectId dimension, List<(int Flag, Corner Corner)> points)
  {
    var contents = new List<TypedValue>
    {
      new(0, "DIMASSOC"), new(100, "AcDbDimAssoc"), new(330, dimension), new(90, points.Sum(point => point.Flag)), new(70, (short)0), new(71, (short)0),
    };
    foreach (var (_, corner) in points)
    {
      contents.AddRange(new TypedValue[]
      {
        new(1, "AcDbOsnapPointRef"), new(72, (short)(corner.End ? 1 : 13)), new(331, corner.Geometry), new(73, (short)2),
        new(91, corner.Side), new(40, corner.End ? 1.0 : 0.0), new(10, corner.Point), new(75, (short)0),
      });
    }

    var made = new long[2];
    using (var list = new ResultBuffer(contents.ToArray())) Check(acdbEntMakeX(list.UnmanagedObject, made));
    var link = database.GetObjectId(false, new Handle(Convert.ToInt64((string)Read(made).First(value => value.TypeCode == 5).Value, 16)), 0);
    try
    {
      ObjectId entries;
      using (var transaction = database.TransactionManager.StartTransaction())
      {
        var opened = transaction.GetObject(dimension, OpenMode.ForWrite);
        if (opened.ExtensionDictionary.IsNull) opened.CreateExtensionDictionary();
        entries = opened.ExtensionDictionary;
        transaction.Commit();
      }

      Check(acdbDictAdd(NameOf(entries), Entry, made));
      foreach (var id in points.Select(point => point.Corner.Geometry).Append(dimension).Distinct()) Notify(id, link);
    }
    catch
    {
      // Nothing half attached stays behind.
      using var transaction = database.TransactionManager.StartTransaction();
      if (!link.IsErased) transaction.GetObject(link, OpenMode.ForWrite).Erase();
      transaction.Commit();
      throw;
    }
  }

  /// <summary>Makes an object tell the attachment when it changes: a persistent reactor, which .NET can read but not add.</summary>
  private static void Notify(ObjectId id, ObjectId link)
  {
    var list = Read(NameOf(id)).ToList();
    var at = list.FindIndex(value => value.TypeCode == 102 && value.Value as string == "{ACAD_REACTORS");
    if (at >= 0) list.Insert(at + 1, new TypedValue(330, link));
    else list.InsertRange(list.FindIndex(value => value.TypeCode == 5) + 1, new TypedValue[] { new(102, "{ACAD_REACTORS"), new(330, link), new(102, "}") });
    using var changed = new ResultBuffer(list.ToArray());
    Check(acdbEntMod(changed.UnmanagedObject));
  }

  private static long[] NameOf(ObjectId id)
  {
    var name = new long[2];
    Check(acdbHandEnt(id.Handle.ToString(), name));
    return name;
  }

  private static TypedValue[] Read(long[] name)
  {
    var list = acdbEntGet(name);
    if (list == IntPtr.Zero) throw new InvalidOperationException("AutoCAD couldn't read the object");
    using var buffer = ResultBuffer.Create(list, true);
    return buffer.AsArray();
  }

  private static void Check(int answer)
  {
    if (answer != Normal) throw new InvalidOperationException($"AutoCAD refused the attachment ({answer})");
  }
}