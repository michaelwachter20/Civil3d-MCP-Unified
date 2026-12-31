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
  /// side is exactly one of <c>builtSurface</c> with <c>points</c> [{x, y}] or with <c>gridSpacing</c> (a grid over where
  /// both surfaces are, optional <c>inset</c> from their extents' edges and <c>boundary</c> [{x, y}]; grid points off
  /// either surface are left out and counted, not reported missing), <c>pointGroup</c> (each COGO point's own
  /// elevation), <c>pointsFile</c> with <c>pointsFormat</c> (a survey text file, only read: no COGO point is made), or
  /// <c>points</c> [{x, y, z}] (survey shots typed in). <c>tolerances</c> also counts pass and fail against each of
  /// several limits (<c>byTolerance</c>). A sample outside a surface, or one Civil 3D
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
    var pointsFile = PluginRuntime.GetOptionalString(parameters, "pointsFile");
    var pointsFormat = PluginRuntime.GetOptionalString(parameters, "pointsFormat");
    var tolerance = PluginRuntime.GetRequiredDouble(parameters, "tolerance");
    var worstCount = PluginRuntime.GetOptionalInt(parameters, "worstCount") ?? 20;
    var gridSpacing = PluginRuntime.GetOptionalDouble(parameters, "gridSpacing");
    var inset = PluginRuntime.GetOptionalDouble(parameters, "inset") ?? 0;
    var boundary = PluginRuntime.GetParameter(parameters, "boundary") is JsonArray boundaryNode
      ? ReadPoints(boundaryNode, needZ: false).Select(point => (point.X, point.Y)).ToList()
      : null;
    if (gridSpacing.HasValue && (builtName == null || points != null))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "gridSpacing goes with builtSurface instead of points: the grid is where both surfaces are compared.");
    }

    if (gridSpacing is <= 0 || inset < 0 || boundary is { Count: < 3 })
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "gridSpacing must be above 0, inset 0 or more, and boundary at least 3 points {x, y}.");
    }
    if (!double.IsFinite(tolerance) || tolerance < 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "tolerance must be a distance of 0 or more, in drawing units.");
    }

    if (pointsFile == null != (pointsFormat == null))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "pointsFile and pointsFormat go together: the format (pnezd, penz, xyzd or xyz) says which column is the northing.");
    }

    // Exactly one: builtSurface (+ points), pointGroup, pointsFile or points (shots), each alone.
    var valid = (builtName != null && groupName == null && pointsFile == null)
      || (groupName != null && builtName == null && points == null && pointsFile == null)
      || (pointsFile != null && builtName == null && groupName == null && points == null)
      || (builtName == null && groupName == null && pointsFile == null && points != null);
    if (!valid)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Give the built side one way: builtSurface with points [{x, y}], or pointGroup, or pointsFile with pointsFormat, or points [{x, y, z}] (survey shots).");
    }

    if (builtName != null && points == null && gridSpacing == null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "builtSurface needs points [{x, y}] where the two surfaces are compared, or gridSpacing for a grid over where both are.");
    }

    if (builtName != null && string.Equals(builtName, designName, StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "designSurface and builtSurface must be two different surfaces.");
    }

    var limits = (PluginRuntime.GetParameter(parameters, "tolerances") as JsonArray)?
      .Select((node, index) => node is JsonValue value && value.TryGetValue<double>(out var limit) && double.IsFinite(limit) && limit >= 0
        ? limit : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"tolerances[{index}] must be a distance of 0 or more, in drawing units."))
      .Distinct().OrderBy(limit => limit).ToList();
    var typed = pointsFile != null ? ReadPointsFile(pointsFile, pointsFormat!)
      : points == null ? new List<(string Label, double X, double Y, double? Z)>() : ReadPoints(points, needZ: builtName == null);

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

      Dictionary<string, object?>? grid = null;
      if (built != null && gridSpacing.HasValue)
      {
        (double, double, double, double) Extents(CivilSurface surface)
        {
          var general = surface.GetGeneralProperties();
          return (general.MinimumCoordinateX, general.MinimumCoordinateY, general.MaximumCoordinateX, general.MaximumCoordinateY);
        }

        var (cells, reason) = DeviationMath.Grid(Extents(design), Extents(built), gridSpacing.Value, inset, boundary, MaxSamples);
        if (cells == null)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No grid: {reason}.");
        }

        shots = cells.Select((cell, index) => ((index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), cell.X, cell.Y, (double?)null)).ToList();
        grid = new Dictionary<string, object?> { ["spacing"] = gridSpacing.Value, ["inset"] = inset, ["boundary"] = boundary != null, ["gridPoints"] = cells.Count };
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

      // On a grid, points off either surface (holes, ragged outlines) aren't samples: they are left out and counted.
      if (grid != null)
      {
        grid["offSurface"] = samples.RemoveAll(sample => !sample.Deviation.HasValue);
        if (samples.Count == 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "No grid point is on both surfaces: check the boundary, inset and gridSpacing.");
        }
      }

      var summary = DeviationMath.Summarize(samples, tolerance, Math.Clamp(worstCount, 0, 200));
      var missing = samples.Where(sample => !sample.Deviation.HasValue).Take(20)
        .Select(sample => new Dictionary<string, object?> { ["label"] = sample.Label, ["x"] = sample.X, ["y"] = sample.Y, ["reason"] = sample.MissingReason })
        .ToList();
      return new Dictionary<string, object?>
      {
        ["designSurface"] = design.Name,
        ["built"] = built != null ? $"surface {built.Name}" : groupName != null ? $"point group {groupName}" : pointsFile != null ? $"file {Path.GetFileName(pointsFile)} ({pointsFormat})" : "points given",
        ["grid"] = grid,
        ["convention"] = "deviation = built minus design (positive = above design); a sample passes when |deviation| <= tolerance",
        ["tolerance"] = tolerance,
        ["requested"] = summary.Requested,
        ["paired"] = summary.Paired,
        ["missing"] = summary.Missing,
        ["passed"] = summary.Passed,
        ["failed"] = summary.Failed,
        ["allWithinTolerance"] = summary.AllWithinTolerance,
        ["byTolerance"] = limits?.Select(limit => DeviationMath.Counts(samples, limit)).Select(count => new Dictionary<string, object?>
        {
          ["tolerance"] = count.Tolerance,
          ["passed"] = count.Passed,
          ["failed"] = count.Failed,
          ["percentPassed"] = count.PercentPassed,
        }).ToList(),
        ["minimum"] = summary.Minimum,
        ["maximum"] = summary.Maximum,
        ["mean"] = summary.Mean,
        ["meanAbsoluteError"] = summary.MeanAbsolute,
        ["rmse"] = summary.Rmse,
        ["standardDeviation"] = summary.StandardDeviation,
        // 95 % of paired samples are within percentile95Absolute; accuracy95 is 1.96 x RMSE (NSSDA / ASPRS vertical).
        ["accuracy95"] = summary.Accuracy95,
        ["percentile95Absolute"] = summary.Percentile95Absolute,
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

  /// <summary>
  /// The shots of a text file, read with PointText.Parse (dot decimals); one heading line without any digit is skipped.
  /// The file must be inside the import folders (FileBoundary). CIVIL3D.INVALID_INPUT names a line that doesn't fit.
  /// Ideas for a file and several tolerances: the 2026-12-10 review of an as-built research server.
  /// </summary>
  private static List<(string Label, double X, double Y, double? Z)> ReadPointsFile(string file, string format)
  {
    var path = FileBoundary.ResolveImportPath(file, ".txt", ".csv", ".pnt", ".xyz", ".nez", ".prn", ".asc", ".dat");
    if (new FileInfo(path).Length > 20_000_000)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{Path.GetFileName(path)} is over 20 MB, far more than the {MaxSamples} shots this check takes.");
    }

    var text = File.ReadAllText(path);
    var firstLine = text.TrimStart().Split('\n')[0];
    if (firstLine.Length > 0 && !firstLine.Any(char.IsAsciiDigit)) text = text.TrimStart()[firstLine.Length..];
    var shots = PointText.Parse(text, format).Take(MaxSamples + 1)
      .Select((point, index) => (point.Number?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), point.X, point.Y, (double?)point.Z))
      .ToList();
    return shots.Count > 0 ? shots : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{Path.GetFileName(path)} has no points in it.");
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
