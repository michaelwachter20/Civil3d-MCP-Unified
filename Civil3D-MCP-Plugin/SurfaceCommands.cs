// SurfaceCommands.cs - surfaces (civil3d_surface, src/tools/domains/surfaceDomain.ts, including its comparison and
// drainage workflows; workflowDomain.ts also calls calculateSurfaceVolume). Methods (CommandDispatcher.cs): listSurfaces,
// getSurface, getSurfaceElevation, getSurfaceElevationsAlong, getSurfaceStatistics, getSurfaceStatisticsDetailed,
// sampleSurfaceElevations, createSurface, deleteSurface, addSurfacePoints, addSurfaceBreakline, addSurfaceBoundary,
// extractSurfaceContours, computeSurfaceVolume, calculateSurfaceVolume, getSurfaceVolumeReport,
// calculateSurfaceVolumeByRegion, analyzeSurfaceSlope/Elevation/Directions, setSurfaceContourInterval,
// addSurfaceWatershed(s), createSurfaceFromDem. Reads: CivilExecution.ReadAsync (no undo step). Writes: WriteAsync (one
// transaction, one undo step). Exact volumes: MeasureAsync (a temporary TIN volume surface under the lock, never
// committed). Watersheds: WithDocumentLockAsync plus LandCom (COM). The DEM path goes through FileBoundary.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods behind the civil3d_surface tool (src/tools/domains/surfaceDomain.ts): listing and inspecting
/// surfaces, sampling elevations, adding TIN data (points, breaklines, boundaries), contours, volumes, the stored
/// analysis ranges, and DEM import. Each method is registered by name in CommandDispatcher.cs.
///
/// Reads go through CivilExecution.ReadAsync and writes through WriteAsync, so they share the host queue and a write is
/// one undo step. Surfaces are found by name (case-insensitive) with CivilObjectUtils.FindSurfaceByName; a missing one
/// is CIVIL3D.OBJECT_NOT_FOUND.
///
/// The TIN volume methods create a temporary TIN volume surface through CivilExecution.MeasureAsync: under the document
/// lock (Civil 3D won't create one without it), but never committed, so the volume surface is discarded with the
/// transaction and the drawing is left unchanged apart from one blank undo step (scripts/live-host-smoke.mjs checks
/// that the surface list is the same before and after).
/// </summary>
public static class SurfaceCommands
{
  /// <summary>Lists every surface in the drawing: name, handle, type (TIN, Grid, TINVolume), and whether it is a data
  /// reference (with its source path).</summary>
  public static Task<object?> ListSurfacesAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surfaces = civilDoc.GetSurfaceIds()
        .Cast<ObjectId>()
        .Select(id => CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, id, OpenMode.ForRead))
        .Select(surface => new Dictionary<string, object?>
        {
          ["name"] = surface.Name,
          ["handle"] = CivilObjectUtils.GetHandle(surface),
          ["type"] = MapSurfaceType(surface),
          ["isReference"] = surface.IsReferenceObject,
          // No ReferencePath on 2027's surfaces (always null): the data shortcut's own source (ADN review 2026-12-10).
          ["sourcePath"] = surface.IsReferenceObject ? DataShortcutCommands.ReferenceSourceDrawing(surface) : null,
        })
        .ToList();

      return new Dictionary<string, object?>
      {
        ["surfaces"] = surfaces,
      };
    });
  }

  /// <summary>
  /// One surface's detail for <c>name</c>: style, layer, elevation and area statistics, triangle count (TIN only),
  /// bounding box and drawing units. <c>dependentAlignments</c>, <c>dependentCorridors</c>, <c>dependentSurfaces</c>
  /// and <c>dependentSampleLineGroups</c> list what uses the surface (see <see cref="Dependents"/>); a surface with no
  /// points has zero statistics and a note.
  /// Read-only. CIVIL3D.OBJECT_NOT_FOUND for an unknown name.
  /// </summary>
  public static Task<object?> GetSurfaceAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      // An empty surface can still be used (a corridor target, a volume surface's base), so it is read for both.
      var dependents = Dependents(civilDoc, transaction, surface.ObjectId);
      if (IsEmpty(surface))
      {
        return new Dictionary<string, object?>
        {
          ["name"] = surface.Name,
          ["handle"] = CivilObjectUtils.GetHandle(surface),
          ["type"] = MapSurfaceType(surface),
          ["style"] = CivilObjectUtils.GetName(transaction.GetObject(surface.StyleId, OpenMode.ForRead)) ?? string.Empty,
          ["layer"] = surface.Layer,
          ["statistics"] = EmptyStatistics(),
          ["boundingBox"] = new Dictionary<string, object?> { ["minX"] = 0.0, ["minY"] = 0.0, ["maxX"] = 0.0, ["maxY"] = 0.0 },
          ["units"] = CivilObjectUtils.LinearUnits(database),
          ["isReference"] = surface.IsReferenceObject,
          ["dependentAlignments"] = dependents.Alignments,
          ["dependentCorridors"] = dependents.Corridors,
          ["dependentSurfaces"] = dependents.Surfaces,
          ["dependentSampleLineGroups"] = null,
          ["note"] = "This surface has no points yet.",
        };
      }

      var generalProperties = surface.GetGeneralProperties();
      var terrainProperties = GetTerrainProperties(surface);
      var extents = surface.GeometricExtents;

      return new Dictionary<string, object?>
      {
        ["name"] = surface.Name,
        ["handle"] = CivilObjectUtils.GetHandle(surface),
        ["type"] = MapSurfaceType(surface),
        ["style"] = CivilObjectUtils.GetName(transaction.GetObject(surface.StyleId, OpenMode.ForRead)) ?? string.Empty,
        ["layer"] = surface.Layer,
        ["statistics"] = new Dictionary<string, object?>
        {
          ["minimumElevation"] = generalProperties.MinimumElevation,
          ["maximumElevation"] = generalProperties.MaximumElevation,
          ["meanElevation"] = generalProperties.MeanElevation,
          ["area2d"] = terrainProperties?.SurfaceArea2D,
          ["area3d"] = terrainProperties?.SurfaceArea3D,
          ["numberOfPoints"] = generalProperties.NumberOfPoints,
          ["numberOfTriangles"] = GetTriangleCount(surface),
        },
        ["boundingBox"] = new Dictionary<string, object?>
        {
          ["minX"] = extents.MinPoint.X,
          ["minY"] = extents.MinPoint.Y,
          ["maxX"] = extents.MaxPoint.X,
          ["maxY"] = extents.MaxPoint.Y,
        },
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["isReference"] = surface.IsReferenceObject,
        // 2026-12-03 review: one Dependents pass (it walked every alignment, corridor and network twice), and the
        // surfaces that paste this one in are listed too.
        ["dependentAlignments"] = dependents.Alignments,
        ["dependentCorridors"] = dependents.Corridors,
        ["dependentSurfaces"] = dependents.Surfaces,
        // Null, not an empty list: these aren't looked at (see Dependents), and [] read as "none use it".
        ["dependentSampleLineGroups"] = null,
      };
    });
  }

  /// <summary>
  /// What uses a surface: alignments with a profile sampled from it, corridors with a target on it, pipe networks with
  /// it as their reference, and surfaces with a paste-surface operation of it. TIN volume surfaces and sample line groups
  /// aren't checked: reading what they use needs them open for write, which crashed Civil 3D in this read (live 2026-12-04). Each list
  /// holds names; a surface is listed as "surface X (paste)".
  /// </summary>
  private static SurfaceDependents Dependents(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, ObjectId surfaceId)
  {
    var alignments = new List<string>();
    foreach (ObjectId alignmentId in civilDoc.GetAlignmentIds())
    {
      var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignmentId, OpenMode.ForRead);
      // Only a surface profile has a source: asking a layout profile for one throws.
      if (alignment.GetProfileIds().Cast<ObjectId>()
        .Select(id => CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead))
        .Any(profile => profile.ProfileType == ProfileType.EG && profile.DataSourceId == surfaceId))
      {
        alignments.Add(alignment.Name);
      }
    }

    var corridors = new List<string>();
    foreach (ObjectId corridorId in civilDoc.CorridorCollection)
    {
      var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForRead);
      var targets = corridor.Baselines.SelectMany(baseline => baseline.BaselineRegions).SelectMany(region => region.GetTargets());
      if (targets.Any(target => target.TargetIds.Contains(surfaceId)))
      {
        corridors.Add(corridor.Name);
      }
    }

    var networks = PipeNetworkCommands.NetworksOnSurface(civilDoc, transaction, surfaceId);

    // 2026-12-03 review: deleting a surface that another surface pastes in left that surface silently changed; it now
    // counts as a use.
    var surfaces = new List<string>();
    foreach (ObjectId otherId in civilDoc.GetSurfaceIds())
    {
      if (otherId == surfaceId || otherId.IsErased) continue;
      var other = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, otherId, OpenMode.ForRead);
      // A volume surface's base and comparison can only be read with GetVolumeProperties, which needs the volume surface
      // open for write (it crashed Civil 3D with eNotOpenForWrite here, live 2026-12-04), so volume surfaces aren't checked.
      if (other is TinVolumeSurface or GridVolumeSurface) continue;

      try
      {
        var operations = other.Operations;
        for (var index = 0; index < (operations?.Count ?? 0); index++)
        {
          if (operations![index] is SurfaceOperationPasteSurface paste && paste.SurfaceId == surfaceId)
          {
            surfaces.Add($"surface {other.Name} (paste)");
            break;
          }
        }
      }
      catch (Exception exception) when (exception is not JsonRpcDispatchException)
      {
        // A surface whose definition can't be read (a data reference has none here) is reported, not counted as a
        // user: the read must not fail over it.
        PluginLog.Warn("SurfaceCommands", $"Couldn't read the definition of surface '{other.Name}' for its uses: {exception.Message}");
      }
    }

    // Sample line groups aren't checked: their section sources can only be read with SampleLineGroup.GetSectionSources(),
    // which updates the group and crashed Civil 3D (eNotOpenForWrite) on a group opened for read in this read-only
    // request (live 2026-12-04; ScriptSandbox blocks the same call in scripts).
    return new SurfaceDependents(alignments, corridors, networks, surfaces);
  }

  /// <summary>What <see cref="Dependents"/> can't check, as words ("2 volume surface(s) and 1 sample line group(s)"), or
  /// null when the drawing has none.</summary>
  private static string? UncheckedUsers(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, ObjectId surfaceId)
  {
    var volumeSurfaces = civilDoc.GetSurfaceIds().Cast<ObjectId>()
      .Count(id => id != surfaceId && !id.IsErased
        && transaction.GetObject(id, OpenMode.ForRead) is TinVolumeSurface or GridVolumeSurface);
    var groups = civilDoc.GetAlignmentIds().Cast<ObjectId>()
      .Sum(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead).GetSampleLineGroupIds().Count);
    var parts = new List<string>();
    if (volumeSurfaces > 0) parts.Add($"{volumeSurfaces} volume surface(s)");
    if (groups > 0) parts.Add($"{groups} sample line group(s)");
    return parts.Count == 0 ? null : string.Join(" and ", parts);
  }

  /// <summary>The names of what uses a surface (see <see cref="Dependents"/>).</summary>
  private sealed record SurfaceDependents(
    List<string> Alignments, List<string> Corridors, List<string> Networks, List<string> Surfaces);

  /// <summary>Whether a surface has no points: its statistics and extents throw then ("no point or triangle").</summary>
  internal static bool IsEmpty(CivilSurface surface)
  {
    try
    {
      return surface.GetGeneralProperties().NumberOfPoints == 0;
    }
    catch (InvalidOperationException)
    {
      return true;
    }
  }

  /// <summary>All-zero statistics for a surface with no points.</summary>
  private static Dictionary<string, object?> EmptyStatistics() => new()
  {
    ["minimumElevation"] = 0.0,
    ["maximumElevation"] = 0.0,
    ["meanElevation"] = 0.0,
    ["area2d"] = 0.0,
    ["area3d"] = 0.0,
    ["numberOfPoints"] = 0,
    ["numberOfTriangles"] = 0,
  };

  /// <summary>Elevation of surface <c>name</c> at (<c>x</c>, <c>y</c>), with the slope there: <c>slope</c> (Civil 3D's
  /// FindSlopeAtXY, a ratio: 0.05 is 5 %), <c>slopePercent</c>, and which way the ground falls (<c>downhillAzimuth</c>,
  /// degrees clockwise from north, from the elevations 0.01 either side). Slope fields are null where Civil 3D can't
  /// give them (a flat spot has no downhill direction). A point outside the surface is CIVIL3D.API_ERROR, not a null
  /// elevation. Idea from the 2026-12-10 reviews.</summary>
  public static Task<object?> GetSurfaceElevationAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var elevation = InvokeSurfaceElevation(surface, x, y);
      double? slope = null, downhillAzimuth = null;
      try { slope = surface.FindSlopeAtXY(x, y); }
      catch (Exception) { slope = null; }
      try
      {
        const double step = 0.01;
        var east = (InvokeSurfaceElevation(surface, x + step, y) - InvokeSurfaceElevation(surface, x - step, y)) / (2 * step);
        var north = (InvokeSurfaceElevation(surface, x, y + step) - InvokeSurfaceElevation(surface, x, y - step)) / (2 * step);
        if (Math.Abs(east) + Math.Abs(north) > 1e-12)
        {
          // Downhill is against the gradient; azimuth counts clockwise from north.
          var azimuth = Math.Atan2(-east, -north) * 180 / Math.PI;
          downhillAzimuth = Math.Round(azimuth < 0 ? azimuth + 360 : azimuth, 4);
        }
      }
      catch (Exception) { downhillAzimuth = null; } // at the surface's edge a neighbour is off it
      if (slope is { } s && !double.IsFinite(s)) slope = null;

      return new Dictionary<string, object?>
      {
        ["elevation"] = elevation,
        ["slope"] = slope,
        ["slopePercent"] = slope is { } ratio ? Math.Round(ratio * 100, 4) : null,
        ["downhillAzimuth"] = downhillAzimuth,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["surfaceName"] = surface.Name,
      };
    });
  }

  /// <summary>Elevations of surface <c>name</c> at each of <c>points</c> ([{x, y}]). A point off the surface keeps its
  /// row with elevation null and status "outside_surface" (it used to fail the whole call); <c>outside</c> counts them.
  /// More than <see cref="MaxListedSamples"/> points, or a point without numeric x/y, is CIVIL3D.INVALID_INPUT.</summary>
  public static Task<object?> GetSurfaceElevationsAlongAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    // Read and checked before the host queue (2026-12-03 review): a point that wasn't an object was dropped, a
    // missing coordinate was a NullReferenceException, and the list had no limit.
    var points = StationMath.ReadVertices(PluginRuntime.GetParameter(parameters, "points") as JsonArray,
      "getSurfaceElevationsAlong", minimumCount: 1, maximumCount: MaxListedSamples);

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var samples = new List<Dictionary<string, object?>>(points.Count);
      foreach (var (x, y, _) in points)
      {
        samples.Add(SampleRow(surface, x, y));
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["samples"] = samples,
        ["outside"] = samples.Count(sample => sample["elevation"] == null),
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  /// <summary>Elevation range, mean, 2D/3D area, point and triangle counts of surface <c>name</c>.
  /// <c>analysisType</c> is only echoed back.</summary>
  public static Task<object?> GetSurfaceStatisticsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var analysisType = PluginRuntime.GetOptionalString(parameters, "analysisType");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      if (IsEmpty(surface))
      {
        var empty = EmptyStatistics();
        empty["surfaceName"] = surface.Name;
        empty["analysisType"] = analysisType;
        empty["note"] = "This surface has no points yet.";
        return empty;
      }

      var generalProperties = surface.GetGeneralProperties();
      var terrainProperties = GetTerrainProperties(surface);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["analysisType"] = analysisType,
        ["minimumElevation"] = generalProperties.MinimumElevation,
        ["maximumElevation"] = generalProperties.MaximumElevation,
        ["meanElevation"] = generalProperties.MeanElevation,
        ["area2d"] = terrainProperties?.SurfaceArea2D,
        ["area3d"] = terrainProperties?.SurfaceArea3D,
        ["numberOfPoints"] = generalProperties.NumberOfPoints,
        ["numberOfTriangles"] = GetTriangleCount(surface),
      };
    });
  }

  /// <summary>Creates an empty TIN surface <c>name</c> with an optional <c>style</c> (default style when missing),
  /// <c>layer</c> and <c>description</c>. Data is added afterwards with the add* methods. Changes the drawing (one undo
  /// step). CIVIL3D.CONFLICT when a surface already has that name (case-insensitive).</summary>
  public static Task<object?> CreateSurfaceAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      RequireNewSurfaceName(civilDoc, transaction, name);

      var styleId = LookupUtils.GetSurfaceStyleId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "style"));
      var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
      var layerId = LookupUtils.GetLayerId(database, transaction, layerName);
      var surfaceId = CreateTinSurface(name, styleId);
      var surface = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, surfaceId, OpenMode.ForWrite);
      if (!string.IsNullOrWhiteSpace(layerName))
      {
        surface.LayerId = layerId;
      }

      var description = PluginRuntime.GetOptionalString(parameters, "description");
      if (!string.IsNullOrWhiteSpace(description))
      {
        surface.Description = description;
      }

      PostCommitVerification.ExpectText<CivilSurface>(surfaceId, "surface name", name, s => s.Name, exactCase: true);

      return new Dictionary<string, object?>
      {
        ["name"] = surface.Name,
        ["handle"] = CivilObjectUtils.GetHandle(surface),
        ["created"] = true,
      };
    });
  }

  /// <summary>CIVIL3D.CONFLICT when a surface already has this name: Civil 3D would quietly make "EG (1)" and leave the
  /// caller adding points to the wrong surface.</summary>
  private static void RequireNewSurfaceName(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, string name)
  {
    foreach (ObjectId existingId in civilDoc.GetSurfaceIds())
    {
      var existing = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, existingId, OpenMode.ForRead);
      if (string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"A surface named '{existing.Name}' is already in this drawing.");
      }
    }
  }

  /// <summary>Erases surface <c>name</c> (one undo step). Approval-gated on the TypeScript side. Refuses with
  /// CIVIL3D.CONFLICT, naming them, when alignments (EG profiles), corridors (targets), pipe networks or surfaces that
  /// paste it in use it; CIVIL3D.OBJECT_NOT_FOUND for an unknown name. Volume surfaces and sample line groups can't be
  /// checked (see <see cref="Dependents"/>), so the answer's <c>note</c> says when the drawing has any.</summary>
  public static Task<object?> DeleteSurfaceAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);
      var dependents = Dependents(civilDoc, transaction, surface.ObjectId);
      var users = dependents.Alignments.Select(item => $"alignment {item}")
        .Concat(dependents.Corridors.Select(item => $"corridor {item}"))
        .Concat(dependents.Networks.Select(item => $"pipe network {item}"))
        .Concat(dependents.Surfaces)
        .ToList();
      if (users.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Surface '{surface.Name}' is used by {string.Join(", ", users)}. Change those first.");
      }

      var unchecked_ = UncheckedUsers(civilDoc, transaction, surface.ObjectId);
      surface.Erase();
      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["deleted"] = true,
        ["note"] = unchecked_ == null ? null : $"Not checked whether these used it: {unchecked_}. Look at them, and undo if one did.",
      };
    });
  }

  /// <summary>Adds <c>points</c> ([{x, y, z}], z required) as TIN vertices to surface <c>name</c> and rebuilds it.
  /// Only TIN surfaces accept vertices (CIVIL3D.API_ERROR otherwise). Reports points added and points ignored (on the
  /// XY of an existing vertex). Changes the drawing (one undo step).</summary>
  public static Task<object?> AddSurfacePointsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var points = ParseRequiredPoint3dArray(parameters, "points", "addSurfacePoints requires at least one point.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(surface);
      if (surface is not TinSurface tinSurface)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Adding TIN vertices is not supported for surface type '{surface.GetType().Name}'.");
      }
      var pointsBefore = IsEmpty(surface) ? 0 : surface.GetGeneralProperties().NumberOfPoints;
      tinSurface.AddVertices(points);
      RebuildSurfaceIfAvailable(surface);

      // A point on the XY of an existing vertex isn't added, and Civil 3D doesn't say so.
      var added = surface.GetGeneralProperties().NumberOfPoints - pointsBefore;
      var pointsAfter = pointsBefore + added;
      PostCommitVerification.ExpectNumber<CivilSurface>(surface.ObjectId, "surface point count", pointsAfter,
        s => s.GetGeneralProperties().NumberOfPoints, 0);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["pointsAdded"] = added,
        ["pointsIgnored"] = points.Count - added,
        // It used to replace the surface's own description (audit 2026-12-22).
        ["note"] = string.Join(" ", new[]
        {
          points.Count <= added ? null : "Civil 3D leaves out a point at the same spot as another, and a lone point far off the edge that only a very flat triangle would reach.",
          string.IsNullOrWhiteSpace(description) ? null : "The description wasn't used: Civil 3D keeps none for added points, and the surface's own description is left as it is.",
        }.Where(part => part != null)) is { Length: > 0 } note ? note : null,
      };
    });
  }

  /// <summary>
  /// Adds one standard breakline through <c>points</c> (at least two, with z) to TIN surface <c>name</c> and rebuilds
  /// it. <c>description</c> is the breakline's own, as the surface's Definition lists it. Only <c>breaklineType = "standard"</c> is supported; other types are refused before anything changes, so the
  /// caller isn't left with a half-applied edit.
  /// </summary>
  public static Task<object?> AddSurfaceBreaklineAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var breaklineType = PluginRuntime.GetOptionalString(parameters, "breaklineType") ?? "standard";
    if (!string.Equals(breaklineType, "standard", StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        $"Breakline type '{breaklineType}' is not supported by this endpoint. No surface was modified; use breaklineType='standard'.");
    }
    var points = ParseRequiredPoint3dArray(parameters, "points", "addSurfaceBreakline requires at least two points.");
    if (points.Count < 2)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "addSurfaceBreakline requires at least two points.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(surface);
      if (surface is not TinSurface tinSurface)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Adding standard breaklines is not supported for surface type '{surface.GetType().Name}'.");
      }
      var operation = tinSurface.BreaklinesDefinition.AddStandardBreaklines(points, 1.0, 0.0, 0.0, 0.0);
      if (!string.IsNullOrWhiteSpace(description)) operation.Description = description;
      RebuildSurfaceIfAvailable(surface);

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["breaklineType"] = breaklineType,
        ["vertexCount"] = points.Count,
        ["description"] = operation.Description,
      };
    });
  }

  /// <summary>Adds a boundary polygon (<c>points</c>, at least three, x/y only) of type <c>boundaryType</c>
  /// (outer by default; show, hide, data clip) to surface <c>name</c> and rebuilds it. Changes the drawing (one undo
  /// step). CIVIL3D.INVALID_INPUT for too few points or an unknown type.</summary>
  public static Task<object?> AddSurfaceBoundaryAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var boundaryType = PluginRuntime.GetOptionalString(parameters, "boundaryType") ?? "outer";
    var points = ParseRequiredPoint2dArray(parameters, "points", "addSurfaceBoundary requires at least three points.");
    if (points.Count < 3)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "addSurfaceBoundary requires at least three points.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(surface);
      surface.BoundariesDefinition.AddBoundaries(points, 1.0, ResolveBoundaryType(boundaryType), true);

      RebuildSurfaceIfAvailable(surface);

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["boundaryType"] = boundaryType,
        ["vertexCount"] = points.Count,
      };
    });
  }

  /// <summary>
  /// Extracts contours of surface <c>name</c> as drawing objects at <c>minorInterval</c>, and again at
  /// <c>majorInterval</c> when it differs, returning their handles. It is a write (new objects in model space) although
  /// the surface itself is only read. A minor contour at a major elevation is erased again, so each major contour is
  /// drawn once (it was drawn twice and counted twice; Ligorote72 review 2026-12-10).
  /// </summary>
  public static Task<object?> ExtractSurfaceContoursAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var minorInterval = PluginRuntime.GetRequiredDouble(parameters, "minorInterval");
    var majorInterval = PluginRuntime.GetRequiredDouble(parameters, "majorInterval");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var extracted = ExtractContourEntities(surface, minorInterval, majorInterval, transaction);

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["minorInterval"] = minorInterval,
        ["majorInterval"] = majorInterval,
        ["contourCount"] = extracted.Count,
        ["handles"] = extracted
          .Select(objectId => CivilObjectUtils.GetHandle(CivilObjectUtils.GetRequiredObject<Autodesk.AutoCAD.DatabaseServices.Entity>(transaction, objectId, OpenMode.ForRead)))
          .ToList(),
      };
    });
  }

  /// <summary>Cut, fill and net volume between <c>baseSurface</c> and <c>comparisonSurface</c>, from a temporary
  /// TIN volume surface (see the class remarks). Cut and fill areas aren't available from the API and come back null.
  /// Leaves the drawing unchanged. CIVIL3D.OBJECT_NOT_FOUND for an unknown surface; the same surface twice is refused
  /// (CivilObjectUtils.RequireDifferentSurfaces).</summary>
  public static Task<object?> ComputeSurfaceVolumeAsync(JsonObject? parameters)
  {
    var baseSurfaceName = PluginRuntime.GetRequiredString(parameters, "baseSurface");
    var comparisonSurfaceName = PluginRuntime.GetRequiredString(parameters, "comparisonSurface");

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var baseSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, baseSurfaceName, OpenMode.ForRead);
      var comparisonSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, comparisonSurfaceName, OpenMode.ForRead);
      var volumeProperties = GetVolumeProperties(civilDoc, transaction, baseSurface, comparisonSurface);

      return new Dictionary<string, object?>
      {
        ["cutVolume"] = volumeProperties.UnadjustedCutVolume,
        ["fillVolume"] = volumeProperties.UnadjustedFillVolume,
        ["netVolume"] = volumeProperties.UnadjustedNetVolume,
        ["cutArea"] = null,
        ["fillArea"] = null,
        ["units"] = new Dictionary<string, object?>
        {
          ["volume"] = $"{CivilObjectUtils.LinearUnits(database)}^3",
          ["area"] = $"{CivilObjectUtils.LinearUnits(database)}^2",
        },
      };
    });
  }

  // ─── New analysis methods ───────────────────────────────────────────────

  /// <summary>
  /// Same volumes as ComputeSurfaceVolumeAsync, with the surface names and <c>method</c> in the answer. Only
  /// tin_volume is computed here (a TIN volume surface, the exact difference of the two surfaces). average_end_area and
  /// prismoidal used to be accepted and echoed while the number was still the TIN volume, so the answer named a method
  /// it hadn't used; they are now refused (CIVIL3D.INVALID_INPUT) with where average end area is computed
  /// (civil3d_quantity_takeoff earthwork_by_sections, QuantityCommands.QtyEarthworkBySectionsAsync).
  /// </summary>
  public static Task<object?> CalculateSurfaceVolumeAsync(JsonObject? parameters)
  {
    var baseSurfaceName = PluginRuntime.GetRequiredString(parameters, "baseSurface");
    var comparisonSurfaceName = PluginRuntime.GetRequiredString(parameters, "comparisonSurface");
    var method = PluginRuntime.GetOptionalString(parameters, "method") ?? "tin_volume";
    if (!string.Equals(method, "tin_volume", StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"method '{method}' isn't computed by a surface-to-surface volume: it is always the TIN volume (method tin_volume). For average end area along an alignment, use civil3d_quantity_takeoff action=earthwork_by_sections.");
    }

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var baseSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, baseSurfaceName, OpenMode.ForRead);
      var comparisonSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, comparisonSurfaceName, OpenMode.ForRead);
      var volumeProperties = GetVolumeProperties(civilDoc, transaction, baseSurface, comparisonSurface);
      var units = CivilObjectUtils.LinearUnits(database);

      return new Dictionary<string, object?>
      {
        ["baseSurface"] = baseSurfaceName,
        ["comparisonSurface"] = comparisonSurfaceName,
        ["cutVolume"] = volumeProperties.UnadjustedCutVolume,
        ["fillVolume"] = volumeProperties.UnadjustedFillVolume,
        ["netVolume"] = volumeProperties.UnadjustedNetVolume,
        ["cutArea"] = null,
        ["fillArea"] = null,
        ["method"] = method,
        ["units"] = new Dictionary<string, object?>
        {
          ["volume"] = $"{units}^3",
          ["area"] = $"{units}^2",
        },
      };
    });
  }

  /// <summary>The TIN volumes between two surfaces as a plain-text report plus the numbers; <c>format = "detailed"</c>
  /// adds the net balance and the cut/fill ratio.</summary>
  public static Task<object?> GetSurfaceVolumeReportAsync(JsonObject? parameters)
  {
    var baseSurfaceName = PluginRuntime.GetRequiredString(parameters, "baseSurface");
    var comparisonSurfaceName = PluginRuntime.GetRequiredString(parameters, "comparisonSurface");
    var format = PluginRuntime.GetOptionalString(parameters, "format") ?? "summary";

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var baseSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, baseSurfaceName, OpenMode.ForRead);
      var comparisonSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, comparisonSurfaceName, OpenMode.ForRead);
      var volumeProperties = GetVolumeProperties(civilDoc, transaction, baseSurface, comparisonSurface);
      var units = CivilObjectUtils.LinearUnits(database);

      var cut = volumeProperties.UnadjustedCutVolume;
      var fill = volumeProperties.UnadjustedFillVolume;
      var net = volumeProperties.UnadjustedNetVolume;

      var lines = new List<string>
      {
        $"Surface Volume Report",
        $"====================",
        $"Base Surface:       {baseSurfaceName}",
        $"Comparison Surface: {comparisonSurfaceName}",
        $"",
        $"Cut Volume:  {cut:F3} {units}^3",
        $"Fill Volume: {fill:F3} {units}^3",
        $"Net Volume:  {net:F3} {units}^3",
        $"",
        "Cut and fill areas are not exposed by VolumeSurfaceProperties.",
      };

      if (format == "detailed")
      {
        lines.Add($"");
        // UnadjustedNetVolume is fill minus cut: positive means more fill. (Checked in Civil 3D 2027 with a comparison
        // surface 2 above a flat base: cut 0, fill and net +20000. This line used to say the opposite.)
        var balance = net > 0 ? "Fill exceeds cut" : net < 0 ? "Cut exceeds fill" : "Cut and fill balance";
        lines.Add(net == 0 ? $"Net Balance: {balance}" : $"Net Balance: {balance} by {Math.Abs(net):F3} {units}^3");
        lines.Add($"Cut/Fill Ratio: {(fill > 0 ? (cut / fill).ToString("F3") : "N/A")}");
      }

      return new Dictionary<string, object?>
      {
        ["baseSurface"] = baseSurfaceName,
        ["comparisonSurface"] = comparisonSurfaceName,
        ["format"] = format,
        ["report"] = string.Join("\n", lines),
        ["volumes"] = new Dictionary<string, object?>
        {
          ["cut"] = cut,
          ["fill"] = fill,
          ["net"] = net,
        },
        ["areas"] = new Dictionary<string, object?>
        {
          ["cut"] = null,
          ["fill"] = null,
        },
        ["units"] = new Dictionary<string, object?>
        {
          ["volume"] = $"{units}^3",
          ["area"] = $"{units}^2",
        },
      };
    });
  }

  /// <summary>
  /// Cut and fill between two surfaces inside a <c>boundary</c> polygon (at least three points). The volumes are exact:
  /// Civil 3D's own GetBoundedVolumes over a temporary TIN volume surface that is never kept (MeasureAsync); they
  /// matched the region-boundary method of qtySurfaceVolume to the last digit live (2026-12-10), where the grid estimate
  /// this used to give was 0.03 % off. The cut and fill areas, which that call doesn't give, still come from sampling
  /// both surfaces on a grid of about 50 x 50 cells (cells where either surface has no elevation are skipped), and are
  /// marked approximate. <c>method</c> says which. CIVIL3D.INVALID_INPUT for the same surface twice.
  /// </summary>
  public static Task<object?> CalculateSurfaceVolumeByRegionAsync(JsonObject? parameters)
  {
    var baseSurfaceName = PluginRuntime.GetRequiredString(parameters, "baseSurface");
    var comparisonSurfaceName = PluginRuntime.GetRequiredString(parameters, "comparisonSurface");
    var boundary = ParseRequiredPoint2dArray(parameters, "boundary", "calculateSurfaceVolumeByRegion requires at least 3 boundary points.");
    if (boundary.Count < 3)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "calculateSurfaceVolumeByRegion requires at least 3 boundary points.");
    }

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var baseSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, baseSurfaceName, OpenMode.ForRead);
      var comparisonSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, comparisonSurfaceName, OpenMode.ForRead);
      CivilObjectUtils.RequireDifferentSurfaces(baseSurface, comparisonSurface);
      var units = CivilObjectUtils.LinearUnits(database);

      // Exact volumes: a temporary volume surface (gone with the uncommitted transaction) and a closed polygon, as the
      // bounded-volume call expects. null with a reason if Civil 3D can't compute them (the grid figures then stand).
      double? exactCut = null, exactFill = null;
      string? exactError = null;
      try
      {
        var volumeId = TinVolumeSurface.Create($"MCP_TMP_REGION_{Guid.NewGuid():N}", baseSurface.ObjectId, comparisonSurface.ObjectId);
        var volumeSurface = CivilObjectUtils.GetRequiredObject<TinVolumeSurface>(transaction, volumeId, OpenMode.ForRead);
        var polygon = new Point3dCollection();
        foreach (Point2d point in boundary) polygon.Add(new Point3d(point.X, point.Y, 0));
        if (polygon[0].DistanceTo(polygon[polygon.Count - 1]) > 1e-9) polygon.Add(polygon[0]);
        var bounded = volumeSurface.GetBoundedVolumes(polygon);
        (exactCut, exactFill) = (bounded.Cut, bounded.Fill);
      }
      catch (Exception exception) when (exception is not JsonRpcDispatchException)
      {
        exactError = exception.Message;
      }

      // Sample elevations on a grid within the boundary and compute volume manually
      var minX = boundary.OfType<Point2d>().Min(p => p.X);
      var maxX = boundary.OfType<Point2d>().Max(p => p.X);
      var minY = boundary.OfType<Point2d>().Min(p => p.Y);
      var maxY = boundary.OfType<Point2d>().Max(p => p.Y);
      // About 50 cells each way, sized per axis: one square cell from the longer side skipped a long thin strip
      // entirely (5000 x 40: cells of 100, the first row at y 50, off the strip, so 0 cut and 0 fill) or counted a row
      // wider than it (plugin audit 2026-12-10).
      var spacingX = Math.Max((maxX - minX) / 50.0, 0.01);
      var spacingY = Math.Max((maxY - minY) / 50.0, 0.01);

      double cutVolume = 0;
      double fillVolume = 0;
      double cutArea = 0;
      double fillArea = 0;
      var cellsOffSurface = 0;
      var cellArea = spacingX * spacingY;

      for (var x = minX + spacingX / 2; x < maxX; x += spacingX)
      {
        for (var y = minY + spacingY / 2; y < maxY; y += spacingY)
        {
          if (!IsPointInPolygon(x, y, boundary))
          {
            continue;
          }

          double baseZ;
          double compZ;
          try
          {
            baseZ = InvokeSurfaceElevation(baseSurface, x, y);
            compZ = InvokeSurfaceElevation(comparisonSurface, x, y);
          }
          catch
          {
            cellsOffSurface++;
            continue;
          }

          var diff = compZ - baseZ;
          if (diff > 0)
          {
            fillVolume += diff * cellArea;
            fillArea += cellArea;
          }
          else if (diff < 0)
          {
            cutVolume += Math.Abs(diff) * cellArea;
            cutArea += cellArea;
          }
        }
      }

      var exact = exactCut.HasValue && exactFill.HasValue;
      var cut = exact ? exactCut!.Value : cutVolume;
      var fill = exact ? exactFill!.Value : fillVolume;
      return new Dictionary<string, object?>
      {
        ["baseSurface"] = baseSurfaceName,
        ["comparisonSurface"] = comparisonSurfaceName,
        ["cutVolume"] = cut,
        ["fillVolume"] = fill,
        ["netVolume"] = fill - cut,
        ["method"] = exact ? "exact (Civil 3D bounded volume)" : "grid estimate",
        ["cutArea"] = cutArea,
        ["fillArea"] = fillArea,
        ["areasApproximate"] = true,
        ["regionBoundaryPointCount"] = boundary.Count,
        ["cellsOffSurface"] = cellsOffSurface,
        ["note"] = string.Join(" ", new[]
        {
          exact ? null : $"Civil 3D couldn't compute the exact volumes ({exactError}); these are the grid estimate.",
          $"The areas are from a grid of {spacingX:0.##} x {spacingY:0.##} cells" + (cellsOffSurface > 0 ? $"; {cellsOffSurface} cells fell outside a surface and aren't counted." : "."),
        }.Where(part => part != null)),
        ["units"] = new Dictionary<string, object?>
        {
          ["volume"] = $"{units}^3",
          ["area"] = $"{units}^2",
        },
      };
    });
  }

  /// <summary>
  /// The slope ranges stored in surface <c>name</c>'s Analysis tab, in percent, with their colors. It doesn't run a
  /// new analysis: <c>numRanges</c> and <c>ranges</c> are only echoed, and a surface without stored ranges is an error
  /// that tells the user to generate them in Surface Properties.
  /// </summary>
  public static Task<object?> AnalyzeSurfaceSlopeAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var requestedRanges = (PluginRuntime.GetParameter(parameters, "numRanges") as JsonNode)?.GetValue<int>();
    var numRanges = requestedRanges is > 0 ? requestedRanges.Value : 5;
    var rangesNode = PluginRuntime.GetParameter(parameters, "ranges") as JsonArray;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var analysisData = surface.Analysis.GetSlopeData();
      if (analysisData.Length == 0)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.API_ERROR",
          $"Surface '{name}' has no stored slope analysis. Make one with civil3d_surface set_analysis (kind slopes), which changes the drawing, or the user can on the Analysis tab of Surface Properties; then retry.");
      }

      var slopeBands = analysisData.Select((range, index) => new Dictionary<string, object?>
      {
        ["rangeIndex"] = index,
        ["minPercent"] = range.MinimumSlope * 100.0,
        ["maxPercent"] = range.MaximumSlope * 100.0,
        ["color"] = ColorText(range.Scheme),
      }).ToList();

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = name,
        ["analysisType"] = "slope",
        ["numRanges"] = slopeBands.Count,
        ["requestedRanges"] = requestedRanges,
        ["requestedCustomRanges"] = rangesNode?.Count,
        ["slopeBands"] = slopeBands,
        ["units"] = new Dictionary<string, object?>
        {
          ["slope"] = "percent",
        },
        ["note"] = "These are the exact slope ranges stored by Civil 3D. The managed API does not report area or percent-of-surface for each range.",
      };
    });
  }

  /// <summary>The elevation ranges stored in surface <c>name</c>'s Analysis tab plus its overall minimum and maximum;
  /// like the slope method, it reads what Civil 3D stored and doesn't compute new ranges.</summary>
  public static Task<object?> AnalyzeSurfaceElevationAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var numRanges = (int?)((PluginRuntime.GetParameter(parameters, "numRanges") as JsonNode)?.GetValue<int>()) ?? 5;
    var rangesNode = PluginRuntime.GetParameter(parameters, "ranges") as JsonArray;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var generalProperties = surface.GetGeneralProperties();
      var units = CivilObjectUtils.LinearUnits(database);
      var analysisData = surface.Analysis.GetElevationData();
      if (analysisData.Length == 0)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.API_ERROR",
          $"Surface '{name}' has no stored elevation analysis. Make one with civil3d_surface set_analysis (kind elevations), which changes the drawing, or the user can on the Analysis tab of Surface Properties; then retry.");
      }

      var elevBands = analysisData.Select((range, index) => new Dictionary<string, object?>
      {
        ["rangeIndex"] = index,
        ["minElevation"] = range.MinimumElevation,
        ["maxElevation"] = range.MaximumElevation,
        ["color"] = ColorText(range.Scheme),
      }).ToList();

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = name,
        ["analysisType"] = "elevation",
        ["numRanges"] = elevBands.Count,
        ["requestedRanges"] = numRanges,
        ["requestedCustomRanges"] = rangesNode?.Count,
        ["overallMin"] = generalProperties.MinimumElevation,
        ["overallMax"] = generalProperties.MaximumElevation,
        ["elevationBands"] = elevBands,
        ["units"] = new Dictionary<string, object?>
        {
          ["elevation"] = units,
        },
        ["note"] = "These are the exact elevation ranges stored by Civil 3D. The managed API does not report area or percent-of-surface for each range.",
      };
    });
  }

  /// <summary>A band's colour: its name, else its AutoCAD colour number, else red,green,blue. An index colour has no name.</summary>
  private static string ColorText(Autodesk.AutoCAD.Colors.Color color) =>
    !string.IsNullOrEmpty(color.ColorName) ? color.ColorName
    : color.IsByAci ? color.ColorIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
    : $"{color.Red},{color.Green},{color.Blue}";

  /// <summary>The direction (aspect) ranges stored in surface <c>name</c>'s Analysis tab, converted from radians to
  /// degrees. Reads stored ranges only.</summary>
  public static Task<object?> AnalyzeSurfaceDirectionsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var requestedRanges = (int?)((PluginRuntime.GetParameter(parameters, "numRanges") as JsonNode)?.GetValue<int>());

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var analysisData = surface.Analysis.GetDirectionData();
      if (analysisData.Length == 0)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.API_ERROR",
          $"Surface '{name}' has no stored direction analysis. Generate direction ranges on the Surface Properties Analysis tab, then retry.");
      }

      var directionBands = analysisData.Select((band, index) => new Dictionary<string, object?>
      {
        ["sectorIndex"] = index,
        ["startAngle"] = band.MinimumDirection * 180.0 / Math.PI,
        ["endAngle"] = band.MaximumDirection * 180.0 / Math.PI,
        ["color"] = ColorText(band.Scheme),
      }).ToList();

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = name,
        ["analysisType"] = "directions",
        ["numSectors"] = directionBands.Count,
        ["requestedSectors"] = requestedRanges,
        ["directionBands"] = directionBands,
        ["units"] = new Dictionary<string, object?>
        {
          ["angle"] = "degrees",
        },
        ["note"] = "These are the exact direction ranges stored by Civil 3D. The managed API does not report area or percent-of-surface for each range.",
      };
    });
  }

  /// <summary>
  /// Runs Civil 3D's watershed analysis on surface <c>name</c> through COM (the .NET API has no call for it) and lists
  /// the regions. <c>depthThreshold</c> (default 0.1) merges depressions shallower than that, and
  /// <c>mergeAdjacentWatersheds</c> joins adjacent boundary watersheds, as on the Analysis tab of Surface Properties.
  /// Changes the surface's stored analysis (WithDocumentLockAsync: command context, lock, no transaction of its own).
  /// Serves both <c>addSurfaceWatershed</c> and <c>addSurfaceWatersheds</c>. CIVIL3D.OBJECT_NOT_FOUND for an unknown name.
  /// </summary>
  public static Task<object?> AddSurfaceWatershedsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var depthThreshold = PluginRuntime.GetParameter(parameters, "depthThreshold") is JsonNode dt ? dt.GetValue<double>() : 0.1;
    var mergeAdjacent = PluginRuntime.GetParameter(parameters, "mergeAdjacentWatersheds") is JsonNode ma && ma.GetValue<bool>();

    return CivilExecution.WithDocumentLockAsync<object?>((doc, civilDoc) =>
    {
      // Only to check the name (clear error); COM then opens the surface itself, so no transaction may stay open.
      using (var transaction = doc.Database.TransactionManager.StartOpenCloseTransaction())
      {
        CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      }

      var analysis = LandCom.FindSurface(name).SurfaceAnalysis.WatershedAnalysis;
      analysis.MergeDepression = depthThreshold;
      analysis.MergeAdjacentBoundaries = mergeAdjacent;
      analysis.CalculateWatersheds();

      var regions = new List<Dictionary<string, object?>>();
      foreach (var region in analysis.WatershedRegions)
      {
        regions.Add(new Dictionary<string, object?>
        {
          ["id"] = (int)region.Id,
          ["type"] = (int)region.Type,
          ["area"] = (double)region.Area,
        });
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = name,
        ["depthThreshold"] = depthThreshold,
        ["mergeAdjacentWatersheds"] = mergeAdjacent,
        ["watershedsAdded"] = true,
        ["watershedCount"] = regions.Count,
        ["regions"] = regions,
        ["units"] = $"{CivilObjectUtils.LinearUnits(doc.Database)}²",
      };
    });
  }

  /// <summary>
  /// Sets the minor and major contour intervals on surface <c>name</c>'s style. The change is to the style, so every
  /// surface that uses the same style changes too: the answer names the style and those surfaces (alsoChanged), which
  /// it didn't say before (review of KevinGriffin-new/civil3d-mcp, 2026-12-10). Changes the drawing (one undo step).
  /// CIVIL3D.INVALID_INPUT for an
  /// interval that isn't positive or a major interval smaller than the minor one.
  /// </summary>
  public static Task<object?> SetSurfaceContourIntervalAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var minorInterval = PluginRuntime.GetRequiredDouble(parameters, "minorInterval");
    var majorInterval = PluginRuntime.GetRequiredDouble(parameters, "majorInterval");
    RequireContourIntervals(minorInterval, majorInterval);

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForWrite);

      var styleId = surface.StyleId;
      var style = CivilObjectUtils.GetRequiredObject<SurfaceStyle>(transaction, styleId, OpenMode.ForWrite);
      style.ContourStyle.MinorContourInterval = minorInterval;
      style.ContourStyle.MajorContourInterval = majorInterval;

      var alsoChanged = new List<string>();
      foreach (ObjectId otherId in civilDoc.GetSurfaceIds())
      {
        if (otherId == surface.ObjectId) continue;
        var other = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Surface>(transaction, otherId, OpenMode.ForRead);
        if (other.StyleId == styleId) alsoChanged.Add(other.Name);
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = name,
        ["styleName"] = style.Name,
        ["minorInterval"] = minorInterval,
        ["majorInterval"] = majorInterval,
        ["applied"] = true,
        ["alsoChanged"] = alsoChanged,
        ["status"] = alsoChanged.Count == 0
          ? $"Contour intervals set on style '{style.Name}': minor={minorInterval}, major={majorInterval}. No other surface uses it."
          : $"Contour intervals set on style '{style.Name}': minor={minorInterval}, major={majorInterval}. It is the style, so these surfaces changed too: {string.Join(", ", alsoChanged)}. Tell the user; to change only this surface, give it its own copy of the style first.",
      };
    });
  }

  /// <summary>
  /// getSurfaceVolumeToElevation (read-only): cut and fill between surface <c>name</c> and a flat <c>elevation</c>
  /// (required), inside <c>boundary</c> (at least three {x, y}; default the surface's extents), from Civil 3D's bounded
  /// volumes (Surface.GetBoundedVolumes with a datum), which take the elevation as the base: fill is where the surface
  /// is above it, cut where below (checked live 2026-12-10 against planar sums). volumeAbove / volumeBelow say it
  /// without the cut/fill convention. No temporary flat surface is made and nothing is left in the drawing (the reviewed server built and erased one; idea
  /// from KevinGriffin-new/civil3d-mcp, 2026-12-10). Volumes in cubic drawing units. CIVIL3D.OBJECT_NOT_FOUND for an
  /// unknown surface, CIVIL3D.INVALID_INPUT for a boundary of fewer than three points.
  /// </summary>
  public static Task<object?> GetSurfaceVolumeToElevationAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var elevation = PluginRuntime.GetRequiredDouble(parameters, "elevation");
    var boundaryGiven = PluginRuntime.GetParameter(parameters, "boundary") is JsonArray;
    var boundary = boundaryGiven
      ? ParseRequiredPoint2dArray(parameters, "boundary", "boundary needs at least 3 points {x, y}.")
      : null;
    if (boundary is { Count: < 3 })
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "boundary needs at least 3 points {x, y}.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var polygon = new Point3dCollection();
      if (boundary != null)
      {
        foreach (Point2d point in boundary) polygon.Add(new Point3d(point.X, point.Y, 0));
      }
      else
      {
        var general = surface.GetGeneralProperties();
        polygon.Add(new Point3d(general.MinimumCoordinateX, general.MinimumCoordinateY, 0));
        polygon.Add(new Point3d(general.MaximumCoordinateX, general.MinimumCoordinateY, 0));
        polygon.Add(new Point3d(general.MaximumCoordinateX, general.MaximumCoordinateY, 0));
        polygon.Add(new Point3d(general.MinimumCoordinateX, general.MaximumCoordinateY, 0));
      }

      // Closed, as the bounded-volume call expects.
      if (polygon[0].DistanceTo(polygon[polygon.Count - 1]) > 1e-9) polygon.Add(polygon[0]);
      var volumes = surface.GetBoundedVolumes(polygon, elevation);
      var units = CivilObjectUtils.LinearUnits(database);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["elevation"] = elevation,
        // Civil 3D's bounded volumes take the datum as the base: fill = surface above it, cut = surface below.
        ["volumeAbove"] = volumes.Fill,
        ["volumeBelow"] = volumes.Cut,
        ["cutVolume"] = volumes.Cut,
        ["fillVolume"] = volumes.Fill,
        ["netVolume"] = volumes.Net,
        ["meaning"] = "volumeAbove: between the elevation and the surface where the surface is above it (Civil 3D's fill, the elevation taken as the base); volumeBelow: where the surface is below it (cut); net = fill - cut",
        ["boundary"] = boundary != null ? "given" : "the surface's extents",
        ["units"] = new Dictionary<string, object?> { ["volume"] = $"{units}^3" },
      };
    });
  }

  /// <summary>
  /// getSurfaceDefinition (read-only): what surface <c>name</c> is built from, in the order Civil 3D applies it (its
  /// Definition tab): each operation's type, whether it is on, and what it names (point group, breakline type and count,
  /// boundary name and type and the outline it is linked to, file, drawing-object type); a run of edge swaps or other edits is counted as one entry.
  /// Idea from antonhofstader/Civil3D-mcp-python-COM (MIT), written for this plugin; the go-by conversion skill reads the
  /// same list. A grid or volume surface (no TIN operations) says so. CIVIL3D.OBJECT_NOT_FOUND for an unknown surface.
  /// </summary>
  public static Task<object?> GetSurfaceDefinitionAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      if (surface is not TinSurface tin)
      {
        return new Dictionary<string, object?>
        {
          ["surfaceName"] = surface.Name,
          ["operations"] = Array.Empty<object>(),
          ["note"] = $"'{surface.Name}' isn't a TIN surface, so it has no definition operations to list.",
        };
      }

      var operations = new List<Dictionary<string, object?>>();
      var linked = Extras.SurfaceBoundaries.Of(tin, transaction).Where(one => !one.LinkedTo.IsNull).ToDictionary(one => one.Operation.Guid, one => one.LinkedTo);
      for (var index = 0; index < tin.Operations.Count; index++)
      {
        var operation = tin.Operations[index];
        var type = operation.GetType().Name.Replace("SurfaceOperation", string.Empty);
        var entry = new Dictionary<string, object?> { ["type"] = type, ["enabled"] = operation.Enabled };
        switch (operation)
        {
          case SurfaceOperationAddPointGroup pointGroup:
            entry["pointGroup"] = transaction.GetObject(pointGroup.PointGroupId, OpenMode.ForRead) is PointGroup group ? group.Name : null;
            break;
          case SurfaceOperationAddBreakline breaklines:
            entry["breaklineType"] = breaklines.BreaklineType.ToString();
            entry["count"] = breaklines.Count;
            entry["description"] = breaklines.Description;
            break;
          case SurfaceOperationAddBoundary boundary:
            entry["boundaryName"] = boundary.Name;
            entry["boundaryType"] = boundary.BoundaryType.ToString();
            entry["count"] = boundary.Count;
            if (linked.TryGetValue(boundary.Guid, out var outline)) entry["linkedTo"] = outline.IsErased ? "an outline that was deleted" : outline.Handle.ToString();
            break;
          case SurfaceOperationAddPointFile pointFile:
            entry["file"] = pointFile.PointFileName;
            break;
          case SurfaceOperationAddDrawingObject drawingObjects:
            entry["objectType"] = drawingObjects.ObjectType.ToString();
            entry["description"] = drawingObjects.Description;
            break;
          case SurfaceOperationPasteSurface paste:
            entry["surface"] = !paste.SurfaceId.IsNull && !paste.SurfaceId.IsErased
              && transaction.GetObject(paste.SurfaceId, OpenMode.ForRead) is CivilSurface pasted ? pasted.Name : null;
            break;
        }

        // Edits come by the hundred (each swapped edge is one operation): a run of the same kind counts as one entry.
        if (operations.Count > 0 && entry.Count == 2 && operations[^1]["type"] as string == type
          && Equals(operations[^1]["enabled"], operation.Enabled) && operations[^1].Count <= 3)
        {
          operations[^1]["times"] = (operations[^1].TryGetValue("times", out var times) && times is int n ? n : 1) + 1;
          continue;
        }

        operations.Add(entry);
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["operationCount"] = tin.Operations.Count,
        ["operations"] = operations,
      };
    });
  }

  /// <summary>The statistics of GetSurfaceStatisticsAsync with horizontal, vertical and area units. A surface with no
  /// points (whose statistics the API can't give) answers zero statistics with <c>isEmpty</c> and a note, as
  /// getSurface does, instead of failing.</summary>
  public static Task<object?> GetSurfaceStatisticsDetailedAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var units = CivilObjectUtils.LinearUnits(database);
      var unitNames = new Dictionary<string, object?>
      {
        ["horizontal"] = units,
        ["vertical"] = units,
        ["area"] = $"{units}^2",
      };

      if (IsEmpty(surface))
      {
        var empty = EmptyStatistics();
        empty["surfaceName"] = surface.Name;
        empty["isEmpty"] = true;
        empty["note"] = "This surface has no points yet, so it has no elevations or area.";
        empty["units"] = unitNames;
        return empty;
      }

      var generalProperties = surface.GetGeneralProperties();
      var terrainProperties = GetTerrainProperties(surface);

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["minimumElevation"] = generalProperties.MinimumElevation,
        ["maximumElevation"] = generalProperties.MaximumElevation,
        ["meanElevation"] = generalProperties.MeanElevation,
        ["area2d"] = terrainProperties?.SurfaceArea2D,
        ["area3d"] = terrainProperties?.SurfaceArea3D,
        ["numberOfPoints"] = generalProperties.NumberOfPoints,
        ["numberOfTriangles"] = GetTriangleCount(surface),
        ["isEmpty"] = false,
        ["units"] = unitNames,
      };
    });
  }

  /// <summary>The most grid points one sampleSurfaceElevations call samples: every one is a surface lookup on the host
  /// queue and a row in the answer. 2026-12-03 review: it was 1,000,000, an answer of some 70 MB that held Civil 3D
  /// for minutes; 100,000 rows is still about 7 MB.</summary>
  private const int MaxGridSamples = 100_000;

  /// <summary>The most points one call samples by list (method points, getSurfaceElevationsAlong) or transect.</summary>
  private const int MaxListedSamples = 10_000;

  /// <summary>
  /// Samples surface <c>name</c> by <c>method</c>: <c>grid</c> (every <c>gridSpacing</c> over the surface extents,
  /// optionally only inside <c>boundary</c>), <c>points</c> (the given points), or <c>transect</c> (<c>numSamples</c>,
  /// default 50, evenly spaced from <c>startPoint</c> to <c>endPoint</c>, with the distance as <c>station</c>).
  /// Points off the surface are left out instead of failing the call, so a sample may have fewer points than asked.
  /// A small grid spacing over a large surface can return a very large answer; a spacing that isn't positive, or one
  /// giving more than <see cref="MaxGridSamples"/> grid points, is CIVIL3D.INVALID_INPUT, and so are more than
  /// <see cref="MaxListedSamples"/> points or transect samples and a point (or boundary vertex) without numeric x/y.
  /// </summary>
  public static Task<object?> SampleSurfaceElevationsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var method = PluginRuntime.GetRequiredString(parameters, "method");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
      var units = CivilObjectUtils.LinearUnits(database);
      var samples = new List<Dictionary<string, object?>>();
      var gridOutside = 0;

      if (method == "grid")
      {
        var gridSpacing = PluginRuntime.GetRequiredDouble(parameters, "gridSpacing");
        if (!(gridSpacing > 0) || double.IsInfinity(gridSpacing))
        {
          // Zero or less never moves across the surface, so the grid loop below would not end.
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"gridSpacing must be a positive distance in drawing units ({units}), not {gridSpacing}.");
        }

        if (IsEmpty(surface))
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Surface '{name}' has no points yet, so there's nothing to sample.");
        }

        var extents = CivilObjectUtils.GetPropertyValue<Extents3d?>(surface, "GeometricExtents");
        if (extents == null)
        {
          throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Unable to get extents for surface '{name}'.");
        }

        var minX = extents.Value.MinPoint.X;
        var maxX = extents.Value.MaxPoint.X;
        var minY = extents.Value.MinPoint.Y;
        var maxY = extents.Value.MaxPoint.Y;

        // Read once, checked (a missing x was a NullReferenceException), and one collection for every grid point (a
        // new one was built per point). 2026-12-03 review.
        var boundaryNode = PluginRuntime.GetParameter(parameters, "boundary") as JsonArray;
        var boundaryPoints = boundaryNode != null
          ? new Point2dCollection(StationMath.ReadVertices(boundaryNode, "sampleSurfaceElevations boundary", minimumCount: 3)
            .Select(vertex => new Point2d(vertex.X, vertex.Y)).ToArray())
          : null;
        if (boundaryPoints != null)
        {
          // Only the boundary's part of the grid is walked and counted, on the same grid lines: a small boundary on a
          // large surface was refused for the points outside it (audit 2026-12-22).
          var corners = boundaryPoints.Cast<Point2d>().ToList();
          minX += Math.Max(0, Math.Floor((corners.Min(point => point.X) - minX) / gridSpacing)) * gridSpacing;
          minY += Math.Max(0, Math.Floor((corners.Min(point => point.Y) - minY) / gridSpacing)) * gridSpacing;
          maxX = Math.Min(maxX, corners.Max(point => point.X));
          maxY = Math.Min(maxY, corners.Max(point => point.Y));
        }

        var gridPoints = Math.Max(0, Math.Floor((maxX - minX) / gridSpacing) + 1) * Math.Max(0, Math.Floor((maxY - minY) / gridSpacing) + 1);
        if (gridPoints > MaxGridSamples)
        {
          throw new JsonRpcDispatchException(
            "CIVIL3D.INVALID_INPUT",
            $"gridSpacing {gridSpacing} gives about {gridPoints:0} grid points over surface '{name}' ({maxX - minX:0.##} x {maxY - minY:0.##} {units}), more than {MaxGridSamples}: use a larger spacing.");
        }

        for (var x = minX; x <= maxX; x += gridSpacing)
        {
          for (var y = minY; y <= maxY; y += gridSpacing)
          {
            if (boundaryPoints != null && !IsPointInPolygon(x, y, boundaryPoints))
            {
              continue;
            }

            double elevation;
            try
            {
              elevation = InvokeSurfaceElevation(surface, x, y);
            }
            catch
            {
              // A grid covers the surface's extents, so points off its edge are expected: counted, not listed.
              gridOutside++;
              continue;
            }

            samples.Add(new Dictionary<string, object?>
            {
              ["x"] = x,
              ["y"] = y,
              ["elevation"] = elevation,
            });
          }
        }
      }
      else if (method == "points")
      {
        var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "sampleSurfaceElevations with method=points requires 'points' array.");

        // Checked and capped (2026-12-03 review): a point that wasn't an object was dropped without a word, a missing
        // coordinate was a NullReferenceException, and the list had no limit.
        foreach (var (x, y, _) in StationMath.ReadVertices(pointsNode, "sampleSurfaceElevations", minimumCount: 1, maximumCount: MaxListedSamples))
        {
          // Every asked point keeps its row (a point off the surface used to vanish, which hid a gap in as-built checks).
          samples.Add(SampleRow(surface, x, y));
        }
      }
      else if (method == "transect")
      {
        var startNode = PluginRuntime.GetParameter(parameters, "startPoint") as JsonObject
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "sampleSurfaceElevations with method=transect requires 'startPoint'.");
        var endNode = PluginRuntime.GetParameter(parameters, "endPoint") as JsonObject
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "sampleSurfaceElevations with method=transect requires 'endPoint'.");
        var numSamples = (int?)((PluginRuntime.GetParameter(parameters, "numSamples") as JsonNode)?.GetValue<int>()) ?? 50;
        if (numSamples < 2) numSamples = 2;
        if (numSamples > MaxListedSamples)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"numSamples is at most {MaxListedSamples}, not {numSamples}.");
        }

        var ends = StationMath.ReadVertices(new JsonArray(startNode.DeepClone(), endNode.DeepClone()), "sampleSurfaceElevations transect (startPoint, endPoint)");
        var (x0, y0, _) = ends[0];
        var (x1, y1, _) = ends[1];
        var totalLength = Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));

        for (var i = 0; i < numSamples; i++)
        {
          var t = (double)i / (numSamples - 1);
          var x = x0 + t * (x1 - x0);
          var y = y0 + t * (y1 - y0);
          var row = SampleRow(surface, x, y);
          row["station"] = t * totalLength;
          samples.Add(row);
        }
      }
      else
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unknown sampling method '{method}'. Use 'grid', 'points', or 'transect'.");
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = name,
        ["method"] = method,
        ["sampleCount"] = samples.Count,
        ["outsideSurface"] = method == "grid" ? gridOutside : samples.Count(sample => sample["elevation"] == null),
        ["isOutOfDate"] = surface.IsOutOfDate,
        ["samples"] = samples,
        ["units"] = new Dictionary<string, object?>
        {
          ["horizontal"] = units,
          ["vertical"] = units,
        },
      };
    });
  }

  /// <summary>One sample: x, y and the surface's elevation there, or elevation null and status "outside_surface" (off
  /// the surface or inside a hide boundary, where FindElevationAtXY throws), never a made-up 0.</summary>
  private static Dictionary<string, object?> SampleRow(CivilSurface surface, double x, double y)
  {
    try
    {
      return new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["elevation"] = InvokeSurfaceElevation(surface, x, y) };
    }
    catch (Exception)
    {
      return new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["elevation"] = null, ["status"] = "outside_surface" };
    }
  }

  /// <summary>
  /// Creates TIN surface <c>name</c> from a DEM file (.dem, .tif, .tiff, .asc, .adf). The path goes through
  /// FileBoundary.ResolveImportPath, so it must be inside the import roots and not in the suite's shared folder.
  /// <c>coordinateSystem</c> is the DEM file's own coordinate system code (e.g. LL83 for a latitude/longitude grid):
  /// Civil 3D transforms the grid into the drawing's coordinate system (AddDEMFile's coordinateSystemCode overload; seen
  /// live 2026-12-11: an LL83 grid came in at the right place in a CA83-VIF drawing). It needs a drawing with a
  /// coordinate system, and the code must be one Civil 3D knows. If the import fails, the new surface is erased so no
  /// empty surface is left behind.
  /// </summary>
  public static Task<object?> CreateSurfaceFromDemAsync(JsonObject? parameters)
  {
    var filePath = FileBoundary.ResolveImportPath(
      PluginRuntime.GetRequiredString(parameters, "filePath"),
      ".dem", ".tif", ".tiff", ".asc", ".adf");
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var style = PluginRuntime.GetOptionalString(parameters, "style");
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var coordinateSystem = PluginRuntime.GetOptionalString(parameters, "coordinateSystem")?.Trim();
    if (string.IsNullOrEmpty(coordinateSystem)) coordinateSystem = null;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      if (coordinateSystem != null)
      {
        // A drawing without one reports "." (lesson-59); there is nothing to transform the grid into.
        var drawingCode = civilDoc.Settings.DrawingSettings.UnitZoneSettings.CoordinateSystemCode;
        if (string.IsNullOrWhiteSpace(drawingCode) || drawingCode.Trim() == ".")
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"coordinateSystem '{coordinateSystem}' needs a drawing with a coordinate system to transform the DEM into, and this drawing has none. Set the drawing's coordinate system first, or leave coordinateSystem out to import the grid as it is.");
        }
      }

      RequireNewSurfaceName(civilDoc, transaction, name);
      var styleId = LookupUtils.GetSurfaceStyleId(civilDoc, transaction, style);

      var surfaceId = CreateTinSurface(name, styleId);
      var surface = CivilObjectUtils.GetRequiredObject<TinSurface>(transaction, surfaceId, OpenMode.ForWrite);
      try
      {
        if (coordinateSystem != null) surface.DEMFilesDefinition.AddDEMFile(filePath, coordinateSystem, false, 0);
        else surface.DEMFilesDefinition.AddDEMFile(filePath);
      }
      catch (ArgumentException exception) when (coordinateSystem != null)
      {
        // An unknown code fails with only the parameter's name ("coordinateSystemCode"), seen live 2026-12-11.
        surface.Erase();
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Civil 3D refused coordinate system '{coordinateSystem}' ({exception.Message}). Give a code from Civil 3D's coordinate system library, e.g. LL83 for a latitude/longitude grid on NAD83. Nothing was made.");
      }
      catch (Exception exception)
      {
        surface.Erase();
        throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Unable to import DEM file '{filePath}': {exception.Message}");
      }
      if (!string.IsNullOrWhiteSpace(layer)) surface.Layer = layer;
      if (!string.IsNullOrWhiteSpace(description)) surface.Description = description;
      surface.Rebuild();

      return new Dictionary<string, object?>
      {
        ["name"] = surface.Name,
        ["handle"] = CivilObjectUtils.GetHandle(surface),
        ["filePath"] = filePath,
        ["created"] = true,
        ["coordinateSystem"] = coordinateSystem,
      };
    });
  }

  // ─── Private helpers for new methods ────────────────────────────────────

  /// <summary>Even-odd ray casting: whether (x, y) is inside the polygon.</summary>
  private static bool IsPointInPolygon(double x, double y, Point2dCollection polygon)
  {
    var count = polygon.Count;
    var inside = false;
    for (int i = 0, j = count - 1; i < count; j = i++)
    {
      var xi = polygon[i].X;
      var yi = polygon[i].Y;
      var xj = polygon[j].X;
      var yj = polygon[j].Y;
      if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
      {
        inside = !inside;
      }
    }

    return inside;
  }

  /// <summary>"TINVolume", "GridVolume", "Grid", or "TIN" for anything else.</summary>
  private static string MapSurfaceType(CivilSurface surface)
  {
    return surface switch
    {
      TinVolumeSurface => "TINVolume",
      GridVolumeSurface => "GridVolume",
      GridSurface => "Grid",
      _ => "TIN",
    };
  }

  /// <summary>FindElevationAtXY with the API's exception turned into CIVIL3D.API_ERROR naming the surface and
  /// point; callers that sample many points catch it and skip the point.</summary>
  private static double InvokeSurfaceElevation(CivilSurface surface, double x, double y)
  {
    try
    {
      return surface.FindElevationAtXY(x, y);
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.API_ERROR",
        $"Could not sample surface '{surface.Name}' at ({x}, {y}): {exception.Message}");
    }
  }

  /// <summary>2D/3D area properties for TIN and grid surfaces; null for volume surfaces.</summary>
  private static TerrainSurfaceProperties? GetTerrainProperties(CivilSurface surface) => surface switch
  {
    TinSurface tinSurface => tinSurface.GetTerrainProperties(),
    GridSurface gridSurface => gridSurface.GetTerrainProperties(),
    _ => null,
  };

  /// <summary>Triangle count for TIN and TIN volume surfaces; null for grids.</summary>
  private static int? GetTriangleCount(CivilSurface surface) => surface switch
  {
    TinSurface tinSurface => tinSurface.GetTinProperties().NumberOfTriangles,
    TinVolumeSurface volumeSurface => volumeSurface.GetTinProperties().NumberOfTriangles,
    _ => null,
  };

  private static ObjectId CreateTinSurface(string name, ObjectId styleId) => TinSurface.Create(name, styleId);

  /// <summary>Reads an array of {x, y, z} (non-objects skipped); CIVIL3D.INVALID_INPUT with
  /// <paramref name="errorMessage"/> when empty, or naming the missing coordinate.</summary>
  private static Point3dCollection ParseRequiredPoint3dArray(JsonObject? parameters, string name, string errorMessage)
  {
    var pointsNode = PluginRuntime.GetParameter(parameters, name) as JsonArray;
    if (pointsNode == null || pointsNode.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", errorMessage);
    }

    var points = new Point3dCollection();
    foreach (var pointNode in pointsNode)
    {
      if (pointNode is not JsonObject point)
      {
        continue;
      }

      var x = point["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing x.");
      var y = point["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing y.");
      var z = point["z"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing z.");
      points.Add(new Point3d(x, y, z));
    }

    if (points.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", errorMessage);
    }

    return points;
  }

  /// <summary>As <see cref="ParseRequiredPoint3dArray"/> for {x, y}.</summary>
  private static Point2dCollection ParseRequiredPoint2dArray(JsonObject? parameters, string name, string errorMessage)
  {
    var pointsNode = PluginRuntime.GetParameter(parameters, name) as JsonArray;
    if (pointsNode == null || pointsNode.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", errorMessage);
    }

    var points = new Point2dCollection();
    foreach (var pointNode in pointsNode)
    {
      if (pointNode is not JsonObject point)
      {
        continue;
      }

      var x = point["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing x.");
      var y = point["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point is missing y.");
      points.Add(new Point2d(x, y));
    }

    if (points.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", errorMessage);
    }

    return points;
  }

  /// <summary>show, hide, outer, or dataclip (also data_clip / data-clip); CIVIL3D.INVALID_INPUT otherwise.</summary>
  private static SurfaceBoundaryType ResolveBoundaryType(string boundaryType) => boundaryType.Trim().ToLowerInvariant() switch
  {
    "show" => SurfaceBoundaryType.Show,
    "hide" => SurfaceBoundaryType.Hide,
    "outer" => SurfaceBoundaryType.Outer,
    "dataclip" or "data_clip" or "data-clip" => SurfaceBoundaryType.DataClip,
    _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unsupported surface boundary type '{boundaryType}'."),
  };


  private static void RebuildSurfaceIfAvailable(CivilSurface surface)
  {
    surface.Rebuild();
  }

  /// <summary>The most contour elevations one extraction draws at the minor interval (each elevation can be many
  /// polylines).</summary>
  private const int MaxContourLevels = 2_000;

  /// <summary>
  /// Refuses contour intervals that aren't finite and positive, or a major interval smaller than the minor one
  /// (CIVIL3D.INVALID_INPUT). Shared by extractSurfaceContours and setSurfaceContourInterval (2026-12-03 review: the
  /// latter wrote any number, 0 or negative included, into the style).
  /// </summary>
  private static void RequireContourIntervals(double minorInterval, double majorInterval)
  {
    if (!(minorInterval > 0) || !(majorInterval > 0) || double.IsInfinity(minorInterval) || double.IsInfinity(majorInterval))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Contour intervals must be positive distances (minor {minorInterval}, major {majorInterval}). Nothing was changed.");
    }

    if (majorInterval < minorInterval - 1e-9)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"majorInterval ({majorInterval}) is smaller than minorInterval ({minorInterval}); the major interval is the larger one (often 5 x minor). Nothing was changed.");
    }
  }

  /// <summary>Extracts contour entities into the drawing at the minor interval and, when different, the major one
  /// (TIN and grid surfaces only, CIVIL3D.API_ERROR otherwise); CIVIL3D.INVALID_INPUT for bad intervals (see
  /// <see cref="RequireContourIntervals"/>), an empty surface, or more than <see cref="MaxContourLevels"/> elevations.</summary>
  private static List<ObjectId> ExtractContourEntities(CivilSurface surface, double minorInterval, double majorInterval, Transaction transaction)
  {
    RequireContourIntervals(minorInterval, majorInterval);
    if (IsEmpty(surface))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Surface '{surface.Name}' has no points yet, so it has no contours. Nothing was drawn.");
    }

    // 2026-12-03 review: no limit, so a tiny interval drew hundreds of thousands of polylines in one undo step.
    var general = surface.GetGeneralProperties();
    var levels = DesignMath.ContourLevelCount(general.MinimumElevation, general.MaximumElevation, minorInterval);
    if (levels > MaxContourLevels)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"minorInterval {minorInterval} gives {levels:0} contour elevations over surface '{surface.Name}' ({general.MinimumElevation:0.###} to {general.MaximumElevation:0.###}), more than {MaxContourLevels}. Use a larger interval. Nothing was drawn.");
    }
    // From the first multiple of the interval above the lowest point, so contours sit at round elevations (100, 102,
    // ...) as the surface style draws them: ExtractContours(interval) started at the lowest point itself (97.21 gave
    // 99.21, 101.21, ...), and the majors at 107.21, 117.21 (seen live 2026-12-10).
    double First(double interval) => Math.Ceiling(general.MinimumElevation / interval - 1e-9) * interval;
    var top = general.MaximumElevation;
    // A surface flatter than one interval has no contour at a multiple of it: nothing to extract for that pass.
    var minorContours = First(minorInterval) > top ? new ObjectIdCollection() : surface switch
    {
      TinSurface tinSurface => tinSurface.ExtractContours(First(minorInterval), top, minorInterval),
      GridSurface gridSurface => gridSurface.ExtractContours(First(minorInterval), top, minorInterval),
      _ => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Contour extraction is not supported for surface type '{surface.GetType().Name}'."),
    };
    var extracted = minorContours.Cast<ObjectId>().ToList();
    if (Math.Abs(majorInterval - minorInterval) > 1.0e-9)
    {
      // The minor pass also draws every major elevation: those copies go, so the major pass draws each once.
      static bool OnMajor(double elevation, double interval) =>
        Math.Abs(elevation / interval - Math.Round(elevation / interval)) * interval < 1.0e-6;
      foreach (var id in extracted.ToList())
      {
        var elevation = transaction.GetObject(id, OpenMode.ForRead) switch
        {
          Autodesk.AutoCAD.DatabaseServices.Polyline polyline => polyline.Elevation,
          Polyline2d polyline2d => polyline2d.Elevation,
          _ => double.NaN,
        };
        if (double.IsFinite(elevation) && OnMajor(elevation, majorInterval))
        {
          transaction.GetObject(id, OpenMode.ForWrite).Erase();
          extracted.Remove(id);
        }
      }

      var majorContours = First(majorInterval) > top ? new ObjectIdCollection() : surface switch
      {
        TinSurface tinSurface => tinSurface.ExtractContours(First(majorInterval), top, majorInterval),
        GridSurface gridSurface => gridSurface.ExtractContours(First(majorInterval), top, majorInterval),
        _ => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Contour extraction is not supported for surface type '{surface.GetType().Name}'."),
      };
      extracted.AddRange(majorContours.Cast<ObjectId>());
    }
    return extracted;
  }

  /// <summary>Volumes between two surfaces via a TIN volume surface created in the caller's transaction, which
  /// MeasureAsync never commits, so the volume surface doesn't stay in the drawing.</summary>
  private static VolumeSurfaceProperties GetVolumeProperties(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, CivilSurface baseSurface, CivilSurface comparisonSurface)
  {
    var volumeSurface = CreateTinVolumeSurface(civilDoc, transaction, baseSurface, comparisonSurface);
    return volumeSurface.GetVolumeProperties();
  }

  /// <summary>Creates the temporary "MCP_TMP_VOLUME_&lt;guid&gt;" TIN volume surface (base vs comparison) in the
  /// caller's transaction; refuses the same surface twice.</summary>
  private static TinVolumeSurface CreateTinVolumeSurface(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, CivilSurface baseSurface, CivilSurface comparisonSurface)
  {
    CivilObjectUtils.RequireDifferentSurfaces(baseSurface, comparisonSurface);
    var name = $"MCP_TMP_VOLUME_{Guid.NewGuid():N}";
    var surfaceId = TinVolumeSurface.Create(name, baseSurface.ObjectId, comparisonSurface.ObjectId);
    return CivilObjectUtils.GetRequiredObject<TinVolumeSurface>(transaction, surfaceId, OpenMode.ForRead);
  }
}
