// Detention basin sizing (pure math) and a stage-storage table measured from a TIN surface.
// JSON-RPC methods (CommandDispatcher): calculateDetentionBasinSize, calculateDetentionStageStorage. Called by
// src/tools/domains/detentionDomain.ts (civil3d_detention), and by HydrologyCommands' runoffDetentionWorkflow.
// calculateDetentionBasinSize only reads the drawing's units (CivilExecution.ReadAsync), so its answer is in feet and
// cfs or meters and m³/s as the drawing is; the arithmetic is in DesignMath. calculateDetentionStageStorage runs in
// CivilExecution.MeasureAsync: it extracts contours into the drawing to measure them, inside a transaction that is never
// committed, so nothing is left behind (one blank undo step from the lock). No file access, no reflection.
using System.Collections;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Detention basin sizing and stage-storage commands.
/// Implements Modified Rational Method storage estimation and
/// stage-storage table generation from Civil 3D surfaces.
/// </summary>
public static class DetentionCommands
{
  // ─── calculateDetentionBasinSize ─────────────────────────────────────────────

  /// <summary>
  /// calculateDetentionBasinSize: required storage for peak <c>inflow</c> and allowed <c>outflow</c> (required) over
  /// <c>stormDuration</c> minutes (default 60) by <c>method</c> modified_rational (default) or triangular_hydrograph
  /// (half of it), a trapezoidal basin with <c>bottomWidth</c>, length twice that, <c>sideSlope</c> z:1 (default 3)
  /// and <c>freeboardDepth</c>, and a round orifice at the basin's bottom for the outflow at full depth, its head measured
  /// to its centre (DesignMath.OrificeAtBottom); its sizes are null, with a note, when no opening under the water passes it.
  /// Units follow the drawing (CivilObjectUtils.LinearUnits): in a feet drawing flows are cfs, lengths feet and the
  /// orifice is given in inches (defaults: bottom width 10 ft, freeboard 1 ft); in any other drawing flows are m³/s,
  /// lengths meters and the orifice in millimeters (defaults 3 m and 0.3 m). The storage is given in cubic feet,
  /// acre-feet and cubic meters either way, and <c>units</c> says which system the inputs were read in.
  /// Outflow >= inflow answers an <c>error</c> field instead of throwing; a non-positive inflow, storm duration or
  /// bottom width, or a negative outflow or side slope, is CIVIL3D.INVALID_INPUT. Reads only the drawing's units.
  /// </summary>
  public static Task<object?> CalculateDetentionBasinSizeAsync(JsonObject? parameters)
  {
    var inflow = PluginRuntime.GetRequiredDouble(parameters, "inflow");
    var outflow = PluginRuntime.GetRequiredDouble(parameters, "outflow");
    var stormDuration = PluginRuntime.GetOptionalDouble(parameters, "stormDuration") ?? 60.0;
    var method = PluginRuntime.GetOptionalString(parameters, "method") ?? "modified_rational";
    var sideSlope = PluginRuntime.GetOptionalDouble(parameters, "sideSlope") ?? 3.0;
    var bottomWidthGiven = PluginRuntime.GetOptionalDouble(parameters, "bottomWidth");
    var freeboardGiven = PluginRuntime.GetOptionalDouble(parameters, "freeboardDepth");

    // 2026-12-03 review: a zero or negative inflow or storm, or a negative outflow, gave a negative or zero storage
    // and a nonsense basin; refuse them instead.
    if (!(inflow > 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"inflow must be a positive peak flow (got {inflow}).");
    }

    if (!(stormDuration > 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"stormDuration must be a positive number of minutes (got {stormDuration}).");
    }

    if (!(outflow >= 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"outflow can't be negative (got {outflow}); send 0 for a basin with no outlet.");
    }

    if (bottomWidthGiven is { } width && !(width > 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"bottomWidth must be positive (got {width}).");
    }

    if (!(sideSlope >= 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"sideSlope (z in z:1) can't be negative (got {sideSlope}).");
    }

    if (outflow >= inflow)
    {
      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["error"] = "Outflow must be less than inflow for detention to be required.",
        ["inflow"] = inflow,
        ["outflow"] = outflow,
        ["storageRequired"] = false,
      });
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
      SizeBasin(CivilObjectUtils.LinearUnits(database), inflow, outflow, stormDuration, method, sideSlope, bottomWidthGiven, freeboardGiven));
  }

  /// <summary>The basin size answer of calculateDetentionBasinSize, in <paramref name="linearUnits"/> (feet: ft, cfs,
  /// inches; anything else: m, m³/s, mm). Pure arithmetic (DesignMath) once the units are known.</summary>
  private static Dictionary<string, object?> SizeBasin(string linearUnits, double inflow, double outflow, double stormDuration,
    string method, double sideSlope, double? bottomWidthGiven, double? freeboardGiven)
  {
    var feet = linearUnits == "feet";
    var bottomWidth = bottomWidthGiven ?? (feet ? 10.0 : 3.0);
    var freeboardDepth = freeboardGiven ?? (feet ? 1.0 : 0.3);

    // Modified Rational Method: Vs = (Qi - Qo) * t * 60, in the flow's own cubic units (ft³ or m³).
    var triangular = string.Equals(method, "triangular_hydrograph", StringComparison.OrdinalIgnoreCase);
    var methodLabel = triangular ? "Triangular Hydrograph Approximation" : "Modified Rational Method";
    var storageVolume = DesignMath.DetentionStorage(inflow, outflow, stormDuration, triangular);
    var storageVolumeCf = feet ? storageVolume : DesignMath.CubicMetersToCubicFeet(storageVolume);
    var storageVolumeCuM = feet ? DesignMath.CubicFeetToCubicMeters(storageVolume) : storageVolume;
    var storageVolumeAcFt = storageVolumeCf / 43560.0;

    // Basin geometry — trapezoidal cross-section, assuming L = 2 * W for plan view; the depth is found by bisection
    // until the prismoidal volume matches (DesignMath.TrapezoidalBasinDepth).
    double basinDepth = DesignMath.TrapezoidalBasinDepth(storageVolume, bottomWidth, sideSlope);
    double basinLength = 2.0 * bottomWidth;
    double topWidth = bottomWidth + 2.0 * sideSlope * basinDepth;
    double topLength = basinLength + 2.0 * sideSlope * basinDepth;
    double totalDepth = basinDepth + freeboardDepth;

    // Orifice sizing: Q = Cd * A * sqrt(2*g*h), g in the drawing's units, h from full depth to the opening's centre.
    const double cd = 0.6;
    var sized = DesignMath.OrificeAtBottom(outflow, basinDepth, cd, PipeMath.Gravity(linearUnits));

    var orifice = new Dictionary<string, object?>
    {
      ["designFlow"] = outflow,
      ["dischargeCoefficient"] = cd,
      ["designHead"] = sized is { } head ? Math.Round(head.Head, 2) : null,
    };
    if (sized is not { } opening)
    {
      foreach (var size in feet
        ? new[] { "requiredAreaSqFt", "requiredDiameterInches", "recommendedDiameterInches" }
        : new[] { "requiredAreaSqM", "requiredDiameterMm", "recommendedDiameterMm" })
      {
        orifice[size] = null;
      }

      orifice["note"] = string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"No single round opening that stays under the full {basinDepth:0.##} {(feet ? "ft" : "m")} of water passes {outflow:0.###} {(feet ? "cfs" : "m³/s")}. Use several openings, a weir or a riser, or a deeper basin.");
    }
    else if (feet)
    {
      var (orificeArea, orificeDiameter, _) = opening;
      var orificeDiameterIn = orificeDiameter * 12.0;
      orifice["requiredAreaSqFt"] = Math.Round(orificeArea, 4);
      orifice["requiredDiameterInches"] = Math.Round(orificeDiameterIn, 2);
      orifice["recommendedDiameterInches"] = Math.Round(Math.Ceiling(orificeDiameterIn * 2) / 2.0, 1);
    }
    else
    {
      var (orificeArea, orificeDiameter, _) = opening;
      var orificeDiameterMm = orificeDiameter * 1000.0;
      orifice["requiredAreaSqM"] = Math.Round(orificeArea, 5);
      orifice["requiredDiameterMm"] = Math.Round(orificeDiameterMm, 1);
      orifice["recommendedDiameterMm"] = Math.Ceiling(orificeDiameterMm / 10.0) * 10.0;
    }

    return new Dictionary<string, object?>
    {
      ["method"] = methodLabel,
      ["units"] = feet ? "feet, cfs" : "meters, m³/s",
      ["inflow"] = inflow,
      ["outflow"] = outflow,
      ["stormDurationMinutes"] = stormDuration,
      ["requiredStorageCubicFeet"] = Math.Round(storageVolumeCf, 0),
      ["requiredStorageAcreFeet"] = Math.Round(storageVolumeAcFt, 3),
      ["requiredStorageCubicMeters"] = Math.Round(storageVolumeCuM, 1),
      ["basinGeometry"] = new Dictionary<string, object?>
      {
        ["bottomWidth"] = Math.Round(bottomWidth, 1),
        ["bottomLength"] = Math.Round(basinLength, 1),
        ["sideSlope"] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{sideSlope}:1"),
        ["designDepth"] = Math.Round(basinDepth, 2),
        ["freeboardDepth"] = Math.Round(freeboardDepth, 2),
        ["totalDepth"] = Math.Round(totalDepth, 2),
        ["topWidth"] = Math.Round(topWidth, 1),
        ["topLength"] = Math.Round(topLength, 1),
      },
      ["outletOrifice"] = orifice,
      ["notes"] = new[]
      {
        "Storage volume uses simplified Modified Rational Method — confirm with routing software for permit submittals.",
        "Basin dimensions assume trapezoidal cross-section with L = 2W plan ratio.",
        "Orifice at the basin's bottom, sized at full depth with the head measured to its centre — verify with stage-discharge routing.",
        "Add freeboard to design depth before specifying construction drawings.",
      },
    };
  }

  // ─── calculateDetentionStageStorage ──────────────────────────────────────────

  /// <summary>
  /// calculateDetentionStageStorage: for TIN surface <c>surfaceName</c> from <c>bottomElevation</c> to
  /// <c>topElevation</c> (all required) every <c>elevationIncrement</c> (default 0.5), the area inside the contours and
  /// the cumulative volume (conic formula) at each stage, stopping where a contour runs off the surface or the basin
  /// spills. Optional <c>basinX</c>/<c>basinY</c> (a point inside the basin, together) measure only the contour around
  /// it; without them every closed contour on the surface is summed. In a feet drawing each stage also gets the outlet discharge (<c>outletType</c> orifice with
  /// <c>outletDiameter</c> in inches, its bottom at <c>bottomElevation</c> and its head measured to its centre, or weir with
  /// <c>weirLength</c>; <c>dischargeCoefficient</c> default 0.6 / 3.33).
  /// Leaves the drawing unchanged. CIVIL3D.INVALID_INPUT for top &lt;= bottom, a non-positive increment or a surface that
  /// isn't TIN; CIVIL3D.OBJECT_NOT_FOUND for an unknown surface.
  /// </summary>
  public static Task<object?> CalculateDetentionStageStorageAsync(JsonObject? parameters)
  {
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var bottomElevation = PluginRuntime.GetRequiredDouble(parameters, "bottomElevation");
    var topElevation = PluginRuntime.GetRequiredDouble(parameters, "topElevation");
    var elevIncrement = PluginRuntime.GetOptionalDouble(parameters, "elevationIncrement") ?? 0.5;
    var outletType = PluginRuntime.GetOptionalString(parameters, "outletType") ?? "orifice";
    var outletDiameter = PluginRuntime.GetOptionalDouble(parameters, "outletDiameter"); // inches
    var weirLength = PluginRuntime.GetOptionalDouble(parameters, "weirLength");
    var cd = PluginRuntime.GetOptionalDouble(parameters, "dischargeCoefficient")
            ?? (string.Equals(outletType, "weir", StringComparison.OrdinalIgnoreCase) ? 3.33 : 0.6);
    // 2026-12-03 review: a point inside the basin (its low point) limits the measurement to the contour around it.
    var basinX = PluginRuntime.GetOptionalDouble(parameters, "basinX");
    var basinY = PluginRuntime.GetOptionalDouble(parameters, "basinY");
    if (basinX.HasValue != basinY.HasValue)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Send basinX and basinY together (a point inside the basin, such as its low point), or neither.");
    }

    (double X, double Y)? basinPoint = basinX is { } bx && basinY is { } by ? (bx, by) : null;

    if (topElevation <= bottomElevation)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "topElevation must be greater than bottomElevation.");
    }

    if (elevIncrement <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "elevationIncrement must be positive.");
    }

    // Each step extracts contours on Civil 3D's main thread: a tiny increment (0.0001 over 10 ft is 100,000 steps)
    // froze it (plugin audit 2026-12-10).
    if ((topElevation - bottomElevation) / elevIncrement > 1000)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"elevationIncrement {elevIncrement} gives more than 1,000 steps from {bottomElevation} to {topElevation}; use a larger one.");
    }

    // Contours are extracted into the drawing to measure them. MeasureAsync never commits, so none are left behind.
    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // ForRead (2026-12-03 review): extracting contours adds entities to model space, not to the surface, as
      // SurfaceCommands' extractSurfaceContours already does from a surface open for read.
      if (CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead) is not TinSurface surface)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Surface '{surfaceName}' isn't a TIN surface.");
      }

      // The discharge formulas below are in feet and cfs, so any drawing not in feet gets no discharge column.
      var metric = CivilObjectUtils.LinearUnits(database) != "feet";
      var steps = (int)Math.Ceiling((topElevation - bottomElevation) / elevIncrement - 1e-9);
      var rows = new List<Dictionary<string, object?>>();
      var notes = new List<string>
      {
        "Area is what the surface's contours enclose at each stage, so a mound inside the basin isn't taken out.",
        "Volume between stages is by the conic formula, exact for a basin with straight sides.",
        basinPoint is null
          ? "Every closed contour on the whole surface at a stage is counted, and the first contour anywhere that runs off the surface ends the table: on a surface with more than the basin, send basinX and basinY (a point inside the basin) to measure only the contour around it."
          : "Only the largest closed contour around basinX, basinY is measured at each stage.",
      };
      if (!metric && outletDiameter is { } opening && !string.Equals(outletType, "weir", StringComparison.OrdinalIgnoreCase))
      {
        notes.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
          $"The orifice's bottom is taken at {bottomElevation:0.###} and its head to its centre, so it passes nothing below {bottomElevation + opening / 24.0:0.###}. Below its top, {bottomElevation + opening / 12.0:0.###}, it isn't covered and the discharge is rough."));
      }

      double previousArea = 0, previousElevation = bottomElevation, volume = 0;

      for (var step = 0; step <= steps; step++)
      {
        var elevation = Math.Min(bottomElevation + step * elevIncrement, topElevation);
        var (area, open) = AreaAt(surface, elevation, transaction, basinPoint);
        if (open)
        {
          notes.Add($"Stopped at {elevation}: a contour there runs off the surface, so the basin doesn't hold water to that height.");
          break;
        }

        if (basinPoint is not null && area <= 0 && previousArea > 0)
        {
          notes.Add($"Stopped at {elevation}: no closed contour there goes around the basin point, so the basin spills below that height and {previousElevation} is its top.");
          break;
        }

        // Above the rim there's no contour at all, which isn't a basin with no area: the water has gone.
        if (area <= 0 && previousArea > 0)
        {
          notes.Add($"Stopped at {elevation}: the surface is lower than that everywhere, so {previousElevation} is the top of the basin.");
          break;
        }

        var depth = elevation - previousElevation;
        volume += depth / 3.0 * (previousArea + area + Math.Sqrt(previousArea * area));
        rows.Add(new Dictionary<string, object?>
        {
          ["elevation"] = elevation,
          ["area"] = Math.Round(area, 2),
          ["cumulativeVolume"] = Math.Round(volume, 2),
          ["discharge"] = metric ? null : Discharge(outletType, outletDiameter, weirLength, cd, elevation - bottomElevation),
        });
        previousArea = area;
        previousElevation = elevation;
      }

      // 2026-12-04, seen live: a basin point at the surface's lowest point, which was on its edge, gave a table of
      // zeros with nothing saying why.
      if (volume <= 0 && previousArea <= 0)
      {
        notes.Add(basinPoint is not null
          ? "No closed contour goes around basinX, basinY at any stage, so the point isn't inside a basin on this surface (a low point on the surface's edge drains off it). Give a point inside a closed depression, or check the elevations."
          : "No closed contour at any stage: the surface holds no water between these elevations.");
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surfaceName,
        ["stages"] = rows,
        ["totalVolume"] = Math.Round(volume, 2),
        ["units"] = metric ? "metres" : "feet, cfs",
        ["notes"] = notes,
      };
    });
  }

  /// <summary>
  /// The plan area a surface's contours enclose at an elevation. Civil 3D marks these polylines not closed even when they
  /// end where they start, so the ends are compared. Without <paramref name="basinPoint"/> every closed contour on the
  /// whole surface is summed and <c>Open</c> is true as soon as any contour runs off the surface (a limit the answer's
  /// notes state: other hollows or a far edge at that height count too). With it (2026-12-03 review) only the largest
  /// closed contour going around the point counts and <c>Open</c> stays false: 0 means none goes around it.
  /// </summary>
  private static (double Area, bool Open) AreaAt(TinSurface surface, double elevation, Transaction transaction, (double X, double Y)? basinPoint)
  {
    var area = 0.0;
    foreach (ObjectId id in surface.ExtractContoursAt(elevation))
    {
      var contour = (Curve)transaction.GetObject(id, OpenMode.ForRead);
      var closed = contour.StartPoint.DistanceTo(contour.EndPoint) <= 1e-6;
      if (basinPoint is not { } point)
      {
        if (!closed) return (0, true);
        area += contour.Area;
        continue;
      }

      if (closed && Contains(contour, point.X, point.Y))
      {
        area = Math.Max(area, contour.Area);
      }
    }

    return (area, false);
  }

  /// <summary>Whether a closed contour goes around a plan point (ray casting on its vertices, or on 256 points along
  /// a curve that isn't a polyline). Arc bulges are ignored: close enough to tell inside from outside.</summary>
  private static bool Contains(Curve contour, double x, double y)
  {
    var points = new List<(double X, double Y)>();
    if (contour is Polyline polyline)
    {
      for (var i = 0; i < polyline.NumberOfVertices; i++)
      {
        var vertex = polyline.GetPoint2dAt(i);
        points.Add((vertex.X, vertex.Y));
      }
    }
    else
    {
      const int Samples = 256;
      for (var i = 0; i < Samples; i++)
      {
        var at = contour.GetPointAtParameter(contour.StartParam + (contour.EndParam - contour.StartParam) * i / Samples);
        points.Add((at.X, at.Y));
      }
    }

    var inside = false;
    for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
    {
      var (xi, yi) = points[i];
      var (xj, yj) = points[j];
      if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
      {
        inside = !inside;
      }
    }

    return inside;
  }

  /// <summary>Flow through the outlet in cfs with the water <paramref name="head"/> feet over its bottom; null without the
  /// size it needs.</summary>
  private static double? Discharge(string outletType, double? diameterInches, double? weirLength, double coefficient, double head)
  {
    if (string.Equals(outletType, "weir", StringComparison.OrdinalIgnoreCase))
    {
      return weirLength is { } length ? Math.Round(coefficient * length * Math.Pow(head, 1.5), 3) : null;
    }

    if (diameterInches is not { } inches)
    {
      return null;
    }

    return Math.Round(DesignMath.OrificeFlow(inches / 12.0, head, coefficient, 32.2), 3);
  }

}
