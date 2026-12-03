// SurfaceDeviationCommands.cs - the as-built check of civil3d_surface (action deviation_check,
// src/tools/domains/surfaceDomain.ts). JSON-RPC method: surfaceDeviationCheck, a read (CivilExecution.ReadAsync: main
// thread, no undo step). It compares what was built with the design: a built surface at given XY points, or survey
// shots (a COGO point group, read only - points are never changed - or a list of x, y, z) against the design surface.
// The statistics are DeviationMath.cs. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, SurfaceComparison.cs).
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>The as-built versus design deviation check.</summary>
public static class SurfaceDeviationCommands
{
  private const int MaxSamples = 20_000;

  /// <summary>
  /// surfaceDeviationCheck (read only): deviation = built minus design (positive above design) at each sample, against
  /// <c>tolerance</c> (required, drawing units, inclusive). <c>designSurface</c> (required) is the design; the built
  /// side is exactly one of <c>builtSurface</c> with <c>points</c> [{x, y}], <c>pointGroup</c> (each COGO point's own
  /// elevation), or <c>points</c> [{x, y, z}] (survey shots typed in). A sample outside a surface, or one Civil 3D
  /// can't read, is counted as missing with the reason, never as 0. Returns the counts, min / max / mean, mean absolute
  /// error, RMSE, standard deviation, whether every sample passed (null when some couldn't be paired) and the
  /// <c>worstCount</c> (default 20) largest deviations. Throws CIVIL3D.INVALID_INPUT for a bad combination or more than
  /// 20,000 samples, CIVIL3D.OBJECT_NOT_FOUND for an unknown surface or point group.
  /// </summary>
  public static Task<object?> SurfaceDeviationCheckAsync(JsonObject? parameters)
  {
    var designName = PluginRuntime.GetRequiredString(parameters, "designSurface");
    var builtName = PluginRuntime.GetOptionalString(parameters, "builtSurface");
    var groupName = PluginRuntime.GetOptionalString(parameters, "pointGroup");
    var points = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    var tolerance = PluginRuntime.GetRequiredDouble(parameters, "tolerance");
    var worstCount = PluginRuntime.GetOptionalInt(parameters, "worstCount") ?? 20;
    if (!double.IsFinite(tolerance) || tolerance < 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "tolerance must be a distance of 0 or more, in drawing units.");
    }

    // Exactly one: builtSurface (+ points), pointGroup (alone), or points (shots, alone).
    var valid = (builtName != null && groupName == null)
      || (groupName != null && builtName == null && points == null)
      || (builtName == null && groupName == null && points != null);
    if (!valid)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Give the built side one way: builtSurface with points [{x, y}], or pointGroup, or points [{x, y, z}] (survey shots).");
    }

    if (builtName != null && points == null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "builtSurface needs points [{x, y}] where the two surfaces are compared.");
    }

    if (builtName != null && string.Equals(builtName, designName, StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "designSurface and builtSurface must be two different surfaces.");
    }

    var typed = points == null ? new List<(string Label, double X, double Y, double? Z)>() : ReadPoints(points, needZ: builtName == null);

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var design = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, designName, OpenMode.ForRead);
      var built = builtName == null ? null : CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, builtName, OpenMode.ForRead);
      var warnings = new List<string>();
      foreach (var surface in new[] { design, built })
      {
        if (surface is { IsOutOfDate: true })
        {
          warnings.Add($"Surface '{surface.Name}' is out of date, so its elevations may not be current: rebuild it first for a trustworthy check.");
        }
      }

      var shots = typed;
      if (groupName != null)
      {
        var numbers = PointCommands.GetPointNumbersForGroup(civilDoc, transaction, groupName);
        shots = PointCommands.EnumeratePoints(civilDoc, transaction)
          .Where(point => numbers.Contains(point.PointNumber))
          .OrderBy(point => point.PointNumber)
          .Select(point => (point.PointNumber.ToString(System.Globalization.CultureInfo.InvariantCulture), point.Easting, point.Northing, (double?)point.Elevation))
          .ToList();
        if (shots.Count == 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Point group '{groupName}' has no points.");
        }
      }

      if (shots.Count > MaxSamples)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{shots.Count} samples is over the {MaxSamples} this check takes at once.");
      }

      var samples = new List<DeviationSample>(shots.Count);
      foreach (var (label, x, y, z) in shots)
      {
        var (designZ, designWhy) = ElevationAt(design, x, y);
        double? builtZ;
        string? builtWhy = null;
        if (built != null)
        {
          (builtZ, builtWhy) = ElevationAt(built, x, y);
        }
        else
        {
          builtZ = z is { } shot && double.IsFinite(shot) ? shot : null;
          if (builtZ == null) builtWhy = "the shot has no elevation";
        }

        var why = string.Join("; ", new[] { designWhy, builtWhy }.Where(reason => reason != null));
        samples.Add(new DeviationSample(label, x, y, designZ, builtZ, why.Length == 0 ? null : why));
      }

      var summary = DeviationMath.Summarize(samples, tolerance, Math.Clamp(worstCount, 0, 200));
      var missing = samples.Where(sample => !sample.Deviation.HasValue).Take(20)
        .Select(sample => new Dictionary<string, object?> { ["label"] = sample.Label, ["x"] = sample.X, ["y"] = sample.Y, ["reason"] = sample.MissingReason })
        .ToList();
      return new Dictionary<string, object?>
      {
        ["designSurface"] = design.Name,
        ["built"] = built != null ? $"surface {built.Name}" : groupName != null ? $"point group {groupName}" : "points given",
        ["convention"] = "deviation = built minus design (positive = above design); a sample passes when |deviation| <= tolerance",
        ["tolerance"] = tolerance,
        ["requested"] = summary.Requested,
        ["paired"] = summary.Paired,
        ["missing"] = summary.Missing,
        ["passed"] = summary.Passed,
        ["failed"] = summary.Failed,
        ["allWithinTolerance"] = summary.AllWithinTolerance,
        ["minimum"] = summary.Minimum,
        ["maximum"] = summary.Maximum,
        ["mean"] = summary.Mean,
        ["meanAbsoluteError"] = summary.MeanAbsolute,
        ["rmse"] = summary.Rmse,
        ["standardDeviation"] = summary.StandardDeviation,
        ["worst"] = summary.Worst.Select(sample => new Dictionary<string, object?>
        {
          ["label"] = sample.Label,
          ["x"] = sample.X,
          ["y"] = sample.Y,
          ["design"] = sample.Design,
          ["built"] = sample.Built,
          ["deviation"] = sample.Deviation,
          ["withinTolerance"] = Math.Abs(sample.Deviation!.Value) <= tolerance,
        }).ToList(),
        ["missingExamples"] = missing,
        ["warnings"] = warnings,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = "Statistics describe these samples only (each has equal weight); they say nothing about the surface between samples.",
      };
    });
  }

  /// <summary>The surface's elevation at (x, y), or null and why (outside the surface, or Civil 3D refused).</summary>
  private static (double? Elevation, string? Reason) ElevationAt(CivilSurface surface, double x, double y)
  {
    try
    {
      var z = surface.FindElevationAtXY(x, y);
      return double.IsFinite(z) ? (z, null) : (null, $"no elevation on {surface.Name}");
    }
    catch (Exception)
    {
      return (null, $"outside {surface.Name}");
    }
  }

  /// <summary>The points [{x, y[, z], label?}] as samples; z is required for survey shots. CIVIL3D.INVALID_INPUT names a bad point.</summary>
  private static List<(string Label, double X, double Y, double? Z)> ReadPoints(JsonArray points, bool needZ)
  {
    if (points.Count == 0 || points.Count > MaxSamples)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points must have 1 to {MaxSamples} entries.");
    }

    var result = new List<(string, double, double, double?)>(points.Count);
    for (var index = 0; index < points.Count; index++)
    {
      if (points[index] is not JsonObject point
        || !TryNumber(point["x"], out var x) || !TryNumber(point["y"], out var y))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{index}] needs finite x and y.");
      }

      double? z = TryNumber(point["z"], out var zValue) ? zValue : null;
      if (needZ && z == null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points[{index}] needs z: without builtSurface, the points are the built shots.");
      }

      var label = point["label"] is JsonValue labelValue && labelValue.TryGetValue<string>(out var text) ? text : (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
      result.Add((label, x, y, z));
    }

    return result;

    static bool TryNumber(JsonNode? node, out double value)
    {
      value = 0;
      return node is JsonValue json && json.TryGetValue(out value) && double.IsFinite(value);
    }
  }
}
