// QC checks on the open drawing: alignments, profiles, corridors, gravity pipe networks, surfaces, styles and label
// sets, and layer standards. Each check returns findings (severity, type, message) for the AI to summarize or act on.
// JSON-RPC methods (CommandDispatcher.cs): qcAuditDrawing, qcCheckAlignment, qcCheckProfile, qcCheckCorridor, qcCheckPipeNetwork,
// qcCheckSurface and qcReportGenerate serve civil3d_qc (src/tools/domains/qcDomain.ts); qcCheckLabels,
// qcCheckDrawingStandards and qcFixDrawingStandards serve civil3d_standards (standardsDomain.ts).
// Every check reads through CivilExecution.ReadAsync (main thread, no undo step). qcReportGenerate also writes a .txt
// file, only through FileBoundary.WriteAllTextAtomic. qcFixDrawingStandards is the one drawing write: WriteAsync
// (command context, document lock, one transaction, one undo step), with a dryRun preview.
// Unexpected errors come back as CIVIL3D.QC_ERROR; a JsonRpcDispatchException thrown inside passes through as is.
// Civil 3D properties are read late-bound through CivilObjectUtils helpers; this file does no reflection of its own.
using System.Collections;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;

namespace Civil3DMcpPlugin;

/// <summary>
/// QC check commands: analysis tools that inspect Civil 3D objects and return structured findings (two of them also
/// write; see the remarks). Uses reflection for API compatibility.
/// </summary>
/// <remarks>
/// Behind the civil3d_qc tool (src/tools/domains/qcDomain.ts), the drawing-standards actions of civil3d_standards
/// (standardsDomain.ts) and the QC workflows. Each check returns a list of findings, each with a <c>severity</c>
/// (error, warning, info), a machine-readable <c>type</c> and a message, so the AI can summarize or act on them.
/// Optional limits without a default (maxGrade, minCover, ...) are only checked when the caller gives them.
///
/// Not everything here is read-only: QcReportGenerateAsync writes a text file (through FileBoundary, so only inside
/// the export roots and never over an existing file without <c>overwrite</c>), and QcFixDrawingStandardsAsync renames
/// and recolors layers (a write, one undo step, with a <c>dryRun</c> preview).
///
/// Properties are read late-bound (CivilObjectUtils.GetPropertyValue), and a property a release doesn't have reads
/// as 0 or null, which can silence a check or, where 0 is a failing value, raise one.
/// </remarks>
public static class QcCommands
{
  // -------------------------------------------------------------------------
  // qcAuditDrawing
  // -------------------------------------------------------------------------

  /// <summary>
  /// qcAuditDrawing (read only): a health check of the whole drawing to run before working in it - units, coordinate
  /// system, every xref and whether it resolved, and for surfaces, alignments, profiles, corridors, pipe and pressure
  /// networks, feature lines and sample line groups: how many there are, which are data-shortcut references and
  /// whether each reference is stale or broken, and which surfaces and corridors are out of date. A value that can't be
  /// read is counted as unknown with the reason, never as fine. Up to <c>exampleLimit</c> (0-200, default 50) problems
  /// are named. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, AuditCommand.cs), written for this plugin.
  /// </summary>
  public static Task<object?> QcAuditDrawingAsync(JsonObject? parameters)
  {
    var exampleLimit = PluginRuntime.GetOptionalInt(parameters, "exampleLimit") ?? 50;
    if (exampleLimit is < 0 or > 200)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "exampleLimit must be 0 to 200.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var problems = new List<Dictionary<string, object?>>();
      var omitted = 0;
      var unknown = new List<string>();
      void Problem(Dictionary<string, object?> row)
      {
        if (problems.Count < exampleLimit) problems.Add(row);
        else omitted++;
      }

      string? coordinateSystem = null;
      try { coordinateSystem = DrawingCommands.ReadCoordinateSystemCode(civilDoc); }
      catch (Exception exception) { unknown.Add("coordinate system: " + exception.Message); }

      var xrefs = new List<Dictionary<string, object?>>();
      try
      {
        using var graph = database.GetHostDwgXrefGraph(true);
        for (var index = 1; index < graph.NumNodes; index++)
        {
          var node = graph.GetXrefNode(index);
          var status = node.XrefStatus.ToString();
          var row = new Dictionary<string, object?>
          {
            ["name"] = node.Name,
            ["status"] = status,
            ["nested"] = node.IsNested,
          };
          xrefs.Add(row);
          if (node.XrefStatus != XrefStatus.Resolved)
          {
            Problem(new Dictionary<string, object?> { ["kind"] = "xref", ["name"] = node.Name, ["problem"] = "xref " + status });
          }
        }
      }
      catch (Exception exception) { unknown.Add("xrefs: " + exception.Message); }

      var kinds = new List<(string Kind, Func<IEnumerable<ObjectId>> Ids)>
      {
        ("surface", () => civilDoc.GetSurfaceIds().Cast<ObjectId>()),
        ("alignment", () => civilDoc.GetAlignmentIds().Cast<ObjectId>()),
        ("profile", () => civilDoc.GetAlignmentIds().Cast<ObjectId>()
          .SelectMany(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead).GetProfileIds().Cast<ObjectId>())),
        ("sample_line_group", () => civilDoc.GetAlignmentIds().Cast<ObjectId>()
          .SelectMany(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead).GetSampleLineGroupIds().Cast<ObjectId>())),
        ("corridor", () => civilDoc.CorridorCollection.Cast<ObjectId>()),
        ("pipe_network", () => civilDoc.GetPipeNetworkIds().Cast<ObjectId>()),
        ("pressure_network", () => PressureNetworkCommands.GetPressureNetworkIds(civilDoc)),
        ("feature_line", () => civilDoc.GetSiteIds().Cast<ObjectId>()
          .SelectMany(id => CivilObjectUtils.GetRequiredObject<Site>(transaction, id, OpenMode.ForRead).GetFeatureLineIds().Cast<ObjectId>())
          .Concat(civilDoc.GetSitelessFeatureLineIds().Cast<ObjectId>())),
      };

      var types = new Dictionary<string, object?>();
      foreach (var (kind, ids) in kinds)
      {
        int count = 0, references = 0, stale = 0, broken = 0, outOfDate = 0, unreadable = 0;
        List<ObjectId> list;
        try { list = ids().ToList(); }
        catch (Exception exception)
        {
          unknown.Add(kind + ": " + exception.Message);
          types[kind] = null;
          continue;
        }

        foreach (var id in list)
        {
          count++;
          try
          {
            var item = transaction.GetObject(id, OpenMode.ForRead);
            var name = CivilObjectUtils.GetName(item);
            var issues = new List<string>();
            if (item is Autodesk.Civil.DatabaseServices.Entity civilEntity && civilEntity.IsReferenceObject)
            {
              references++;
              if (civilEntity.IsReferenceStale) { stale++; issues.Add("data-shortcut reference is stale (its source changed): synchronize it"); }
              if (!civilEntity.IsReferenceValid) { broken++; issues.Add("data-shortcut reference is broken (its source can't be found): repair it"); }
            }

            if ((item is CivilSurface surface && surface.IsOutOfDate) || (item is Corridor corridor && corridor.IsOutOfDate))
            {
              outOfDate++;
              issues.Add("out of date: rebuild it");
            }

            foreach (var issue in issues)
            {
              Problem(new Dictionary<string, object?> { ["kind"] = kind, ["name"] = name, ["handle"] = item.Handle.ToString(), ["problem"] = issue });
            }
          }
          catch (Exception exception)
          {
            unreadable++;
            Problem(new Dictionary<string, object?> { ["kind"] = kind, ["handle"] = id.Handle.ToString(), ["problem"] = "unreadable: " + exception.Message });
          }
        }

        types[kind] = new Dictionary<string, object?>
        {
          ["count"] = count,
          ["references"] = references,
          ["staleReferences"] = stale,
          ["brokenReferences"] = broken,
          ["outOfDate"] = kind is "surface" or "corridor" ? outOfDate : null,
          ["unreadable"] = unreadable,
        };
      }

      var problemCount = problems.Count + omitted;
      return new Dictionary<string, object?>
      {
        ["drawing"] = Path.GetFileName(doc.Name),
        ["units"] = new Dictionary<string, object?>
        {
          ["linear"] = CivilObjectUtils.LinearUnits(database),
          ["volume"] = CivilObjectUtils.VolumeUnits(database),
        },
        ["coordinateSystem"] = string.IsNullOrWhiteSpace(coordinateSystem) || coordinateSystem == "." ? null : coordinateSystem,
        ["xrefs"] = xrefs,
        ["types"] = types,
        ["problemCount"] = problemCount,
        ["problems"] = problems,
        ["problemsOmitted"] = omitted,
        ["unknown"] = unknown,
        ["summary"] = problemCount == 0 && unknown.Count == 0
          ? "No stale or broken references, unresolved xrefs or out-of-date surfaces and corridors."
          : $"{problemCount} problem(s)" + (unknown.Count > 0 ? $"; {unknown.Count} part(s) couldn't be read (see unknown)" : "") + ".",
        ["note"] = "A health check of references and currency only: it doesn't check geometry or design standards (the check_* actions do).",
      };
    });
  }

  // -------------------------------------------------------------------------
  // qcCheckAlignment
  // -------------------------------------------------------------------------

  /// <summary>
  /// Checks alignment <c>name</c> piece by piece (GeometricDesignChecks.CheckHorizontal): zero-length tangents, curves
  /// and spirals, invalid radii and spiral parameters; with <c>designSpeed</c> (mph in a feet drawing, km/h otherwise)
  /// curves under AASHTO's minimum radius at <c>maxSuperelevation</c> (percent, default 8) and broken-back curves
  /// (tangent shorter than <c>brokenBackSeconds</c>, default 6, of travel); with <c>minReverseTangent</c> (drawing
  /// units) short tangents between reverse curves. <c>checkTangents</c>, <c>checkCurves</c>, <c>checkSpirals</c> (on by
  /// default) select the checks. Every grouped entity (spiral-curve-spiral, curve-line-curve, ...) is read per
  /// sub-entity: reading it as one entity took the group's radius as 0 and reported a false invalid radius.
  /// AASHTO's lengths are in feet (mph) or metres (km/h), scaled into the drawing's units (criteria <c>lengthScale</c>, shown
  /// when not 1: 1000 in a millimetre drawing). Stations are raw (measured) stations, as everywhere in the plugin.
  /// Read-only. Returns the alignment's name, length, stations, <c>criteria</c> (what was checked, with the AASHTO
  /// basis), <c>findings</c> and <c>totalViolations</c>. CIVIL3D.INVALID_INPUT (no name, a speed outside AASHTO's
  /// table), CIVIL3D.OBJECT_NOT_FOUND, CIVIL3D.QC_ERROR for any other failure.
  /// </summary>
  public static Task<object?> QcCheckAlignmentAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var designSpeed = PluginRuntime.GetOptionalDouble(parameters, "designSpeed");
    var maxSuperelevation = PluginRuntime.GetOptionalDouble(parameters, "maxSuperelevation") ?? 8.0;
    var minReverseTangent = PluginRuntime.GetOptionalDouble(parameters, "minReverseTangent");
    var brokenBackSeconds = PluginRuntime.GetOptionalDouble(parameters, "brokenBackSeconds") ?? 6.0;
    var checkTangents = PluginRuntime.GetOptionalBool(parameters, "checkTangents") ?? true;
    var checkCurves = PluginRuntime.GetOptionalBool(parameters, "checkCurves") ?? true;
    var checkSpirals = PluginRuntime.GetOptionalBool(parameters, "checkSpirals") ?? true;
    if (brokenBackSeconds is <= 0 or > 30)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "brokenBackSeconds must be above 0 and at most 30 (AASHTO's guideline is about 6).");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
        var linearUnits = CivilObjectUtils.LinearUnits(database);
        var mph = DesignMath.SpeedInMph(linearUnits);
        var pieces = ReadHorizontalPieces(alignment);
        var lengthScale = CivilObjectUtils.DesignLengthScale(database);   // mm/cm drawings (2026-12-03 review)
        var criteria = new HorizontalCriteria(designSpeed, mph, maxSuperelevation, minReverseTangent, brokenBackSeconds,
          checkTangents, checkCurves, checkSpirals, lengthScale);
        var findings = GeometricDesignChecks.CheckHorizontal(pieces, criteria);

        return new Dictionary<string, object?>
        {
          ["alignmentName"] = alignment.Name,
          ["length"] = alignment.Length,
          ["startStation"] = alignment.StartingStation,
          ["endStation"] = alignment.EndingStation,
          ["pieceCount"] = pieces.Count,
          ["criteria"] = new Dictionary<string, object?>
          {
            ["designSpeed"] = designSpeed,
            ["speedUnit"] = DesignMath.SpeedUnit(linearUnits),
            ["maxSuperelevation"] = designSpeed.HasValue ? maxSuperelevation : null,
            ["minimumRadius"] = designSpeed is { } speed ? Math.Round(DesignMath.MinimumRadius(speed, linearUnits, maxSuperelevation) * lengthScale, 2) : null,
            ["brokenBackGuideline"] = designSpeed is { } speedForTangent
              ? Math.Round(DesignMath.TravelDistance(speedForTangent, mph, brokenBackSeconds) * lengthScale, 2) : null,
            ["lengthScale"] = lengthScale == 1.0 ? null : lengthScale,
            ["minReverseTangent"] = minReverseTangent,
            ["basis"] = designSpeed.HasValue ? DesignMath.AashtoBasis : null,
            ["notChecked"] = designSpeed.HasValue ? null : "Give designSpeed to check minimum radius and broken-back curves.",
          },
          ["findings"] = findings,
          ["totalViolations"] = findings.Count,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error checking alignment '{name}': {ex.Message}");
      }
    });
  }

  /// <summary>
  /// The alignment's geometry as plain pieces, one per sub-entity (line, arc or spiral), with the entity's index and
  /// type. Grouped entities (spiral-curve-spiral, curve-line-curve, ...) have no radius or A of their own; their arcs
  /// and spirals do.
  /// </summary>
  private static List<HorizontalPiece> ReadHorizontalPieces(Alignment alignment)
  {
    var pieces = new List<HorizontalPiece>();
    var index = 0;
    foreach (AlignmentEntity entity in alignment.Entities)
    {
      var entityType = entity.EntityType.ToString();
      for (var sub = 0; sub < entity.SubEntityCount; sub++)
      {
        var piece = entity[sub];
        pieces.Add(piece switch
        {
          AlignmentSubEntityArc arc => new HorizontalPiece(index, sub, entityType, "arc", arc.StartStation, arc.EndStation, arc.Length, arc.Radius, arc.Clockwise, 0),
          AlignmentSubEntitySpiral spiral => new HorizontalPiece(index, sub, entityType, "spiral", spiral.StartStation, spiral.EndStation, spiral.Length, 0, false, spiral.A),
          _ => new HorizontalPiece(index, sub, entityType, "line", piece.StartStation, piece.EndStation, piece.Length, 0, false, 0),
        });
      }

      index++;
    }

    return pieces;
  }

  // -------------------------------------------------------------------------
  // qcCheckProfile
  // -------------------------------------------------------------------------

  /// <summary>Reads a tangent or a symmetric, asymmetric or circular vertical curve as a VerticalPiece. Any other entity
  /// type reads as a curve with grades 0.</summary>
  private static VerticalPiece ReadVerticalPiece(ProfileEntity entity)
  {
    var (tangent, gradeIn, gradeOut) = entity switch
    {
      ProfileTangent line => (true, line.Grade, line.Grade),
      ProfileParabolaSymmetric curve => (false, curve.GradeIn, curve.GradeOut),
      ProfileParabolaAsymmetric curve => (false, curve.GradeIn, curve.GradeOut),
      ProfileCircular curve => (false, curve.GradeIn, curve.GradeOut),
      _ => (false, 0.0, 0.0),
    };
    return new VerticalPiece(tangent, entity.StartStation, entity.EndStation, entity.Length, gradeIn, gradeOut);
  }

  /// <summary>
  /// Checks profile <c>profileName</c> of alignment <c>alignmentName</c> (GeometricDesignChecks.CheckVertical), grades in
  /// PERCENT: grades above <c>maxGradePercent</c>, tangents flatter than <c>minGradePercent</c> (drainage), vertical
  /// curves with K below <c>minKValue</c>, with <c>designSpeed</c> curves shorter than AASHTO's minimum length, and
  /// two tangents meeting with a grade change above <c>maxGradeBreakPercent</c> (default 0.5) and no vertical curve.
  /// The minimum-grade and grade-break checks are skipped on a ground (EG) profile. Limits left out aren't checked.
  /// AASHTO's minimum curve length is scaled into the drawing's units (criteria <c>lengthScale</c>, as check_alignment).
  /// Read-only. Returns the two names, <c>profileType</c>, <c>criteria</c>, <c>findings</c> and <c>totalViolations</c>.
  /// CIVIL3D.INVALID_INPUT (missing name, a limit out of range), CIVIL3D.OBJECT_NOT_FOUND, CIVIL3D.QC_ERROR.
  /// </summary>
  public static Task<object?> QcCheckProfileAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var maxGrade = PluginRuntime.GetOptionalDouble(parameters, "maxGradePercent");
    var minGrade = PluginRuntime.GetOptionalDouble(parameters, "minGradePercent");
    var maxGradeBreak = PluginRuntime.GetOptionalDouble(parameters, "maxGradeBreakPercent") ?? 0.5;
    var minKValue = PluginRuntime.GetOptionalDouble(parameters, "minKValue");
    var designSpeed = PluginRuntime.GetOptionalDouble(parameters, "designSpeed");
    if (maxGrade is <= 0 or > 100 || minGrade is < 0 or > 100 || maxGradeBreak is < 0 or > 100)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Grades are in percent (6 for 6 %): maxGradePercent above 0, minGradePercent and maxGradeBreakPercent 0 or more, all at most 100.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
        var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForRead);
        var linearUnits = CivilObjectUtils.LinearUnits(database);
        var mph = DesignMath.SpeedInMph(linearUnits);
        var ground = profile.ProfileType == ProfileType.EG;

        // By entity, not by PVI. Reading PVIs takes about 4 ms each, by index or by enumerating, so 9,662 of them on a
        // 6.5 mile ground profile took 34 s; the same profile's entities take under a second.
        // Civil 3D lists them in the order they were made, not along the road; CheckVertical sorts them.
        var pieces = profile.Entities.Cast<ProfileEntity>().Select(ReadVerticalPiece).ToList();
        var lengthScale = CivilObjectUtils.DesignLengthScale(database);   // mm/cm drawings (2026-12-03 review)
        var criteria = new VerticalCriteria(maxGrade, minGrade, minKValue, maxGradeBreak, designSpeed, mph, ground, lengthScale);
        var findings = GeometricDesignChecks.CheckVertical(pieces, criteria);

        return new Dictionary<string, object?>
        {
          ["alignmentName"] = alignmentName,
          ["profileName"] = profileName,
          ["profileType"] = profile.ProfileType.ToString(),
          ["criteria"] = new Dictionary<string, object?>
          {
            ["maxGradePercent"] = maxGrade,
            ["minGradePercent"] = ground ? null : minGrade,
            ["maxGradeBreakPercent"] = ground ? null : maxGradeBreak,
            ["minKValue"] = minKValue,
            ["designSpeed"] = designSpeed,
            ["speedUnit"] = DesignMath.SpeedUnit(linearUnits),
            ["minimumCurveLength"] = designSpeed is { } speed ? Math.Round(DesignMath.MinimumVerticalCurveLength(speed, mph) * lengthScale, 2) : null,
            ["lengthScale"] = lengthScale == 1.0 ? null : lengthScale,
            ["basis"] = designSpeed.HasValue ? DesignMath.AashtoBasis : null,
            ["skipped"] = ground ? "A ground (EG) profile: grade breaks and the minimum grade aren't checked." : null,
          },
          ["findings"] = findings,
          ["totalViolations"] = findings.Count,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error checking profile '{profileName}': {ex.Message}");
      }
    });
  }

  // -------------------------------------------------------------------------
  // qcCheckCorridor
  // -------------------------------------------------------------------------

  /// <summary>
  /// What makes a corridor look fine yet hold nothing (idea from the 2026-12-10 reviews): no baseline; a baseline with no
  /// region; and, only once it is built (an out-of-date corridor already has its own finding), a region with no stations,
  /// a region whose assembly gives no links at its first station (subassemblies that drew nothing, often a missing
  /// target), and a corridor surface with no points (no link code or feature line added). Typed API; one quirk on one
  /// part doesn't stop the rest.
  /// </summary>
  private static List<Dictionary<string, object?>> EmptyCorridorFindings(Corridor corridor, Transaction transaction)
  {
    var findings = new List<Dictionary<string, object?>>();
    Dictionary<string, object?> Finding(string severity, string type, string message, string? baseline = null, string? region = null) => new()
    {
      ["severity"] = severity,
      ["type"] = type,
      ["corridorName"] = corridor.Name,
      ["baseline"] = baseline,
      ["region"] = region,
      ["message"] = message,
    };

    if (corridor.Baselines.Count == 0)
    {
      findings.Add(Finding("error", "corridor_empty", $"Corridor '{corridor.Name}' has no baseline, so it holds nothing: add a baseline and a region."));
      return findings;
    }

    var built = !corridor.IsOutOfDate;
    foreach (Baseline baseline in corridor.Baselines)
    {
      var baselineName = baseline.Name;
      if (baseline.BaselineRegions.Count == 0)
      {
        findings.Add(Finding("warning", "corridor_baseline_no_regions", $"Baseline '{baselineName}' has no region, so nothing is built along it.", baselineName));
        continue;
      }

      if (!built) continue;
      foreach (BaselineRegion region in baseline.BaselineRegions)
      {
        try
        {
          if (region.AssemblyId.IsNull) continue; // already reported as corridor_region_no_assembly
          var stations = region.SortedStations();
          if (stations.Length == 0)
          {
            findings.Add(Finding("error", "corridor_region_empty",
              $"Baseline '{baselineName}', region '{region.Name}' has no stations: the corridor draws nothing there. Check its frequencies and station range, then rebuild.",
              baselineName, region.Name));
            continue;
          }

          if (baseline.GetAppliedAssemblyAtStation(stations[0]).Links.Count == 0)
          {
            findings.Add(Finding("warning", "corridor_region_no_geometry",
              $"Baseline '{baselineName}', region '{region.Name}': the assembly makes no links at station {stations[0]:F2}. Its subassemblies drew nothing; check the region's targets.",
              baselineName, region.Name));
          }
        }
        catch (Exception)
        {
          // A region Civil 3D can't report on isn't evidence it is empty.
        }
      }
    }

    if (built)
    {
      foreach (CorridorSurface corridorSurface in corridor.CorridorSurfaces)
      {
        try
        {
          if (transaction.GetObject(corridorSurface.SurfaceId, OpenMode.ForRead) is TinSurface surface
            && surface.GetGeneralProperties().NumberOfPoints == 0)
          {
            findings.Add(Finding("warning", "corridor_surface_empty",
              $"Corridor surface '{corridorSurface.Name}' has no points: add link codes or feature lines to it, then rebuild the corridor."));
          }
        }
        catch (Exception)
        {
          // As above: no answer is not an empty surface.
        }
      }
    }

    return findings;
  }

  /// <summary>Checks corridor <c>name</c>: whether it reports itself invalid (needs a rebuild), and each baseline
  /// region for zero or inverted station ranges and a missing assembly. It also finds a corridor that is built but
  /// empty: no baseline, a baseline with no region, and once built (not out of date) a region with no stations, a
  /// region whose assembly made no links, and a corridor surface with no points. <c>name</c> is required. Read-only. Returns
  /// <c>corridorName</c>, <c>findings</c> and <c>totalViolations</c>. Throws CIVIL3D.INVALID_INPUT without
  /// <c>name</c>, CIVIL3D.OBJECT_NOT_FOUND for an unknown corridor, CIVIL3D.QC_ERROR for anything else.</summary>
  public static Task<object?> QcCheckCorridorAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
        var findings = new List<Dictionary<string, object?>>();

        // Civil 3D 2027's Corridor has no IsValid (read late-bound, it always came back "valid", so this never fired;
        // plugin audit 2026-12-10): it has IsOutOfDate, true when it needs a rebuild.
        if (corridor.IsOutOfDate)
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "error",
            ["type"] = "corridor_invalid",
            ["corridorName"] = corridor.Name,
            ["message"] = $"Corridor '{corridor.Name}' is out of date: rebuild it before trusting its sections, surfaces and quantities.",
          });
        }

        // Iterate baselines and regions
        var baselines = CivilObjectUtils.GetPropertyValue<object>(corridor, "Baselines");
        if (baselines is IEnumerable baselineEnumerable)
        {
          var baselineIndex = 0;
          foreach (var baseline in baselineEnumerable)
          {
            if (baseline == null) { baselineIndex++; continue; }

            var baselineName = CivilObjectUtils.GetName(baseline) ?? $"Baseline[{baselineIndex}]";
            var regions = CivilObjectUtils.GetPropertyValue<object>(baseline, "BaselineRegions");
            if (regions is IEnumerable regionEnumerable)
            {
              var regionIndex = 0;
              foreach (var region in regionEnumerable)
              {
                if (region == null) { regionIndex++; continue; }

                var regionName = CivilObjectUtils.GetName(region) ?? $"Region[{regionIndex}]";
                var startStation = CivilObjectUtils.GetPropertyValue<double?>(region, "StartStation") ?? 0;
                var endStation = CivilObjectUtils.GetPropertyValue<double?>(region, "EndStation") ?? 0;

                // Zero-length or inverted region
                if (endStation <= startStation)
                {
                  findings.Add(new Dictionary<string, object?>
                  {
                    ["severity"] = "error",
                    ["type"] = "corridor_region_zero_length",
                    ["baseline"] = baselineName,
                    ["region"] = regionName,
                    ["startStation"] = startStation,
                    ["endStation"] = endStation,
                    ["message"] = $"Baseline '{baselineName}', region '{regionName}': end station {endStation:F2} <= start station {startStation:F2}.",
                  });
                }

                // Check assembly assignment
                var assemblyId = CivilObjectUtils.GetPropertyValue<ObjectId?>(region, "AssemblyId");
                if (assemblyId == null || assemblyId == ObjectId.Null)
                {
                  findings.Add(new Dictionary<string, object?>
                  {
                    ["severity"] = "warning",
                    ["type"] = "corridor_region_no_assembly",
                    ["baseline"] = baselineName,
                    ["region"] = regionName,
                    ["startStation"] = startStation,
                    ["endStation"] = endStation,
                    ["message"] = $"Baseline '{baselineName}', region '{regionName}': no assembly assigned.",
                  });
                }

                regionIndex++;
              }
            }

            baselineIndex++;
          }
        }

        findings.AddRange(EmptyCorridorFindings(corridor, transaction));

        return new Dictionary<string, object?>
        {
          ["corridorName"] = corridor.Name,
          ["findings"] = findings,
          ["totalViolations"] = findings.Count,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error checking corridor '{name}': {ex.Message}");
      }
    });
  }

  // -------------------------------------------------------------------------
  // qcCheckPipeNetwork
  // -------------------------------------------------------------------------

  /// <summary>
  /// Checks every pipe of gravity network <c>name</c> against the limits given: <c>minSlope</c> / <c>maxSlope</c>,
  /// <c>minCover</c> / <c>maxCover</c>, <c>minVelocity</c> / <c>maxVelocity</c>. Cover is what Civil 3D keeps on the pipe. Civil 3D 2027
  /// keeps no velocity on a pipe, so a velocity limit gives a "pipe_velocity_unknown" info finding for each.
  /// <c>name</c> is required; every limit is optional and unchecked when left out. With a cover limit, a pipe with no
  /// reference surface gets a "pipe_cover_unknown" info finding instead of a cover check (its slope and velocity are
  /// still checked).
  /// Read-only. Returns <c>networkName</c>, <c>findings</c>, <c>totalViolations</c> (the info findings aren't
  /// violations) and <c>notChecked</c> (how many of those there are). Throws CIVIL3D.INVALID_INPUT without <c>name</c>,
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown network, CIVIL3D.QC_ERROR for anything else.
  /// </summary>
  public static Task<object?> QcCheckPipeNetworkAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var minCover = PluginRuntime.GetOptionalDouble(parameters, "minCover");
    var maxCover = PluginRuntime.GetOptionalDouble(parameters, "maxCover");
    if (minCover > maxCover)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"minCover ({minCover}) is more than maxCover ({maxCover}).");
    }

    var maxSlope = PluginRuntime.GetOptionalDouble(parameters, "maxSlope");
    var minSlope = PluginRuntime.GetOptionalDouble(parameters, "minSlope");
    var minVelocity = PluginRuntime.GetOptionalDouble(parameters, "minVelocity");
    var maxVelocity = PluginRuntime.GetOptionalDouble(parameters, "maxVelocity");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        // Find the pipe network via reflection (same pattern as PipeNetworkCommands)
        var networkObj = FindPipeNetworkByNameReflection(civilDoc, transaction, name)
          ?? throw LookupUtils.NotFound("Pipe network", name, LookupUtils.NamesOf(transaction, civilDoc.GetPipeNetworkIds()));

        var findings = new List<Dictionary<string, object?>>();

        // Iterate pipes
        foreach (var pipeId in GetChildObjectIds(networkObj, "GetPipeIds", "PipeIds", "Pipes", "PipeCollection"))
        {
          var pipe = transaction.GetObject(pipeId, OpenMode.ForRead);
          var pipeName = CivilObjectUtils.GetName(pipe) ?? pipeId.Handle.ToString();

          var slope = GetAnyDouble(pipe, "Slope", "FlowSlope") ?? 0;
          var absSlope = Math.Abs(slope);

          if (maxSlope.HasValue && absSlope > maxSlope.Value)
          {
            findings.Add(new Dictionary<string, object?>
            {
              ["severity"] = "warning",
              ["type"] = "pipe_slope_exceeds_maximum",
              ["pipeName"] = pipeName,
              ["slope"] = slope,
              ["maxSlope"] = maxSlope,
              ["message"] = $"Pipe '{pipeName}': slope {slope:P3} exceeds maximum {maxSlope:P3}.",
            });
          }

          if (minSlope.HasValue && absSlope < minSlope.Value)
          {
            findings.Add(new Dictionary<string, object?>
            {
              ["severity"] = "warning",
              ["type"] = "pipe_slope_below_minimum",
              ["pipeName"] = pipeName,
              ["slope"] = slope,
              ["minSlope"] = minSlope,
              ["message"] = $"Pipe '{pipeName}': slope {slope:P3} is below minimum {minSlope:P3}.",
            });
          }

          if (minCover.HasValue || maxCover.HasValue)
          {
            // Civil 3D works out cover against the pipe's reference surface, and gives 0 without one: not a real depth.
            // The velocity checks below don't need a surface, so this skips only the cover check.
            if (pipe is not Pipe coveredPipe || HasNoReferenceSurface(coveredPipe))
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "info",
                ["type"] = "pipe_cover_unknown",
                ["pipeName"] = pipeName,
                ["message"] = $"Pipe '{pipeName}' has no reference surface, so its cover can't be checked.",
              });
            }
            else
            {
              if (minCover.HasValue && Math.Min(coveredPipe.CoverOfStartPoint, coveredPipe.CoverOfEndpoint) is var coverDepth
                  && coverDepth < minCover.Value)
              {
                findings.Add(new Dictionary<string, object?>
                {
                  ["severity"] = "warning",
                  ["type"] = "pipe_cover_below_minimum",
                  ["pipeName"] = pipeName,
                  ["coverDepth"] = coverDepth,
                  ["minCover"] = minCover,
                  ["message"] = $"Pipe '{pipeName}': cover depth {coverDepth:F3} is below minimum {minCover:F3}.",
                });
              }

              // The deepest spot can be between the ends (a pipe through a hill), which MaximumCover looks for.
              if (maxCover.HasValue && Math.Max(coveredPipe.MaximumCover, Math.Max(coveredPipe.CoverOfStartPoint, coveredPipe.CoverOfEndpoint)) is var deepest
                  && deepest > maxCover.Value)
              {
                findings.Add(new Dictionary<string, object?>
                {
                  ["severity"] = "warning",
                  ["type"] = "pipe_cover_exceeds_maximum",
                  ["pipeName"] = pipeName,
                  ["coverDepth"] = deepest,
                  ["maxCover"] = maxCover,
                  ["message"] = $"Pipe '{pipeName}': cover depth {deepest:F3} exceeds maximum {maxCover:F3}.",
                });
              }
            }
          }

          if (minVelocity.HasValue || maxVelocity.HasValue)
          {
            // A pipe has no velocity property on Civil 3D 2027, so this read gave 0 and no velocity finding ever came out
            // (plugin audit 2026-12-10): say it can't be checked here, as for cover, rather than nothing.
            var readVelocity = GetAnyDouble(pipe, "Velocity", "FlowVelocity");
            if (readVelocity == null)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "info",
                ["type"] = "pipe_velocity_unknown",
                ["pipeName"] = pipeName,
                ["message"] = $"Pipe '{pipeName}': Civil 3D gives no velocity for a pipe, so it can't be checked here. Run civil3d_pipe hydraulic_analysis (with the design flows) for velocities.",
              });
              continue;
            }

            var velocity = readVelocity.Value;
            if (minVelocity.HasValue && velocity < minVelocity.Value && velocity > 0)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "warning",
                ["type"] = "pipe_velocity_below_minimum",
                ["pipeName"] = pipeName,
                ["velocity"] = velocity,
                ["minVelocity"] = minVelocity,
                ["message"] = $"Pipe '{pipeName}': velocity {velocity:F3} is below minimum {minVelocity:F3}.",
              });
            }
            if (maxVelocity.HasValue && velocity > maxVelocity.Value)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "warning",
                ["type"] = "pipe_velocity_exceeds_maximum",
                ["pipeName"] = pipeName,
                ["velocity"] = velocity,
                ["maxVelocity"] = maxVelocity,
                ["message"] = $"Pipe '{pipeName}': velocity {velocity:F3} exceeds maximum {maxVelocity:F3}.",
              });
            }
          }
        }

        return new Dictionary<string, object?>
        {
          ["networkName"] = name,
          ["findings"] = findings,
          ["totalViolations"] = findings.Count(finding => (string?)finding["severity"] != "info"),
          ["notChecked"] = findings.Count(finding => (string?)finding["severity"] == "info"),
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error checking pipe network '{name}': {ex.Message}");
      }
    });
  }

  // -------------------------------------------------------------------------
  // qcCheckSurface
  // -------------------------------------------------------------------------

  /// <summary>
  /// Sanity checks on surface <c>name</c> from its general properties: an elevation range over ten times
  /// <c>spikeThreshold</c> (default 10, so 100 units), no points, points but no triangles, a flat surface (range below
  /// <c>flatTriangleThreshold</c>), and every elevation near zero (a likely datum or units problem). The triangle count
  /// comes from a TIN surface's TIN properties, as in SurfaceCommands; a grid surface has none, so the no-triangles
  /// check doesn't apply to it.
  /// <c>name</c> is required; <c>flatTriangleThreshold</c> defaults to 0.01. Read-only. Returns the surface name, point
  /// and triangle counts, min and max elevation, <c>findings</c> and <c>totalViolations</c>; an empty surface returns a
  /// single "surface_no_points" finding. Throws CIVIL3D.INVALID_INPUT without <c>name</c>, CIVIL3D.OBJECT_NOT_FOUND for
  /// an unknown surface, CIVIL3D.QC_ERROR for anything else.
  /// </summary>
  public static Task<object?> QcCheckSurfaceAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var spikeThreshold = PluginRuntime.GetOptionalDouble(parameters, "spikeThreshold") ?? 10.0;
    var flatTriangleThreshold = PluginRuntime.GetOptionalDouble(parameters, "flatTriangleThreshold") ?? 0.01;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
        var findings = new List<Dictionary<string, object?>>();

        // A surface defined but with nothing in it yet is common in real drawings, and Civil 3D throws when asked its
        // properties, so this is a finding and not a failure.
        if (SurfaceCommands.IsEmpty(surface))
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "error",
            ["type"] = "surface_no_points",
            ["surfaceName"] = name,
            ["message"] = $"Surface '{name}' has no data points.",
          });
          return new Dictionary<string, object?>
          {
            ["surfaceName"] = name,
            ["numberOfPoints"] = 0,
            ["numberOfTriangles"] = 0,
            ["minElevation"] = null,
            ["maxElevation"] = null,
            ["findings"] = findings,
            ["totalViolations"] = findings.Count,
          };
        }

        var generalProperties = CivilObjectUtils.InvokeMethod(surface, "GetGeneralProperties");
        var minElevation = CivilObjectUtils.GetPropertyValue<double?>(generalProperties, "MinimumElevation") ?? 0;
        var maxElevation = CivilObjectUtils.GetPropertyValue<double?>(generalProperties, "MaximumElevation") ?? 0;
        var numberOfPoints = CivilObjectUtils.GetPropertyValue<int?>(generalProperties, "NumberOfPoints") ?? 0;
        // A TIN surface's triangle count is in its TIN properties, not the general ones (which have none, so reading
        // it there always gave 0). Null for a grid or other surface: the no-triangles check doesn't apply to it.
        long? numberOfTriangles = surface is TinSurface tin ? Convert.ToInt64(tin.GetTinProperties().NumberOfTriangles) : null;

        var elevationRange = maxElevation - minElevation;
        if (elevationRange > spikeThreshold * 10)
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "warning",
            ["type"] = "surface_large_elevation_range",
            ["surfaceName"] = name,
            ["elevationRange"] = elevationRange,
            ["minElevation"] = minElevation,
            ["maxElevation"] = maxElevation,
            ["message"] = $"Surface '{name}': elevation range {elevationRange:F2} may indicate spike data (min={minElevation:F2}, max={maxElevation:F2}).",
          });
        }

        if (numberOfPoints == 0)
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "error",
            ["type"] = "surface_no_points",
            ["surfaceName"] = name,
            ["message"] = $"Surface '{name}' has no data points.",
          });
        }

        if (numberOfTriangles == 0 && numberOfPoints > 2)
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "error",
            ["type"] = "surface_no_triangles",
            ["surfaceName"] = name,
            ["numberOfPoints"] = numberOfPoints,
            ["message"] = $"Surface '{name}' has {numberOfPoints} points but no triangles — surface may need rebuilding.",
          });
        }

        // Check for flat surface (zero elevation range with points present)
        if (numberOfPoints > 2 && (numberOfTriangles ?? 1) > 0 && elevationRange < flatTriangleThreshold)
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "warning",
            ["type"] = "surface_flat_or_constant_elevation",
            ["surfaceName"] = name,
            ["elevationRange"] = elevationRange,
            ["flatTriangleThreshold"] = flatTriangleThreshold,
            ["message"] = $"Surface '{name}': elevation range {elevationRange:F4} is below flat-triangle threshold {flatTriangleThreshold:F4}. All triangles may be flat.",
          });
        }

        // Check for datum issues (elevations near zero when they shouldn't be)
        if (numberOfPoints > 0 && Math.Abs(minElevation) < 0.001 && Math.Abs(maxElevation) < 0.001)
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "warning",
            ["type"] = "surface_possible_datum_issue",
            ["surfaceName"] = name,
            ["message"] = $"Surface '{name}': all elevations near zero — possible datum/units issue.",
          });
        }

        return new Dictionary<string, object?>
        {
          ["surfaceName"] = name,
          ["numberOfPoints"] = numberOfPoints,
          ["numberOfTriangles"] = numberOfTriangles,
          ["minElevation"] = minElevation,
          ["maxElevation"] = maxElevation,
          ["findings"] = findings,
          ["totalViolations"] = findings.Count,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error checking surface '{name}': {ex.Message}");
      }
    });
  }

  // -------------------------------------------------------------------------
  // qcCheckLabels
  // -------------------------------------------------------------------------

  /// <summary>Looks for alignments without a label set and alignments, surfaces and corridors without a style.
  /// <c>objectType</c> limits the check to one kind of object.
  /// All parameters are optional: <c>objectType</c> ("alignment", "surface", "corridor" or "all", the default; anything
  /// else is CIVIL3D.INVALID_INPUT), <c>checkMissing</c> (label sets, alignments only) and <c>checkStyleViolations</c> (styles), both on by
  /// default. Read-only. Returns <c>objectType</c> ("all" when not given), <c>findings</c> and <c>totalViolations</c>.
  /// Throws CIVIL3D.QC_ERROR on failure.</summary>
  public static Task<object?> QcCheckLabelsAsync(JsonObject? parameters)
  {
    var objectType = PluginRuntime.GetOptionalString(parameters, "objectType");
    var checkMissing = PluginRuntime.GetOptionalBool(parameters, "checkMissing") ?? true;
    var checkStyleViolations = PluginRuntime.GetOptionalBool(parameters, "checkStyleViolations") ?? true;
    // "all" is what the server sends by default; it matched none of the kinds below, so nothing was ever checked and the
    // answer was 0 violations (audit 2026-12-22).
    if (string.IsNullOrWhiteSpace(objectType) || objectType.Equals("all", StringComparison.OrdinalIgnoreCase)) objectType = null;
    else if (objectType.ToLowerInvariant() is not ("alignment" or "surface" or "corridor"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{objectType}' can't be checked: objectType is alignment, surface, corridor or all.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var findings = new List<Dictionary<string, object?>>();

        // Check alignments for missing label sets (checkMissing) and missing styles (checkStyleViolations), each on its own
        if ((checkMissing || checkStyleViolations)
            && (string.IsNullOrWhiteSpace(objectType) || objectType!.Equals("alignment", StringComparison.OrdinalIgnoreCase)))
        {
          foreach (ObjectId alignId in civilDoc.GetAlignmentIds())
          {
            var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignId, OpenMode.ForRead);
            // Civil 3D 2027 has no Alignment.LabelSetId (reading it flagged every alignment): an alignment is labelled
            // when it has label groups (what a label set makes).
            if (checkMissing && alignment.GetAlignmentLabelGroupIds().Count == 0)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "info",
                ["type"] = "alignment_no_label_set",
                ["objectName"] = alignment.Name,
                ["objectType"] = "alignment",
                ["message"] = $"Alignment '{alignment.Name}' has no station or geometry labels (no label groups): apply a label set.",
              });
            }

            if (checkStyleViolations)
            {
              var styleId = CivilObjectUtils.GetPropertyValue<ObjectId?>(alignment, "StyleId");
              if (styleId == null || styleId == ObjectId.Null)
              {
                findings.Add(new Dictionary<string, object?>
                {
                  ["severity"] = "warning",
                  ["type"] = "alignment_no_style",
                  ["objectName"] = alignment.Name,
                  ["objectType"] = "alignment",
                  ["message"] = $"Alignment '{alignment.Name}' has no style assigned.",
                });
              }
            }
          }
        }

        // Check surfaces for missing style
        if (checkStyleViolations && (string.IsNullOrWhiteSpace(objectType) || objectType!.Equals("surface", StringComparison.OrdinalIgnoreCase)))
        {
          foreach (ObjectId surfaceId in civilDoc.GetSurfaceIds())
          {
            var surface = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, surfaceId, OpenMode.ForRead);
            if (surface.StyleId == ObjectId.Null)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "warning",
                ["type"] = "surface_no_style",
                ["objectName"] = surface.Name,
                ["objectType"] = "surface",
                ["message"] = $"Surface '{surface.Name}' has no style assigned.",
              });
            }
          }
        }

        // Check corridors for missing style
        if (checkStyleViolations && (string.IsNullOrWhiteSpace(objectType) || objectType!.Equals("corridor", StringComparison.OrdinalIgnoreCase)))
        {
          foreach (ObjectId corridorId in civilDoc.CorridorCollection)
          {
            var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForRead);
            if (corridor.StyleId == ObjectId.Null)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "warning",
                ["type"] = "corridor_no_style",
                ["objectName"] = corridor.Name,
                ["objectType"] = "corridor",
                ["message"] = $"Corridor '{corridor.Name}' has no style assigned.",
              });
            }
          }
        }

        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType ?? "all",
          ["findings"] = findings,
          ["totalViolations"] = findings.Count,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error checking labels: {ex.Message}");
      }
    });
  }

  // -------------------------------------------------------------------------
  // qcReportGenerate
  // -------------------------------------------------------------------------

  /// <summary>
  /// Runs the selected checks over every object in the drawing (alignments, corridors, pipe networks, surfaces and
  /// labels by default; profiles and drawing standards on request) and writes a plain-text report to
  /// <c>outputPath</c> (.txt, through FileBoundary.WriteAllTextAtomic: inside the export roots, no overwrite unless
  /// <c>overwrite</c>). The checks here are simpler than the single-object ones above. It runs as a read: the drawing
  /// isn't changed, only the file is written.
  /// <c>outputPath</c> is required; the include flags are optional: <c>includeAlignments</c>, <c>includeCorridors</c>,
  /// <c>includePipeNetworks</c>, <c>includeSurfaces</c>, <c>includeLabels</c> (on by default), <c>includeProfiles</c>
  /// (zero-length entities of every profile) and <c>includeDrawingStandards</c> (both off by default here).
  /// Returns the canonical <c>outputPath</c>, <c>checksRun</c>, <c>totalViolations</c>, <c>sectionsIncluded</c> and
  /// <c>reportGenerated</c>. FileBoundary's own codes pass through (CIVIL3D.PATH_NOT_ALLOWED, FILE_TYPE_NOT_ALLOWED,
  /// CONFLICT for an existing file without <c>overwrite</c>, FILE_IO_ERROR); other failures are CIVIL3D.QC_ERROR.
  /// </summary>
  public static Task<object?> QcReportGenerateAsync(JsonObject? parameters)
  {
    var outputPath = PluginRuntime.GetRequiredString(parameters, "outputPath");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var includeAlignments = PluginRuntime.GetOptionalBool(parameters, "includeAlignments") ?? true;
    var includeProfiles = PluginRuntime.GetOptionalBool(parameters, "includeProfiles") ?? false;
    var includeCorridors = PluginRuntime.GetOptionalBool(parameters, "includeCorridors") ?? true;
    var includePipeNetworks = PluginRuntime.GetOptionalBool(parameters, "includePipeNetworks") ?? true;
    var includeSurfaces = PluginRuntime.GetOptionalBool(parameters, "includeSurfaces") ?? true;
    var includeLabels = PluginRuntime.GetOptionalBool(parameters, "includeLabels") ?? true;
    var includeDrawingStandards = PluginRuntime.GetOptionalBool(parameters, "includeDrawingStandards") ?? false;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var sb = new StringBuilder();
        sb.AppendLine("=======================================================");
        sb.AppendLine("  CIVIL 3D QC REPORT");
        sb.AppendLine($"  Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("=======================================================");
        sb.AppendLine();

        var totalViolations = 0;
        var checksRun = 0;
        var sectionsIncluded = new List<string>();

        // Alignments
        if (includeAlignments)
        {
          checksRun++;
          sectionsIncluded.Add("alignments");
          sb.AppendLine("--- ALIGNMENT CHECKS ---");
          foreach (ObjectId alignId in civilDoc.GetAlignmentIds())
          {
            var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignId, OpenMode.ForRead);
            var entityCollection = CivilObjectUtils.GetPropertyValue<object>(alignment, "Entities");
            var entityViolations = 0;
            if (entityCollection is IEnumerable enumerable)
            {
              var index = 0;
              foreach (var entity in enumerable)
              {
                if (entity == null) { index++; continue; }
                var length = CivilObjectUtils.EntityLength(entity);
                if (length <= 0)
                {
                  sb.AppendLine($"  [WARN] {alignment.Name} entity[{index}]: zero/negative length");
                  entityViolations++;
                }
                index++;
              }
            }
            if (entityViolations == 0)
              sb.AppendLine($"  [OK] {alignment.Name} (length={alignment.Length:F2})");
            totalViolations += entityViolations;
          }
          sb.AppendLine();
        }

        // Profiles: every profile of every alignment, entity by entity (as qcCheckProfile reads them; PVIs are slow).
        if (includeProfiles)
        {
          checksRun++;
          sectionsIncluded.Add("profiles");
          sb.AppendLine("--- PROFILE CHECKS ---");
          foreach (ObjectId alignId in civilDoc.GetAlignmentIds())
          {
            var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignId, OpenMode.ForRead);
            foreach (ObjectId profileId in alignment.GetProfileIds())
            {
              var profile = CivilObjectUtils.GetRequiredObject<Profile>(transaction, profileId, OpenMode.ForRead);
              var profileViolations = 0;
              var entityCount = 0;
              foreach (ProfileEntity entity in profile.Entities)
              {
                entityCount++;
                if (entity.Length <= 0)
                {
                  sb.AppendLine($"  [WARN] {alignment.Name} / {profile.Name}: zero/negative length entity at sta {entity.StartStation:F2}");
                  profileViolations++;
                }
              }

              if (profileViolations == 0)
                sb.AppendLine($"  [OK] {alignment.Name} / {profile.Name} ({entityCount} entities)");
              totalViolations += profileViolations;
            }
          }
          sb.AppendLine();
        }

        // Surfaces
        if (includeSurfaces)
        {
          checksRun++;
          sectionsIncluded.Add("surfaces");
          sb.AppendLine("--- SURFACE CHECKS ---");
          foreach (ObjectId surfId in civilDoc.GetSurfaceIds())
          {
            var surface = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, surfId, OpenMode.ForRead);
            // An empty surface throws when asked its properties (see qcCheckSurface).
            var npts = SurfaceCommands.IsEmpty(surface)
              ? 0
              : CivilObjectUtils.GetPropertyValue<int?>(CivilObjectUtils.InvokeMethod(surface, "GetGeneralProperties"), "NumberOfPoints") ?? 0;
            // As in qcCheckSurface: the triangle count is in a TIN surface's TIN properties (the general ones always read
            // 0); a grid or other surface has none, so the no-triangles check doesn't apply to it.
            long? ntri = npts > 0 && surface is TinSurface tin ? Convert.ToInt64(tin.GetTinProperties().NumberOfTriangles) : null;
            if (npts == 0)
            {
              sb.AppendLine($"  [ERROR] {surface.Name}: no data points");
              totalViolations++;
            }
            else if (ntri == 0 && npts > 2)
            {
              sb.AppendLine($"  [ERROR] {surface.Name}: {npts} pts but no triangles — rebuild required");
              totalViolations++;
            }
            else
            {
              sb.AppendLine(ntri.HasValue
                ? $"  [OK] {surface.Name} (pts={npts}, tri={ntri})"
                : $"  [OK] {surface.Name} (pts={npts})");
            }
          }
          sb.AppendLine();
        }

        // Corridors
        if (includeCorridors)
        {
          checksRun++;
          sectionsIncluded.Add("corridors");
          sb.AppendLine("--- CORRIDOR CHECKS ---");
          foreach (ObjectId corrId in civilDoc.CorridorCollection)
          {
            var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corrId, OpenMode.ForRead);
            // IsOutOfDate, not IsValid (no such property on 2027's Corridor: every corridor printed [OK]).
            if (corridor.IsOutOfDate)
            {
              sb.AppendLine($"  [ERROR] {corridor.Name}: out of date, rebuild required");
              totalViolations++;
            }
            else
            {
              sb.AppendLine($"  [OK] {corridor.Name}");
            }
          }
          sb.AppendLine();
        }

        // Pipe Networks
        if (includePipeNetworks)
        {
          // Only listed, not checked (it printed [OK] and counted as a check; plugin audit 2026-12-10): the pipe checks
          // need limits, which check_pipe_network takes.
          sectionsIncluded.Add("pipeNetworks");
          sb.AppendLine("--- PIPE NETWORKS (listed, not checked: run check_pipe_network with cover and velocity limits) ---");
          foreach (var networkObj in EnumerateAllPipeNetworks(civilDoc, transaction))
          {
            var networkName = CivilObjectUtils.GetName(networkObj) ?? "unknown";
            var pipeIds = GetChildObjectIds(networkObj, "GetPipeIds", "PipeIds", "Pipes", "PipeCollection").ToList();
            sb.AppendLine($"  {networkName} ({pipeIds.Count} pipes)");
          }
          sb.AppendLine();
        }

        // Labels
        if (includeLabels)
        {
          checksRun++;
          sectionsIncluded.Add("labels");
          sb.AppendLine("--- LABEL / STYLE CHECKS ---");
          foreach (ObjectId alignId in civilDoc.GetAlignmentIds())
          {
            var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignId, OpenMode.ForRead);
            if (alignment.StyleId == ObjectId.Null)
            {
              sb.AppendLine($"  [WARN] Alignment '{alignment.Name}': no style");
              totalViolations++;
            }
          }
          sb.AppendLine();
        }

        // Drawing standards
        if (includeDrawingStandards)
        {
          checksRun++;
          sectionsIncluded.Add("drawingStandards");
          sb.AppendLine("--- DRAWING STANDARDS ---");
          var lt = transaction.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
          if (lt != null)
          {
            foreach (ObjectId layerId in lt)
            {
              var ltr = transaction.GetObject(layerId, OpenMode.ForRead) as LayerTableRecord;
              if (ltr == null) continue;
              if (ltr.Name.Length > 64)
              {
                sb.AppendLine($"  [WARN] Layer '{ltr.Name}': name exceeds 64 characters");
                totalViolations++;
              }
            }
          }
          sb.AppendLine();
        }

        sb.AppendLine("=======================================================");
        sb.AppendLine($"  SUMMARY: {totalViolations} violation(s) across {checksRun} check(s)");
        sb.AppendLine("=======================================================");

        var canonicalOutputPath = FileBoundary.WriteAllTextAtomic(
          outputPath, sb.ToString(), Encoding.UTF8, overwrite, ".txt");

        return new Dictionary<string, object?>
        {
          ["outputPath"] = canonicalOutputPath,
          ["checksRun"] = checksRun,
          ["totalViolations"] = totalViolations,
          ["sectionsIncluded"] = sectionsIncluded,
          ["reportGenerated"] = true,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error generating QC report: {ex.Message}");
      }
    });
  }

  // -------------------------------------------------------------------------
  // qcCheckDrawingStandards
  // -------------------------------------------------------------------------

  /// <summary>
  /// Checks every layer except 0, Defpoints and those of xrefs (their names and settings are the other drawing's, and
  /// fix_drawing_standards leaves them alone too): missing <c>layerPrefix</c>, names over 64 characters or with spaces,
  /// frozen layers, and, on request, ByLayer lineweights (<c>checkLineweights</c>) and ByLayer/ByBlock colors
  /// (<c>checkColors</c>). Most findings are "info": they point at things a standard may forbid.
  /// All parameters are optional; <c>checkLineweights</c> and <c>checkColors</c> are off by default. Read-only.
  /// Returns <c>layerPrefix</c>, <c>findings</c> and <c>totalViolations</c>. Throws CIVIL3D.QC_ERROR on failure.
  /// </summary>
  public static Task<object?> QcCheckDrawingStandardsAsync(JsonObject? parameters)
  {
    var layerPrefix = PluginRuntime.GetOptionalString(parameters, "layerPrefix");
    var checkLineweights = PluginRuntime.GetOptionalBool(parameters, "checkLineweights") ?? false;
    var checkColors = PluginRuntime.GetOptionalBool(parameters, "checkColors") ?? false;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      try
      {
        var findings = new List<Dictionary<string, object?>>();

        var lt = transaction.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
        if (lt == null)
        {
          return new Dictionary<string, object?>
          {
            ["findings"] = findings,
            ["totalViolations"] = 0,
          };
        }

        foreach (ObjectId layerId in lt)
        {
          var ltr = transaction.GetObject(layerId, OpenMode.ForRead) as LayerTableRecord;
          if (ltr == null) continue;

          var layerName = ltr.Name;

          // Skip "0" and "Defpoints" reserved layers
          if (layerName == "0" || layerName.Equals("Defpoints", StringComparison.OrdinalIgnoreCase) || ltr.IsDependent)
            continue;

          // Prefix check
          if (!string.IsNullOrWhiteSpace(layerPrefix))
          {
            if (!layerName.StartsWith(layerPrefix, StringComparison.OrdinalIgnoreCase))
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "info",
                ["type"] = "layer_prefix_violation",
                ["layerName"] = layerName,
                ["expectedPrefix"] = layerPrefix,
                ["message"] = $"Layer '{layerName}' does not start with required prefix '{layerPrefix}'.",
              });
            }
          }

          // Name length check
          if (layerName.Length > 64)
          {
            findings.Add(new Dictionary<string, object?>
            {
              ["severity"] = "warning",
              ["type"] = "layer_name_too_long",
              ["layerName"] = layerName,
              ["nameLength"] = layerName.Length,
              ["message"] = $"Layer '{layerName}' has a name that exceeds 64 characters.",
            });
          }

          // Check for spaces in layer name (common standard violation)
          if (layerName.Contains(' '))
          {
            findings.Add(new Dictionary<string, object?>
            {
              ["severity"] = "info",
              ["type"] = "layer_name_contains_space",
              ["layerName"] = layerName,
              ["message"] = $"Layer '{layerName}' contains spaces — may cause compatibility issues.",
            });
          }

          // Lineweight check
          if (checkLineweights)
          {
            var lineweight = ltr.LineWeight;
            if (lineweight == LineWeight.ByLayer)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "info",
                ["type"] = "layer_lineweight_by_layer",
                ["layerName"] = layerName,
                ["message"] = $"Layer '{layerName}': lineweight set to ByLayer — consider explicit assignment for standards compliance.",
              });
            }
          }

          // Color check
          if (checkColors)
          {
            var color = ltr.Color;
            if (color.IsByLayer || color.IsByBlock)
            {
              findings.Add(new Dictionary<string, object?>
              {
                ["severity"] = "info",
                ["type"] = "layer_color_by_layer_or_block",
                ["layerName"] = layerName,
                ["colorName"] = color.ColorNameForDisplay,
                ["message"] = $"Layer '{layerName}': color is ByLayer/ByBlock — may not meet drawing standard requirements.",
              });
            }
          }

          // Frozen/off layer check
          if (ltr.IsFrozen)
          {
            findings.Add(new Dictionary<string, object?>
            {
              ["severity"] = "info",
              ["type"] = "layer_frozen",
              ["layerName"] = layerName,
              ["message"] = $"Layer '{layerName}' is frozen.",
            });
          }
        }

        return new Dictionary<string, object?>
        {
          ["layerPrefix"] = layerPrefix,
          ["findings"] = findings,
          ["totalViolations"] = findings.Count,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error checking drawing standards: {ex.Message}");
      }
    });
  }

  /// <summary>
  /// Fixes layer names to a standard (every layer except 0, Defpoints and xref layers): spaces to underscores
  /// (<c>fixSpaces</c>, on by default), <c>layerPrefix</c> added where missing, names cut to <c>maxNameLength</c>
  /// (default 64). <c>colorIndex</c> and <c>lineweight</c>, when given, are set on the layers that break the
  /// matching rule of qcCheckDrawingStandards (a color ByLayer or ByBlock, a lineweight ByLayer), or on every layer
  /// with <c>applyToAllLayers</c>; a layer that already has them isn't listed.
  /// A rename to a name that already exists is skipped and reported. With <c>dryRun</c> it only lists what would
  /// change. Approval-gated on the TypeScript side.
  /// All parameters are optional. Changes the drawing unless <c>dryRun</c> (one WriteAsync transaction, one undo step;
  /// a dry run still goes through WriteAsync but opens layers for read only). Returns <c>layerPrefix</c>,
  /// <c>applyToAllLayers</c>, <c>changedCount</c>, <c>changes</c> (per layer: <c>renamedTo</c> or
  /// <c>renameSkipped</c>/<c>targetName</c>, <c>colorIndex</c>, <c>lineweight</c>) and <c>dryRun</c>.
  /// Throws CIVIL3D.QC_ERROR when an API call fails.
  /// </summary>
  public static Task<object?> QcFixDrawingStandardsAsync(JsonObject? parameters)
  {
    var layerPrefix = PluginRuntime.GetOptionalString(parameters, "layerPrefix");
    var fixSpaces = PluginRuntime.GetOptionalBool(parameters, "fixSpaces") ?? true;
    var maxNameLength = PluginRuntime.GetOptionalInt(parameters, "maxNameLength") ?? 64;
    var colorIndex = PluginRuntime.GetOptionalInt(parameters, "colorIndex");
    var lineweight = PluginRuntime.GetOptionalInt(parameters, "lineweight");
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var applyToAllLayers = PluginRuntime.GetOptionalBool(parameters, "applyToAllLayers") ?? false;

    // A dry run is a read: it needs no edit permission and asks nobody.
    return dryRun
      ? CivilExecution.ReadAsync<object?>((_, _, database, transaction) => Fix(database, transaction))
      : CivilExecution.WriteAsync<object?>((_, _, database, transaction) => Fix(database, transaction));

    object? Fix(Database database, Transaction transaction)
    {
      try
      {
        var changes = new List<Dictionary<string, object?>>();
        // The new names given so far: a dry run renames nothing, so two layers going to one name must be seen here.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lt = transaction.GetObject(database.LayerTableId, OpenMode.ForRead) as LayerTable;
        if (lt == null)
        {
          return new Dictionary<string, object?>
          {
            ["changedCount"] = 0,
            ["changes"] = changes,
            ["dryRun"] = dryRun,
          };
        }

        foreach (ObjectId layerId in lt)
        {
          var layer = transaction.GetObject(layerId, dryRun ? OpenMode.ForRead : OpenMode.ForWrite) as LayerTableRecord;
          if (layer == null) continue;
          if (layer.Name == "0" || layer.Name.Equals("Defpoints", StringComparison.OrdinalIgnoreCase)) continue;
          // An xref's layer ("Base|C-ROAD") belongs to the xref: it can't be renamed here, and changes don't last.
          if (layer.IsDependent) continue;

          var originalName = layer.Name;
          var targetName = originalName;

          if (fixSpaces)
          {
            targetName = targetName.Replace(' ', '_');
          }

          if (!string.IsNullOrWhiteSpace(layerPrefix) &&
              !targetName.StartsWith(layerPrefix, StringComparison.OrdinalIgnoreCase))
          {
            targetName = $"{layerPrefix}{targetName}";
          }

          if (targetName.Length > maxNameLength)
          {
            targetName = targetName[..maxNameLength];
          }

          var layerChanges = new Dictionary<string, object?>
          {
            ["layerName"] = originalName,
          };

          if (!string.Equals(originalName, targetName, StringComparison.Ordinal))
          {
            if (!dryRun)
            {
              if (!TryRenameLayer(database, transaction, layer, targetName, out var finalName))
              {
                layerChanges["renameSkipped"] = true;
                layerChanges["targetName"] = targetName;
              }
              else
              {
                layerChanges["renamedTo"] = finalName;
              }
            }
            else if (!string.Equals(originalName, targetName, StringComparison.OrdinalIgnoreCase) && (lt.Has(targetName) || !taken.Add(targetName)))
            {
              // As TryRenameLayer would find it: the dry run listed these as renames (audit 2026-12-22).
              layerChanges["renameSkipped"] = true;
              layerChanges["targetName"] = targetName;
            }
            else
            {
              layerChanges["renamedTo"] = targetName;
            }
          }

          // The rules qcCheckDrawingStandards reports (checkColors, checkLineweights).
          var colorBreaksRule = layer.Color.IsByLayer || layer.Color.IsByBlock;
          var lineweightBreaksRule = layer.LineWeight == LineWeight.ByLayer;
          if (colorIndex.HasValue && (colorBreaksRule || applyToAllLayers)
              && !(layer.Color.ColorMethod == ColorMethod.ByAci && layer.Color.ColorIndex == colorIndex.Value))
          {
            layerChanges["colorIndex"] = colorIndex.Value;
            if (!dryRun)
            {
              layer.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)colorIndex.Value);
            }
          }

          if (lineweight.HasValue && (lineweightBreaksRule || applyToAllLayers) && (int)layer.LineWeight != lineweight.Value)
          {
            layerChanges["lineweight"] = lineweight.Value;
            if (!dryRun)
            {
              layer.LineWeight = (LineWeight)lineweight.Value;
            }
          }

          if (layerChanges.Count > 1)
          {
            changes.Add(layerChanges);
          }
        }

        if (changes.All(change => change.ContainsKey("renameSkipped") && change.Count == 3)) CivilExecution.MarkRunKeptNothing();
        return new Dictionary<string, object?>
        {
          ["layerPrefix"] = layerPrefix,
          ["applyToAllLayers"] = applyToAllLayers,
          ["changedCount"] = changes.Count,
          ["changes"] = changes,
          ["dryRun"] = dryRun,
        };
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.QC_ERROR", $"Error fixing drawing standards: {ex.Message}");
      }
    }
  }

  // -------------------------------------------------------------------------
  // Private helpers
  // -------------------------------------------------------------------------

  /// <summary>The gravity pipe network named <paramref name="name"/> (case-insensitive), opened for read, or null.
  /// Despite its name it uses the typed GetPipeNetworkIds and reads the name through CivilObjectUtils.</summary>
  private static AcDbObject? FindPipeNetworkByNameReflection(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction,
    string name)
  {
    foreach (ObjectId objectId in civilDoc.GetPipeNetworkIds())
    {
      if (objectId == ObjectId.Null) continue;
      var obj = transaction.GetObject(objectId, OpenMode.ForRead);
      if (string.Equals(CivilObjectUtils.GetName(obj), name, StringComparison.OrdinalIgnoreCase))
        return obj;
    }

    return null;
  }

  /// <summary>Every gravity pipe network in the drawing, opened for read.</summary>
  private static IEnumerable<AcDbObject> EnumerateAllPipeNetworks(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction)
  {
    foreach (ObjectId objectId in civilDoc.GetPipeNetworkIds())
    {
      if (objectId == ObjectId.Null) continue;
      yield return transaction.GetObject(objectId, OpenMode.ForRead);
    }
  }

  /// <summary>
  /// Child object ids of <paramref name="owner"/>, trying each member name both as a method and as a property, for
  /// members named differently across releases. Null ids are skipped, and each id is given once even when a name works
  /// as both or two names reach the same list.
  /// </summary>
  private static IEnumerable<ObjectId> GetChildObjectIds(AcDbObject owner, params string[] memberNames)
  {
    var seen = new HashSet<ObjectId>();
    foreach (var memberName in memberNames)
    {
      var methodResult = CivilObjectUtils.InvokeMethod(owner, memberName);
      foreach (var objectId in CivilObjectUtils.ToObjectIds(methodResult))
      {
        if (objectId != ObjectId.Null && seen.Add(objectId)) yield return objectId;
      }

      var propVal = CivilObjectUtils.GetPropertyValue<object>(owner, memberName);
      foreach (var objectId in CivilObjectUtils.ToObjectIds(propVal))
      {
        if (objectId != ObjectId.Null && seen.Add(objectId)) yield return objectId;
      }
    }
  }

  /// <summary>Renames a layer unless another layer already has the target name (returns false then, nothing changed).</summary>
  private static bool TryRenameLayer(Database database, Transaction transaction, LayerTableRecord layer, string targetName, out string finalName)
  {
    finalName = targetName;
    if (string.Equals(layer.Name, targetName, StringComparison.OrdinalIgnoreCase))
    {
      finalName = layer.Name;
      return true;
    }

    var layerTable = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
    if (layerTable.Has(targetName))
    {
      return false;
    }

    layer.Name = targetName;
    finalName = layer.Name;
    return true;
  }

  /// <summary>Whether a pipe has no reference surface: Civil 3D throws on the id when none was ever set.</summary>
  private static bool HasNoReferenceSurface(Pipe pipe)
  {
    try
    {
      return pipe.RefSurfaceId.IsNull;
    }
    catch (Exception exception) when (exception.GetType().Name == "CivilException")
    {
      return true;
    }
  }

  /// <summary>The first of several property names that has a value, for properties named differently across releases.</summary>
  private static double? GetAnyDouble(object? value, params string[] propertyNames)
  {
    foreach (var propertyName in propertyNames)
    {
      var v = CivilObjectUtils.GetPropertyValue<double?>(value, propertyName);
      if (v.HasValue) return v.Value;
    }
    return null;
  }
}
