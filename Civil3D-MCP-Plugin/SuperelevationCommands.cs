// SuperelevationCommands.cs - alignment superelevation. Methods (CommandDispatcher.cs): getSuperelevation,
// setSuperelevation, setSuperelevationStation, checkSuperelevationDesign, generateSuperelevationReport. Caller:
// src/tools/domains/superelevationDomain.ts (civil3d_superelevation). Reads run in CivilExecution.ReadAsync (no undo
// step); setSuperelevationStation is the only write, in CivilExecution.WriteAsync (one transaction, one undo step).
// setSuperelevation always refuses (no API runs the wizard). Rule: no design standard is assumed; checks need the
// engineer's limits, and nothing claims a violation without them. The report file goes through FileBoundary.
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for civil3d_superelevation_* tools.
///
/// Civil 3D API notes:
///   Alignment.SuperelevationCurves exposes calculated curve groups and their
///   typed critical stations. Wizard calculation settings are not exposed by
///   the managed API and therefore are never inferred, but a reviewed table can be
///   entered one critical station at a time.
/// </summary>
public static class SuperelevationCommands
{
  // -------------------------------------------------------------------------
  // getSuperelevation
  // -------------------------------------------------------------------------

  /// <summary><c>getSuperelevation</c>: reads <c>alignmentName</c> (required) and <c>includeRawData</c> (bool). Returns
  /// design speeds, superelevation type, curve count, whether any superelevation was calculated, and with
  /// <c>includeRawData</c> the critical-station table (slopes in percent). Wizard settings come back null (not exposed).
  /// Read-only. CIVIL3D.OBJECT_NOT_FOUND for an unknown alignment.</summary>
  public static Task<object?> GetSuperelevationAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var includeRawData = PluginRuntime.GetOptionalBool(parameters, "includeRawData") ?? false;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);

      var curves = alignment.SuperelevationCurves;
      var designSpeeds = alignment.DesignSpeeds
        .Select(speed => new Dictionary<string, object?>
        {
          ["station"] = speed.Station,
          ["value"] = speed.Value,
          ["comment"] = speed.Comment,
        })
        .ToList();

      var result = new Dictionary<string, object?>
      {
        ["alignmentName"] = alignmentName,
        ["designSpeed"] = designSpeeds.FirstOrDefault()?.GetValueOrDefault("value"),
        ["designSpeeds"] = designSpeeds,
        ["attainmentMethod"] = null,
        ["normalCrownSlope"] = null,
        ["pivotPoint"] = null,
        ["superelevationType"] = alignment.SuperelevationType.ToString(),
        ["curveCount"] = curves.Count,
        ["hasSuperelevation"] = HasSuperelevation(alignment),
        ["managedApiLimit"] = "Civil 3D does not expose wizard attainment, crown, or pivot settings through the managed API.",
      };

      if (includeRawData)
      {
        result["rawTable"] = ReadSuperelevationTable(alignment);
      }

      return result;
    });
  }

  /// <summary>
  /// Whether the alignment has superelevation. Civil 3D lists every curve whether or not it was ever designed, with its
  /// start and end as critical stations and 0 slopes; calculated superelevation adds the transition stations between
  /// them, and one typed in by hand has slopes. The alignment's own two ends can be listed too, on an alignment without
  /// a single curve as well, and say nothing.
  /// </summary>
  private static bool HasSuperelevation(Alignment alignment) =>
    alignment.SuperelevationCriticalStations.Cast<SuperelevationCriticalStation>().Count(station => station.StationType is not
      (SuperelevationCriticalStationType.BeginAlignment or SuperelevationCriticalStationType.EndAlignment)) > alignment.SuperelevationCurves.Count * 2
      || ReadSuperelevationTable(alignment).Any(row =>
        Math.Abs(row["leftSlope"] as double? ?? 0) > 1e-9 || Math.Abs(row["rightSlope"] as double? ?? 0) > 1e-9);

  // -------------------------------------------------------------------------
  // setSuperelevation
  // -------------------------------------------------------------------------

  /// <summary><c>setSuperelevation</c>: checks <c>alignmentName</c>, <c>designSpeed</c>, <c>normalCrownSlope</c> are
  /// given, then always throws CIVIL3D.API_ERROR: the wizard can't be run through the API. Changes nothing; use
  /// setSuperelevationStation for a reviewed table.</summary>
  public static Task<object?> SetSuperelevationAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var designSpeed = PluginRuntime.GetRequiredDouble(parameters, "designSpeed");
    var normalCrownSlope = PluginRuntime.GetRequiredDouble(parameters, "normalCrownSlope");
    var attainmentMethod = PluginRuntime.GetOptionalString(parameters, "attainmentMethod") ?? "AASHTO_2011";
    var pivotPoint = PluginRuntime.GetOptionalString(parameters, "pivotPoint") ?? "centerline";

    throw new JsonRpcDispatchException(
      "CIVIL3D.API_ERROR",
      "Civil 3D has no call that runs the superelevation wizard. Use the wizard, or enter a reviewed table with set_station; no alignment data was modified.");
  }

  // -------------------------------------------------------------------------
  // setSuperelevationStation
  // -------------------------------------------------------------------------

  /// <summary>
  /// Sets the cross slopes at one critical station, adding the station if it isn't one yet. Slopes are percent, as the
  /// table reads them. A road without a median has no inner lanes, so a side's slope goes on whichever segments it has.
  /// <c>setSuperelevationStation</c>: reads <c>alignmentName</c>, <c>station</c> (required), <c>stationType</c> (a
  /// SuperelevationCriticalStationType name, default Manual), <c>region</c> (entry or exit of the curve; normal crown,
  /// level crown, reverse crown and full super stations need it, which this didn't pass before) and at least one of <c>leftLaneSlope</c>,
  /// <c>rightLaneSlope</c>, <c>leftShoulderSlope</c>, <c>rightShoulderSlope</c>. Changes the drawing (WriteAsync, one
  /// undo step). A slope with no segment on this road is named in <c>slopesNotWritten</c> with a <c>warning</c>.
  /// CIVIL3D.INVALID_INPUT (bad type, no slope, station off the alignment, no slope written at all: nothing changed),
  /// CIVIL3D.OBJECT_NOT_FOUND. The station is a raw (measured) station, not one after station equations.
  /// </summary>
  public static Task<object?> SetSuperelevationStationAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var typeName = PluginRuntime.GetOptionalString(parameters, "stationType") ?? nameof(SuperelevationCriticalStationType.Manual);
    if (!Enum.TryParse<SuperelevationCriticalStationType>(typeName, true, out var stationType))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{typeName}' isn't a critical station type: {string.Join(", ", Enum.GetNames<SuperelevationCriticalStationType>())}.");
    }

    // Normal crown, level crown, reverse crown and full super stations belong to the entry or the exit of a curve: Civil
    // 3D refuses them without it ("can not be added with ending attainment region type", seen live on 2027).
    var regionName = PluginRuntime.GetOptionalString(parameters, "region");
    SuperelevationAttainmentRegionType? region = regionName?.Trim().ToLowerInvariant() switch
    {
      null or "" => null,
      "entry" => SuperelevationAttainmentRegionType.BeginingAttainmentRegion,
      "exit" => SuperelevationAttainmentRegionType.EndingAttainmentRegion,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"region '{regionName}' must be entry or exit."),
    };

    var slopes = new (string Name, SuperelevationCrossSegmentType[] Segments)[]
    {
      ("leftLaneSlope", [SuperelevationCrossSegmentType.LeftOutLaneCrossSlope, SuperelevationCrossSegmentType.LeftInLaneCrossSlope]),
      ("rightLaneSlope", [SuperelevationCrossSegmentType.RightOutLaneCrossSlope, SuperelevationCrossSegmentType.RightInLaneCrossSlope]),
      ("leftShoulderSlope", [SuperelevationCrossSegmentType.LeftOutShoulderCrossSlope, SuperelevationCrossSegmentType.LeftInShoulderCrossSlope]),
      ("rightShoulderSlope", [SuperelevationCrossSegmentType.RightOutShoulderCrossSlope, SuperelevationCrossSegmentType.RightInShoulderCrossSlope]),
    }
      .Select(slope => (slope.Name, slope.Segments, Percent: PluginRuntime.GetOptionalDouble(parameters, slope.Name)))
      .Where(slope => slope.Percent.HasValue)
      .ToList();
    if (slopes.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give at least one of leftLaneSlope, rightLaneSlope, leftShoulderSlope, rightShoulderSlope.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      const double tolerance = 0.001;
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      if (station < alignment.StartingStation || station > alignment.EndingStation)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Station {station} is off alignment '{alignmentName}' ({alignment.StartingStation} to {alignment.EndingStation}).");
      }

      alignment.UpgradeOpen();
      var stations = alignment.SuperelevationCriticalStations;
      var added = !stations.IsCriticalStation(station, tolerance);
      if (added)
      {
        try
        {
          if (region is { } attainment) stations.Add(station, stationType, attainment);
          else stations.Add(station, stationType);
        }
        catch (ArgumentException exception)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Civil 3D refused a {stationType} station at {station}{(region == null ? " without a region" : "")}: {exception.Message} Give region entry (before the curve's full super) or exit (after it).");
        }
      }
      var critical = stations.GetCriticalStationAt(station, tolerance);

      var written = 0;
      var notWritten = new List<string>();
      foreach (var (slopeName, segments, percent) in slopes)
      {
        var writtenForSlope = 0;
        foreach (var segment in segments)
        {
          try
          {
            critical.SetSlope(segment, percent!.Value / 100.0);
            written++;
            writtenForSlope++;
          }
          catch (InvalidOperationException)
          {
            // This road has no such segment.
          }
        }

        if (writtenForSlope == 0) notWritten.Add(slopeName);
      }

      // 2026-12-03 review: a call that wrote no slope at all answered as a success. Refused now, so the write (and a
      // station it added) is rolled back; a slope that found no segment is named in the answer.
      if (written == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Alignment '{alignmentName}' has none of the cross segments for {string.Join(", ", notWritten)} at station {station}, so no slope was written and nothing was changed. " +
          "Check that the alignment has superelevation data with those lanes or shoulders (civil3d_superelevation action=get lists them).");
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignmentName,
        ["station"] = critical.Station,
        ["stationType"] = critical.StationType.ToString(),
        ["added"] = added,
        ["segmentsWritten"] = written,
        ["slopesNotWritten"] = notWritten,
        ["warning"] = notWritten.Count > 0 ? $"No segment for {string.Join(", ", notWritten)} on this road, so those slopes weren't written." : null,
        ["leftOutLaneSlope"] = TryGetSlopePercent(critical, SuperelevationCrossSegmentType.LeftOutLaneCrossSlope),
        ["rightOutLaneSlope"] = TryGetSlopePercent(critical, SuperelevationCrossSegmentType.RightOutLaneCrossSlope),
      };
    });
  }

  // -------------------------------------------------------------------------
  // checkSuperelevationDesign
  // -------------------------------------------------------------------------

  /// <summary>
  /// <c>checkSuperelevationDesign</c> (read-only) on alignment <c>alignmentName</c> at <c>designSpeed</c> (both
  /// required; mph in a feet drawing, km/h otherwise), slopes in percent:
  /// - with <c>maxSuperelevation</c>: each critical station's largest lane cross slope against it;
  /// - with <c>checkRunoffLength</c>: each transition's runoff (level crown to full super) against AASHTO 2018's
  ///   L_r = w n1 e_d b_w / Δ (DesignMath.RunoffLength), e_d read at the full-super station;
  /// - with <c>checkAttainmentLength</c>: each transition's tangent runout (normal crown to level crown) against
  ///   L_t = (e_NC / e_d) L_r.
  /// The length checks need <c>laneWidth</c> (drawing units) and take <c>lanesRotated</c> (default 1). A transition
  /// without the stations a check needs is listed in <c>notChecked</c>, never passed. The length checks used to be
  /// An alignment whose superelevation was never calculated lists every curve with 0 slopes, which passed the maximum
  /// check as a design (2026-12-29): refused as not calculated. The length checks used to be
  /// refused (and their switches defaulted to on, so leaving them out threw); the formula needs only the table Civil 3D
  /// already calculated (idea from the review of arihov/civil3d-mcp-bridge, MIT). CIVIL3D.INVALID_INPUT (nothing to
  /// check, no laneWidth for a length check, a speed outside AASHTO's table), CIVIL3D.API_ERROR (no calculated stations,
  /// a station with no lane slope), CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  public static Task<object?> CheckSuperelevationDesignAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var designSpeed = PluginRuntime.GetRequiredDouble(parameters, "designSpeed");
    var maxSuperelevation = PluginRuntime.GetOptionalDouble(parameters, "maxSuperelevation");
    var checkAttainmentLength = PluginRuntime.GetOptionalBool(parameters, "checkAttainmentLength") ?? false;
    var checkRunoffLength = PluginRuntime.GetOptionalBool(parameters, "checkRunoffLength") ?? false;
    var laneWidth = PluginRuntime.GetOptionalDouble(parameters, "laneWidth");
    var lanesRotated = PluginRuntime.GetOptionalDouble(parameters, "lanesRotated") ?? 1.0;
    if (!maxSuperelevation.HasValue && !checkRunoffLength && !checkAttainmentLength)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Nothing to check: give an engineer-approved maxSuperelevation (percent), and/or checkRunoffLength / checkAttainmentLength with laneWidth.");
    }

    if ((checkRunoffLength || checkAttainmentLength) && laneWidth is not > 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "The runoff and tangent runout checks need laneWidth, the width of one lane in drawing units (3.6 m, 12 ft), and take lanesRotated (default 1).");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var mph = DesignMath.SpeedInMph(CivilObjectUtils.LinearUnits(database));
      var violations = new List<Dictionary<string, object?>>();
      var transitions = new List<Dictionary<string, object?>>();
      var notChecked = new List<Dictionary<string, object?>>();

      var rawTable = ReadSuperelevationTable(alignment);
      if (rawTable.Count == 0 || !HasSuperelevation(alignment))
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.API_ERROR",
          $"Alignment '{alignmentName}' has no calculated superelevation to check: nothing was checked, which is not a pass. Calculate it in Civil 3D first (Superelevation, Calculate/Edit Superelevation).");
      }

      if (maxSuperelevation is { } maximum)
      {
        foreach (var row in rawTable)
        {
          var leftSlope = row["leftSlope"] as double?;
          var rightSlope = row["rightSlope"] as double?;
          var station = Convert.ToDouble(row["station"]);

          if (!leftSlope.HasValue && !rightSlope.HasValue)
          {
            throw new JsonRpcDispatchException(
              "CIVIL3D.API_ERROR",
              $"No lane cross-slope is defined at station {station} on alignment '{alignmentName}'.");
          }

          // 0.07 x 100 is 7.000000000000001, so a plain > flagged 7 % against a 7 % maximum (audit 2026-12-22).
          if ((leftSlope.HasValue && Math.Abs(leftSlope.Value) > maximum + 1e-6)
            || (rightSlope.HasValue && Math.Abs(rightSlope.Value) > maximum + 1e-6))
          {
            violations.Add(new Dictionary<string, object?>
            {
              ["station"] = station,
              ["violationType"] = "MAX_SUPERELEVATION_EXCEEDED",
              ["leftSlope"] = leftSlope,
              ["rightSlope"] = rightSlope,
              ["maxAllowed"] = maximum,
            });
          }
        }
      }
      if (checkRunoffLength || checkAttainmentLength)
      {
        foreach (SuperelevationCurve curve in alignment.SuperelevationCurves)
        {
          var stations = curve.CriticalStations.Cast<SuperelevationCriticalStation>().ToList();
          foreach (var region in new[] { SuperelevationTransitionRegionType.In, SuperelevationTransitionRegionType.Out })
          {
            var entry = region == SuperelevationTransitionRegionType.In;
            SuperelevationCriticalStation? Find(SuperelevationCriticalStationType type) =>
              stations.FirstOrDefault(station => station.StationType == type && station.TransitionRegionType == region);
            var full = Find(entry ? SuperelevationCriticalStationType.BeginFullSuper : SuperelevationCriticalStationType.EndFullSuper);
            var level = Find(SuperelevationCriticalStationType.LevelCrown);
            var normal = Find(entry ? SuperelevationCriticalStationType.EndNormalCrown : SuperelevationCriticalStationType.BeginNormalCrown);
            var side = entry ? "entry" : "exit";
            if (full == null || level == null)
            {
              notChecked.Add(new Dictionary<string, object?>
              {
                ["curveName"] = curve.Name,
                ["transition"] = side,
                ["reason"] = "No level crown or full super station in this transition (not calculated, or the curve doesn't reach full super).",
              });
              continue;
            }

            var designSuper = LaneSlopeMagnitude(full);
            if (designSuper is not > 0)
            {
              notChecked.Add(new Dictionary<string, object?> { ["curveName"] = curve.Name, ["transition"] = side, ["reason"] = "No lane slope at the full super station." });
              continue;
            }

            var required = DesignMath.RunoffLength(laneWidth!.Value, lanesRotated, designSuper.Value, designSpeed, mph);
            var runoff = Math.Abs(full.Station - level.Station);
            var transition = new Dictionary<string, object?>
            {
              ["curveName"] = curve.Name,
              ["transition"] = side,
              ["designSuperelevation"] = Math.Round(designSuper.Value, 3),
              ["levelCrownStation"] = level.Station,
              ["fullSuperStation"] = full.Station,
              ["runoffLength"] = Math.Round(runoff, 3),
              ["requiredRunoffLength"] = Math.Round(required, 3),
            };

            if (checkRunoffLength && runoff < required - 0.005)
            {
              violations.Add(new Dictionary<string, object?>
              {
                ["station"] = Math.Min(full.Station, level.Station),
                ["violationType"] = "RUNOFF_TOO_SHORT",
                ["curveName"] = curve.Name,
                ["transition"] = side,
                ["length"] = Math.Round(runoff, 3),
                ["required"] = Math.Round(required, 3),
              });
            }

            if (checkAttainmentLength)
            {
              var normalCrown = normal == null ? null : LaneSlopeMagnitude(normal);
              if (normal == null || normalCrown is not > 0)
              {
                notChecked.Add(new Dictionary<string, object?> { ["curveName"] = curve.Name, ["transition"] = side, ["reason"] = "No normal crown station (or slope) for the tangent runout." });
              }
              else
              {
                var runout = Math.Abs(level.Station - normal.Station);
                var requiredRunout = DesignMath.TangentRunoutLength(normalCrown.Value, designSuper.Value, required);
                transition["normalCrownStation"] = normal.Station;
                transition["tangentRunoutLength"] = Math.Round(runout, 3);
                transition["requiredTangentRunout"] = Math.Round(requiredRunout, 3);
                if (runout < requiredRunout - 0.005)
                {
                  violations.Add(new Dictionary<string, object?>
                  {
                    ["station"] = Math.Min(level.Station, normal.Station),
                    ["violationType"] = "TANGENT_RUNOUT_TOO_SHORT",
                    ["curveName"] = curve.Name,
                    ["transition"] = side,
                    ["length"] = Math.Round(runout, 3),
                    ["required"] = Math.Round(requiredRunout, 3),
                  });
                }
              }
            }

            transitions.Add(transition);
          }
        }
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignmentName,
        ["designSpeed"] = designSpeed,
        ["speedUnit"] = mph ? "mph" : "km/h",
        ["maxSuperelevation"] = maxSuperelevation,
        ["laneWidth"] = laneWidth,
        ["lanesRotated"] = checkRunoffLength || checkAttainmentLength ? lanesRotated : null,
        ["maxRelativeGradientPercent"] = checkRunoffLength || checkAttainmentLength ? DesignMath.MaxRelativeGradientPercent(designSpeed, mph) : null,
        ["basis"] = checkRunoffLength || checkAttainmentLength ? DesignMath.AashtoBasis + " Runoff L_r = w n1 e_d b_w / Δ (Eq. 3-23), tangent runout L_t = (e_NC / e_d) L_r (Eq. 3-24)." : null,
        ["passed"] = violations.Count == 0 && notChecked.Count == 0,
        ["violationCount"] = violations.Count,
        ["violations"] = violations,
        ["transitions"] = transitions,
        ["notChecked"] = notChecked,
      };
    });
  }

  /// <summary>The largest lane cross slope magnitude at a critical station, in percent, or null when it has none.</summary>
  private static double? LaneSlopeMagnitude(SuperelevationCriticalStation station)
  {
    var slopes = new[]
    {
      TryGetSlopePercent(station, SuperelevationCrossSegmentType.LeftOutLaneCrossSlope),
      TryGetSlopePercent(station, SuperelevationCrossSegmentType.LeftInLaneCrossSlope),
      TryGetSlopePercent(station, SuperelevationCrossSegmentType.RightOutLaneCrossSlope),
      TryGetSlopePercent(station, SuperelevationCrossSegmentType.RightInLaneCrossSlope),
    }.Where(slope => slope.HasValue).Select(slope => Math.Abs(slope!.Value)).ToList();
    return slopes.Count == 0 ? null : slopes.Max();
  }

  // -------------------------------------------------------------------------
  // generateSuperelevationReport
  // -------------------------------------------------------------------------

  /// <summary><c>generateSuperelevationReport</c>: a plain-text report (design speeds, type, and with
  /// <c>includeRunoffTable</c>, default true, the critical-station table). Reads <c>alignmentName</c> (required),
  /// <c>outputPath</c> (optional .txt, written atomically through FileBoundary; <c>overwrite</c> to replace) and
  /// <c>includeViolations</c>, which must be false (CIVIL3D.INVALID_INPUT otherwise: no criteria, no violations).
  /// Returns the text inline when no path is given. Doesn't change the drawing; path errors come from FileBoundary.</summary>
  public static Task<object?> GenerateSuperelevationReportAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var outputPath = PluginRuntime.GetOptionalString(parameters, "outputPath");
    var includeRunoffTable = PluginRuntime.GetOptionalBool(parameters, "includeRunoffTable") ?? true;
    var includeViolations = PluginRuntime.GetOptionalBool(parameters, "includeViolations") ?? true;
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      if (includeViolations)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.INVALID_INPUT",
          "A report cannot claim design violations without an explicit reviewed criteria set. Set includeViolations=false to export the Civil 3D data table only.");
      }

      var designSpeeds = alignment.DesignSpeeds.Select(speed => speed.Value).ToList();
      var rawTable = includeRunoffTable ? ReadSuperelevationTable(alignment) : new List<Dictionary<string, object?>>();
      var sb = new StringBuilder();

      sb.AppendLine($"SUPERELEVATION REPORT — {alignmentName}");
      sb.AppendLine($"Design Speeds:       {(designSpeeds.Count == 0 ? "not assigned" : string.Join(", ", designSpeeds))}");
      sb.AppendLine($"Superelevation Type: {alignment.SuperelevationType}");
      sb.AppendLine($"Report Date:         {DateTime.Now:yyyy-MM-dd HH:mm}");
      sb.AppendLine(new string('-', 70));

      if (includeRunoffTable && rawTable.Count > 0)
      {
        sb.AppendLine();
        sb.AppendLine("SUPERELEVATION TABLE");
        sb.AppendLine($"{"Station",-14} {"Left Slope %",-14} {"Right Slope %",-14} {"Station Type",-20}");
        sb.AppendLine(new string('-', 62));
        foreach (var row in rawTable)
        {
          // A lane with no cross slope at a station is null: a dash, not 0.00 (Convert.ToDouble(null) is 0), which
          // would read as a flat lane.
          var station = row.TryGetValue("station", out var st) && st != null ? $"{Convert.ToDouble(st):F3}" : "—";
          var left = row.TryGetValue("leftSlope", out var ls) && ls != null ? $"{Convert.ToDouble(ls):F2}" : "—";
          var right = row.TryGetValue("rightSlope", out var rs) && rs != null ? $"{Convert.ToDouble(rs):F2}" : "—";
          sb.AppendLine($"{station,-14} {left,-14} {right,-14} {row["stationType"],-20}");
        }
      }

      var reportText = sb.ToString();

      if (!string.IsNullOrWhiteSpace(outputPath))
      {
        outputPath = FileBoundary.WriteAllTextAtomic(
          outputPath, reportText, Encoding.UTF8, overwrite, ".txt");
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignmentName,
        ["designSpeeds"] = designSpeeds,
        ["superelevationType"] = alignment.SuperelevationType.ToString(),
        ["rowCount"] = rawTable.Count,
        ["report"] = string.IsNullOrWhiteSpace(outputPath) ? reportText : null,
        ["outputPath"] = outputPath,
      };
    });
  }

  // -------------------------------------------------------------------------
  // Helpers
  // -------------------------------------------------------------------------

  /// <summary>Every critical station of every superelevation curve: station, types, the four lane slopes in percent
  /// (null where the road has no such segment) and the largest-magnitude slope per side.</summary>
  private static List<Dictionary<string, object?>> ReadSuperelevationTable(Alignment alignment)
  {
    var table = new List<Dictionary<string, object?>>();

    foreach (SuperelevationCurve curve in alignment.SuperelevationCurves)
    {
      foreach (SuperelevationCriticalStation station in curve.CriticalStations)
      {
        var leftOut = TryGetSlopePercent(station, SuperelevationCrossSegmentType.LeftOutLaneCrossSlope);
        var leftIn = TryGetSlopePercent(station, SuperelevationCrossSegmentType.LeftInLaneCrossSlope);
        var rightOut = TryGetSlopePercent(station, SuperelevationCrossSegmentType.RightOutLaneCrossSlope);
        var rightIn = TryGetSlopePercent(station, SuperelevationCrossSegmentType.RightInLaneCrossSlope);
        table.Add(new Dictionary<string, object?>
        {
          ["curveName"] = curve.Name,
          ["station"] = station.Station,
          ["stationType"] = station.StationType.ToString(),
          ["transitionRegionType"] = station.TransitionRegionType.ToString(),
          ["leftOutLaneSlope"] = leftOut,
          ["leftInLaneSlope"] = leftIn,
          ["rightOutLaneSlope"] = rightOut,
          ["rightInLaneSlope"] = rightIn,
          ["leftSlope"] = MaximumMagnitude(leftOut, leftIn),
          ["rightSlope"] = MaximumMagnitude(rightOut, rightIn),
        });
      }
    }

    return table;
  }

  /// <summary>A segment's slope in percent, or null when the station has no such segment (the API throws then).</summary>
  private static double? TryGetSlopePercent(
    SuperelevationCriticalStation station,
    SuperelevationCrossSegmentType segmentType)
  {
    try
    {
      return station.GetSlope(segmentType) * 100.0;
    }
    catch (InvalidOperationException)
    {
      return null;
    }
  }

  /// <summary>The value with the largest absolute size, sign kept; null when all are null.</summary>
  private static double? MaximumMagnitude(params double?[] values)
  {
    return values
      .Where(value => value.HasValue)
      .OrderByDescending(value => Math.Abs(value!.Value))
      .FirstOrDefault();
  }
}
