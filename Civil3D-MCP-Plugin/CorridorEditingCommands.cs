// Corridor creation, and region and target editing on one baseline at a time.
// JSON-RPC methods (CommandDispatcher): createCorridor, corridorAddSurface, getCorridorTargetMappings,
// setCorridorTargetMappings, addCorridorRegion, editCorridorRegion, deleteCorridorRegion. Called by src/tools/domains/corridorDomain.ts (civil3d_corridor).
// createCorridor is a WriteAsync that makes the corridor, then starts CorridorCommands' rebuild job after the commit
// (two undo steps): a rebuild inside the creating transaction leaves a new corridor out of date.
// getCorridorTargetMappings is a CivilExecution.ReadAsync. The edits are CivilExecution.WriteAsync (one undo
// step) and rebuild the corridor synchronously inside that write, unlike rebuildCorridor's background job, so a large
// corridor holds the host queue until the rebuild ends. That is on purpose: the edit and its rebuild stay one undo step
// and never leave the corridor half done. rebuildCorridor's job holds the host queue just as long (Corridor.Rebuild()
// has to run on the command thread inside a write); the job only lets the call answer at once with a jobId. Moving the
// rebuild here into a job would split the edit into two undo steps or change these answers to jobs. Baselines and
// regions are addressed by index. Everything here that rebuilds first checks that Civil 3D can find the subassemblies'
// files (CorridorAssemblies.RequireFiles; allowMissingSubassemblyFiles goes on without them). No file access.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using CivilAssembly = Autodesk.Civil.DatabaseServices.Assembly;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for civil3d_corridor_editing tools:
///   getCorridorTargetMappings / setCorridorTargetMappings /
///   addCorridorRegion / editCorridorRegion / deleteCorridorRegion.
///
/// Civil 3D API notes:
///   Corridor.Baselines  → Baseline collection
///   Baseline.BaselineRegions → BaselineRegion collection
///   BaselineRegion.AssemblyId, StartStation, EndStation
///   Target mappings are on SubassemblyTargetInfo objects attached to each region.
/// </summary>
public static class CorridorEditingCommands
{
  // -------------------------------------------------------------------------
  // createCorridor
  // -------------------------------------------------------------------------

  /// <summary>
  /// createCorridor: corridor <c>name</c> along alignment <c>alignmentName</c> and its profile <c>profileName</c>, with
  /// one region of assembly <c>assemblyName</c> (all required) from <c>startStation</c> to <c>endStation</c> (default
  /// where the alignment and the profile both run, with a <c>rangeNote</c> when that is less than the alignment) sampled every <c>frequency</c> (default 25) along tangents, curves and profile curves. With
  /// <c>targetSurface</c> every surface target (daylight) points at that surface; with <c>corridorSurface</c> a corridor
  /// surface of that name is added from the <c>surfaceLinkCode</c> links (default Top). Optional <c>layer</c>, else the
  /// drawing's corridor object layer when it exists. Two undo steps: the write that makes it, then the rebuild, which
  /// runs as a job after the commit (a rebuild inside the creating transaction leaves the corridor out of date and
  /// its surface empty); the answer has the job's <c>jobId</c> for civil3d_job. Throws CIVIL3D.CONFLICT for a name in
  /// use, CIVIL3D.OBJECT_NOT_FOUND for an unknown alignment, profile, assembly, surface or layer, CIVIL3D.INVALID_INPUT
  /// for stations off the alignment or a frequency that isn't positive.
  /// </summary>
  public static async Task<object?> CreateCorridorAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var startStation = PluginRuntime.GetOptionalDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetOptionalDouble(parameters, "endStation");
    var frequency = PluginRuntime.GetOptionalDouble(parameters, "frequency") ?? 25.0;
    var targetSurface = PluginRuntime.GetOptionalString(parameters, "targetSurface");
    var corridorSurface = PluginRuntime.GetOptionalString(parameters, "corridorSurface");
    var linkCode = PluginRuntime.GetOptionalString(parameters, "surfaceLinkCode") ?? "Top";
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");
    var allowMissingFiles = AllowMissingFiles(parameters);
    if (!(frequency > 0) || double.IsInfinity(frequency))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"frequency must be a positive distance in drawing units, not {frequency}.");
    }

    var created = await CivilExecution.WriteAsync<Dictionary<string, object?>>((doc, civilDoc, database, transaction) =>
    {
      foreach (ObjectId existingId in civilDoc.CorridorCollection)
      {
        var existing = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, existingId, OpenMode.ForRead);
        if (string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"A corridor named '{existing.Name}' is already in this drawing.");
        }
      }

      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForRead);
      var assemblyId = FindAssemblyId(civilDoc, transaction, assemblyName);
      CorridorAssemblies.RequireFiles(transaction, assemblyId, allowMissingFiles, $"The corridor '{name}'");
      var surfaceId = string.IsNullOrWhiteSpace(targetSurface)
        ? (ObjectId?)null
        : ResolveTargetObjectId(civilDoc, database, transaction, "surface", targetSurface)
          ?? throw LookupUtils.NotFound("Surface", targetSurface, LookupUtils.NamesOf(transaction, civilDoc.GetSurfaceIds()));
      // Without stations the region goes where the alignment and its profile both are: a corridor past the profile's end
      // has no elevations there (idea from the reviews of Jjo37/new-acad).
      var from = startStation ?? Math.Max(alignment.StartingStation, profile.StartingStation);
      var to = endStation ?? Math.Min(alignment.EndingStation, profile.EndingStation);
      var profileShort = (startStation == null && from > alignment.StartingStation + 0.001) || (endStation == null && to < alignment.EndingStation - 0.001);
      if (startStation == null && endStation == null && !(to > from))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Profile '{profile.Name}' ({profile.StartingStation:0.###} to {profile.EndingStation:0.###}) covers no part of alignment '{alignment.Name}' ({alignment.StartingStation:0.###} to {alignment.EndingStation:0.###}).");
      }

      AlignmentCommands.RequireStation(alignment, from);
      AlignmentCommands.RequireStation(alignment, to);
      if (!(to > from))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"endStation ({to}) must be after startStation ({from}).");
      }

      var layerId = LookupUtils.GetObjectLayerId(civilDoc, database, transaction, layer, Autodesk.Civil.Settings.SettingsObjectLayerType.Corridor);
      var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, civilDoc.CorridorCollection.Add(name), OpenMode.ForWrite);
      corridor.LayerId = layerId;
      var baseline = corridor.Baselines.Add(alignment.Name, alignment.ObjectId, profile.ObjectId);
      var region = baseline.BaselineRegions.Add("Region 1", assemblyId, from, to);
      region.AppliedAssemblySetting.FrequencyAlongTangents = frequency;
      region.AppliedAssemblySetting.FrequencyAlongCurves = frequency;
      region.AppliedAssemblySetting.FrequencyAlongProfileCurves = frequency;

      var surfaceTargets = 0;
      var targets = region.GetTargets();
      if (surfaceId is { } surfaceTargetId)
      {
        foreach (var info in targets)
        {
          if (info.TargetType != SubassemblyLogicalNameType.Surface) continue;
          info.TargetIds = new ObjectIdCollection { surfaceTargetId };
          surfaceTargets++;
        }

        region.SetTargets(targets);
      }

      string? corridorSurfaceName = null;
      string? extentsBoundary = null;
      if (!string.IsNullOrWhiteSpace(corridorSurface))
      {
        // Link codes exist only once the corridor has been built ("Code is not a link code" live); this in-transaction
        // build gives them, while the state that sticks comes from the rebuild job after the commit.
        corridor.Rebuild();
        var surface = corridor.CorridorSurfaces.Add(corridorSurface);
        surface.AddLinkCode(linkCode, true);
        extentsBoundary = AddExtentsBoundary(surface);
        corridorSurfaceName = surface.Name;
      }

      PostCommitVerification.ExpectFact<Corridor>(corridor.ObjectId, $"one region from {from} to {to}",
        c => c.Baselines.Count == 1 && c.Baselines[0].BaselineRegions.Count == 1
          && Math.Abs(c.Baselines[0].BaselineRegions[0].StartStation - from) < 0.001
          && Math.Abs(c.Baselines[0].BaselineRegions[0].EndStation - to) < 0.001);
      if (corridorSurfaceName != null)
      {
        PostCommitVerification.ExpectFact<Corridor>(corridor.ObjectId, $"corridor surface {corridorSurfaceName}",
          c => c.CorridorSurfaces.Count == 1 && c.CorridorSurfaces[0].Name == corridorSurfaceName);
      }

      return new Dictionary<string, object?>
      {
        ["name"] = corridor.Name,
        ["handle"] = CivilObjectUtils.GetHandle(corridor),
        ["baseline"] = baseline.Name,
        ["assemblyName"] = assemblyName,
        ["startStation"] = from,
        ["endStation"] = to,
        ["rangeNote"] = profileShort ? $"Profile '{profile.Name}' runs only from {profile.StartingStation:0.###} to {profile.EndingStation:0.###} of the alignment's {alignment.StartingStation:0.###} to {alignment.EndingStation:0.###}, so the region covers just that part. Give startStation and endStation for another range." : null,
        ["frequency"] = frequency,
        ["surfaceTargetsSet"] = surfaceTargets,
        ["surfaceTargetsNotSet"] = targets.Count(info => info.TargetType == SubassemblyLogicalNameType.Surface) - surfaceTargets,
        ["corridorSurface"] = corridorSurfaceName,
        ["corridorSurfaceBoundary"] = extentsBoundary,
      };
    });

    // After the commit: a rebuild in the creating transaction doesn't stick.
    var rebuild = await CorridorCommands.RebuildCorridorAsync(new JsonObject { ["name"] = name, ["allowMissingSubassemblyFiles"] = allowMissingFiles });
    created["rebuild"] = rebuild;
    created["note"] = "The corridor is rebuilding in the background (civil3d_job status with rebuild.jobId); it reads out of date until that ends.";
    return created;
  }

  // -------------------------------------------------------------------------
  // corridorAddSurface
  // -------------------------------------------------------------------------

  /// <summary>
  /// corridorAddSurface: adds corridor surface <c>surfaceName</c> to corridor <c>corridorName</c> from the link codes
  /// <c>linkCodes</c> (all required; idea from Jjo37/new-acad), each added as breaklines unless <c>asBreaklines</c> is
  /// false, with <c>overhangCorrection</c> none (default), top_links or bottom_links and an outer boundary at the
  /// corridor's extents (AddExtentsBoundary; the answer's <c>boundary</c>), then rebuilds the corridor. The
  /// codes must be ones the built corridor has (Corridor.GetLinkCodes; a never-built corridor has none, so it must be
  /// rebuilt first). Choosing every code is allowed but warned about: such a surface mixes top, datum and side links,
  /// so its area and volumes mean nothing (their test: 12.7% too much area). CIVIL3D.CONFLICT for a surface name the
  /// corridor already has, CIVIL3D.INVALID_INPUT for an unknown code (the message lists the corridor's codes).
  /// </summary>
  public static Task<object?> CorridorAddSurfaceAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var asBreaklines = PluginRuntime.GetOptionalBool(parameters, "asBreaklines") ?? true;
    var overhang = (PluginRuntime.GetOptionalString(parameters, "overhangCorrection") ?? "none").ToLowerInvariant() switch
    {
      "none" => OverhangCorrectionType.None,
      "top_links" => OverhangCorrectionType.TopLinks,
      "bottom_links" => OverhangCorrectionType.BottomLinks,
      var other => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"overhangCorrection must be none, top_links or bottom_links, not {other}."),
    };
    var codes = (PluginRuntime.GetParameter(parameters, "linkCodes") as JsonArray)?
      .Select(node => node?.GetValue<string>()?.Trim())
      .Where(code => !string.IsNullOrWhiteSpace(code))
      .Select(code => code!)
      .Distinct(StringComparer.OrdinalIgnoreCase)
      .ToList() ?? new List<string>();
    if (codes.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "linkCodes is required: the link codes the surface is made from (Top for finished grade, Datum for subgrade).");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      CorridorAssemblies.RequireFiles(transaction, corridor, AllowMissingFiles(parameters));
      if (corridor.CorridorSurfaces.SurfaceNames().Contains(surfaceName, StringComparer.OrdinalIgnoreCase))
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Corridor '{corridor.Name}' already has a surface named '{surfaceName}'.");
      }

      var available = corridor.GetLinkCodes() ?? Array.Empty<string>();
      if (available.Length == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Corridor '{corridor.Name}' has no link codes yet: link codes exist only once it is built. Rebuild it (action=rebuild), then add the surface.");
      }

      var unknown = codes.Where(code => !available.Contains(code, StringComparer.OrdinalIgnoreCase)).ToList();
      if (unknown.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Corridor '{corridor.Name}' has no link code {string.Join(", ", unknown)}. Its link codes: {string.Join(", ", available)}.");
      }

      var surface = corridor.CorridorSurfaces.Add(surfaceName);
      foreach (var code in codes)
      {
        // The corridor's own spelling: codes are matched ignoring case above.
        surface.AddLinkCode(available.First(name => string.Equals(name, code, StringComparison.OrdinalIgnoreCase)), asBreaklines);
      }

      surface.OverhangCorrection = overhang;
      var extentsBoundary = AddExtentsBoundary(surface);
      corridor.Rebuild();
      var allCodes = available.All(code => codes.Contains(code, StringComparer.OrdinalIgnoreCase));
      PostCommitVerification.ExpectFact<Corridor>(corridor.ObjectId, $"corridor surface {surfaceName} with {codes.Count} link code(s)",
        c => c.CorridorSurfaces.SurfaceNames().Contains(surfaceName, StringComparer.OrdinalIgnoreCase));

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["surfaceName"] = surface.Name,
        ["linkCodes"] = surface.LinkCodes(),
        ["asBreaklines"] = asBreaklines,
        ["overhangCorrection"] = overhang.ToString(),
        ["boundary"] = extentsBoundary,
        ["corridorLinkCodes"] = available,
        ["warning"] = allCodes && available.Length > 1
          ? "This surface uses every link code, so it mixes top, datum and side links: its area and volumes mean nothing. Use Top for finished grade or Datum for subgrade."
          : null,
      };
    });
  }

  /// <summary>
  /// Gives a new corridor surface an outside boundary at the corridor's extents and returns its name. Without one the
  /// surface triangulates across the gaps (inside curves, between baselines), so its area and volumes include ground the
  /// corridor doesn't cover (idea from the review of arihov/civil3d-mcp-bridge, MIT). The name is the one Civil 3D's
  /// own "Corridor extents as outer boundary" gives.
  /// </summary>
  private static string AddExtentsBoundary(CorridorSurface surface)
  {
    const string name = "Corridor Extents";
    surface.Boundaries.AddCorridorExtentsBoundary(name);
    return name;
  }

  /// <summary>The assembly named <paramref name="assemblyName"/> (ignoring case), or CIVIL3D.OBJECT_NOT_FOUND.</summary>
  internal static ObjectId FindAssemblyId(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, string assemblyName)
  {
    var names = new List<string>();
    foreach (ObjectId aid in civilDoc.AssemblyCollection)
    {
      var asm = CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, aid, OpenMode.ForRead);
      if (string.Equals(asm.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
      {
        return aid;
      }

      names.Add(asm.Name);
    }

    throw LookupUtils.NotFound("Assembly", assemblyName, names);
  }

  /// <summary>Whether the call accepts a corridor built without the parts whose files Civil 3D can't find.</summary>
  internal static bool AllowMissingFiles(JsonObject? parameters)
  {
    return PluginRuntime.GetOptionalBool(parameters, "allowMissingSubassemblyFiles") ?? false;
  }

  // -------------------------------------------------------------------------
  // getCorridorTargetMappings
  // -------------------------------------------------------------------------

  /// <summary>
  /// getCorridorTargetMappings: for corridor <c>corridorName</c> (required), baseline <c>baselineIndex</c> (default 0)
  /// and optionally one <c>regionIndex</c>, each region's stations and its targets (parameter and logical name,
  /// subassembly, target type, target object names). Read only. CIVIL3D.OBJECT_NOT_FOUND for an unknown corridor,
  /// CIVIL3D.INVALID_INPUT for a baseline or region index out of range (a wrong region index used to answer an empty
  /// list, which read as "no targets").
  /// </summary>
  public static Task<object?> GetCorridorTargetMappingsAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var regionIndex = PluginRuntime.GetOptionalInt(parameters, "regionIndex");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);
      var baseline = GetBaseline(corridor, baselineIndex);

      var results = new List<Dictionary<string, object?>>();

      var regions = baseline.BaselineRegions;
      if (regionIndex is { } wanted && (wanted < 0 || wanted >= regions.Count))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Region index {wanted} is out of range. Corridor '{corridorName}' baseline {baselineIndex} has "
          + (regions.Count == 0 ? "no regions." : $"{regions.Count} region(s), 0 to {regions.Count - 1}."));
      }

      for (var ri = 0; ri < regions.Count; ri++)
      {
        if (regionIndex.HasValue && ri != regionIndex.Value) continue;
        var region = regions[ri];
        var targets = ReadTargetMappings(region, transaction);
        results.Add(new Dictionary<string, object?>
        {
          ["regionIndex"] = ri,
          ["regionName"] = region.Name,
          ["startStation"] = region.StartStation,
          ["endStation"] = region.EndStation,
          ["targets"] = targets,
        });
      }

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["regions"] = results,
      };
    });
  }

  // -------------------------------------------------------------------------
  // setCorridorTargetMappings
  // -------------------------------------------------------------------------

  /// <summary>
  /// setCorridorTargetMappings: on corridor <c>corridorName</c> (required), baseline <c>baselineIndex</c> and region
  /// <c>regionIndex</c> (both default 0), points each target named in <c>targets</c> (required array of
  /// <c>{parameterName, targetType surface|alignment|profile, targetName}</c>, optional <c>alignmentName</c> for a
  /// profile whose name is on several alignments; incomplete entries are skipped and counted in
  /// <c>entriesSkipped</c>) at that object, then rebuilds the corridor. Changes the drawing. Returns how many targets
  /// were set. Throws CIVIL3D.INVALID_INPUT for a missing targets array, no complete entry at all (nothing changed),
  /// an index out of range, an ambiguous profile name or a target name the region doesn't have (message lists its
  /// targets), CIVIL3D.OBJECT_NOT_FOUND for an unknown corridor or target object (or type).
  /// </summary>
  public static Task<object?> SetCorridorTargetMappingsAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var regionIndex = PluginRuntime.GetOptionalInt(parameters, "regionIndex") ?? 0;
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var targetsNode = PluginRuntime.GetParameter(parameters, "targets") as JsonArray
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "targets array is required.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);

      if (regionIndex < 0 || regionIndex >= baseline.BaselineRegions.Count)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Region index {regionIndex} is out of range. Corridor '{corridorName}' baseline {baselineIndex} has {baseline.BaselineRegions.Count} region(s).");

      CorridorAssemblies.RequireFiles(transaction, corridor, AllowMissingFiles(parameters));
      var region = baseline.BaselineRegions[regionIndex];
      var appliedCount = 0;
      var skipped = 0;
      var targetInfos = region.GetTargets();
      var applied = new List<Dictionary<string, object?>>();

      foreach (var targetNode in targetsNode)
      {
        if (targetNode is not JsonObject t) continue;
        var paramName = t["parameterName"]?.GetValue<string>();
        var targetType = t["targetType"]?.GetValue<string>();
        var targetName = t["targetName"]?.GetValue<string>();
        var subassemblyName = t["subassemblyName"]?.GetValue<string>();
        var targetAlignmentName = t["alignmentName"]?.GetValue<string>();
        int? targetIndex = t["targetIndex"] is JsonValue indexValue && indexValue.TryGetValue<int>(out var parsedIndex) ? parsedIndex : null;
        if ((string.IsNullOrWhiteSpace(paramName) && targetIndex is null) || string.IsNullOrWhiteSpace(targetType) || string.IsNullOrWhiteSpace(targetName))
        {
          skipped++;
          continue;
        }

        // Find the Civil 3D object to use as target
        var targetId = ResolveTargetObjectId(civilDoc, database, transaction, targetType!, targetName!, targetAlignmentName);
        if (targetId == null)
          throw TargetNotFound(civilDoc, database, transaction, targetType!, targetName!, targetAlignmentName);

        // By index (get_target_mappings' order) picks exactly one; by name, a target name the left and right
        // subassemblies share matches both sides, so subassemblyName narrows it to one.
        List<SubassemblyTargetInfo> matches;
        if (targetIndex is { } index)
        {
          if (index < 0 || index >= targetInfos.Count)
            throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
              $"targetIndex {index} is out of range: region '{region.Name}' has {targetInfos.Count} target(s) (get_target_mappings lists them with their index).");
          matches = new List<SubassemblyTargetInfo> { targetInfos[index] };
        }
        else
        {
          matches = targetInfos.Where(info => string.Equals(info.DisplayName, paramName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(info.LogicalName, paramName, StringComparison.OrdinalIgnoreCase)).ToList();
          if (!string.IsNullOrWhiteSpace(subassemblyName))
            matches = matches.Where(info => string.Equals(info.SubassemblyName, subassemblyName, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (matches.Count == 0)
        {
          var known = string.Join(", ", targetInfos.Select(info => $"{info.DisplayName} ({info.SubassemblyName})").Distinct());
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Region '{region.Name}' has no target named '{paramName}'" + (string.IsNullOrWhiteSpace(subassemblyName) ? ". " : $" on subassembly '{subassemblyName}'. ") +
            (known.Length > 0 ? $"Its targets: {known}." : "Its subassemblies take no targets."));
        }

        foreach (var info in matches)
        {
          RequireTargetFits(info, targetType!, targetName!);
          // What it pointed at before (idea from the review of Andy-rba30/civil3d-mcp, 2026-12-10): a record of the
          // old targets, to put them back later with the same call (undo works too, checked live).
          var previous = TargetNames(info, transaction);
          info.TargetIds = new ObjectIdCollection { targetId.Value };
          appliedCount++;
          applied.Add(new Dictionary<string, object?>
          {
            ["parameterName"] = info.DisplayName,
            ["subassemblyName"] = info.SubassemblyName,
            ["targetType"] = targetType,
            ["targetName"] = targetName,
            ["previousTargetNames"] = previous,
          });
        }
      }

      // 2026-12-03 review: with every entry incomplete it answered "Applied 0 target mapping(s)" as a success and
      // still rebuilt the corridor. Nothing is changed now.
      if (appliedCount == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"None of the {targetsNode.Count} target entr{(targetsNode.Count == 1 ? "y" : "ies")} could be applied: each needs parameterName (or targetIndex), targetType and targetName. Nothing was changed.");
      }

      region.SetTargets(targetInfos);

      // Rebuild corridor to apply changes
      corridor.Rebuild();

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["regionIndex"] = regionIndex,
        ["targetsApplied"] = appliedCount,
        ["applied"] = applied,
        ["entriesSkipped"] = skipped,
        ["note"] = applied.Any(row => NormalizeTargetType((string?)row["targetType"] ?? string.Empty) == "polyline")
          ? "If a 3D polyline target is moved later, a plain rebuild may keep the old line: rebuild with rereadTargets=true then."
          : null,
        ["message"] = $"Applied {appliedCount} target mapping(s) and rebuilt corridor '{corridorName}'."
          + (skipped > 0 ? $" {skipped} incomplete entr{(skipped == 1 ? "y was" : "ies were")} skipped (each needs parameterName or targetIndex, targetType and targetName)." : string.Empty),
      };
    });
  }

  // -------------------------------------------------------------------------
  // addCorridorRegion
  // -------------------------------------------------------------------------

  /// <summary>
  /// addCorridorRegion: adds region "Region n" (the first number not already a region name; the answer's
  /// <c>regionName</c>) with assembly <c>assemblyName</c> from <c>startStation</c> to <c>endStation</c> (raw stations,
  /// all required, with <c>corridorName</c>; on the baseline and not over another region) on baseline
  /// <c>baselineIndex</c> (default 0), sets
  /// <c>frequency</c> along tangents (default 10), <c>frequencyAtCurves</c> (along horizontal curves) and
  /// <c>frequencyAlongProfileCurves</c> (along vertical curves; both default to frequency) and, when given,
  /// <c>frequencyAlongSpirals</c>, then rebuilds the corridor. Changes the drawing. <c>frequencyAtKneePoints</c> is
  /// refused (CIVIL3D.INVALID_INPUT): Civil 3D has no frequency at knee points, and it used to be applied silently as the
  /// profile-curve frequency. CIVIL3D.OBJECT_NOT_FOUND for an unknown corridor or assembly, CIVIL3D.INVALID_INPUT for a
  /// bad baseline index, a frequency that isn't positive, or stations reversed or off the baseline; CIVIL3D.CONFLICT
  /// for stations overlapping an existing region.
  /// </summary>
  public static Task<object?> AddCorridorRegionAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var startStation = PluginRuntime.GetRequiredDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetRequiredDouble(parameters, "endStation");
    var frequency = PluginRuntime.GetOptionalDouble(parameters, "frequency") ?? 10.0;
    var frequencyAtCurves = PluginRuntime.GetOptionalDouble(parameters, "frequencyAtCurves") ?? frequency;
    var frequencyAlongProfileCurves = PluginRuntime.GetOptionalDouble(parameters, "frequencyAlongProfileCurves") ?? frequency;
    var frequencyAlongSpirals = PluginRuntime.GetOptionalDouble(parameters, "frequencyAlongSpirals");
    if (PluginRuntime.GetOptionalDouble(parameters, "frequencyAtKneePoints") is { } kneePoints)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        $"Civil 3D has no corridor frequency at knee points, so frequencyAtKneePoints ({kneePoints}) can't be applied. " +
        "Send frequencyAlongProfileCurves for the spacing along vertical curves (or frequencyAtCurves for horizontal curves) instead.");
    }

    RequireSpacing(frequency, frequencyAtCurves, frequencyAlongProfileCurves, frequencyAlongSpirals);

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);

      var assemblyId = FindAssemblyId(civilDoc, transaction, assemblyName);
      CorridorAssemblies.RequireFiles(transaction, corridor, AllowMissingFiles(parameters), also: assemblyId);

      // 2026-12-03 review: stations were passed to Civil 3D unchecked (a region past the baseline's ends or over
      // another region), and "Region {Count+1}" repeated a name left after a delete.
      (startStation, endStation) = CheckedRange(baseline, baselineIndex, corridorName, startStation, endStation, self: null);
      RequireSectionCount(startStation, endStation, frequency, frequencyAtCurves, frequencyAlongProfileCurves, frequencyAlongSpirals);
      var existingNames = new HashSet<string>(baseline.BaselineRegions.Cast<BaselineRegion>().Select(existing => existing.Name), StringComparer.OrdinalIgnoreCase);

      // Add region via baseline API
      var regionNumber = baseline.BaselineRegions.Count + 1;
      while (existingNames.Contains($"Region {regionNumber}")) regionNumber++;
      var added = baseline.BaselineRegions.Add($"Region {regionNumber}", assemblyId, startStation, endStation);
      added.AppliedAssemblySetting.FrequencyAlongTangents = frequency;
      added.AppliedAssemblySetting.FrequencyAlongCurves = frequencyAtCurves;
      added.AppliedAssemblySetting.FrequencyAlongProfileCurves = frequencyAlongProfileCurves;
      if (frequencyAlongSpirals is { } spirals)
      {
        added.AppliedAssemblySetting.FrequencyAlongSpirals = spirals;
      }

      // Rebuild corridor
      corridor.Rebuild();

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        // Where it is now: regions are kept by station, so a new one isn't always the last.
        ["regionIndex"] = baseline.BaselineRegions.Cast<BaselineRegion>().ToList().FindIndex(region => region.Name == added.Name),
        ["regionName"] = added.Name,
        ["assemblyName"] = assemblyName,
        ["startStation"] = startStation,
        ["endStation"] = endStation,
        ["frequency"] = frequency,
        ["message"] = $"Region added to corridor '{corridorName}' at stations {startStation:F3}–{endStation:F3}." + ListOrderNote(baseline),
      };
    });
  }

  // -------------------------------------------------------------------------
  // editCorridorRegion
  // -------------------------------------------------------------------------

  /// <summary>
  /// editCorridorRegion: changes region <c>regionIndex</c> (required) of baseline <c>baselineIndex</c> (default 0) of
  /// corridor <c>corridorName</c> (required) in place, then rebuilds the corridor (one undo step). Any of:
  /// <c>startStation</c>, <c>endStation</c> (raw stations, not over another region); section spacing <c>frequency</c>
  /// (tangents), <c>frequencyAtCurves</c>, <c>frequencyAlongSpirals</c>, <c>frequencyAlongProfileCurves</c>;
  /// <c>clearAddedStations</c>; <c>addStations</c> (raw stations) and <c>sampleLineGroupName</c> (a section at each sample
  /// line of that group on the baseline's alignment). A station off the region or within 0.02 of a section already
  /// there isn't added (counted in the answer). A spacing along curves needs Civil 3D's curve rule to use an increment, so
  /// a region set to space by curvature only is switched (reported). Idea from nezolder/civil3d-mcp-roslyn (MIT);
  /// written fresh, 2026-12-29. CIVIL3D.INVALID_INPUT for nothing to change, a bad index, station or spacing, or over
  /// 20,000 sections; CIVIL3D.CONFLICT for an overlap or a missing subassembly file; CIVIL3D.OBJECT_NOT_FOUND for an
  /// unknown corridor or sample line group.
  /// </summary>
  public static Task<object?> EditCorridorRegionAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var regionIndex = PluginRuntime.GetRequiredInt(parameters, "regionIndex");
    var startStation = PluginRuntime.GetOptionalDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetOptionalDouble(parameters, "endStation");
    var frequency = PluginRuntime.GetOptionalDouble(parameters, "frequency");
    var frequencyAtCurves = PluginRuntime.GetOptionalDouble(parameters, "frequencyAtCurves");
    var frequencyAlongSpirals = PluginRuntime.GetOptionalDouble(parameters, "frequencyAlongSpirals");
    var frequencyAlongProfileCurves = PluginRuntime.GetOptionalDouble(parameters, "frequencyAlongProfileCurves");
    var clearAdded = PluginRuntime.GetOptionalBool(parameters, "clearAddedStations") ?? false;
    var groupName = PluginRuntime.GetOptionalString(parameters, "sampleLineGroupName");
    var addStations = (PluginRuntime.GetParameter(parameters, "addStations") as JsonArray)?
      .Select(node => node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
        ? number
        : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "addStations must be a list of numbers (raw stations)."))
      .ToList() ?? new List<double>();
    RequireSpacing(frequency, frequencyAtCurves, frequencyAlongProfileCurves, frequencyAlongSpirals);
    var changesRange = startStation.HasValue || endStation.HasValue;
    var changesSpacing = frequency.HasValue || frequencyAtCurves.HasValue || frequencyAlongSpirals.HasValue || frequencyAlongProfileCurves.HasValue;
    if (!changesRange && !changesSpacing && !clearAdded && addStations.Count == 0 && string.IsNullOrWhiteSpace(groupName))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Nothing to change: give startStation, endStation, a frequency (frequency, frequencyAtCurves, frequencyAlongSpirals, frequencyAlongProfileCurves), addStations, sampleLineGroupName or clearAddedStations.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);
      if (regionIndex < 0 || regionIndex >= baseline.BaselineRegions.Count)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Region index {regionIndex} is out of range. Corridor '{corridorName}' baseline {baselineIndex} has {baseline.BaselineRegions.Count} region(s).");
      }

      CorridorAssemblies.RequireFiles(transaction, corridor, AllowMissingFiles(parameters));
      var region = baseline.BaselineRegions[regionIndex];
      var setting = region.AppliedAssemblySetting;
      var wanted = addStations.Select(station => (Station: station, Description: "Added station")).ToList();
      if (!string.IsNullOrWhiteSpace(groupName))
      {
        wanted.AddRange(SampleLineStations(transaction, baseline, groupName));
      }

      var before = RegionState(region);
      var (from, to) = changesRange
        ? CheckedRange(baseline, baselineIndex, corridorName, startStation ?? region.StartStation, endStation ?? region.EndStation, region)
        : (region.StartStation, region.EndStation);
      RequireSectionCount(from, to, frequency ?? setting.FrequencyAlongTangents, frequencyAtCurves, frequencyAlongProfileCurves, frequencyAlongSpirals);

      if (changesRange)
      {
        // The end that moves away from the region first, so the start never passes the end on the way.
        if (to > region.EndStation)
        {
          region.EndStation = to;
          region.StartStation = from;
        }
        else
        {
          region.StartStation = from;
          region.EndStation = to;
        }
      }

      if (frequency is { } alongTangents) setting.FrequencyAlongTangents = alongTangents;
      var curveRuleChanged = false;
      if (frequencyAtCurves is { } alongCurves)
      {
        if (setting.CorridorAlongCurvesOption == Autodesk.Civil.CorridorAlongCurveOption.CurveByCurvature)
        {
          setting.CorridorAlongCurvesOption = Autodesk.Civil.CorridorAlongCurveOption.CurveAtIncrement;
          curveRuleChanged = true;
        }

        setting.FrequencyAlongCurves = alongCurves;
      }

      if (frequencyAlongSpirals is { } alongSpirals) setting.FrequencyAlongSpirals = alongSpirals;
      if (frequencyAlongProfileCurves is { } alongProfileCurves) setting.FrequencyAlongProfileCurves = alongProfileCurves;
      if (clearAdded) region.ClearAdditionalStations();

      var added = new List<double>();
      var alreadyThere = 0;
      var outside = new List<double>();
      if (wanted.Count > 0)
      {
        // Which sections are already there is known only after the new range and spacing are built.
        if (changesRange || changesSpacing || clearAdded) corridor.Rebuild();
        const double near = 0.02;
        var there = region.SortedStations().Concat(region.AdditionalStations()).ToList();
        foreach (var (station, description) in wanted.OrderBy(item => item.Station))
        {
          if (station < from - 1e-6 || station > to + 1e-6)
          {
            outside.Add(station);
          }
          else if (there.Any(item => Math.Abs(item - station) <= near))
          {
            alreadyThere++;
          }
          else
          {
            region.AddStation(station, description);
            there.Add(station);
            added.Add(station);
          }
        }
      }

      var changed = changesRange || changesSpacing || clearAdded || added.Count > 0;
      if (changed) corridor.Rebuild();
      else CivilExecution.MarkRunKeptNothing();

      var regionGuid = region.RegionGUID;
      PostCommitVerification.ExpectFact<Corridor>(corridor.ObjectId, $"region '{region.Name}' as set ({from:0.###} to {to:0.###})", c =>
        c.Baselines[baselineIndex].BaselineRegions.Cast<BaselineRegion>().FirstOrDefault(item => item.RegionGUID == regionGuid) is { } kept
          && Math.Abs(kept.StartStation - from) < 0.001 && Math.Abs(kept.EndStation - to) < 0.001
          && (frequency is not { } tangents || Math.Abs(kept.AppliedAssemblySetting.FrequencyAlongTangents - tangents) < 1e-6)
          && (frequencyAtCurves is not { } curves || Math.Abs(kept.AppliedAssemblySetting.FrequencyAlongCurves - curves) < 1e-6)
          && (frequencyAlongSpirals is not { } spirals || Math.Abs(kept.AppliedAssemblySetting.FrequencyAlongSpirals - spirals) < 1e-6)
          && (frequencyAlongProfileCurves is not { } profileCurves || Math.Abs(kept.AppliedAssemblySetting.FrequencyAlongProfileCurves - profileCurves) < 1e-6)
          && added.All(station => kept.AdditionalStations().Any(item => Math.Abs(item - station) < 0.001)));

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["regionIndex"] = regionIndex,
        ["regionName"] = region.Name,
        ["before"] = before,
        ["after"] = RegionState(region),
        ["stationsAdded"] = added,
        ["stationsAlreadyThere"] = alreadyThere,
        ["stationsOutsideRegion"] = outside.Count > 0 ? outside : null,
        ["curveRuleChanged"] = curveRuleChanged ? "The region spaced its sections on curves by curvature only; it now uses the increment given." : null,
        ["message"] = changed
          ? $"Region '{region.Name}' of corridor '{corridorName}' changed and the corridor rebuilt." + ListOrderNote(baseline)
          : "Nothing changed: every station asked for already has a section or is outside the region.",
      };
    });
  }

  /// <summary>A region's range, spacing and section counts, for a before and after.</summary>
  private static Dictionary<string, object?> RegionState(BaselineRegion region) => new()
  {
    ["startStation"] = region.StartStation,
    ["endStation"] = region.EndStation,
    ["frequency"] = region.AppliedAssemblySetting.FrequencyAlongTangents,
    ["frequencyAtCurves"] = region.AppliedAssemblySetting.FrequencyAlongCurves,
    ["frequencyAlongSpirals"] = region.AppliedAssemblySetting.FrequencyAlongSpirals,
    ["frequencyAlongProfileCurves"] = region.AppliedAssemblySetting.FrequencyAlongProfileCurves,
    ["sections"] = region.SortedStations().Length,
    ["addedStations"] = region.AdditionalStations().Length,
  };

  /// <summary>The stations of the sample lines of group <paramref name="groupName"/> on the baseline's alignment, each with
  /// the sample line's name. CIVIL3D.OBJECT_NOT_FOUND naming the groups there are.</summary>
  private static List<(double Station, string Description)> SampleLineStations(Transaction transaction, Baseline baseline, string groupName)
  {
    if (baseline.AlignmentId.IsNull)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Baseline '{baseline.Name}' follows a feature line, so it has no sample lines. Give addStations instead.");
    }

    var names = new List<string>();
    var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, baseline.AlignmentId, OpenMode.ForRead);
    foreach (ObjectId groupId in alignment.GetSampleLineGroupIds())
    {
      var group = CivilObjectUtils.GetRequiredObject<SampleLineGroup>(transaction, groupId, OpenMode.ForRead);
      names.Add(group.Name);
      if (!string.Equals(group.Name, groupName, StringComparison.OrdinalIgnoreCase)) continue;
      return group.GetSampleLineIds().Cast<ObjectId>()
        .Select(id => CivilObjectUtils.GetRequiredObject<SampleLine>(transaction, id, OpenMode.ForRead))
        .Select(line => (line.Station, line.Name))
        .ToList();
    }

    throw LookupUtils.NotFound($"Sample line group on alignment '{alignment.Name}'", groupName, names);
  }

  /// <summary>Refuses a spacing that isn't a positive distance (CIVIL3D.INVALID_INPUT).</summary>
  internal static void RequireSpacing(double? frequency, double? frequencyAtCurves, double? frequencyAlongProfileCurves, double? frequencyAlongSpirals)
  {
    foreach (var (name, value) in new (string, double?)[]
    {
      ("frequency", frequency), ("frequencyAtCurves", frequencyAtCurves),
      ("frequencyAlongProfileCurves", frequencyAlongProfileCurves), ("frequencyAlongSpirals", frequencyAlongSpirals),
    })
    {
      if (value is { } spacing && (!(spacing > 0) || double.IsInfinity(spacing)))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} must be a positive distance in drawing units, not {spacing}.");
      }
    }
  }

  /// <summary>Refuses a spacing that would build more than 20,000 sections: a rebuild can't be stopped, so a spacing in
  /// the wrong unit would hang Civil 3D.</summary>
  internal static void RequireSectionCount(double from, double to, params double?[] spacings)
  {
    const double most = 20000;
    if (spacings.Min() is { } smallest && (to - from) / smallest > most)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"A spacing of {smallest} over {to - from:0.###} would build more than {most:0} sections. Check its unit (drawing units). Nothing was changed.");
    }
  }

  /// <summary>
  /// A region's range, checked: inside the baseline and not over another region (<paramref name="self"/> is the region
  /// being changed). A station within a thousandth of a neighbour's end or the baseline's end becomes exactly that one:
  /// taken as given, it left a sliver of overlap or gap (2026-12-29).
  /// </summary>
  internal static (double From, double To) CheckedRange(Baseline baseline, int baselineIndex, string corridorName, double startStation, double endStation, BaselineRegion? self)
  {
    const double tolerance = 0.001;
    var others = baseline.BaselineRegions.Cast<BaselineRegion>().Select((region, index) => (Region: region, Index: index))
      .Where(item => self == null || item.Region.RegionGUID != self.RegionGUID).ToList();
    double Snap(double station)
    {
      foreach (var exact in others.SelectMany(item => new[] { item.Region.StartStation, item.Region.EndStation }).Append(baseline.StartStation).Append(baseline.EndStation))
      {
        if (Math.Abs(exact - station) <= tolerance) return exact;
      }

      return station;
    }

    startStation = Snap(startStation);
    endStation = Snap(endStation);
    if (!(endStation > startStation + tolerance))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"endStation ({endStation}) must be greater than startStation ({startStation}). Nothing was changed.");
    }
    if (startStation < baseline.StartStation - tolerance || endStation > baseline.EndStation + tolerance)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Stations {startStation} to {endStation} are off baseline {baselineIndex} of corridor '{corridorName}', which runs from {baseline.StartStation} to {baseline.EndStation} (raw stations). Nothing was changed.");
    }
    foreach (var (existing, index) in others)
    {
      if (startStation < existing.EndStation - tolerance && endStation > existing.StartStation + tolerance)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Stations {startStation} to {endStation} overlap region {index} '{existing.Name}' ({existing.StartStation} to {existing.EndStation}). " +
          "Choose stations outside it, or change or delete that region first. Nothing was changed.");
      }
    }

    return (startStation, endStation);
  }

  /// <summary>A note when the baseline's list of regions isn't in station order (an index then says nothing about place), else empty.</summary>
  internal static string ListOrderNote(Baseline baseline)
  {
    var starts = baseline.BaselineRegions.Cast<BaselineRegion>().Select(region => region.StartStation).ToList();
    return starts.SequenceEqual(starts.OrderBy(station => station))
      ? string.Empty
      : " The corridor lists its regions out of station order: read the region indexes again (action=get) before using one.";
  }

  // -------------------------------------------------------------------------
  // deleteCorridorRegion
  // -------------------------------------------------------------------------

  /// <summary>
  /// deleteCorridorRegion: removes region <c>regionIndex</c> (required) of baseline <c>baselineIndex</c> (default 0) of
  /// corridor <c>corridorName</c> (required) and rebuilds the corridor. Changes the drawing; returns what was deleted.
  /// CIVIL3D.INVALID_INPUT for an index out of range, CIVIL3D.OBJECT_NOT_FOUND for an unknown corridor,
  /// CIVIL3D.API_ERROR when Civil 3D doesn't remove the region.
  /// </summary>
  public static Task<object?> DeleteCorridorRegionAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var regionIndex = PluginRuntime.GetRequiredInt(parameters, "regionIndex");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = GetBaseline(corridor, baselineIndex);

      if (regionIndex < 0 || regionIndex >= baseline.BaselineRegions.Count)
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Region index {regionIndex} is out of range.");

      var region = baseline.BaselineRegions[regionIndex];
      CorridorAssemblies.RequireFiles(transaction, corridor, AllowMissingFiles(parameters), leavingOut: region);
      var regionName = region.Name;
      var startStation = region.StartStation;
      var endStation = region.EndStation;

      if (!baseline.BaselineRegions.Remove(region))
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D didn't remove region '{regionName}' from corridor '{corridorName}'.");
      }

      corridor.Rebuild();

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridorName,
        ["baselineIndex"] = baselineIndex,
        ["deletedRegionIndex"] = regionIndex,
        ["deletedRegionName"] = regionName,
        ["deletedStartStation"] = startStation,
        ["deletedEndStation"] = endStation,
        ["message"] = $"Region '{regionName}' deleted from corridor '{corridorName}'.",
      };
    });
  }

  // -------------------------------------------------------------------------
  // Helpers
  // -------------------------------------------------------------------------

  /// <summary>The corridor's baseline at <paramref name="index"/>. CIVIL3D.INVALID_INPUT when out of range.</summary>
  internal static Baseline GetBaseline(Corridor corridor, int index)
  {
    if (index < 0 || index >= corridor.Baselines.Count)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Baseline index {index} is out of range. Corridor '{corridor.Name}' has {corridor.Baselines.Count} baseline(s).");
    return corridor.Baselines[index];
  }

  /// <summary>The names of the objects a target points at (a polyline by its handle; erased ones left out).</summary>
  private static List<string?> TargetNames(SubassemblyTargetInfo info, Transaction transaction) =>
    info.TargetIds.Cast<ObjectId>()
      .Where(id => !id.IsNull && !id.IsErased)
      .Select(id => transaction.GetObject(id, OpenMode.ForRead))
      .Select(target => CivilObjectUtils.GetName(target) ?? CivilObjectUtils.GetHandle(target))
      .ToList();

  /// <summary>A region's targets as answer rows, with the names of the objects each one targets.</summary>
  private static List<Dictionary<string, object?>> ReadTargetMappings(
    BaselineRegion region, Transaction transaction)
  {
    var mappings = new List<Dictionary<string, object?>>();
    var index = 0;
    foreach (var info in region.GetTargets())
    {
      // A polyline has no name: it is named by its handle, which is how set_target_mappings takes it back. An erased
      // target (deleted after it was mapped) is skipped: opening it threw and failed the whole read (2026-12-03 review).
      var targetNames = TargetNames(info, transaction);
      mappings.Add(new Dictionary<string, object?>
      {
        ["index"] = index++,
        ["parameterName"] = info.DisplayName,
        ["logicalName"] = info.LogicalName,
        ["subassemblyName"] = info.SubassemblyName,
        ["targetType"] = info.TargetType.ToString(),
        ["targetName"] = targetNames.FirstOrDefault(),
        ["targetNames"] = targetNames,
        ["erasedTargets"] = info.TargetIds.Cast<ObjectId>().Count(id => !id.IsNull && id.IsErased),
      });
    }

    return mappings;
  }

  /// <summary>True for target types that are drawn geometry rather than a Civil 3D design object by name.</summary>
  private static bool IsDrawnTargetType(string targetType) =>
    NormalizeTargetType(targetType) is "featureline" or "polyline";

  /// <summary>"Feature line", "feature_line", "FeatureLine" -> "featureline"; "3dpolyline", "polyline3d", "pline" -> "polyline".</summary>
  private static string NormalizeTargetType(string targetType)
  {
    var key = new string(targetType.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    return key switch
    {
      "polyline3d" or "3dpolyline" or "pline" or "lwpolyline" => "polyline",
      _ => key,
    };
  }

  /// <summary>
  /// Refuses a target object the subassembly parameter can't take, before Civil 3D ignores it: a surface target takes
  /// only a surface, an offset target an alignment, feature line or polyline, an elevation target a profile, feature
  /// line or polyline. CIVIL3D.INVALID_INPUT naming what fits.
  /// </summary>
  private static void RequireTargetFits(SubassemblyTargetInfo info, string targetType, string targetName)
  {
    var kind = NormalizeTargetType(targetType);
    var fits = info.TargetType switch
    {
      SubassemblyLogicalNameType.Surface => kind == "surface",
      SubassemblyLogicalNameType.Offset or SubassemblyLogicalNameType.OffsetPipe => kind is "alignment" or "featureline" or "polyline",
      SubassemblyLogicalNameType.Elevation or SubassemblyLogicalNameType.ElevationPipe => kind is "profile" or "featureline" or "polyline",
      SubassemblyLogicalNameType.Alignment => kind == "alignment",
      SubassemblyLogicalNameType.Profile => kind == "profile",
      _ => true,
    };
    if (!fits)
    {
      var takes = info.TargetType switch
      {
        SubassemblyLogicalNameType.Surface => "a surface",
        SubassemblyLogicalNameType.Offset or SubassemblyLogicalNameType.OffsetPipe => "an alignment, feature line or polyline",
        SubassemblyLogicalNameType.Elevation or SubassemblyLogicalNameType.ElevationPipe => "a profile, feature line or polyline",
        SubassemblyLogicalNameType.Alignment => "an alignment",
        _ => "a profile",
      };
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Target '{info.DisplayName}' of '{info.SubassemblyName}' is a target of type {info.TargetType} and takes {takes}, not the {targetType} '{targetName}'.");
    }
  }

  /// <summary>The refusal for a target <see cref="ResolveTargetObjectId"/> didn't find, with the closest names of its type.</summary>
  private static JsonRpcDispatchException TargetNotFound(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database,
    Transaction transaction, string targetType, string targetName, string? alignmentName)
  {
    switch (NormalizeTargetType(targetType))
    {
      case "featureline":
        return GradingCommands.FeatureLineNotFound(transaction, targetName, database);
      case "surface":
        return LookupUtils.NotFound("Target surface", targetName, LookupUtils.NamesOf(transaction, civilDoc.GetSurfaceIds()));
      case "alignment":
        return LookupUtils.NotFound("Target alignment", targetName, LookupUtils.NamesOf(transaction, civilDoc.GetAlignmentIds()));
      case "profile":
        var alignments = civilDoc.GetAlignmentIds().Cast<ObjectId>()
          .Select(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead)).ToList();
        if (!string.IsNullOrWhiteSpace(alignmentName))
        {
          var named = alignments.Where(alignment => string.Equals(alignment.Name, alignmentName, StringComparison.OrdinalIgnoreCase)).ToList();
          if (named.Count == 0) return LookupUtils.NotFound("Alignment", alignmentName, alignments.Select(alignment => alignment.Name));
          alignments = named;
        }

        return LookupUtils.NotFound("Target profile", targetName,
          alignments.SelectMany(alignment => LookupUtils.NamesOf(transaction, alignment.GetProfileIds())),
          string.IsNullOrWhiteSpace(alignmentName) ? "on any alignment" : $"on alignment '{alignmentName}'");
      default:
        return new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"Target object '{targetName}' of type '{targetType}' was not found. A polyline is given by its handle.");
    }
  }

  /// <summary>
  /// The target object named <paramref name="targetName"/>, by <paramref name="targetType"/>: a surface or alignment
  /// by name, a profile by name (on <paramref name="alignmentName"/> when given), a model-space feature line by name or
  /// handle, or a polyline (2D, light or 3D) by handle. Null when not found or the type is something else. A profile name
  /// found on more than one alignment without <paramref name="alignmentName"/> is CIVIL3D.INVALID_INPUT naming them
  /// (2026-12-03 review: the first one found was used, often on the wrong alignment).
  /// </summary>
  private static ObjectId? ResolveTargetObjectId(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database,
    Transaction transaction, string targetType, string targetName, string? alignmentName = null)
  {
    switch (NormalizeTargetType(targetType))
    {
      case "featureline":
        return GradingCommands.FindFeatureLineByName(civilDoc, transaction, targetName, database)?.ObjectId;
      case "polyline":
        try
        {
          var handle = new Handle(Convert.ToInt64(targetName.Trim(), 16));
          if (!database.TryGetObjectId(handle, out var polylineId) || polylineId.IsErased) return null;
          var drawn = transaction.GetObject(polylineId, OpenMode.ForRead);
          return drawn is Polyline or Polyline2d or Polyline3d ? polylineId : null;
        }
        catch (FormatException)
        {
          return null;
        }
        catch (OverflowException)
        {
          return null;
        }
      case "surface":
        foreach (ObjectId id in civilDoc.GetSurfaceIds())
        {
          var s = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, id, OpenMode.ForRead);
          if (string.Equals(s.Name, targetName, StringComparison.OrdinalIgnoreCase)) return id;
        }
        break;
      case "alignment":
        foreach (ObjectId id in civilDoc.GetAlignmentIds())
        {
          var a = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead);
          if (string.Equals(a.Name, targetName, StringComparison.OrdinalIgnoreCase)) return id;
        }
        break;
      case "profile":
        var found = new List<(ObjectId Id, string AlignmentName)>();
        foreach (ObjectId aid in civilDoc.GetAlignmentIds())
        {
          var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, aid, OpenMode.ForRead);
          if (!string.IsNullOrWhiteSpace(alignmentName) && !string.Equals(alignment.Name, alignmentName, StringComparison.OrdinalIgnoreCase)) continue;
          foreach (ObjectId pid in alignment.GetProfileIds())
          {
            var p = CivilObjectUtils.GetRequiredObject<Profile>(transaction, pid, OpenMode.ForRead);
            if (string.Equals(p.Name, targetName, StringComparison.OrdinalIgnoreCase)) found.Add((pid, alignment.Name));
          }
        }
        if (found.Count > 1)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Profile '{targetName}' is on more than one alignment ({string.Join(", ", found.Select(item => item.AlignmentName).Distinct())}). " +
            "Send alignmentName with the target to say whose profile it is. Nothing was changed.");
        }
        return found.Count == 1 ? found[0].Id : null;
    }
    return null;
  }

}
