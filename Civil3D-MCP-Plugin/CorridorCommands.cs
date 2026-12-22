// Corridor reads, the background rebuild, and corridor-vs-surface volumes.
// JSON-RPC methods (CommandDispatcher): listCorridors, getCorridor, rebuildCorridor, getCorridorSurfaces,
// getCorridorFeatureLines, computeCorridorVolumes, getCorridorSection (the design section at a station),
// getCorridorShapeQuantities (shape volumes by average end area). Called by src/tools/domains/corridorDomain.ts (civil3d_corridor);
// rebuild progress is polled through JobCommands (civil3d_job).
// Reads use CivilExecution.ReadAsync. rebuildCorridor runs one CivilExecution.WriteAsync (one undo step) in a
// background job (JobRegistry) bound to the drawing it was started for. computeCorridorVolumes uses
// CivilExecution.MeasureAsync: a temporary TIN volume surface in a transaction that is never committed.
// No file access and no late-bound reads.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods behind civil3d_corridor (src/tools/domains/corridorDomain.ts): <c>listCorridors</c>,
/// <c>getCorridor</c>, <c>rebuildCorridor</c>, <c>getCorridorSurfaces</c>, <c>getCorridorFeatureLines</c> and
/// <c>computeCorridorVolumes</c>. Region and target editing live in CorridorEditingCommands.
/// <para>
/// The rebuild is the one long operation: it runs as a background job (JobRegistry), so the call answers at once
/// with a job id and the caller polls civil3d_job. Everything else is a plain read. Volumes are in the drawing's
/// volume units (<c>CivilObjectUtils.VolumeUnits</c>).
/// </para>
/// </summary>
public static class CorridorCommands
{
  /// <summary>
  /// Every corridor in the drawing: name, handle, baseline, region and corridor-surface counts, whether it is out of
  /// date, and its last build time when Civil 3D exposes one. Read only.
  /// </summary>
  public static Task<object?> ListCorridorsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridors = new List<Dictionary<string, object?>>();
      foreach (ObjectId objectId in civilDoc.CorridorCollection)
      {
        var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, objectId, OpenMode.ForRead);
        corridors.Add(ToCorridorSummary(corridor));
      }

      return new Dictionary<string, object?>
      {
        ["corridors"] = corridors,
      };
    });
  }

  /// <summary>
  /// One corridor by <c>name</c>: style, layer, state, its baselines (alignment, profile and regions with assembly
  /// and station range), corridor surfaces and the number of feature line codes. Read only.
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown corridor.
  /// </summary>
  public static Task<object?> GetCorridorAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
      var baselines = new List<Dictionary<string, object?>>();

      foreach (Baseline baseline in corridor.Baselines)
      {
        var regions = new List<Dictionary<string, object?>>();
        foreach (BaselineRegion region in baseline.BaselineRegions)
        {
          regions.Add(new Dictionary<string, object?>
          {
            ["name"] = region.Name,
            ["assemblyName"] = NameOrEmpty(transaction, region.AssemblyId),
            ["startStation"] = region.StartStation,
            ["endStation"] = region.EndStation,
            ["frequency"] = region.AppliedAssemblySetting.FrequencyAlongTangents,
          });
        }

        baselines.Add(new Dictionary<string, object?>
        {
          ["name"] = baseline.Name,
          ["alignmentName"] = NameOrEmpty(transaction, baseline.AlignmentId),
          ["profileName"] = NameOrEmpty(transaction, baseline.ProfileId),
          ["regions"] = regions,
        });
      }

      var surfaces = ReadCorridorSurfaces(corridor, transaction);
      var featureLines = ReadCorridorFeatureLines(corridor);

      return new Dictionary<string, object?>
      {
        ["name"] = corridor.Name,
        ["handle"] = CivilObjectUtils.GetHandle(corridor),
        ["style"] = CivilObjectUtils.GetName(transaction.GetObject(corridor.StyleId, OpenMode.ForRead)) ?? string.Empty,
        ["layer"] = corridor.Layer,
        ["baselines"] = baselines,
        ["surfaces"] = surfaces,
        ["featureLineCount"] = featureLines.Count,
        ["state"] = GetCorridorState(corridor),
      };
    });
  }

  /// <summary>
  /// The name of the object behind <paramref name="id"/>, or empty for a null or erased id: a feature-line baseline
  /// has no alignment or profile, and an erased assembly or alignment made GetObject throw and fail the whole read
  /// (2026-12-03 review).
  /// </summary>
  private static string NameOrEmpty(Transaction transaction, ObjectId id) =>
    id.IsNull || id.IsErased ? string.Empty : CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead)) ?? string.Empty;

  /// <summary>
  /// Starts rebuilding corridor <c>name</c> as a background job and answers at once with its <c>jobId</c> (state
  /// "running"); civil3d_job <c>status</c> reports progress and the result. The rebuild itself is one
  /// <c>CivilExecution.WriteAsync</c> (one undo step) on the drawing that was active when the job started; another
  /// drawing active by then makes the job fail with nothing changed. Cancelling only works before
  /// <c>Corridor.Rebuild()</c> starts or is noticed after it returns, because Civil 3D's rebuild can't be interrupted.
  /// The name is checked first with a read, so an unknown corridor is CIVIL3D.OBJECT_NOT_FOUND before any job exists.
  /// </summary>
  public static async Task<object?> RebuildCorridorAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");

    // Checked here, or a misspelled name answers "queued" and fails unseen in the background.
    await CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
      return null;
    });

    // Create the job up front so the caller gets a jobId immediately — they
    // poll civil3d_job(status, jobId) until the background rebuild finishes.
    var requestId = PluginRuntime.GetCurrentRequestId();
    var job = JobRegistry.Create(
      $"Rebuilding corridor {name}",
      "corridor_rebuild",
      requestId,
      await CivilExecution.OnMainThreadAsync(() => Task.FromResult(PluginRuntime.GetActiveDrawingIdentity())));
    job.CancellationSource = new CancellationTokenSource();
    var cancellationToken = job.CancellationSource.Token;

    // Dispatch the rebuild to the Civil 3D command thread via
    // CivilExecution.WriteAsync, but do NOT await it here so the JSON-RPC
    // handler returns immediately and the HTTP/TCP command timeout does not
    // apply to long-running rebuilds.
    _ = Task.Run(async () =>
    {
      try
      {
        await PluginRuntime.RunWithRequestContextAsync(
          "rebuildCorridor",
          $"{requestId ?? "job"}:job:{job.JobId}",
          cancellationToken,
          job.DrawingIdentity,
          async () =>
          {
            cancellationToken.ThrowIfCancellationRequested();
            JobRegistry.Progress(job.JobId, 10, $"Scheduling rebuild for corridor {name}", null);

            var result = await CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
            {
              cancellationToken.ThrowIfCancellationRequested();

              var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForWrite);

              // Corridor.Rebuild() is synchronous and exposes no cancellation
              // handle. Abort before entering and after it returns.
              JobRegistry.Progress(job.JobId, 40, $"Rebuilding corridor {name}", null);
              corridor.Rebuild();
              cancellationToken.ThrowIfCancellationRequested();

              return new Dictionary<string, object?>
              {
                ["corridorName"] = name,
                ["state"] = GetCorridorState(corridor),
              };
            });

            JobRegistry.Complete(job.JobId, result);
            PluginLog.Info("Corridor", $"Rebuild completed for corridor '{name}' (job {job.JobId}).");
            return result;
          });
      }
      catch (OperationCanceledException)
      {
        JobRegistry.AcknowledgeCancellation(job.JobId);
        PluginLog.Info("Corridor", $"Rebuild cancelled for corridor '{name}' (job {job.JobId}).");
      }
      catch (Exception ex)
      {
        PluginLog.Error("Corridor", $"Rebuild failed for corridor '{name}' (job {job.JobId}).", ex);
        try
        {
          // A CIVIL3D.* code (e.g. the drawing changed) is kept as the failure category, as JobCommands does.
          JobRegistry.Fail(job.JobId, ex.Message, (ex as JsonRpcDispatchException)?.Code);
        }
        catch (Exception failEx)
        {
          PluginLog.Error("Corridor", $"Unable to mark job {job.JobId} as failed.", failEx);
        }
      }
      finally
      {
        // Release the cancellation source once the worker has exited, whether it completed, was cancelled or failed
        // (clearing it in the failure catch first left a failed job's source undisposed), then clear it so a later
        // Cancel finds nothing to signal. Same order as JobCommands.StartJob.
        try
        {
          job.CancellationSource?.Dispose();
        }
        catch (ObjectDisposedException)
        {
          // Already disposed (e.g. by Cancel/Dispose race); safe to ignore.
        }
        job.CancellationSource = null;
      }
    }, CancellationToken.None);

    return new Dictionary<string, object?>
    {
      ["jobId"] = job.JobId,
      ["state"] = "running",
      ["message"] = $"Corridor '{name}' rebuild queued. Poll civil3d_job with action='status' to track progress.",
    };
  }

  /// <summary>The corridor surfaces of corridor <c>name</c>: name, the built surface's handle (null if not built) and boundary names. Read only.</summary>
  public static Task<object?> GetCorridorSurfacesAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["surfaces"] = ReadCorridorSurfaces(corridor, transaction),
      };
    });
  }

  /// <summary>The feature line codes of corridor <c>name</c> (code names only, not their geometry). Read only.</summary>
  public static Task<object?> GetCorridorFeatureLinesAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["featureLines"] = ReadCorridorFeatureLines(corridor),
      };
    });
  }

  /// <summary>
  /// Cut, fill and net volume between one of corridor <c>name</c>'s surfaces (<c>corridorSurface</c>, which must be
  /// built) and a drawing surface (<c>referenceSurface</c>), in the drawing's volume units, from a temporary TIN
  /// volume surface (see <see cref="ComputeVolumeBetweenSurfaces"/>), with a <c>warning</c> when the corridor is out of
  /// date. CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// corridor surface, CIVIL3D.API_ERROR for one that isn't built.
  /// </summary>
  public static Task<object?> ComputeCorridorVolumesAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var corridorSurfaceName = PluginRuntime.GetRequiredString(parameters, "corridorSurface");
    var referenceSurfaceName = PluginRuntime.GetRequiredString(parameters, "referenceSurface");

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
      var corridorSurface = FindCorridorSurfaceByName(corridor, corridorSurfaceName, transaction);
      var referenceSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, referenceSurfaceName, OpenMode.ForRead);
      // The reference (existing ground) is the base and the corridor the comparison, so cut is ground above the
      // corridor, as surface volumes and earthwork_summary report it. The two were the other way round, which swapped
      // cut and fill (seen live: 13,569 cut / 121,740 fill where the ground is mostly cut).
      var volumes = ComputeVolumeBetweenSurfaces(database, transaction, referenceSurface, corridorSurface);
      volumes["warning"] = corridor.IsOutOfDate
        ? $"Corridor '{corridor.Name}' is out of date, so these volumes are of the design as last built: rebuild it (civil3d_corridor action=rebuild) and measure again."
        : null;
      return volumes;
    });
  }

  /// <summary>The short form of a corridor used by listCorridors. lastBuildTime is always null: Civil 3D 2027 has no build
  /// date on a corridor (the late-bound "RebuildDate" it was read from exists nowhere in its DLLs, found by
  /// tests/LateBoundNames 2026-12-10); kept so the answer's shape doesn't change.</summary>
  private static Dictionary<string, object?> ToCorridorSummary(Corridor corridor)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = corridor.Name,
      ["handle"] = CivilObjectUtils.GetHandle(corridor),
      ["baselineCount"] = corridor.Baselines.Count,
      ["regionCount"] = corridor.Baselines.Cast<Baseline>().Sum(baseline => baseline.BaselineRegions.Count),
      ["surfaceCount"] = ReadCorridorSurfaces(corridor, null).Count,
      ["state"] = GetCorridorState(corridor),
      ["lastBuildTime"] = null,
    };
  }

  /// <summary>Each corridor surface's name, built surface handle (null when not built) and boundary names. The transaction is unused.</summary>
  private static List<Dictionary<string, object?>> ReadCorridorSurfaces(Corridor corridor, Transaction? transaction)
  {
    var corridorSurfaces = corridor.CorridorSurfaces;
    return corridorSurfaces.Cast<CorridorSurface>()
      .Select(surface => new Dictionary<string, object?>
      {
        ["name"] = surface.Name,
        ["surfaceId"] = surface.SurfaceId == ObjectId.Null ? null : surface.SurfaceId.Handle.ToString(),
        ["boundaries"] = surface.Boundaries.Cast<CorridorSurfaceBoundary>().Select(boundary => boundary.Name).ToList(),
      })
      .ToList();
  }

  /// <summary>The corridor's feature line code names.</summary>
  private static List<Dictionary<string, object?>> ReadCorridorFeatureLines(Corridor corridor)
  {
    var featureLines = corridor.FeatureLineCodeInfos;
    return featureLines.Cast<FeatureLineCodeInfo>()
      .Select(feature => new Dictionary<string, object?>
      {
        ["name"] = feature.CodeName,
      })
      .ToList();
  }

  private static string GetCorridorState(Corridor corridor) => corridor.IsOutOfDate ? "out_of_date" : "built";

  /// <summary>
  /// The built surface behind corridor surface <paramref name="name"/>. CIVIL3D.OBJECT_NOT_FOUND when the corridor
  /// has no such corridor surface, CIVIL3D.API_ERROR when it was never built.
  /// </summary>
  private static Autodesk.Civil.DatabaseServices.Surface FindCorridorSurfaceByName(Corridor corridor, string name, Transaction transaction)
  {
    var definition = corridor.CorridorSurfaces.Cast<CorridorSurface>()
      .FirstOrDefault(surface => string.Equals(surface.Name, name, StringComparison.OrdinalIgnoreCase))
      ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Corridor surface '{name}' was not found on corridor '{corridor.Name}'.");

    if (definition.SurfaceId == ObjectId.Null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Corridor surface '{name}' has no built Civil 3D surface ObjectId.");
    }

    return CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Surface>(transaction, definition.SurfaceId, OpenMode.ForRead);
  }

  /// <summary>
  /// Unadjusted cut, fill and net volume of <paramref name="comparisonSurface"/> against
  /// <paramref name="baseSurface"/>, from a TIN volume surface with a throwaway name. It is created inside
  /// CivilExecution.MeasureAsync's transaction, which is never committed, so the drawing keeps nothing.
  /// </summary>
  private static Dictionary<string, object?> ComputeVolumeBetweenSurfaces(
    Database database,
    Transaction transaction,
    Autodesk.Civil.DatabaseServices.Surface baseSurface,
    Autodesk.Civil.DatabaseServices.Surface comparisonSurface)
  {
    CivilObjectUtils.RequireDifferentSurfaces(baseSurface, comparisonSurface);
    var temporaryName = $"MCP_TMP_CORRIDOR_VOLUME_{Guid.NewGuid():N}";
    ObjectId volumeSurfaceId;
    try
    {
      volumeSurfaceId = TinVolumeSurface.Create(temporaryName, baseSurface.ObjectId, comparisonSurface.ObjectId);
    }
    catch (ArgumentException exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
        $"Civil 3D couldn't measure against '{baseSurface.Name}' ({exception.Message}). If the corridor changed since it was last built, rebuild it first.");
    }

    var volumeSurface = CivilObjectUtils.GetRequiredObject<TinVolumeSurface>(transaction, volumeSurfaceId, OpenMode.ForRead);
    var properties = volumeSurface.GetVolumeProperties();
    return new Dictionary<string, object?>
    {
      ["cutVolume"] = properties.UnadjustedCutVolume,
      ["fillVolume"] = properties.UnadjustedFillVolume,
      ["netVolume"] = properties.UnadjustedNetVolume,
      ["units"] = new Dictionary<string, object?>
      {
        ["volume"] = CivilObjectUtils.VolumeUnits(database),
      },
      ["source"] = "TinVolumeSurface.GetVolumeProperties",
    };
  }

  /// <summary>
  /// The corridor's design cross-section at a station (idea from the 2026-12-10 reviews): every point, link and shape
  /// the assembly made there, read from the built corridor (Baseline.GetAppliedAssemblyAtStation). <c>corridorName</c>
  /// and <c>station</c> are required; <c>baselineName</c> picks the baseline, otherwise the first whose range holds the
  /// station. Civil 3D keeps sections only at the stations it processed (its frequencies), so another station gives the
  /// nearest processed one, with <c>exact</c> false and a note saying so. Points are sorted by offset (negative = left
  /// of the baseline) with their codes, offset, elevation (absolute) and x, y; links list their codes and points;
  /// shapes their codes and area. Read only. CIVIL3D.INVALID_INPUT for a station outside every baseline or an unknown
  /// baseline, CIVIL3D.CONFLICT for an out-of-date or never-built corridor (rebuild it first).
  /// </summary>
  public static Task<object?> GetCorridorSectionAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var baselineName = PluginRuntime.GetOptionalString(parameters, "baselineName");
    if (!double.IsFinite(station))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "station must be a finite number.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);
      var baselines = corridor.Baselines.Cast<Baseline>().ToList();
      Baseline? baseline;
      if (!string.IsNullOrWhiteSpace(baselineName))
      {
        baseline = baselines.FirstOrDefault(item => string.Equals(item.Name, baselineName, StringComparison.OrdinalIgnoreCase))
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Corridor '{corridor.Name}' has no baseline '{baselineName}'. Its baselines: {string.Join(", ", baselines.Select(item => item.Name))}.");
      }
      else
      {
        baseline = baselines.FirstOrDefault(item => station >= item.StartStation - 1e-6 && station <= item.EndStation + 1e-6)
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Station {station:0.###} is outside every baseline of corridor '{corridor.Name}' ({string.Join("; ", baselines.Select(item => $"{item.Name}: {item.StartStation:0.###} to {item.EndStation:0.###}"))}).");
      }

      if (corridor.IsOutOfDate)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Corridor '{corridor.Name}' is out of date, so its sections may not match its design: rebuild it first (civil3d_corridor action=rebuild).");
      }

      var processed = baseline.SortedStations();
      if (processed.Length == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Baseline '{baseline.Name}' of corridor '{corridor.Name}' has no processed stations: rebuild the corridor, and check its regions.");
      }

      var used = processed.OrderBy(item => Math.Abs(item - station)).First();
      var exact = Math.Abs(used - station) <= 1e-6;
      AppliedAssembly applied;
      try
      {
        applied = baseline.GetAppliedAssemblyAtStation(used);
      }
      catch (Exception exception) when (exception is not JsonRpcDispatchException)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Civil 3D has no section of corridor '{corridor.Name}' at station {used:0.###} ({exception.Message}): rebuild it, then try again.");
      }

      static List<string> Codes(CorridorCodeCollection codes) => codes.Cast<object>().Select(code => code?.ToString() ?? "").Where(code => code.Length > 0).ToList();
      static Dictionary<string, object?> Point(CalculatedPoint point)
      {
        var soe = point.StationOffsetElevationToBaseline;
        var xyz = point.XYZ;
        return new Dictionary<string, object?>
        {
          ["codes"] = Codes(point.CorridorCodes),
          ["offset"] = Math.Round(soe.Y, 4),
          ["elevation"] = Math.Round(xyz.Z, 4),
          ["x"] = Math.Round(xyz.X, 4),
          ["y"] = Math.Round(xyz.Y, 4),
        };
      }

      var points = applied.Points.Cast<CalculatedPoint>().Select(Point).OrderBy(item => (double)item["offset"]!).ToList();
      var links = applied.Links.Cast<CalculatedLink>().Select(link => new Dictionary<string, object?>
      {
        ["codes"] = Codes(link.CorridorCodes),
        ["points"] = link.CalculatedPoints.Cast<CalculatedPoint>().Select(Point).ToList(),
      }).ToList();
      var shapes = applied.Shapes.Cast<CalculatedShape>().Select(shape => new Dictionary<string, object?>
      {
        ["codes"] = Codes(shape.CorridorCodes),
        ["area"] = Math.Round(shape.Area, 4),
      }).ToList();

      var nearby = processed.Where(item => Math.Abs(item - station) <= Math.Abs(used - station) * 3 + 1e-6).Take(5).ToList();
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["baseline"] = baseline.Name,
        ["stationAsked"] = station,
        ["station"] = used,
        ["exact"] = exact,
        ["points"] = points,
        ["links"] = links,
        ["shapes"] = shapes,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = exact
          ? "Offsets are from the baseline (negative = left); elevations are absolute; shape areas are in square drawing units."
          : $"Civil 3D keeps sections only at the stations it processed; the nearest to {station:0.###} is {used:0.###} (nearby: {string.Join(", ", nearby.Select(item => item.ToString("0.###")))}). For a section exactly at {station:0.###}, add it to the region's stations and rebuild.",
      };
    });
  }

  /// <summary>
  /// Quantities of a corridor's shapes (pavement, base, curb...): for each shape code, the volume by average end area
  /// of its shape areas at the stations Civil 3D processed, region by region (no volume is carried across a gap
  /// between regions), over every baseline or <c>baselineName</c>; <c>shapeCodes</c> narrows the codes. A shape with
  /// several codes counts toward each. Civil 3D's own QTO can't take corridor shapes through the API on 2027
  /// (QTOMaterial.Add(corridorId, shapeCode) refused them, seen live 2026-12-10), so this reads the corridor itself, as
  /// section_at does. No curve correction: on curves the volume is that of the straight run between stations. Read
  /// only. CIVIL3D.CONFLICT for an out-of-date corridor; CIVIL3D.INVALID_INPUT for an unknown baseline.
  /// </summary>
  public static Task<object?> GetCorridorShapeQuantitiesAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineName = PluginRuntime.GetOptionalString(parameters, "baselineName");
    var wanted = (PluginRuntime.GetParameter(parameters, "shapeCodes") as JsonArray)?
      .Select(node => node?.GetValue<string>()).Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code!)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);
      if (corridor.IsOutOfDate)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Corridor '{corridor.Name}' is out of date, so its shapes may not match its design: rebuild it first (civil3d_corridor action=rebuild).");
      }

      var baselines = corridor.Baselines.Cast<Baseline>().ToList();
      if (!string.IsNullOrWhiteSpace(baselineName))
      {
        baselines = baselines.Where(item => string.Equals(item.Name, baselineName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (baselines.Count == 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Corridor '{corridor.Name}' has no baseline '{baselineName}'. Its baselines: {string.Join(", ", corridor.Baselines.Cast<Baseline>().Select(item => item.Name))}.");
        }
      }

      // code -> (volume, length, stations)
      var totals = new Dictionary<string, (double Volume, double Length, int Stations)>(StringComparer.OrdinalIgnoreCase);
      var regions = new List<Dictionary<string, object?>>();
      var skipped = new List<string>();
      foreach (var baseline in baselines)
      {
        foreach (BaselineRegion region in baseline.BaselineRegions)
        {
          double[] stations;
          try { stations = region.SortedStations(); }
          catch (Exception exception) { skipped.Add($"{baseline.Name} / {region.Name}: {exception.Message}"); continue; }
          if (stations.Length == 0) { skipped.Add($"{baseline.Name} / {region.Name}: no stations"); continue; }

          var regionTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
          Dictionary<string, double>? previous = null;
          var previousStation = 0.0;
          foreach (var station in stations)
          {
            var areas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
              foreach (CalculatedShape shape in baseline.GetAppliedAssemblyAtStation(station).Shapes)
              {
                foreach (var code in shape.CorridorCodes.Cast<object>().Select(code => code?.ToString() ?? "").Where(code => code.Length > 0))
                {
                  if (wanted != null && !wanted.Contains(code)) continue;
                  areas[code] = areas.GetValueOrDefault(code) + shape.Area;
                }
              }
            }
            catch (Exception exception) when (exception is not JsonRpcDispatchException)
            {
              skipped.Add($"{baseline.Name} / {region.Name} at {station:0.###}: {exception.Message}");
              previous = null; // don't bridge a station Civil 3D couldn't give
              continue;
            }

            if (previous != null)
            {
              var length = station - previousStation;
              foreach (var code in areas.Keys.Union(previous.Keys, StringComparer.OrdinalIgnoreCase))
              {
                var volume = (areas.GetValueOrDefault(code) + previous.GetValueOrDefault(code)) / 2 * length;
                regionTotals[code] = regionTotals.GetValueOrDefault(code) + volume;
                var total = totals.GetValueOrDefault(code);
                totals[code] = (total.Volume + volume, total.Length + length, total.Stations);
              }
            }

            foreach (var code in areas.Keys)
            {
              var total = totals.GetValueOrDefault(code);
              totals[code] = (total.Volume, total.Length, total.Stations + 1);
            }

            previous = areas;
            previousStation = station;
          }

          regions.Add(new Dictionary<string, object?>
          {
            ["baseline"] = baseline.Name,
            ["region"] = region.Name,
            ["startStation"] = stations[0],
            ["endStation"] = stations[^1],
            ["stations"] = stations.Length,
            ["volumes"] = regionTotals.OrderBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => (object?)Math.Round(pair.Value, 4)),
          });
        }
      }

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["shapes"] = totals.OrderBy(pair => pair.Key).Select(pair => new Dictionary<string, object?>
        {
          ["code"] = pair.Key,
          ["volume"] = Math.Round(pair.Value.Volume, 4),
          ["length"] = Math.Round(pair.Value.Length, 4),
          ["stationsWithShape"] = pair.Value.Stations,
        }).ToList(),
        ["regions"] = regions,
        ["skipped"] = skipped.Count > 0 ? skipped : null,
        ["units"] = new Dictionary<string, object?>
        {
          ["volume"] = CivilObjectUtils.VolumeUnits(database),
          ["length"] = CivilObjectUtils.LinearUnits(database),
        },
        ["note"] = totals.Count == 0
          ? (wanted != null ? "None of those shape codes is in the corridor's assemblies." : "The corridor's assemblies make no shapes.")
          : "Average end area of each code's shape areas at the processed stations, region by region; no curve correction. More stations (smaller frequencies) give a closer figure.",
      };
    });
  }
}