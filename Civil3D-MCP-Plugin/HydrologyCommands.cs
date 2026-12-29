// Surface-sampling hydrology: flow path, low point, watershed and catchment-area estimates, Rational runoff, and three
// workflows that chain them with DetentionCommands and PipeHydraulicsCommands.
// JSON-RPC methods (CommandDispatcher): listHydrologyCapabilities, traceHydrologyFlowPath, findHydrologyLowPoint,
// estimateHydrologyRunoff, delineateWatershed, calculateCatchmentArea, watershedRunoffWorkflow,
// runoffDetentionWorkflow, runoffPipeWorkflow. Called by src/tools/domains/hydrologyDomain.ts (civil3d_hydrology) and
// surfaceDomain.ts (its drainage_workflow).
// Surface reads are CivilExecution.ReadAsync (no undo step); runoff and the capability list are pure arithmetic. The
// workflows run each step as its own request on the host queue, not one transaction; the detention stage-storage step
// measures inside an uncommitted transaction (MeasureAsync). Nothing here changes the drawing. Elevations come from a
// late-bound surface call through CivilObjectUtils. No file access.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods behind civil3d_hydrology's surface-based actions (src/tools/domains/hydrologyDomain.ts): flow-path
/// tracing, low point, Rational Method runoff, watershed and catchment-area estimates, and three workflows that chain
/// them with detention sizing (DetentionCommands) or pipe hydraulics (PipeHydraulicsCommands). Catchment objects,
/// time of concentration and SSA live in their own classes.
///
/// Everything here is computed by sampling the surface (FindElevationAtXY) rather than with Civil 3D's own
/// watershed or catchment tools, so results are approximations whose quality depends on the step and grid spacing.
/// Nothing in this class changes the drawing. The grid methods trace a flow path from every grid point, so a small
/// spacing over a large area can run for a long time inside the host queue.
/// </summary>
public static class HydrologyCommands
{
  /// <summary>A static list of the hydrology operations and notes on their limits; doesn't touch the drawing.</summary>
  public static Task<object?> ListHydrologyCapabilitiesAsync()
  {
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["domain"] = "hydrology",
      ["operations"] = new List<Dictionary<string, object?>>()
      {
        new()
        {
          ["name"] = "list_capabilities",
          ["status"] = "implemented",
          ["description"] = "Lists currently supported hydrology-domain operations in the plugin.",
        },
        new()
        {
          ["name"] = "trace_flow_path",
          ["status"] = "implemented",
          ["description"] = "Traces a downhill flow path over a surface by iteratively following the steepest sampled descent.",
        },
        new()
        {
          ["name"] = "find_low_point",
          ["status"] = "implemented",
          ["description"] = "Approximates the lowest point on a surface by sampling its extents on a regular grid.",
        },
        new()
        {
          ["name"] = "delineate_watershed",
          ["status"] = "implemented",
          ["description"] = "Delineates a watershed boundary by tracing flow paths from perimeter points to determine contributing area to an outlet point.",
        },
        new()
        {
          ["name"] = "calculate_catchment_area",
          ["status"] = "implemented",
          ["description"] = "Calculates the catchment area for a given outlet point by analyzing surface drainage patterns.",
        },
        new()
        {
          ["name"] = "estimate_runoff",
          ["status"] = "implemented",
          ["description"] = "Estimates peak runoff with the Rational Method using user-provided drainage area, runoff coefficient, and rainfall intensity.",
        },
        new()
        {
          ["name"] = "list_catchment_groups",
          ["status"] = "implemented",
          ["description"] = "Lists Civil 3D catchment groups available in the active drawing.",
        },
        new()
        {
          ["name"] = "get_catchment_group",
          ["status"] = "implemented",
          ["description"] = "Gets a detailed summary for a specific catchment group.",
        },
        new()
        {
          ["name"] = "list_catchments",
          ["status"] = "implemented",
          ["description"] = "Lists catchments in the active drawing together with their containing groups.",
        },
        new()
        {
          ["name"] = "get_catchment_properties",
          ["status"] = "implemented",
          ["description"] = "Reads detailed properties for a specific catchment.",
        },
        new()
        {
          ["name"] = "set_catchment_properties",
          ["status"] = "implemented",
          ["description"] = "Updates supported catchment properties such as runoff coefficient, Manning's coefficient, curve number, description, or name.",
        },
        new()
        {
          ["name"] = "copy_catchment_to_group",
          ["status"] = "implemented",
          ["description"] = "Copies a catchment into another catchment group.",
        },
        new()
        {
          ["name"] = "get_catchment_flow_path",
          ["status"] = "implemented",
          ["description"] = "Returns the stored flow path geometry for a catchment when available.",
        },
        new()
        {
          ["name"] = "get_catchment_boundary",
          ["status"] = "implemented",
          ["description"] = "Returns the stored boundary geometry for a catchment when available.",
        },
        new()
        {
          ["name"] = "list_tc_methods",
          ["status"] = "implemented",
          ["description"] = "Lists supported time-of-concentration methods and their required inputs.",
        },
        new()
        {
          ["name"] = "calculate_tc",
          ["status"] = "implemented",
          ["description"] = "Calculates time of concentration using supported hydrology formulas such as Kirpich, TR-55, FAA, and NRCS lag.",
        },
        new()
        {
          ["name"] = "generate_hydrograph",
          ["status"] = "implemented",
          ["description"] = "Generates supported hydrograph outputs from drainage area, runoff depth, and time of concentration inputs.",
        },
        new()
        {
          ["name"] = "list_ssa_capabilities",
          ["status"] = "implemented",
          ["description"] = "Lists supported Storm and Sanitary Analysis interoperability actions.",
        },
        new()
        {
          ["name"] = "export_stm",
          ["status"] = "implemented",
          ["description"] = "Exports a pipe network to a Hydraflow Storm Sewers .STM file, through Civil 3D's own dialog.",
        },
        new()
        {
          ["name"] = "import_stm",
          ["status"] = "implemented",
          ["description"] = "Imports Hydraflow Storm Sewers results from an .STM file, through Civil 3D's own dialog.",
        },
        new()
        {
          ["name"] = "open_storm_sanitary_analysis",
          ["status"] = "implemented",
          ["description"] = "Runs Analyze Gravity Network, Civil 3D's own hydraulic analysis window (it can resize pipes and change inverts).",
        },
        new()
        {
          ["name"] = "watershed_runoff_workflow",
          ["status"] = "implemented",
          ["description"] = "Runs a combined low-point, watershed, catchment-area, and Rational Method runoff workflow.",
        },
        new()
        {
          ["name"] = "runoff_detention_workflow",
          ["status"] = "implemented",
          ["description"] = "Runs a combined runoff-to-detention sizing workflow and can optionally generate stage-storage output.",
        },
        new()
        {
          ["name"] = "runoff_pipe_workflow",
          ["status"] = "implemented",
          ["description"] = "Runs a combined runoff-to-pipe-network workflow including HGL and hydraulic capacity analysis.",
        },
      },
      ["notes"] = new List<string>
      {
        "Surface tracing tools operate on sampled Civil 3D surface data and return approximate drainage behavior suitable for engineering workflows, not regulatory certification by themselves.",
        "Catchment, Tc, SSA, detention, and pipe-network actions are exposed through the hydrology domain even when their underlying implementation lives in specialized helper command classes.",
        "Hydrology workflow actions are now available as native plugin entry points that orchestrate the implemented lower-level commands and return combined results.",
      },
    });
  }

  /// <summary>
  /// Follows water downhill on surface <c>surfaceName</c> from (<c>x</c>, <c>y</c>): each step moves
  /// <c>stepDistance</c> (default 5) toward the lowest of eight compass directions that is lower than the current
  /// point, for at most <c>maxSteps</c> (default 100). <c>status</c> says why it stopped: stopped_flat (no lower
  /// neighbour at the start), stopped_local_minimum (a pit) or max_steps_reached; "complete" is only the initial
  /// value and isn't returned for any maxSteps above zero. Read only. CIVIL3D.INVALID_INPUT for a non-positive step or
  /// maxSteps, CIVIL3D.OBJECT_NOT_FOUND for an unknown surface; a start point off the surface fails with Civil 3D's
  /// own error (not caught here).
  /// </summary>
  public static Task<object?> TraceFlowPathAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");
    var stepDistance = PluginRuntime.GetOptionalDouble(parameters, "stepDistance") ?? 5d;
    var maxSteps = PluginRuntime.GetOptionalInt(parameters, "maxSteps") ?? 100;

    if (stepDistance <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "traceHydrologyFlowPath requires a positive stepDistance.");
    }

    if (maxSteps <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "traceHydrologyFlowPath requires maxSteps greater than zero.");
    }

    // Capped, and the loop can be cancelled: an unbounded maxSteps ran on Civil 3D's main thread with no way out
    // (plugin audit 2026-12-10).
    if (maxSteps > 10_000)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"maxSteps {maxSteps} is over the 10,000 one trace takes; use a larger stepDistance.");
    }

    // Taken here: the main-thread callback doesn't see the request's context.
    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead);
      var points = new List<Dictionary<string, object?>>();
      var currentX = x;
      var currentY = y;
      var currentElevation = GetSurfaceElevation(surface, currentX, currentY);
      var startElevation = currentElevation;
      points.Add(ToHydrologyPoint(currentX, currentY, currentElevation));

      var status = "complete";
      var stepCount = 0;

      for (var stepIndex = 0; stepIndex < maxSteps; stepIndex++)
      {
        cancellation.ThrowIfCancellationRequested();
        var nextPoint = FindSteepestDescentPoint(surface, currentX, currentY, currentElevation, stepDistance);
        if (nextPoint == null)
        {
          status = stepIndex == 0 ? "stopped_flat" : "stopped_local_minimum";
          break;
        }

        currentX = nextPoint.X;
        currentY = nextPoint.Y;
        currentElevation = nextPoint.Elevation;
        points.Add(ToHydrologyPoint(currentX, currentY, currentElevation));
        stepCount++;

        if (stepIndex == maxSteps - 1)
        {
          status = "max_steps_reached";
        }
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["status"] = status,
        ["stepDistance"] = stepDistance,
        ["stepCount"] = stepCount,
        ["totalDistance"] = stepCount * stepDistance,
        ["dropElevation"] = startElevation - currentElevation,
        ["startPoint"] = points.First(),
        ["endPoint"] = points.Last(),
        ["points"] = points,
        ["units"] = new Dictionary<string, object?>
        {
          ["horizontal"] = CivilObjectUtils.LinearUnits(database),
          ["vertical"] = CivilObjectUtils.LinearUnits(database),
        },
      };
    });
  }

  /// <summary>The lowest elevation found by sampling surface <c>surfaceName</c> on a grid of <c>sampleSpacing</c>
  /// (default 25) over its extents. A grid sample, so the true low point can lie between samples. Read only; stops
  /// when the request is cancelled. CIVIL3D.INVALID_INPUT for a non-positive spacing or more than
  /// <see cref="MaxLowPointSamples"/> samples, CIVIL3D.TRANSACTION_FAILED when extents or every sample are
  /// unavailable.</summary>
  public static Task<object?> FindLowPointAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var sampleSpacing = PluginRuntime.GetOptionalDouble(parameters, "sampleSpacing") ?? 25d;

    if (sampleSpacing <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "findHydrologyLowPoint requires a positive sampleSpacing.");
    }

    // Taken here: the main-thread callback doesn't see the request's context.
    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead);
      var extents = CivilObjectUtils.GetPropertyValue<Extents3d?>(surface, "GeometricExtents");
      if (!extents.HasValue)
      {
        throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Surface extents are not available for surface '{surface.Name}'.");
      }

      RequireGridSize(extents.Value.MaxPoint.X - extents.Value.MinPoint.X, extents.Value.MaxPoint.Y - extents.Value.MinPoint.Y,
        sampleSpacing, "sampleSpacing", $"surface '{surface.Name}'", MaxLowPointSamples);

      FlowPoint? bestPoint = null;
      var sampledPointCount = 0;

      for (var sampleX = extents.Value.MinPoint.X; sampleX <= extents.Value.MaxPoint.X; sampleX += sampleSpacing)
      {
        cancellation.ThrowIfCancellationRequested();
        for (var sampleY = extents.Value.MinPoint.Y; sampleY <= extents.Value.MaxPoint.Y; sampleY += sampleSpacing)
        {
          double elevation;
          try
          {
            elevation = GetSurfaceElevation(surface, sampleX, sampleY);
          }
          catch
          {
            continue;
          }

          sampledPointCount++;
          if (bestPoint == null || elevation < bestPoint.Elevation)
          {
            bestPoint = new FlowPoint(sampleX, sampleY, elevation);
          }
        }
      }

      if (bestPoint == null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Unable to sample a valid low point on surface '{surface.Name}'.");
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["sampleSpacing"] = sampleSpacing,
        ["sampledPointCount"] = sampledPointCount,
        ["lowPoint"] = ToHydrologyPoint(bestPoint.X, bestPoint.Y, bestPoint.Elevation),
        ["units"] = new Dictionary<string, object?>
        {
          ["horizontal"] = CivilObjectUtils.LinearUnits(database),
          ["vertical"] = CivilObjectUtils.LinearUnits(database),
        },
      };
    });
  }

  /// <summary>
  /// Peak runoff by the Rational Method, Q = C i A, from <c>drainageArea</c> (acres or hectares),
  /// <c>runoffCoefficient</c> (0 to 1) and <c>rainfallIntensity</c> (in/hr or mm/hr). Returns both cfs (C i A with
  /// acres and in/hr, the usual 1.008 factor taken as 1) and m3/s (C i A / 360 with hectares and mm/hr). Pure
  /// arithmetic: it doesn't use the drawing or the host queue. <c>areaUnits</c> must be acres or hectares and
  /// <c>intensityUnits</c> in_per_hr or mm_per_hr; anything else, a non-positive area or intensity, or C outside 0-1 is
  /// CIVIL3D.INVALID_INPUT.
  /// </summary>
  public static Task<object?> EstimateRunoffAsync(JsonObject? parameters)
  {
    var drainageArea = PluginRuntime.GetRequiredDouble(parameters, "drainageArea");
    var runoffCoefficient = PluginRuntime.GetRequiredDouble(parameters, "runoffCoefficient");
    var rainfallIntensity = PluginRuntime.GetRequiredDouble(parameters, "rainfallIntensity");
    var areaUnits = PluginRuntime.GetRequiredString(parameters, "areaUnits");
    var intensityUnits = PluginRuntime.GetRequiredString(parameters, "intensityUnits");

    if (drainageArea <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "estimateHydrologyRunoff requires a positive drainageArea.");
    }

    if (runoffCoefficient < 0 || runoffCoefficient > 1)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "estimateHydrologyRunoff requires runoffCoefficient between 0 and 1.");
    }

    if (rainfallIntensity <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "estimateHydrologyRunoff requires a positive rainfallIntensity.");
    }

    var drainageAreaAcres = areaUnits switch
    {
      "acres" => drainageArea,
      "hectares" => drainageArea * 2.471053814671653,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "estimateHydrologyRunoff requires areaUnits to be 'acres' or 'hectares'."),
    };

    var drainageAreaHectares = areaUnits switch
    {
      "acres" => drainageArea * 0.40468564224,
      "hectares" => drainageArea,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "estimateHydrologyRunoff requires areaUnits to be 'acres' or 'hectares'."),
    };

    var rainfallIntensityInPerHr = intensityUnits switch
    {
      "in_per_hr" => rainfallIntensity,
      "mm_per_hr" => rainfallIntensity / 25.4,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "estimateHydrologyRunoff requires intensityUnits to be 'in_per_hr' or 'mm_per_hr'."),
    };

    var rainfallIntensityMmPerHr = intensityUnits switch
    {
      "in_per_hr" => rainfallIntensity * 25.4,
      "mm_per_hr" => rainfallIntensity,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "estimateHydrologyRunoff requires intensityUnits to be 'in_per_hr' or 'mm_per_hr'."),
    };

    var runoffRateCfs = runoffCoefficient * rainfallIntensityInPerHr * drainageAreaAcres;
    var runoffRateCubicMetersPerSecond = runoffCoefficient * rainfallIntensityMmPerHr * drainageAreaHectares / 360d;

    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["method"] = "rational",
      ["drainageArea"] = drainageArea,
      ["runoffCoefficient"] = runoffCoefficient,
      ["rainfallIntensity"] = rainfallIntensity,
      ["areaUnits"] = areaUnits,
      ["intensityUnits"] = intensityUnits,
      ["runoffRate"] = new Dictionary<string, object?>
      {
        ["cfs"] = runoffRateCfs,
        ["cubicMetersPerSecond"] = runoffRateCubicMetersPerSecond,
      },
      ["normalizedInputs"] = new Dictionary<string, object?>
      {
        ["drainageAreaAcres"] = drainageAreaAcres,
        ["drainageAreaHectares"] = drainageAreaHectares,
        ["rainfallIntensityInPerHr"] = rainfallIntensityInPerHr,
        ["rainfallIntensityMmPerHr"] = rainfallIntensityMmPerHr,
      },
    });
  }

  /// <summary>A point as the hydrology answer shape {x, y, elevation}.</summary>
  private static Dictionary<string, object?> ToHydrologyPoint(double x, double y, double elevation)
  {
    return new Dictionary<string, object?>
    {
      ["x"] = x,
      ["y"] = y,
      ["elevation"] = elevation,
    };
  }

  /// <summary>The lowest of the eight points one step away (every 45 degrees) that is lower than here, or null at a
  /// flat spot or pit; points off the surface are ignored.</summary>
  private static FlowPoint? FindSteepestDescentPoint(CivilSurface surface, double x, double y, double currentElevation, double stepDistance)
  {
    FlowPoint? bestPoint = null;
    double[] directions = [0, 45, 90, 135, 180, 225, 270, 315];

    foreach (var angleDegrees in directions)
    {
      var angleRadians = Math.PI * angleDegrees / 180d;
      var candidateX = x + Math.Cos(angleRadians) * stepDistance;
      var candidateY = y + Math.Sin(angleRadians) * stepDistance;
      double candidateElevation;

      try
      {
        candidateElevation = GetSurfaceElevation(surface, candidateX, candidateY);
      }
      catch
      {
        continue;
      }

      if (candidateElevation >= currentElevation - 1e-6)
      {
        continue;
      }

      if (bestPoint == null || candidateElevation < bestPoint.Elevation)
      {
        bestPoint = new FlowPoint(candidateX, candidateY, candidateElevation);
      }
    }

    return bestPoint;
  }

  /// <summary>Surface elevation at a point through CivilObjectUtils' late-bound call, trying FindElevationAtXY then
  /// GetElevationAtXY so a renamed API member doesn't break every hydrology method. A point off the surface throws
  /// from inside the call (callers catch it); CIVIL3D.TRANSACTION_FAILED when neither method exists.</summary>
  private static double GetSurfaceElevation(CivilSurface surface, double x, double y)
  {
    foreach (var methodName in new[] { "FindElevationAtXY", "GetElevationAtXY" })
    {
      var value = CivilObjectUtils.InvokeMethod(surface, methodName, x, y);
      if (value != null)
      {
        return Convert.ToDouble(value);
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Surface elevation API is not available for surface '{surface.Name}'.");
  }

  private sealed record FlowPoint(double X, double Y, double Elevation);

  /// <summary>The most grid points findHydrologyLowPoint samples (one elevation each).</summary>
  private const int MaxLowPointSamples = 1_000_000;

  /// <summary>The most grid points delineateWatershed and calculateCatchmentArea trace downhill (each up to hundreds of
  /// elevation reads on Civil 3D's main thread).</summary>
  private const int MaxTracedCells = 20_000;

  /// <summary>
  /// Refuses a grid of more than <paramref name="max"/> points over <paramref name="width"/> x <paramref name="height"/>
  /// at <paramref name="spacing"/> (CIVIL3D.INVALID_INPUT naming the spacing to raise). 2026-12-03 review: the grids
  /// had no limit and no way to stop, so a small spacing held Civil 3D's main thread for as long as it took; the loops
  /// now also stop when the request is cancelled.
  /// </summary>
  private static void RequireGridSize(double width, double height, double spacing, string spacingName, string over, int max)
  {
    var points = (Math.Floor(Math.Max(0, width) / spacing) + 1) * (Math.Floor(Math.Max(0, height) / spacing) + 1);
    if (points > max)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"{spacingName} {spacing} gives about {points:0} grid points over {over}, more than {max}: use a larger {spacingName} (or a smaller area).");
    }
  }

  /// <summary>
  /// Approximate watershed of an outlet (<c>outletX</c>, <c>outletY</c>) on surface <c>surfaceName</c>: every point of a
  /// <c>gridSpacing</c> grid (default 10) in a square of half-width <c>searchRadius</c> (default 100) around the outlet
  /// is traced downhill, and points whose path ends near the outlet contribute. The boundary is the convex hull of
  /// those points, so <c>approximateArea</c> overstates a watershed with a concave outline, and nothing beyond the
  /// search square is found. Read only; stops when the request is cancelled. CIVIL3D.INVALID_INPUT for a non-positive
  /// spacing or radius, or more than <see cref="MaxTracedCells"/> grid points,
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown surface. <c>note</c> says when the watershed runs past the search square.
  /// </summary>
  public static Task<object?> DelineateWatershedAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var outletX = PluginRuntime.GetRequiredDouble(parameters, "outletX");
    var outletY = PluginRuntime.GetRequiredDouble(parameters, "outletY");
    var gridSpacing = PluginRuntime.GetOptionalDouble(parameters, "gridSpacing") ?? 10d;
    var searchRadius = PluginRuntime.GetOptionalDouble(parameters, "searchRadius") ?? 100d;

    if (gridSpacing <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "delineateWatershed requires a positive gridSpacing.");
    }

    if (searchRadius <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "delineateWatershed requires a positive searchRadius.");
    }

    RequireGridSize(2 * searchRadius, 2 * searchRadius, gridSpacing, "gridSpacing", $"a search square of half-width {searchRadius}", MaxTracedCells);
    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead);
      var outletElevation = GetSurfaceElevation(surface, outletX, outletY);
      
      var watershedPoints = new List<Dictionary<string, object?>>();
      var contributingPoints = new HashSet<(double x, double y)>();
      var unfinished = 0;

      var minX = outletX - searchRadius;
      var maxX = outletX + searchRadius;
      var minY = outletY - searchRadius;
      var maxY = outletY + searchRadius;

      for (var testX = minX; testX <= maxX; testX += gridSpacing)
      {
        cancellation.ThrowIfCancellationRequested();
        for (var testY = minY; testY <= maxY; testY += gridSpacing)
        {
          // No "already tested" check: the two loops never visit a point twice, and the rounded key (halves to even)
          // made neighbouring columns share one, so about half the grid was skipped for some outlet coordinates
          // (plugin audit 2026-12-10).

          double testElevation;
          try
          {
            testElevation = GetSurfaceElevation(surface, testX, testY);
          }
          catch
          {
            continue;
          }

          var flowPath = TraceFlowToOutlet(surface, testX, testY, outletX, outletY, gridSpacing * 0.5, 500);
          if (flowPath.ReachesOutlet)
          {
            contributingPoints.Add((testX, testY));
          }
          else if (flowPath.Steps >= 500)
          {
            unfinished++;
          }
        }
      }

      foreach (var point in contributingPoints)
      {
        double elevation;
        try
        {
          elevation = GetSurfaceElevation(surface, point.x, point.y);
        }
        catch
        {
          elevation = 0;
        }
        watershedPoints.Add(ToHydrologyPoint(point.x, point.y, elevation));
      }

      var boundaryPoints = ComputeConvexHull(contributingPoints.ToList());
      var boundaryCoordinates = boundaryPoints.Select(p => ToHydrologyPoint(p.x, p.y, GetSurfaceElevation(surface, p.x, p.y))).ToList();

      var area = CalculatePolygonArea(boundaryPoints);

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["outletPoint"] = ToHydrologyPoint(outletX, outletY, outletElevation),
        ["gridSpacing"] = gridSpacing,
        ["searchRadius"] = searchRadius,
        ["contributingPointCount"] = contributingPoints.Count,
        ["boundaryPoints"] = boundaryCoordinates,
        ["approximateArea"] = area,
        ["note"] = CutShortNote(surface, contributingPoints, outletX, outletY, searchRadius, gridSpacing, unfinished, "searchRadius", "gridSpacing", "watershed"),
        ["units"] = new Dictionary<string, object?>
        {
          ["horizontal"] = CivilObjectUtils.LinearUnits(database),
          ["vertical"] = CivilObjectUtils.LinearUnits(database),
          ["area"] = $"{CivilObjectUtils.LinearUnits(database)}²",
        },
      };
    });
  }

  /// <summary>
  /// Catchment area of an outlet as the number of contributing grid cells times the cell area: the same tracing as
  /// DelineateWatershedAsync on a <c>sampleSpacing</c> grid (default 15) within <c>maxDistance</c> (default 200) of the
  /// outlet, plus the contributing points' elevation range. Counting cells gives a better area than the watershed's
  /// convex hull; the area is in drawing units squared. <c>note</c> says when the catchment runs past
  /// <c>maxDistance</c>, so the area is too small. Read only; stops when the request is cancelled.
  /// CIVIL3D.INVALID_INPUT for a non-positive spacing or distance, or more than <see cref="MaxTracedCells"/> grid points, CIVIL3D.OBJECT_NOT_FOUND for an unknown surface.
  /// </summary>
  public static Task<object?> CalculateCatchmentAreaAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var outletX = PluginRuntime.GetRequiredDouble(parameters, "outletX");
    var outletY = PluginRuntime.GetRequiredDouble(parameters, "outletY");
    var sampleSpacing = PluginRuntime.GetOptionalDouble(parameters, "sampleSpacing") ?? 15d;
    var maxDistance = PluginRuntime.GetOptionalDouble(parameters, "maxDistance") ?? 200d;

    if (sampleSpacing <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "calculateCatchmentArea requires a positive sampleSpacing.");
    }

    if (maxDistance <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "calculateCatchmentArea requires a positive maxDistance.");
    }

    RequireGridSize(2 * maxDistance, 2 * maxDistance, sampleSpacing, "sampleSpacing", $"a square of half-width {maxDistance}", MaxTracedCells);
    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead);
      var outletElevation = GetSurfaceElevation(surface, outletX, outletY);

      var contributingCells = new List<(double x, double y, double elevation)>();
      var unfinished = 0;
      var minX = outletX - maxDistance;
      var maxX = outletX + maxDistance;
      var minY = outletY - maxDistance;
      var maxY = outletY + maxDistance;

      for (var sampleX = minX; sampleX <= maxX; sampleX += sampleSpacing)
      {
        cancellation.ThrowIfCancellationRequested();
        for (var sampleY = minY; sampleY <= maxY; sampleY += sampleSpacing)
        {
          double elevation;
          try
          {
            elevation = GetSurfaceElevation(surface, sampleX, sampleY);
          }
          catch
          {
            continue;
          }

          var flowResult = TraceFlowToOutlet(surface, sampleX, sampleY, outletX, outletY, sampleSpacing * 0.5, 300);
          if (flowResult.ReachesOutlet)
          {
            contributingCells.Add((sampleX, sampleY, elevation));
          }
          else if (flowResult.Steps >= 300)
          {
            unfinished++;
          }
        }
      }

      var cellArea = sampleSpacing * sampleSpacing;
      var totalArea = contributingCells.Count * cellArea;

      var elevations = contributingCells.Select(c => c.elevation).ToList();
      var avgElevation = elevations.Any() ? elevations.Average() : outletElevation;
      var maxElevation = elevations.Any() ? elevations.Max() : outletElevation;
      var minElevation = elevations.Any() ? elevations.Min() : outletElevation;

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["outletPoint"] = ToHydrologyPoint(outletX, outletY, outletElevation),
        ["sampleSpacing"] = sampleSpacing,
        ["maxDistance"] = maxDistance,
        ["contributingCellCount"] = contributingCells.Count,
        ["catchmentArea"] = totalArea,
        ["note"] = CutShortNote(surface, contributingCells.Select(cell => (cell.x, cell.y)), outletX, outletY, maxDistance, sampleSpacing, unfinished, "maxDistance", "sampleSpacing", "catchment"),
        ["elevationStatistics"] = new Dictionary<string, object?>
        {
          ["minimum"] = minElevation,
          ["maximum"] = maxElevation,
          ["average"] = avgElevation,
          ["relief"] = maxElevation - minElevation,
        },
        ["units"] = new Dictionary<string, object?>
        {
          ["horizontal"] = CivilObjectUtils.LinearUnits(database),
          ["vertical"] = CivilObjectUtils.LinearUnits(database),
          ["area"] = $"{CivilObjectUtils.LinearUnits(database)}²",
        },
      };
    });
  }

  /// <summary>
  /// Says when a traced catchment is cut short, or null: a cell that drains to the outlet lies on the edge of the search
  /// square with surface beyond it, so the ground outside may drain here too; or a path was still running downhill at the
  /// step limit. Either way the area is too small, and the answer didn't say so (audit 2026-12-22).
  /// </summary>
  private static string? CutShortNote(CivilSurface surface, IEnumerable<(double x, double y)> contributing, double outletX, double outletY,
    double halfWidth, double spacing, int unfinished, string distanceName, string spacingName, string what)
  {
    bool OnSurface(double x, double y)
    {
      try
      {
        GetSurfaceElevation(surface, x, y);
        return true;
      }
      catch
      {
        return false;
      }
    }

    // The outermost row or column of the grid: one more step leaves the square.
    var outermost = halfWidth - spacing + spacing * 1e-6;
    var past = contributing.Count(cell =>
      (cell.x - outletX > outermost && OnSurface(cell.x + spacing, cell.y)) || (outletX - cell.x > outermost && OnSurface(cell.x - spacing, cell.y))
      || (cell.y - outletY > outermost && OnSurface(cell.x, cell.y + spacing)) || (outletY - cell.y > outermost && OnSurface(cell.x, cell.y - spacing)));
    var notes = new List<string>();
    if (past > 0)
    {
      notes.Add(FormattableString.Invariant($"The {what} is probably larger than this: {past} of its cells are at the edge of the search ({distanceName} {halfWidth:0.###}) and the surface goes on past them. Use a larger {distanceName} (and {spacingName} to match) until this note is gone."));
    }

    if (unfinished > 0)
    {
      notes.Add(FormattableString.Invariant($"{unfinished} flow paths were still running downhill when the tracing stopped and weren't counted, so the {what} may be larger. Use a larger {spacingName}."));
    }

    return notes.Count == 0 ? null : string.Join(" ", notes);
  }

  /// <summary>
  /// Watershed to runoff in one call: the outlet is (<c>outletX</c>, <c>outletY</c>) or, when both are omitted, the pit
  /// the surface's sampled low point drains to (<c>outlet.sampledLowPoint</c> is the sample); then the watershed, the catchment area, the area converted from square drawing units
  /// to acres or hectares (feet or meters drawings only), and the Rational runoff. The runoff uses the catchment
  /// area, not the watershed's hull area. Each step is its own read on the host queue, not one transaction. Required:
  /// <c>surfaceName</c>, <c>runoffCoefficient</c>, <c>rainfallIntensity</c>, <c>intensityUnits</c>; the step settings
  /// and <c>runoffAreaUnits</c> are optional. CIVIL3D.INVALID_INPUT for only one outlet coordinate, unsupported
  /// drawing units or no catchment traced to the outlet, plus every step's errors.
  /// </summary>
  public static async Task<object?> WatershedRunoffWorkflowAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var runoffCoefficient = PluginRuntime.GetRequiredDouble(parameters, "runoffCoefficient");
    var rainfallIntensity = PluginRuntime.GetRequiredDouble(parameters, "rainfallIntensity");
    var intensityUnits = PluginRuntime.GetRequiredString(parameters, "intensityUnits");
    var outletX = PluginRuntime.GetOptionalDouble(parameters, "outletX");
    var outletY = PluginRuntime.GetOptionalDouble(parameters, "outletY");
    var findLowPointSampleSpacing = PluginRuntime.GetOptionalDouble(parameters, "findLowPointSampleSpacing") ?? 25d;
    var gridSpacing = PluginRuntime.GetOptionalDouble(parameters, "gridSpacing") ?? 10d;
    var searchRadius = PluginRuntime.GetOptionalDouble(parameters, "searchRadius") ?? 100d;
    var catchmentSampleSpacing = PluginRuntime.GetOptionalDouble(parameters, "catchmentSampleSpacing") ?? 15d;
    var maxDistance = PluginRuntime.GetOptionalDouble(parameters, "maxDistance") ?? 200d;
    var runoffAreaUnits = PluginRuntime.GetOptionalString(parameters, "runoffAreaUnits");

    if (outletX.HasValue != outletY.HasValue)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Provide both outletX and outletY, or omit both to auto-detect the low point.");
    }

    Dictionary<string, object?> outlet;

    if (outletX.HasValue && outletY.HasValue)
    {
      outlet = new Dictionary<string, object?>
      {
        ["x"] = outletX.Value,
        ["y"] = outletY.Value,
        ["elevation"] = null,
        ["source"] = "user_provided",
        ["sampleSpacing"] = null,
        ["sampledPointCount"] = null,
      };
    }
    else
    {
      var lowPointResult = RequireDictionary(
        await FindLowPointAsync(new JsonObject
        {
          ["surfaceName"] = surfaceName,
          ["sampleSpacing"] = findLowPointSampleSpacing,
        }),
        "findHydrologyLowPoint");

      var lowPoint = RequireDictionary(lowPointResult["lowPoint"], "findHydrologyLowPoint.lowPoint");

      // 2026-12-03 review: the lowest grid sample can be up to 0.7 x the spacing from the real pit, farther than the
      // tracing's reach, so no cell drained to it and the workflow failed on a zero drainage area. The outlet is moved
      // downhill from the sample to the pit it drains to, in the tracing's own step.
      var tracingStep = Math.Min(gridSpacing, catchmentSampleSpacing) * 0.5;
      var pit = (FlowPoint)(await DescendToPitAsync(surfaceName,
        RequireDouble(lowPoint["x"], "findHydrologyLowPoint.lowPoint.x"),
        RequireDouble(lowPoint["y"], "findHydrologyLowPoint.lowPoint.y"), tracingStep))!;
      outlet = new Dictionary<string, object?>
      {
        ["x"] = pit.X,
        ["y"] = pit.Y,
        ["elevation"] = pit.Elevation,
        ["sampledLowPoint"] = lowPoint,
        ["source"] = "auto_low_point",
        ["sampleSpacing"] = RequireDouble(lowPointResult["sampleSpacing"], "findHydrologyLowPoint.sampleSpacing"),
        ["sampledPointCount"] = RequireInteger(lowPointResult["sampledPointCount"], "findHydrologyLowPoint.sampledPointCount"),
      };
    }

    var outletPointX = RequireDouble(outlet["x"], "workflow.outlet.x");
    var outletPointY = RequireDouble(outlet["y"], "workflow.outlet.y");

    var watershed = RequireDictionary(
      await DelineateWatershedAsync(new JsonObject
      {
        ["surfaceName"] = surfaceName,
        ["outletX"] = outletPointX,
        ["outletY"] = outletPointY,
        ["gridSpacing"] = gridSpacing,
        ["searchRadius"] = searchRadius,
      }),
      "delineateWatershed");

    var catchment = RequireDictionary(
      await CalculateCatchmentAreaAsync(new JsonObject
      {
        ["surfaceName"] = surfaceName,
        ["outletX"] = outletPointX,
        ["outletY"] = outletPointY,
        ["sampleSpacing"] = catchmentSampleSpacing,
        ["maxDistance"] = maxDistance,
      }),
      "calculateCatchmentArea");

    // A zero area failed later as a bad drainageArea, which isn't what went wrong.
    if (RequireDouble(catchment["catchmentArea"], "calculateCatchmentArea.catchmentArea") <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"No grid point within {maxDistance} of the outlet ({outletPointX:0.###}, {outletPointY:0.###}) was traced down to it, so there is no catchment to work runoff from. " +
        "Give outletX/outletY at the low point the area drains to, or a smaller catchmentSampleSpacing or larger maxDistance.");
    }

    var drainageArea = ConvertCatchmentAreaForRunoff(
      RequireDouble(catchment["catchmentArea"], "calculateCatchmentArea.catchmentArea"),
      RequireNestedString(catchment, "units", "horizontal", "calculateCatchmentArea.units.horizontal"),
      runoffAreaUnits);

    var runoff = RequireDictionary(
      await EstimateRunoffAsync(new JsonObject
      {
        ["drainageArea"] = drainageArea["convertedDrainageArea"] as double? ?? throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", "Converted drainage area is missing."),
        ["runoffCoefficient"] = runoffCoefficient,
        ["rainfallIntensity"] = rainfallIntensity,
        ["areaUnits"] = drainageArea["convertedAreaUnits"] as string ?? throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", "Converted drainage area units are missing."),
        ["intensityUnits"] = intensityUnits,
      }),
      "estimateHydrologyRunoff");

    return new Dictionary<string, object?>
    {
      ["workflow"] = "watershed_to_runoff",
      ["surfaceName"] = surfaceName,
      ["outlet"] = outlet,
      ["watershed"] = watershed,
      ["catchment"] = catchment,
      ["derivedDrainageArea"] = drainageArea,
      ["runoffEstimate"] = runoff,
      ["note"] = catchment["note"] is string cutShort ? $"The runoff is from a catchment that may be cut short, so it may be too low. {cutShort}" : null,
    };
  }

  /// <summary>
  /// Rational runoff as the inflow to DetentionCommands' basin sizing against <c>allowableOutflow</c>, both in the
  /// drawing's flow units (cfs in a feet drawing, m³/s otherwise; the basin's default width and freeboard follow the
  /// same units when left out), plus a
  /// stage-storage-discharge table when <c>basinSurfaceName</c>, <c>bottomElevation</c> and <c>topElevation</c> are all
  /// given (giving only some of them is an error, so a half-specified table isn't silently skipped). Required: the
  /// runoff inputs (<c>drainageArea</c>, <c>areaUnits</c>, <c>runoffCoefficient</c>, <c>rainfallIntensity</c>,
  /// <c>intensityUnits</c>) and <c>allowableOutflow</c>. Doesn't change the drawing (the stage-storage contours are
  /// never committed). CIVIL3D.INVALID_INPUT for a partial stage-storage set, plus the steps' errors.
  /// </summary>
  public static async Task<object?> RunoffDetentionWorkflowAsync(JsonObject? parameters)
  {
    var drainageArea = PluginRuntime.GetRequiredDouble(parameters, "drainageArea");
    var areaUnits = PluginRuntime.GetRequiredString(parameters, "areaUnits");
    var runoffCoefficient = PluginRuntime.GetRequiredDouble(parameters, "runoffCoefficient");
    var rainfallIntensity = PluginRuntime.GetRequiredDouble(parameters, "rainfallIntensity");
    var intensityUnits = PluginRuntime.GetRequiredString(parameters, "intensityUnits");
    var allowableOutflow = PluginRuntime.GetRequiredDouble(parameters, "allowableOutflow");
    var stormDuration = PluginRuntime.GetOptionalDouble(parameters, "stormDuration") ?? 60d;
    var detentionMethod = PluginRuntime.GetOptionalString(parameters, "detentionMethod") ?? "modified_rational";
    var sideSlope = PluginRuntime.GetOptionalDouble(parameters, "sideSlope") ?? 3d;
    // Left out, the basin step picks defaults in the drawing's units (10 ft / 3 m wide, 1 ft / 0.3 m freeboard).
    var bottomWidth = PluginRuntime.GetOptionalDouble(parameters, "bottomWidth");
    var freeboardDepth = PluginRuntime.GetOptionalDouble(parameters, "freeboardDepth");
    var basinSurfaceName = PluginRuntime.GetOptionalString(parameters, "basinSurfaceName");
    var bottomElevation = PluginRuntime.GetOptionalDouble(parameters, "bottomElevation");
    var topElevation = PluginRuntime.GetOptionalDouble(parameters, "topElevation");
    var elevationIncrement = PluginRuntime.GetOptionalDouble(parameters, "elevationIncrement") ?? 0.5d;
    var outletType = PluginRuntime.GetOptionalString(parameters, "outletType") ?? "orifice";
    var outletDiameter = PluginRuntime.GetOptionalDouble(parameters, "outletDiameter");
    var weirLength = PluginRuntime.GetOptionalDouble(parameters, "weirLength");
    var dischargeCoefficient = PluginRuntime.GetOptionalDouble(parameters, "dischargeCoefficient");

    var providedStageStorageFields = new object?[] { basinSurfaceName, bottomElevation, topElevation }.Count(value => value != null);
    if (providedStageStorageFields > 0 && providedStageStorageFields < 3)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Provide basinSurfaceName, bottomElevation, and topElevation together to generate stage-storage output.");
    }

    var runoff = RequireDictionary(
      await EstimateRunoffAsync(new JsonObject
      {
        ["drainageArea"] = drainageArea,
        ["runoffCoefficient"] = runoffCoefficient,
        ["rainfallIntensity"] = rainfallIntensity,
        ["areaUnits"] = areaUnits,
        ["intensityUnits"] = intensityUnits,
      }),
      "estimateHydrologyRunoff");

    // The basin step reads flows in the drawing's units: cfs in feet, m³/s otherwise (allowableOutflow likewise).
    var runoffRate = RequireDictionary(runoff["runoffRate"], "estimateHydrologyRunoff.runoffRate");
    var flowKey = await DrawingUsesFeetAsync() ? "cfs" : "cubicMetersPerSecond";
    var detentionSizing = RequireDictionary(
      await DetentionCommands.CalculateDetentionBasinSizeAsync(new JsonObject
      {
        ["inflow"] = RequireDouble(runoffRate[flowKey], $"estimateHydrologyRunoff.runoffRate.{flowKey}"),
        ["outflow"] = allowableOutflow,
        ["stormDuration"] = stormDuration,
        ["method"] = detentionMethod,
        ["sideSlope"] = sideSlope,
        ["bottomWidth"] = bottomWidth,
        ["freeboardDepth"] = freeboardDepth,
        ["surfaceName"] = basinSurfaceName,
      }),
      "calculateDetentionBasinSize");

    object? stageStorage = null;
    if (basinSurfaceName != null && bottomElevation.HasValue && topElevation.HasValue)
    {
      stageStorage = RequireDictionary(
        await DetentionCommands.CalculateDetentionStageStorageAsync(new JsonObject
        {
          ["surfaceName"] = basinSurfaceName,
          ["bottomElevation"] = bottomElevation.Value,
          ["topElevation"] = topElevation.Value,
          ["elevationIncrement"] = elevationIncrement,
          ["outletType"] = outletType,
          ["outletDiameter"] = outletDiameter,
          ["weirLength"] = weirLength,
          ["dischargeCoefficient"] = dischargeCoefficient,
        }),
        "calculateDetentionStageStorage");
    }

    return new Dictionary<string, object?>
    {
      ["workflow"] = "runoff_to_detention",
      ["inputHydrology"] = new Dictionary<string, object?>
      {
        ["drainageArea"] = drainageArea,
        ["areaUnits"] = areaUnits,
        ["runoffCoefficient"] = runoffCoefficient,
        ["rainfallIntensity"] = rainfallIntensity,
        ["intensityUnits"] = intensityUnits,
      },
      ["runoffEstimate"] = runoff,
      ["detentionSizing"] = detentionSizing,
      ["stageStorage"] = stageStorage,
    };
  }

  /// <summary>
  /// Rational runoff times <c>designFlowMultiplier</c> as the design flow for gravity network <c>networkName</c>, in
  /// the drawing's flow units (cfs in a feet drawing, m³/s otherwise), then PipeHydraulicsCommands' HGL calculation
  /// and hydraulic check (cover, velocity, slope limits; left out, the cover and velocity limits are that step's own
  /// defaults in the drawing's units: 2 ft / 0.61 m cover, 2 to 10 ft/s / 0.61 to 3.05 m/s; 0.5 % slope, n = 0.013).
  /// Required: <c>networkName</c> and the runoff inputs; <c>tailwaterElevation</c> is optional. Returns the design flow
  /// as <c>designFlow</c> with its <c>flowUnit</c>, and in cfs as <c>designFlowCfs</c>. Read only; errors are the
  /// steps' own.
  /// </summary>
  public static async Task<object?> RunoffPipeWorkflowAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var drainageArea = PluginRuntime.GetRequiredDouble(parameters, "drainageArea");
    var areaUnits = PluginRuntime.GetRequiredString(parameters, "areaUnits");
    var runoffCoefficient = PluginRuntime.GetRequiredDouble(parameters, "runoffCoefficient");
    var rainfallIntensity = PluginRuntime.GetRequiredDouble(parameters, "rainfallIntensity");
    var intensityUnits = PluginRuntime.GetRequiredString(parameters, "intensityUnits");
    var designFlowMultiplier = PluginRuntime.GetOptionalDouble(parameters, "designFlowMultiplier") ?? 1d;
    var tailwaterElevation = PluginRuntime.GetOptionalDouble(parameters, "tailwaterElevation");
    var manningsN = PluginRuntime.GetOptionalDouble(parameters, "manningsN") ?? 0.013d;
    // Left out, the hydraulics step converts its feet defaults to the drawing's units.
    var minCoverDepth = PluginRuntime.GetOptionalDouble(parameters, "minCoverDepth");
    var minVelocity = PluginRuntime.GetOptionalDouble(parameters, "minVelocity");
    var maxVelocity = PluginRuntime.GetOptionalDouble(parameters, "maxVelocity");
    var minSlope = PluginRuntime.GetOptionalDouble(parameters, "minSlope") ?? 0.5d;

    var runoff = RequireDictionary(
      await EstimateRunoffAsync(new JsonObject
      {
        ["drainageArea"] = drainageArea,
        ["runoffCoefficient"] = runoffCoefficient,
        ["rainfallIntensity"] = rainfallIntensity,
        ["areaUnits"] = areaUnits,
        ["intensityUnits"] = intensityUnits,
      }),
      "estimateHydrologyRunoff");

    // The hydraulics steps work in the drawing's units (PipeMath): cfs in feet, m³/s otherwise.
    var runoffRate = RequireDictionary(runoff["runoffRate"], "estimateHydrologyRunoff.runoffRate");
    var designFlowCfs = RequireDouble(runoffRate["cfs"], "estimateHydrologyRunoff.runoffRate.cfs") * designFlowMultiplier;
    var feet = await DrawingUsesFeetAsync();
    var designFlow = feet
      ? designFlowCfs
      : RequireDouble(runoffRate["cubicMetersPerSecond"], "estimateHydrologyRunoff.runoffRate.cubicMetersPerSecond") * designFlowMultiplier;

    var hglAnalysis = RequireDictionary(
      await PipeHydraulicsCommands.CalculatePipeNetworkHglAsync(new JsonObject
      {
        ["networkName"] = networkName,
        ["tailwaterElevation"] = tailwaterElevation,
        ["designFlow"] = designFlow,
        ["manningsN"] = manningsN,
      }),
      "calculatePipeNetworkHgl");

    var hydraulicAnalysis = RequireDictionary(
      await PipeHydraulicsCommands.AnalyzePipeNetworkHydraulicsAsync(new JsonObject
      {
        ["networkName"] = networkName,
        ["designFlow"] = designFlow,
        ["manningsN"] = manningsN,
        ["minCoverDepth"] = minCoverDepth,
        ["minVelocity"] = minVelocity,
        ["maxVelocity"] = maxVelocity,
        ["minSlope"] = minSlope,
      }),
      "analyzePipeNetworkHydraulics");

    return new Dictionary<string, object?>
    {
      ["workflow"] = "runoff_to_pipe_network",
      ["networkName"] = networkName,
      ["inputHydrology"] = new Dictionary<string, object?>
      {
        ["drainageArea"] = drainageArea,
        ["areaUnits"] = areaUnits,
        ["runoffCoefficient"] = runoffCoefficient,
        ["rainfallIntensity"] = rainfallIntensity,
        ["intensityUnits"] = intensityUnits,
      },
      ["runoffEstimate"] = runoff,
      ["designFlow"] = designFlow,
      ["flowUnit"] = feet ? "cfs" : "cms",
      ["designFlowCfs"] = designFlowCfs,
      ["hglAnalysis"] = hglAnalysis,
      ["hydraulicAnalysis"] = hydraulicAnalysis,
    };
  }

  /// <summary>
  /// The pit a point drains to on surface <paramref name="surfaceName"/>: steepest descent in steps of
  /// <paramref name="stepDistance"/> until no neighbour is lower (at most 2,000 steps), as a FlowPoint. Read only.
  /// </summary>
  private static Task<object?> DescendToPitAsync(string surfaceName, double x, double y, double stepDistance) =>
    CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead);
      var current = new FlowPoint(x, y, GetSurfaceElevation(surface, x, y));
      for (var step = 0; step < 2000; step++)
      {
        var next = FindSteepestDescentPoint(surface, current.X, current.Y, current.Elevation, stepDistance);
        if (next == null) break;
        current = next;
      }

      return current;
    });

  /// <summary>Traces steepest descent from a start point and says whether it comes within two steps of the outlet
  /// before stopping (pit, flat, off the surface, or maxSteps).</summary>
  private static (bool ReachesOutlet, int Steps) TraceFlowToOutlet(CivilSurface surface, double startX, double startY, double outletX, double outletY, double stepDistance, int maxSteps)
  {
    var currentX = startX;
    var currentY = startY;
    var tolerance = stepDistance * 2;

    for (var step = 0; step < maxSteps; step++)
    {
      var distanceToOutlet = Math.Sqrt(Math.Pow(currentX - outletX, 2) + Math.Pow(currentY - outletY, 2));
      if (distanceToOutlet <= tolerance)
      {
        return (true, step);
      }

      double currentElevation;
      try
      {
        currentElevation = GetSurfaceElevation(surface, currentX, currentY);
      }
      catch
      {
        return (false, step);
      }

      var nextPoint = FindSteepestDescentPoint(surface, currentX, currentY, currentElevation, stepDistance);
      if (nextPoint == null)
      {
        return (false, step);
      }

      currentX = nextPoint.X;
      currentY = nextPoint.Y;
    }

    return (false, maxSteps);
  }

  /// <summary>The convex hull of the points (Andrew's monotone chain), counter-clockwise; fewer than three come back as given.</summary>
  private static List<(double x, double y)> ComputeConvexHull(List<(double x, double y)> points)
  {
    if (points.Count < 3)
    {
      return points;
    }

    var sorted = points.OrderBy(p => p.x).ThenBy(p => p.y).ToList();
    var lower = new List<(double x, double y)>();
    
    foreach (var p in sorted)
    {
      while (lower.Count >= 2 && CrossProduct(lower[^2], lower[^1], p) <= 0)
      {
        lower.RemoveAt(lower.Count - 1);
      }
      lower.Add(p);
    }

    var upper = new List<(double x, double y)>();
    for (var i = sorted.Count - 1; i >= 0; i--)
    {
      var p = sorted[i];
      while (upper.Count >= 2 && CrossProduct(upper[^2], upper[^1], p) <= 0)
      {
        upper.RemoveAt(upper.Count - 1);
      }
      upper.Add(p);
    }

    lower.RemoveAt(lower.Count - 1);
    upper.RemoveAt(upper.Count - 1);
    lower.AddRange(upper);
    
    return lower;
  }

  private static double CrossProduct((double x, double y) o, (double x, double y) a, (double x, double y) b)
  {
    return (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);
  }

  /// <summary>Plan area of a closed polygon by the shoelace formula; 0 for fewer than three points.</summary>
  private static double CalculatePolygonArea(List<(double x, double y)> points)
  {
    if (points.Count < 3)
    {
      return 0;
    }

    var area = 0d;
    for (var i = 0; i < points.Count; i++)
    {
      var j = (i + 1) % points.Count;
      area += points[i].x * points[j].y;
      area -= points[j].x * points[i].y;
    }
    
    return Math.Abs(area) / 2d;
  }

  /// <summary>Whether the open drawing is in feet (CivilObjectUtils.LinearUnits, survey feet included), which decides
  /// whether a workflow hands its next step cfs or m³/s. One short read on the host queue.</summary>
  private static async Task<bool> DrawingUsesFeetAsync()
  {
    var units = await CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) => CivilObjectUtils.LinearUnits(database));
    return units as string == "feet";
  }

  // The Require* helpers check the shape of a step's answer inside a workflow; a mismatch is a plugin bug and is
  // reported as CIVIL3D.TRANSACTION_FAILED naming the field.

  /// <summary>The value as a dictionary, or CIVIL3D.TRANSACTION_FAILED naming <paramref name="context"/>.</summary>
  private static Dictionary<string, object?> RequireDictionary(object? value, string context)
  {
    if (value is Dictionary<string, object?> dictionary)
    {
      return dictionary;
    }

    throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Expected '{context}' to return an object result.");
  }

  /// <summary>The value as a double (from any numeric type), or CIVIL3D.TRANSACTION_FAILED.</summary>
  private static double RequireDouble(object? value, string context)
  {
    return value switch
    {
      double doubleValue => doubleValue,
      float floatValue => floatValue,
      decimal decimalValue => (double)decimalValue,
      int intValue => intValue,
      long longValue => longValue,
      _ => throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Expected '{context}' to contain a numeric value."),
    };
  }

  /// <summary>The value as an int, or CIVIL3D.TRANSACTION_FAILED.</summary>
  private static int RequireInteger(object? value, string context)
  {
    return value switch
    {
      int intValue => intValue,
      long longValue => checked((int)longValue),
      double doubleValue => checked((int)doubleValue),
      _ => throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Expected '{context}' to contain an integer value."),
    };
  }

  /// <summary><c>dictionary[objectKey][valueKey]</c> as non-empty text, or CIVIL3D.TRANSACTION_FAILED.</summary>
  private static string RequireNestedString(Dictionary<string, object?> dictionary, string objectKey, string valueKey, string context)
  {
    var nested = RequireDictionary(dictionary[objectKey], $"{context}.parent");
    if (nested[valueKey] is string stringValue && !string.IsNullOrWhiteSpace(stringValue))
    {
      return stringValue;
    }

    throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Expected '{context}' to contain a non-empty string value.");
  }

  /// <summary>Converts an area in square drawing units to acres and hectares for the runoff step; the target is the
  /// requested units or, by default, acres for feet drawings and hectares for meters drawings. Other drawing units are
  /// refused rather than guessed.</summary>
  private static Dictionary<string, object?> ConvertCatchmentAreaForRunoff(double catchmentArea, string horizontalUnits, string? requestedAreaUnits)
  {
    var normalizedUnits = horizontalUnits.Trim().ToLowerInvariant();
    var targetAreaUnits = requestedAreaUnits ?? normalizedUnits switch
    {
      "meters" => "hectares",
      "feet" => "acres",
      _ => null,
    };

    if (targetAreaUnits == null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unsupported drawing linear units '{horizontalUnits}' for automatic runoff area conversion. Use a feet- or meters-based drawing.");
    }

    if (normalizedUnits == "feet")
    {
      var drainageAreaAcres = catchmentArea / 43560.0;
      var drainageAreaHectares = catchmentArea * 0.09290304 / 10000.0;
      return new Dictionary<string, object?>
      {
        ["horizontalUnits"] = horizontalUnits,
        ["sourceArea"] = catchmentArea,
        ["sourceAreaUnits"] = "square_feet",
        ["convertedDrainageArea"] = targetAreaUnits == "acres" ? drainageAreaAcres : drainageAreaHectares,
        ["convertedAreaUnits"] = targetAreaUnits,
        ["drainageAreaAcres"] = drainageAreaAcres,
        ["drainageAreaHectares"] = drainageAreaHectares,
      };
    }

    if (normalizedUnits == "meters")
    {
      var drainageAreaAcres = catchmentArea / 4046.8564224;
      var drainageAreaHectares = catchmentArea / 10000.0;
      return new Dictionary<string, object?>
      {
        ["horizontalUnits"] = horizontalUnits,
        ["sourceArea"] = catchmentArea,
        ["sourceAreaUnits"] = "square_meters",
        ["convertedDrainageArea"] = targetAreaUnits == "acres" ? drainageAreaAcres : drainageAreaHectares,
        ["convertedAreaUnits"] = targetAreaUnits,
        ["drainageAreaAcres"] = drainageAreaAcres,
        ["drainageAreaHectares"] = drainageAreaHectares,
      };
    }

    throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unsupported drawing linear units '{horizontalUnits}' for automatic runoff area conversion. Use a feet- or meters-based drawing.");
  }
}
