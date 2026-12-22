// ClearanceCommands.cs - civil3d_qc action=clearance_check (plugin method qcClearanceCheck): the least plan distance
// from the objects on some layers (a vehicle's swept paths: Vehicle Tracking draws them on ATR* layers) to the objects on
// other layers (kerbs, buildings, poles, signs), and every spot closer than a limit. Idea from the review of
// solomonkalema/civil3d-vehicle-tracking-mcp (no license: ideas only, written fresh), 2026-12-10. Vehicle Tracking has
// no API we can count on, so this measures what is drawn: curves as they are, and blocks or custom objects (a swept
// path) through their exploded linework. Runs in CivilExecution.MeasureAsync (a write context that is never committed):
// Explode gives nothing for custom objects in a read-only run (as with Civil 3D labels). Changes nothing.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcEntity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin;

/// <summary>The clearance check behind civil3d_qc action=clearance_check.</summary>
public static class ClearanceCommands
{
  private const int MaxPathPieces = 5000;
  private const int MaxObstaclePieces = 20000;
  private const int MaxSamplesPerPiece = 2000;

  /// <summary>One drawn piece: the curve measured, and the object it came from (handle, layer, type).</summary>
  private sealed record Piece(Curve Curve, string Handle, string Layer, string Type, Extents3d? Extents);

  /// <summary>
  /// qcClearanceCheck: <c>obstacleLayers</c> (required, layer names with * and ? wildcards) and <c>pathLayers</c>
  /// (default ["ATR*"], Vehicle Tracking's layers); <c>minClearance</c> lists every path object closer than it;
  /// <c>sampleSpacing</c> (default: each path piece's length / 200) is how far apart the path is measured along.
  /// Plan (XY) distances, so elevations don't matter; a path that crosses an obstacle has clearance 0. Returns per path
  /// object its least clearance and the nearest obstacle, the overall least, the violations, what was found on the path
  /// layers by type, and in <c>notMeasured</c> the objects on either set of layers with no linework to measure (text,
  /// hatches, points, solids). CIVIL3D.INVALID_INPUT for no obstacle layer or nothing on the layers.
  /// </summary>
  public static Task<object?> QcClearanceCheckAsync(JsonObject? parameters)
  {
    var obstaclePatterns = ReadPatterns(parameters, "obstacleLayers")
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "obstacleLayers is required: the layers of what the path must clear (kerbs, buildings, poles), * and ? allowed.");
    var pathPatterns = ReadPatterns(parameters, "pathLayers") ?? new List<string> { "ATR*" };
    var minClearance = PluginRuntime.GetOptionalDouble(parameters, "minClearance");
    var spacing = PluginRuntime.GetOptionalDouble(parameters, "sampleSpacing");
    if (spacing is <= 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "sampleSpacing must be more than 0.");
    var path = ToRegex(pathPatterns);
    var obstacle = ToRegex(obstaclePatterns);

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var cancel = PluginRuntime.GetCurrentRequestCancellationToken();
      var pathPieces = new List<Piece>();
      var obstaclePieces = new List<Piece>();
      var foundOnPath = new Dictionary<string, int>(StringComparer.Ordinal);
      var notMeasured = new Dictionary<string, int>(StringComparer.Ordinal);
      var space = (BlockTableRecord)transaction.GetObject(database.CurrentSpaceId, OpenMode.ForRead);
      foreach (ObjectId id in space)
      {
        cancel.ThrowIfCancellationRequested();
        if (transaction.GetObject(id, OpenMode.ForRead) is not AcEntity entity) continue;
        var onPath = path.IsMatch(entity.Layer);
        var onObstacle = obstacle.IsMatch(entity.Layer);
        if (!onPath && !onObstacle) continue;
        var type = id.ObjectClass.DxfName;
        if (onPath) foundOnPath[type] = foundOnPath.GetValueOrDefault(type) + 1;
        var pieces = Pieces(entity, entity.Handle.ToString(), entity.Layer, type, depth: 0);
        // Said below: a pole drawn as a point or a solid was left out without a word (audit 2026-12-22).
        if (pieces.Count == 0) notMeasured[type] = notMeasured.GetValueOrDefault(type) + 1;
        if (onPath) pathPieces.AddRange(pieces);
        else obstaclePieces.AddRange(pieces);
        if (pathPieces.Count > MaxPathPieces || obstaclePieces.Count > MaxObstaclePieces)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Too much linework on those layers (more than {MaxPathPieces} path or {MaxObstaclePieces} obstacle pieces): narrow pathLayers or obstacleLayers.");
        }
      }

      if (pathPieces.Count == 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Nothing measurable on the path layers ({string.Join(", ", pathPatterns)}) in the current space. Vehicle Tracking puts swept paths on ATR* layers; give pathLayers for others.");
      if (obstaclePieces.Count == 0)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Nothing measurable on the obstacle layers ({string.Join(", ", obstaclePatterns)}) in the current space.");

      // Per path object (a swept path can explode into many pieces): its least clearance and where.
      var best = new Dictionary<string, (double Distance, Piece Path, Piece Obstacle, Point3d At)>(StringComparer.Ordinal);
      foreach (var piece in pathPieces)
      {
        cancel.ThrowIfCancellationRequested();
        var nearestSoFar = best.TryGetValue(piece.Handle, out var known) ? known.Distance : double.MaxValue;
        foreach (var (distance, other, at) in Clearances(piece, obstaclePieces, spacing, nearestSoFar))
        {
          if (!best.TryGetValue(piece.Handle, out var current) || distance < current.Distance)
            best[piece.Handle] = (distance, piece, other, at);
        }
      }

      var rows = best.Values.OrderBy(entry => entry.Distance).Select(entry => new Dictionary<string, object?>
      {
        ["handle"] = entry.Path.Handle,
        ["layer"] = entry.Path.Layer,
        ["type"] = entry.Path.Type,
        ["clearance"] = Math.Round(entry.Distance, 4),
        ["nearestObstacle"] = new Dictionary<string, object?>
        {
          ["handle"] = entry.Obstacle.Handle,
          ["layer"] = entry.Obstacle.Layer,
          ["type"] = entry.Obstacle.Type,
        },
        ["at"] = new Dictionary<string, object?> { ["x"] = Math.Round(entry.At.X, 4), ["y"] = Math.Round(entry.At.Y, 4) },
        ["passes"] = minClearance is { } limit ? entry.Distance >= limit : null,
      }).ToList();

      foreach (var piece in pathPieces.Concat(obstaclePieces)) piece.Curve.Dispose();
      var violations = minClearance is { } threshold ? rows.Count(row => (double)row["clearance"]! < threshold) : (int?)null;
      return new Dictionary<string, object?>
      {
        ["pathLayers"] = pathPatterns,
        ["obstacleLayers"] = obstaclePatterns,
        ["foundOnPathLayers"] = foundOnPath,
        ["leastClearance"] = rows.Count > 0 ? rows[0]["clearance"] : null,
        ["minClearance"] = minClearance,
        ["violations"] = violations,
        ["paths"] = rows,
        ["notMeasured"] = notMeasured.Count > 0 ? notMeasured : null,
        ["warning"] = notMeasured.Count > 0
          ? $"{notMeasured.Values.Sum()} object(s) on those layers have no linework to measure ({string.Join(", ", notMeasured.Select(entry => $"{entry.Value} {entry.Key}"))}), so the clearance to them isn't checked: look at them by eye."
          : null,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = "Plan (XY) distances between what is drawn: the path is measured at points along it, so a figure can be a little more than the true least distance (set sampleSpacing smaller for a closer one); a crossing reads 0. Blocks and custom objects (swept paths) are measured through their exploded linework.",
      };
    });
  }

  /// <summary>The curves an entity is drawn with: itself when it is a curve, otherwise its exploded pieces (blocks,
  /// custom objects such as a swept path), to three levels. Pieces from Explode are in memory only.</summary>
  private static List<Piece> Pieces(AcEntity entity, string handle, string layer, string type, int depth)
  {
    var pieces = new List<Piece>();
    if (entity is Curve curve)
    {
      pieces.Add(new Piece((Curve)curve.Clone(), handle, layer, type, SafeExtents(curve)));
      return pieces;
    }

    if (depth >= 3 || entity is DBText or MText or Hatch) return pieces;
    var exploded = new DBObjectCollection();
    try { entity.Explode(exploded); }
    catch (Exception) { return pieces; } // not explodable: nothing measurable
    foreach (DBObject item in exploded)
    {
      if (item is AcEntity part) pieces.AddRange(Pieces(part, handle, layer, type, depth + 1));
      item.Dispose();
    }

    return pieces;
  }

  /// <summary>For each obstacle piece near enough to matter, the least plan distance from <paramref name="path"/> to it
  /// and where on the path: 0 at a crossing, otherwise the least over points along the path. An obstacle whose box is
  /// farther from the path's than <paramref name="nearest"/> (the least found so far) is skipped: it can't be nearer.</summary>
  private static IEnumerable<(double Distance, Piece Obstacle, Point3d At)> Clearances(Piece path, List<Piece> obstacles, double? spacing, double nearest)
  {
    var curve = path.Curve;
    double length;
    try { length = curve.GetDistanceAtParameter(curve.EndParam); }
    catch (Exception) { yield break; }
    var step = Math.Max(spacing ?? length / 200, length / MaxSamplesPerPiece);
    var samples = new List<Point3d>();
    for (var distance = 0.0; distance < length; distance += Math.Max(step, 1e-6)) samples.Add(Flat(curve.GetPointAtDist(distance)));
    samples.Add(Flat(curve.EndPoint));

    var plane = new Plane(Point3d.Origin, Vector3d.ZAxis);
    foreach (var other in obstacles)
    {
      if (path.Extents is { } pathBox && other.Extents is { } otherBox && BoxGap(pathBox, otherBox) >= nearest) continue;
      // A crossing in plan is clearance 0.
      var crossings = new Point3dCollection();
      try { curve.IntersectWith(other.Curve, Intersect.OnBothOperands, plane, crossings, IntPtr.Zero, IntPtr.Zero); }
      catch (Exception) { /* some curve pairs can't be intersected: the samples still measure them */ }
      if (crossings.Count > 0)
      {
        yield return (0, other, crossings[0]);
        yield break; // nothing is nearer than a crossing
      }

      var least = double.MaxValue;
      var at = samples[0];
      foreach (var point in samples)
      {
        if (other.Extents is { } box && BoxDistance(box, point) >= least) continue;
        Point3d near;
        try { near = other.Curve.GetClosestPointTo(point, Vector3d.ZAxis, false); }
        catch (Exception) { continue; }
        var distance = Math.Sqrt(Math.Pow(near.X - point.X, 2) + Math.Pow(near.Y - point.Y, 2));
        if (distance < least) { least = distance; at = point; }
      }

      nearest = Math.Min(nearest, least);
      if (least < double.MaxValue) yield return (least, other, at);
    }
  }

  private static Point3d Flat(Point3d point) => new(point.X, point.Y, 0);

  /// <summary>The plan distance from a point to a box (0 inside it): no point of the box's curve can be nearer.</summary>
  private static double BoxDistance(Extents3d box, Point3d point)
  {
    var dx = Math.Max(Math.Max(box.MinPoint.X - point.X, 0), point.X - box.MaxPoint.X);
    var dy = Math.Max(Math.Max(box.MinPoint.Y - point.Y, 0), point.Y - box.MaxPoint.Y);
    return Math.Sqrt(dx * dx + dy * dy);
  }

  /// <summary>The plan distance between two boxes (0 when they overlap).</summary>
  private static double BoxGap(Extents3d a, Extents3d b)
  {
    var dx = Math.Max(Math.Max(b.MinPoint.X - a.MaxPoint.X, 0), a.MinPoint.X - b.MaxPoint.X);
    var dy = Math.Max(Math.Max(b.MinPoint.Y - a.MaxPoint.Y, 0), a.MinPoint.Y - b.MaxPoint.Y);
    return Math.Sqrt(dx * dx + dy * dy);
  }

  private static Extents3d? SafeExtents(AcEntity entity)
  {
    try { return entity.GeometricExtents; }
    catch (Exception) { return null; }
  }

  private static List<string>? ReadPatterns(JsonObject? parameters, string name)
  {
    var list = (PluginRuntime.GetParameter(parameters, name) as JsonArray)?
      .Select(node => node?.GetValue<string>()?.Trim()).Where(text => !string.IsNullOrEmpty(text)).Select(text => text!).ToList();
    return list is { Count: > 0 } ? list : null;
  }

  /// <summary>Layer names with * and ? as one case-insensitive pattern.</summary>
  private static Regex ToRegex(IEnumerable<string> patterns) =>
    new("^(" + string.Join("|", patterns.Select(pattern => Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", "."))) + ")$",
      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
