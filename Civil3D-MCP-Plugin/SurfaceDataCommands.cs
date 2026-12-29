// SurfaceDataCommands.cs - surface edits from drawing objects and the surface analysis bands, for civil3d_surface
// (src/tools/domains/surfaceDomain.ts). JSON-RPC methods: surfaceAddBreaklinesFromObjects, surfaceAddContoursFromObjects,
// surfaceAddBoundaryFromObject, surfacePaste, surfaceSetAnalysis; each a CivilExecution.WriteAsync (command context,
// document lock, one transaction, one undo step), verified after the commit (PostCommitVerification). Ideas from
// HorizunGroup/horizun-civil3d-mcp (Apache-2.0, SurfaceCommand.Geometry.cs and SurfaceCommand.Analysis.cs), written
// for this plugin: drawing objects by handle (the user's own breaklines and outlines, not retyped coordinates), the
// warning when a breakline lands after a boundary, and the warning when the surface's style hides the bands.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>Surface definition edits from drawing objects, paste, and elevation/slope analysis bands.</summary>
public static class SurfaceDataCommands
{
  /// <summary>
  /// surfaceAddBreaklinesFromObjects: adds the drawing objects <c>handles</c> (polylines, 3D polylines, feature lines,
  /// lines, arcs) as breaklines of TIN surface <c>name</c>: <c>kind</c> standard (default; uses the objects' elevations),
  /// proximity (elevations taken from the surface points nearest each vertex) or non_destructive. Curves are tessellated
  /// at <c>midOrdinate</c> (default 0.1 drawing units); standard breaklines also take <c>maxDistance</c>,
  /// <c>weedingDistance</c> and <c>weedingAngle</c> (0 = off). Rebuilds the surface. Warns when the surface already has
  /// a boundary: a breakline added after an outer boundary can extend the surface past it (keep the outer boundary the
  /// last operation). Refuses an unknown handle or a kind of object that can't be a breakline (CIVIL3D.INVALID_INPUT),
  /// an unknown surface (CIVIL3D.OBJECT_NOT_FOUND), a data-shortcut reference (CIVIL3D.READ_ONLY_OBJECT).
  /// </summary>
  public static Task<object?> SurfaceAddBreaklinesFromObjectsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var handles = ReadHandles(parameters, "handles");
    var kind = (PluginRuntime.GetOptionalString(parameters, "kind") ?? "standard").ToLowerInvariant();
    var midOrdinate = PluginRuntime.GetOptionalDouble(parameters, "midOrdinate") ?? 0.1;
    var maxDistance = PluginRuntime.GetOptionalDouble(parameters, "maxDistance") ?? 0;
    var weedingDistance = PluginRuntime.GetOptionalDouble(parameters, "weedingDistance") ?? 0;
    var weedingAngle = PluginRuntime.GetOptionalDouble(parameters, "weedingAngle") ?? 0;
    if (kind is not ("standard" or "proximity" or "non_destructive"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "kind must be standard, proximity or non_destructive.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name);
      var ids = ResolveEntities(database, transaction, handles, entity =>
        entity is Polyline or Polyline3d or Polyline2d or FeatureLine or Line or Arc or Spline,
        "a polyline, 3D polyline, feature line, line, arc or spline");
      var warnings = new List<string>();
      if (surface.BoundariesDefinition.Count > 0)
      {
        warnings.Add("The surface already has a boundary: this breakline is added after it, so if it runs outside an outer boundary the surface can grow past it. Keep the outer boundary as the last operation (re-add it last if needed).");
      }

      var pointsBefore = PointCount(surface);
      var collection = new ObjectIdCollection(ids.ToArray());
      switch (kind)
      {
        case "proximity":
          surface.BreaklinesDefinition.AddProximityBreaklines(collection, midOrdinate);
          break;
        case "non_destructive":
          surface.BreaklinesDefinition.AddNonDestructiveBreaklines(collection, midOrdinate);
          break;
        default:
          surface.BreaklinesDefinition.AddStandardBreaklines(collection, midOrdinate, maxDistance, weedingDistance, weedingAngle);
          break;
      }

      surface.Rebuild();
      var operations = surface.BreaklinesDefinition.Count;
      PostCommitVerification.ExpectNumber<TinSurface>(surface.ObjectId, "breakline operations", operations, s => s.BreaklinesDefinition.Count, 0);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["kind"] = kind,
        ["objects"] = ids.Count,
        ["breaklineOperations"] = operations,
        ["pointsBefore"] = pointsBefore,
        ["pointsAfter"] = PointCount(surface),
        ["warnings"] = warnings,
      };
    });
  }

  /// <summary>
  /// surfaceAddContoursFromObjects: adds the drawing objects <c>handles</c> (polylines, 2D or 3D polylines) as contour
  /// data of TIN surface <c>name</c>, Civil 3D's ContoursDefinition.AddContours (idea from Jjo37/new-acad): the usual
  /// way to build existing ground from a topo's contour lines. Each contour is tessellated at <c>midOrdinate</c>
  /// (default 0.1), supplemented every <c>maxDistance</c> (default 50) and weeded at <c>weedingDistance</c> /
  /// <c>weedingAngle</c> (default 0 = keep every vertex); maxDistance must exceed weedingDistance, or Civil 3D throws.
  /// Objects at elevation 0 are left out and listed (almost always contours never given an elevation) unless
  /// <c>includeZero</c>. Rebuilds the surface. Warns when the surface already has a boundary. Refuses an unknown handle
  /// or another kind of object (CIVIL3D.INVALID_INPUT), an unknown surface, a data-shortcut reference. Up to 5,000
  /// handles, as the tool's schema says (the plugin stopped at 1,000).
  /// </summary>
  public static Task<object?> SurfaceAddContoursFromObjectsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var handles = ReadHandles(parameters, "handles", 5000);
    var midOrdinate = PluginRuntime.GetOptionalDouble(parameters, "midOrdinate") ?? 0.1;
    var maxDistance = PluginRuntime.GetOptionalDouble(parameters, "maxDistance") ?? 50;
    var weedingDistance = PluginRuntime.GetOptionalDouble(parameters, "weedingDistance") ?? 0;
    var weedingAngle = PluginRuntime.GetOptionalDouble(parameters, "weedingAngle") ?? 0;
    var includeZero = PluginRuntime.GetOptionalBool(parameters, "includeZero") ?? false;
    if (!(maxDistance > weedingDistance))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"maxDistance ({maxDistance}) must be greater than weedingDistance ({weedingDistance}): Civil 3D refuses contours otherwise.");
    }

    if (!(midOrdinate > 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"midOrdinate must be positive, not {midOrdinate}.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name);
      var ids = ResolveEntities(database, transaction, handles, entity => entity is Polyline or Polyline2d or Polyline3d,
        "a polyline, 2D polyline or 3D polyline");
      var used = new List<ObjectId>();
      var skipped = new List<string>();
      var notLevel = new List<string>();
      foreach (var id in ids)
      {
        var curve = (Curve)transaction.GetObject(id, OpenMode.ForRead);
        var (low, high) = ElevationRange(curve, transaction);
        if (!includeZero && Math.Abs(low) < 1e-9 && Math.Abs(high) < 1e-9)
        {
          skipped.Add(curve.Handle.ToString());
          continue;
        }

        if (high - low > 1e-6) notLevel.Add(curve.Handle.ToString());
        used.Add(id);
      }

      if (used.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Every object given is at elevation 0 ({string.Join(", ", skipped)}), so nothing was added. Give the contours their elevations first, or send includeZero: true if 0 is real.");
      }

      var warnings = new List<string>();
      if (surface.BoundariesDefinition.Count > 0)
      {
        warnings.Add("The surface already has a boundary: these contours are added after it. Keep the outer boundary as the last operation (re-add it last if needed).");
      }

      if (notLevel.Count > 0)
      {
        warnings.Add($"{notLevel.Count} object(s) aren't level ({string.Join(", ", notLevel.Take(10))}): a contour has one elevation; check these are contours and not breaklines.");
      }

      var pointsBefore = PointCount(surface);
      var before = surface.ContoursDefinition.Count;
      surface.ContoursDefinition.AddContours(new ObjectIdCollection(used.ToArray()), midOrdinate, maxDistance, weedingDistance, weedingAngle);
      surface.Rebuild();
      PostCommitVerification.ExpectNumber<TinSurface>(surface.ObjectId, "contour operations", before + 1, s => s.ContoursDefinition.Count, 0);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["contours"] = used.Count,
        ["skippedAtZero"] = skipped,
        ["contourOperations"] = before + 1,
        ["pointsBefore"] = pointsBefore,
        ["pointsAfter"] = PointCount(surface),
        ["warnings"] = warnings,
      };
    });
  }

  /// <summary>The lowest and highest elevation of a contour object: a light polyline's Elevation, else its vertices'.</summary>
  private static (double Low, double High) ElevationRange(Curve curve, Transaction transaction)
  {
    if (curve is Polyline light) return (light.Elevation, light.Elevation);
    var low = double.MaxValue;
    var high = double.MinValue;
    if (curve is Polyline3d polyline3d)
    {
      foreach (ObjectId vertexId in polyline3d)
      {
        var z = ((PolylineVertex3d)transaction.GetObject(vertexId, OpenMode.ForRead)).Position.Z;
        low = Math.Min(low, z);
        high = Math.Max(high, z);
      }
    }
    else if (curve is Polyline2d polyline2d)
    {
      return (polyline2d.Elevation, polyline2d.Elevation);
    }

    return low <= high ? (low, high) : (0, 0);
  }

  /// <summary>
  /// surfaceAddBoundaryFromObject: adds the closed drawing object <c>handle</c> (closed polyline, 3D polyline or
  /// feature line) as a boundary of surface <c>name</c>: <c>boundaryType</c> outer (default), hide, show or data_clip;
  /// <c>nonDestructive</c> (default true) cuts triangles at the boundary instead of dropping whole ones. Rebuilds the
  /// surface. Civil 3D reads the object again whenever the surface is rebuilt, but doesn't rebuild it when the object
  /// changes. With <c>link</c> the drawing also keeps which object it was, so surfaceUpdateBoundaries (or the user's
  /// C3DBOUNDARYUPDATE) finds and updates it after an edit; a boundary of exactly this
  /// shape that is already there is then linked instead of a second one added. An open object is refused (CIVIL3D.INVALID_INPUT): Civil 3D would close it with a straight line.
  /// </summary>
  public static Task<object?> SurfaceAddBoundaryFromObjectAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var boundaryType = (PluginRuntime.GetOptionalString(parameters, "boundaryType") ?? "outer").ToLowerInvariant();
    var nonDestructive = PluginRuntime.GetOptionalBool(parameters, "nonDestructive") ?? true;
    var midOrdinate = PluginRuntime.GetOptionalDouble(parameters, "midOrdinate") ?? 0.1;
    var link = PluginRuntime.GetOptionalBool(parameters, "link") ?? false;
    var type = SurfaceEditCommands.BoundaryType(boundaryType);

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(surface);
      var id = ResolveEntities(database, transaction, new[] { handle }, entity => entity is Polyline or Polyline3d or Polyline2d or FeatureLine,
        "a closed polyline, 3D polyline or feature line")[0];
      var outline = (Curve)transaction.GetObject(id, OpenMode.ForRead);
      if (!outline.Closed && outline.StartPoint.DistanceTo(outline.EndPoint) > 1e-6)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Object '{handle}' is open: a boundary must be a closed outline (Civil 3D would close it with a straight line). Close it first.");
      }

      if (link)
      {
        var tin = surface as TinSurface ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{surface.Name}' isn't a TIN surface, so its boundary can't be linked.");
        Dictionary<string, object?>? answer = null;
        SurfaceEditCommands.Refusals(() =>
        {
          var (boundary, existed) = Extras.SurfaceBoundaries.AddLinked(tin, transaction, id, type, nonDestructive, midOrdinate);
          tin.Rebuild(); // also for one that was there: its outline may have been changed since
          var linkedCount = tin.BoundariesDefinition.Count;
          PostCommitVerification.ExpectNumber<CivilSurface>(tin.ObjectId, "boundary operations", linkedCount, s => s.BoundariesDefinition.Count, 0);
          answer = new Dictionary<string, object?>
          {
            ["surfaceName"] = tin.Name,
            ["boundaryType"] = Extras.SurfaceBoundaries.NameOf(boundary.BoundaryType),
            ["nonDestructive"] = boundary.IsTrimmed,
            ["boundaries"] = linkedCount,
            ["linkedTo"] = handle,
            ["note"] = (existed ? "The surface already had a boundary of this shape, so that one was linked and kept its type. " : string.Empty)
              + "After the outline is edited, use update_boundaries (or the user's Update Boundaries button): the surface doesn't rebuild by itself.",
          };
        });
        return answer;
      }

      var before = surface.BoundariesDefinition.Count;
      surface.BoundariesDefinition.AddBoundaries(new ObjectIdCollection(new[] { id }), midOrdinate, type, nonDestructive);
      surface.Rebuild();
      PostCommitVerification.ExpectNumber<CivilSurface>(surface.ObjectId, "boundary operations", before + 1, s => s.BoundariesDefinition.Count, 0);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["boundaryType"] = boundaryType,
        ["nonDestructive"] = nonDestructive,
        ["boundaries"] = before + 1,
        ["note"] = "The surface doesn't rebuild by itself when the outline is edited; with link=true, update_boundaries finds the boundary and updates it.",
      };
    });
  }

  /// <summary>
  /// surfacePaste: pastes surface <c>pasteSurface</c> into TIN surface <c>name</c> (the pasted one wins where they
  /// overlap) and rebuilds it. Refuses the same surface, a volume surface, and a paste that would loop (the pasted
  /// surface already pastes in the target).
  /// </summary>
  public static Task<object?> SurfacePasteAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var pasteName = PluginRuntime.GetRequiredString(parameters, "pasteSurface");
    if (string.Equals(name, pasteName, StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "A surface can't be pasted into itself.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name);
      var pasted = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, pasteName, OpenMode.ForRead);
      if (pasted is TinVolumeSurface or GridVolumeSurface)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{pasted.Name}' is a volume surface; only elevation surfaces can be pasted.");
      }

      if (pasted is TinSurface pastedTin && PastesIn(pastedTin, surface.ObjectId, transaction))
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"'{pasted.Name}' already has '{surface.Name}' pasted in, so this paste would loop.");
      }

      surface.PasteSurface(pasted.ObjectId);
      surface.Rebuild();
      PostCommitVerification.ExpectFact<TinSurface>(surface.ObjectId, $"{pasted.Name} is pasted in", s => PastesIn(s, pasted.ObjectId, null));
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["pasted"] = pasted.Name,
        ["points"] = PointCount(surface),
      };
    });
  }

  /// <summary>
  /// surfaceSetAnalysis: writes the elevation or slope bands (<c>kind</c> elevations or slopes) of surface <c>name</c>,
  /// which its style's Elevations / Slopes display then colours: either <c>ranges</c> [{min, max, color? (ACI 1-255)}]
  /// or <c>count</c> equal bands over the surface's range (elevations) or 0..<c>maxSlope</c>. Slopes are given in
  /// percent unless <c>slopeUnit</c> is "ratio" (Civil 3D stores ratios). Warns when the style hides that display, as
  /// the bands are then stored but invisible.
  /// </summary>
  public static Task<object?> SurfaceSetAnalysisAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var kind = (PluginRuntime.GetRequiredString(parameters, "kind")).ToLowerInvariant();
    var count = PluginRuntime.GetOptionalInt(parameters, "count");
    var ranges = PluginRuntime.GetParameter(parameters, "ranges") as JsonArray;
    var percent = !string.Equals(PluginRuntime.GetOptionalString(parameters, "slopeUnit"), "ratio", StringComparison.OrdinalIgnoreCase);
    var maxSlope = PluginRuntime.GetOptionalDouble(parameters, "maxSlope");
    if (kind is not ("elevations" or "slopes"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "kind must be elevations or slopes.");
    }

    if ((ranges == null) == (count == null))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give ranges [{min, max, color?}] or count (equal bands), not both.");
    }

    if (count is < 1 or > 64)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "count must be 1 to 64.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);
      var bands = new List<(double Min, double Max, short Color)>();
      if (ranges != null)
      {
        for (var index = 0; index < ranges.Count; index++)
        {
          if (ranges[index] is not JsonObject range || range["min"]?.GetValue<double>() is not { } min || range["max"]?.GetValue<double>() is not { } max || !(max > min))
          {
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"ranges[{index}] needs min and max with max > min.");
          }

          var color = range["color"] is JsonValue colorValue && colorValue.TryGetValue<int>(out var aci) ? aci : RampColor(index, ranges.Count);
          bands.Add((min, max, (short)Math.Clamp(color, 1, 255)));
        }
      }
      else
      {
        double low, high;
        if (kind == "elevations")
        {
          var properties = surface.GetGeneralProperties();
          (low, high) = (properties.MinimumElevation, properties.MaximumElevation);
        }
        else
        {
          (low, high) = (0, maxSlope ?? (percent ? 50 : 0.5));
        }

        if (!(high > low))
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"The {kind} range {low}..{high} is empty: give ranges instead.");
        }

        var step = (high - low) / count!.Value;
        for (var index = 0; index < count.Value; index++)
        {
          bands.Add((low + index * step, index == count.Value - 1 ? high : low + (index + 1) * step, (short)RampColor(index, count.Value)));
        }
      }

      if (kind == "elevations")
      {
        surface.Analysis.SetElevationData(bands.Select(band =>
          new SurfaceAnalysisElevationData(band.Min, band.Max, Color.FromColorIndex(ColorMethod.ByAci, band.Color))).ToArray());
      }
      else
      {
        // Stored as ratios (rise / run): 5 % is 0.05.
        var scale = percent ? 0.01 : 1.0;
        surface.Analysis.SetSlopeData(bands.Select(band =>
          new SurfaceAnalysisSlopeData(band.Min * scale, band.Max * scale, Color.FromColorIndex(ColorMethod.ByAci, band.Color))).ToArray());
      }

      var warnings = new List<string>();
      if (!StyleShows(surface, transaction, kind == "elevations" ? SurfaceDisplayStyleType.Elevations : SurfaceDisplayStyleType.Slopes))
      {
        warnings.Add($"The surface's style doesn't show {kind} in plan, so the bands are stored but invisible: use a style that shows them (e.g. an elevation banding style).");
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["kind"] = kind,
        ["unit"] = kind == "slopes" ? (percent ? "percent" : "ratio") : CivilObjectUtils.LinearUnits(database),
        ["bands"] = bands.Select(band => new Dictionary<string, object?> { ["min"] = band.Min, ["max"] = band.Max, ["color"] = band.Color }).ToList(),
        ["warnings"] = warnings,
      };
    });
  }

  /// <summary>The TIN surface <paramref name="name"/> for a geometry edit (refuses another surface type or a reference).</summary>
  private static TinSurface Tin(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, string name)
  {
    var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);
    CivilObjectUtils.RequireOwnGeometry(surface);
    return surface as TinSurface
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{surface.Name}' is a {surface.GetType().Name}; this edit works on TIN surfaces.");
  }

  private static int? PointCount(CivilSurface surface)
  {
    try { return surface.GetGeneralProperties().NumberOfPoints; }
    catch (Exception) { return null; }
  }

  /// <summary>Whether <paramref name="surface"/>'s definition pastes in <paramref name="pastedId"/>.</summary>
  private static bool PastesIn(TinSurface surface, ObjectId pastedId, Transaction? transaction)
  {
    var operations = surface.Operations;
    for (var index = 0; index < operations.Count; index++)
    {
      if (operations[index] is SurfaceOperationPasteSurface paste && paste.SurfaceId == pastedId) return true;
    }

    return false;
  }

  /// <summary>Whether the surface's style shows <paramref name="display"/> in plan (true when it can't be read).</summary>
  private static bool StyleShows(CivilSurface surface, Transaction transaction, SurfaceDisplayStyleType display)
  {
    try
    {
      var style = (SurfaceStyle)transaction.GetObject(surface.StyleId, OpenMode.ForRead);
      return style.GetDisplayStylePlan(display).Visible;
    }
    catch (Exception)
    {
      return true;
    }
  }

  /// <summary>An ACI colour from blue (low) through green and yellow to red (high).</summary>
  private static int RampColor(int index, int count)
  {
    int[] ramp = { 5, 150, 130, 3, 62, 2, 42, 30, 1 };
    return ramp[count <= 1 ? 0 : (int)Math.Round(index * (ramp.Length - 1) / (double)(count - 1))];
  }

  private static List<string> ReadHandles(JsonObject? parameters, string key, int maximum = 1000)
  {
    var array = PluginRuntime.GetParameter(parameters, key) as JsonArray;
    var handles = array?.Select(node => node?.GetValue<string>()).Where(text => !string.IsNullOrWhiteSpace(text)).Cast<string>().ToList();
    if (handles == null || handles.Count == 0 || handles.Count > maximum)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{key} must list 1 to {maximum} object handles.");
    }

    return handles;
  }

  /// <summary>The entities with <paramref name="handles"/>, each one accepted by <paramref name="accepts"/>.</summary>
  private static List<ObjectId> ResolveEntities(Database database, Transaction transaction, IEnumerable<string> handles,
    Func<Autodesk.AutoCAD.DatabaseServices.Entity, bool> accepts, string what)
  {
    var ids = new List<ObjectId>();
    foreach (var handle in handles)
    {
      if (!long.TryParse(handle, System.Globalization.NumberStyles.HexNumber, null, out var value)
        || !database.TryGetObjectId(new Handle(value), out var id) || id.IsErased)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No object with handle '{handle}'.");
      }

      if (transaction.GetObject(id, OpenMode.ForRead) is not Autodesk.AutoCAD.DatabaseServices.Entity entity || !accepts(entity))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Object '{handle}' must be {what}.");
      }

      ids.Add(id);
    }

    return ids;
  }
}
