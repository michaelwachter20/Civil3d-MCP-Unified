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
  /// <summary>How long each corridor's last rebuild here took, for the job's message: Corridor.Rebuild reports no progress.</summary>
  private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> LastRebuildSeconds = new();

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
  /// One corridor by <c>name</c>: style, layer, state, its baselines (alignment, profile and regions with assembly,
  /// station range and section spacing), corridor surfaces, the number of feature line codes and any subassembly files
  /// Civil 3D can't find (<c>missingSubassemblyFiles</c>, null when all are there). Read only.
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
            ["frequencyAtCurves"] = region.AppliedAssemblySetting.FrequencyAlongCurves,
            ["frequencyAlongSpirals"] = region.AppliedAssemblySetting.FrequencyAlongSpirals,
            ["frequencyAlongProfileCurves"] = region.AppliedAssemblySetting.FrequencyAlongProfileCurves,
            ["curveSpacingRule"] = region.AppliedAssemblySetting.CorridorAlongCurvesOption.ToString(),
            ["addedStations"] = corridor.IsReferenceObject ? null : region.AdditionalStations(),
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
      var missingFiles = CorridorAssemblies.MissingFiles(transaction, corridor);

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
        ["missingSubassemblyFiles"] = missingFiles.Count > 0 ? missingFiles : null,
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
  /// The name is checked first with a read, so an unknown corridor is CIVIL3D.OBJECT_NOT_FOUND before any job exists;
  /// so are the subassembly files (CIVIL3D.CONFLICT when one is missing, unless <c>allowMissingSubassemblyFiles</c>).
  /// <c>rereadTargets</c> also rebuilds the regions with targets that Civil 3D takes as unchanged, for a 3D polyline
  /// target that was moved: a plain rebuild kept the old line (nezolder, live 2025.2.6; 2026-12-29).
  /// </summary>
  public static async Task<object?> RebuildCorridorAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var allowMissingFiles = PluginRuntime.GetOptionalBool(parameters, "allowMissingSubassemblyFiles") ?? false;
    var rereadTargets = PluginRuntime.GetOptionalBool(parameters, "rereadTargets") ?? false;

    // Checked here, or a misspelled name answers "queued" and fails unseen in the background.
    await CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var found = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
      CorridorAssemblies.RequireFiles(transaction, found, allowMissingFiles);
      return null;
    });

    // Asked here, not from the background, where a no would only show in the job.
    await AiPermissions.RequireDrawingWriteAsync();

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
              var rebuildKey = $"{doc.Name}|{corridor.Handle}";
              var last = LastRebuildSeconds.TryGetValue(rebuildKey, out var seconds) ? $" The last time took {Math.Max(1, Math.Round(seconds)):0} s." : string.Empty;
              JobRegistry.Progress(job.JobId, 40, $"Rebuilding corridor {name}: Civil 3D gives no progress and can't be used until it is done.{last}", null);
              int? reread = rereadTargets ? MarkRegionsWithTargets(corridor) : null;
              var clock = System.Diagnostics.Stopwatch.StartNew();
              corridor.Rebuild();
              LastRebuildSeconds[rebuildKey] = clock.Elapsed.TotalSeconds;
              cancellationToken.ThrowIfCancellationRequested();

              return new Dictionary<string, object?>
              {
                ["corridorName"] = name,
                ["state"] = GetCorridorState(corridor),
                ["rebuildSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
                ["regionsReread"] = reread,
              };
            });

            JobRegistry.Complete(job.JobId, PluginRuntime.WithCivilWarnings(result));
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
  /// date. <c>leftWidth</c> and <c>rightWidth</c>, with optional <c>startStation</c>, <c>endStation</c> and
  /// <c>alignmentName</c> (default the corridor's own), count only that strip. CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// corridor surface, CIVIL3D.API_ERROR for one that isn't built.
  /// </summary>
  public static Task<object?> ComputeCorridorVolumesAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var corridorSurfaceName = PluginRuntime.GetRequiredString(parameters, "corridorSurface");
    var referenceSurfaceName = PluginRuntime.GetRequiredString(parameters, "referenceSurface");
    var range = QuantityCommands.StationRange.Read(parameters, alignmentNeeded: false);

    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
      var corridorSurface = FindCorridorSurfaceByName(corridor, corridorSurfaceName, transaction);
      var referenceSurface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, referenceSurfaceName, OpenMode.ForRead);
      // The reference (existing ground) is the base and the corridor the comparison, so cut is ground above the
      // corridor, as surface volumes and earthwork_summary report it. The two were the other way round, which swapped
      // cut and fill (seen live: 13,569 cut / 121,740 fill where the ground is mostly cut).
      List<(double X, double Y)>? region = null;
      Dictionary<string, object?>? used = null;
      if (range != null)
      {
        var alignment = range.AlignmentName != null
          ? CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, range.AlignmentName)
          : corridor.Baselines.Cast<Baseline>().Select(baseline => baseline.AlignmentId).Where(id => !id.IsNull && !id.IsErased).Distinct().ToList() is [var only]
            ? CivilObjectUtils.GetRequiredObject<Alignment>(transaction, only, OpenMode.ForRead)
            : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Corridor '{corridor.Name}' doesn't follow exactly one alignment: give alignmentName for the station range.");
        (region, used) = QuantityCommands.StationRegion(alignment, range);
      }

      var volumes = ComputeVolumeBetweenSurfaces(database, transaction, referenceSurface, corridorSurface, region);
      volumes["stationRange"] = used;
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
  /// Makes Civil 3D take every region that has targets as changed, by moving its end station a hundredth in and back:
  /// that leaves its sections, spacing and targets as they were. Returns how many regions.
  /// </summary>
  private static int MarkRegionsWithTargets(Corridor corridor)
  {
    var marked = 0;
    foreach (Baseline baseline in corridor.Baselines)
    {
      foreach (BaselineRegion region in baseline.BaselineRegions)
      {
        if (region.EndStation - region.StartStation <= 0.02 || !region.GetTargets().Any(target => target.TargetIds.Count > 0)) continue;
        var end = region.EndStation;
        region.EndStation = end - 0.01;
        region.EndStation = end;
        marked++;
      }
    }

    return marked;
  }

  /// <summary>
  /// The built sections of one region, by station. They come from the region's own list by position: at a station two
  /// regions share, asking by station answers with one region's section for both (nezolder, live 2025.2.6; 2026-12-29),
  /// so the other region got its neighbour's shapes. When the list and its stations don't match up, the baseline is
  /// asked by station as before. <c>Foreign</c> marks a section made by another assembly than the region's.
  /// </summary>
  internal static IEnumerable<(double Station, Func<AppliedAssembly> Section)> RegionSections(Baseline baseline, BaselineRegion region)
  {
    var applied = region.AppliedAssemblies;
    var built = applied.Stations();
    foreach (var station in region.SortedStations())
    {
      var index = built.Length == applied.Count ? Array.FindIndex(built, item => Math.Abs(item - station) <= 1e-6) : -1;
      yield return (station, () => index >= 0 ? applied[index] : baseline.GetAppliedAssemblyAtStation(station));
    }
  }

  /// <summary>
  /// The built surface behind corridor surface <paramref name="name"/>. CIVIL3D.OBJECT_NOT_FOUND when the corridor
  /// has no such corridor surface, CIVIL3D.API_ERROR when it was never built.
  /// </summary>
  private static Autodesk.Civil.DatabaseServices.Surface FindCorridorSurfaceByName(Corridor corridor, string name, Transaction transaction)
  {
    var definition = corridor.CorridorSurfaces.Cast<CorridorSurface>()
      .FirstOrDefault(surface => string.Equals(surface.Name, name, StringComparison.OrdinalIgnoreCase))
      ?? throw LookupUtils.NotFound("Corridor surface", name, corridor.CorridorSurfaces.Cast<CorridorSurface>().Select(surface => surface.Name), $"on corridor '{corridor.Name}'");

    if (definition.SurfaceId == ObjectId.Null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Corridor surface '{name}' has no built Civil 3D surface ObjectId.");
    }

    return CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Surface>(transaction, definition.SurfaceId, OpenMode.ForRead);
  }

  /// <summary>
  /// Unadjusted cut, fill and net volume of <paramref name="comparisonSurface"/> against
  /// <paramref name="baseSurface"/>, from a TIN volume surface with a throwaway name. It is created inside
  /// CivilExecution.MeasureAsync's transaction, which is never committed, so the drawing keeps nothing. With
  /// <paramref name="region"/> only the volume inside that outline is counted.
  /// </summary>
  private static Dictionary<string, object?> ComputeVolumeBetweenSurfaces(
    Database database,
    Transaction transaction,
    Autodesk.Civil.DatabaseServices.Surface baseSurface,
    Autodesk.Civil.DatabaseServices.Surface comparisonSurface,
    List<(double X, double Y)>? region)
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

    var volumeSurface = CivilObjectUtils.GetRequiredObject<TinVolumeSurface>(transaction, volumeSurfaceId, region == null ? OpenMode.ForRead : OpenMode.ForWrite);
    if (region != null) QuantityCommands.Clip(volumeSurface, region);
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
  /// nearest processed one, with <c>exact</c> false and a note saying so. <c>exactStation</c> true works out the section at
  /// that very station instead: the station is added to its region and the corridor rebuilt in a trial that is rolled back,
  /// which takes as long as a rebuild and changes nothing. Points are sorted by offset (negative = left
  /// of the baseline) with their codes, offset, elevation (absolute) and x, y; links list their codes and points;
  /// shapes their codes and area. <c>assembly</c> is the one that made the section; where two regions meet, the note says
  /// so, since Civil 3D gives only one of the two sections there. Read only. CIVIL3D.INVALID_INPUT for a station outside every baseline or an unknown
  /// baseline, CIVIL3D.CONFLICT for an out-of-date or never-built corridor (rebuild it first), or with <c>exactStation</c>
  /// a station in no region, a missing subassembly file or a corridor that can't be opened for a change.
  /// </summary>
  public static async Task<object?> GetCorridorSectionAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var baselineName = PluginRuntime.GetOptionalString(parameters, "baselineName");
    var exactStation = PluginRuntime.GetOptionalBool(parameters, "exactStation") ?? false;
    if (!double.IsFinite(station))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "station must be a finite number.");
    }

    var kept = await CivilExecution.ReadAsync((doc, civilDoc, database, transaction) => Read(civilDoc, database, transaction, trial: false));
    if (!exactStation || kept["exact"] is true) return kept;
    return await CivilExecution.MeasureAsync((doc, civilDoc, database, transaction) => Read(civilDoc, database, transaction, trial: true));

    Dictionary<string, object?> Read(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction, bool trial)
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

      if (trial) RebuildWithStation(transaction, corridor, baseline, station);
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

      var regionsHere = baseline.BaselineRegions.Cast<BaselineRegion>()
        .Where(region => used >= region.StartStation - 1e-6 && used <= region.EndStation + 1e-6).ToList();
      // An offset assembly that follows its own alignment measures from that one, so its points can't be placed from here.
      var ownAlignment = regionsHere.SelectMany(region => region.OffsetBaselines.Cast<OffsetBaseline>())
        .Any(offset => offset.BaselineType == CorridorBaselineType.OffsetBaseline);
      var unplaced = false;

      static List<string> Codes(CorridorCodeCollection codes) => codes.Cast<object>().Select(code => code?.ToString() ?? "").Where(code => code.Length > 0).ToList();
      Dictionary<string, object?> Point(CalculatedPoint point)
      {
        var soe = point.StationOffsetElevationToBaseline;
        Autodesk.AutoCAD.Geometry.Point3d? xyz = point.XYZ;
        // A point of an offset assembly answers XYZ in the assembly's own system: X is the station and Z the height above
        // the baseline (nezolder, live 2025.2.6; 2026-12-29). Placed from the main baseline here, or left out.
        if (Math.Abs(xyz.Value.X - soe.X) <= 1e-6)
        {
          xyz = ownAlignment ? null : baseline.StationOffsetElevationToXYZ(soe);
          unplaced |= ownAlignment;
        }

        return new Dictionary<string, object?>
        {
          ["codes"] = Codes(point.CorridorCodes),
          ["offset"] = Math.Round(soe.Y, 4),
          ["elevation"] = xyz is { } place ? Math.Round(place.Z, 4) : null,
          ["x"] = xyz is { } placeX ? Math.Round(placeX.X, 4) : null,
          ["y"] = xyz is { } placeY ? Math.Round(placeY.Y, 4) : null,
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
      var assembly = NameOrEmpty(transaction, applied.AssemblyId);
      var shared = regionsHere.Count > 1
        ? $" Regions {string.Join(" and ", regionsHere.Select(region => $"'{region.Name}' ({NameOrEmpty(transaction, region.AssemblyId)})"))} meet at {used:0.###}; Civil 3D gives one section there, made by assembly '{assembly}'. For the other region, ask for a station inside it."
        : string.Empty;
      var noPlace = unplaced
        ? " Points without x, y and elevation belong to an offset assembly on its own alignment; their offset is from that alignment."
        : string.Empty;
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["baseline"] = baseline.Name,
        ["stationAsked"] = station,
        ["station"] = used,
        ["exact"] = exact,
        ["assembly"] = assembly,
        ["points"] = points,
        ["links"] = links,
        ["shapes"] = shapes,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = (exact
          ? "Offsets are from the baseline (negative = left); elevations are absolute; shape areas are in square drawing units."
            + (trial ? " Worked out for this station in a trial rebuild that was taken back: the corridor itself has no section here and wasn't changed." : string.Empty)
          : $"Civil 3D keeps sections only at the stations it processed; the nearest to {station:0.###} is {used:0.###} (nearby: {string.Join(", ", nearby.Select(item => item.ToString("0.###")))}). For the section exactly at {station:0.###}, ask again with exactStation=true (a trial rebuild, nothing kept), or add the station for good with region_edit (addStations).")
          + shared + noPlace,
      };
    }
  }

  /// <summary>
  /// Adds <paramref name="station"/> to the region it is in and rebuilds the corridor, for a trial the caller rolls back.
  /// Civil 3D works out again only the regions that changed.
  /// </summary>
  private static void RebuildWithStation(Transaction transaction, Corridor corridor, Baseline baseline, double station)
  {
    var region = baseline.BaselineRegions.Cast<BaselineRegion>().FirstOrDefault(item => station > item.StartStation && station < item.EndStation)
      ?? throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
        $"Station {station:0.###} is in no region of baseline '{baseline.Name}', so the corridor has no section there.");
    CorridorAssemblies.RequireFiles(transaction, corridor, false);
    CivilObjectUtils.RequireOwnGeometry(corridor);
    CivilObjectUtils.RequireEditable(corridor, transaction);
    corridor.UpgradeOpen();
    region.AddStation(station, "trial");
    corridor.Rebuild();
  }

  /// <summary>
  /// Quantities of a corridor's shapes (pavement, base, curb...): for each shape code, the volume by average end area
  /// of its shape areas at the stations Civil 3D processed, region by region (no volume is carried across a gap
  /// between regions), over every baseline or <c>baselineName</c>; <c>shapeCodes</c> narrows the codes. A shape with
  /// several codes counts toward each. Civil 3D's own QTO can't take corridor shapes through the API on 2027
  /// (QTOMaterial.Add(corridorId, shapeCode) refused them, seen live 2026-12-10), so this reads the corridor itself, as
  /// section_at does. No curve correction: on curves the volume is that of the straight run between stations. Where two
  /// regions meet and Civil 3D answers with the other region's section, this region's next section inside is used up to
  /// the boundary (counted in the note). Read only. CIVIL3D.CONFLICT for an out-of-date corridor;
  /// CIVIL3D.INVALID_INPUT for an unknown baseline.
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
      var boundariesFromInside = 0;
      foreach (var baseline in baselines)
      {
        foreach (BaselineRegion region in baseline.BaselineRegions)
        {
          List<(double Station, Func<AppliedAssembly> Section)> sections;
          try { sections = RegionSections(baseline, region).ToList(); }
          catch (Exception exception) { skipped.Add($"{baseline.Name} / {region.Name}: {exception.Message}"); continue; }
          if (sections.Count == 0) { skipped.Add($"{baseline.Name} / {region.Name}: no stations"); continue; }

          // Each station's shape areas by code; null where Civil 3D couldn't give the section.
          var read = new Dictionary<string, double>?[sections.Count];
          var foreign = new List<int>();
          for (var i = 0; i < sections.Count; i++)
          {
            var areas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
              var section = sections[i].Section();
              if ((i == 0 || i == sections.Count - 1) && section.AssemblyId != region.AssemblyId)
              {
                foreign.Add(i);
                continue;
              }

              foreach (CalculatedShape shape in section.Shapes)
              {
                foreach (var code in shape.CorridorCodes.Cast<object>().Select(code => code?.ToString() ?? "").Where(code => code.Length > 0))
                {
                  if (wanted != null && !wanted.Contains(code)) continue;
                  areas[code] = areas.GetValueOrDefault(code) + shape.Area;
                }
              }

              read[i] = areas;
            }
            catch (Exception exception) when (exception is not JsonRpcDispatchException)
            {
              skipped.Add($"{baseline.Name} / {region.Name} at {sections[i].Station:0.###}: {exception.Message}");
            }
          }

          foreach (var i in foreign)
          {
            read[i] = sections.Count > 2 ? read[i == 0 ? 1 : i - 1] : null;
            if (read[i] != null) boundariesFromInside++;
            else skipped.Add($"{baseline.Name} / {region.Name} at {sections[i].Station:0.###}: Civil 3D gave the neighbouring region's section");
          }

          var regionTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
          Dictionary<string, double>? previous = null;
          var previousStation = 0.0;
          for (var i = 0; i < sections.Count; i++)
          {
            var station = sections[i].Station;
            if (read[i] is not { } areas)
            {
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
            ["startStation"] = sections[0].Station,
            ["endStation"] = sections[^1].Station,
            ["stations"] = sections.Count,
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
          : "Average end area of each code's shape areas at the processed stations, region by region; no curve correction. More stations (smaller frequencies) give a closer figure."
            + (boundariesFromInside > 0 ? $" At {boundariesFromInside} region end(s) Civil 3D gave only the neighbouring region's section, so the region's next section inside was used up to there." : string.Empty),
      };
    });
  }
}