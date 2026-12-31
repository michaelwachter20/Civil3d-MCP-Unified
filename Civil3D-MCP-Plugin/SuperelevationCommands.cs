// SuperelevationCommands.cs - alignment superelevation. Methods (CommandDispatcher.cs): getSuperelevation,
// calculateSuperelevation, setSuperelevationStation, checkSuperelevationDesign, generateSuperelevationReport. Caller:
// src/tools/domains/superelevationDomain.ts (civil3d_superelevation). Reads run in CivilExecution.ReadAsync (no undo
// step); calculateSuperelevation and setSuperelevationStation write, in CivilExecution.WriteAsync (one undo step). No API
// runs Civil 3D's superelevation wizard, so the calculation is our own (SuperelevationMath.cs). Rule: no design standard
// is assumed; the criteria file, its table and the limits of a check are the engineer's. Files go through FileBoundary.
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
///   the managed API and therefore are never inferred; critical stations and their
///   slopes can be added, which is how a calculated or a reviewed table is written.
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
  // calculateSuperelevation
  // -------------------------------------------------------------------------

  /// <summary>
  /// <c>calculateSuperelevation</c>: works out and writes the superelevation of an alignment's curves as Civil 3D's wizard
  /// does for an undivided crowned road turning about its centerline (SuperelevationMath). Rates, transition lengths and
  /// formulas are read from a Civil 3D design criteria file. Reads <c>alignmentName</c> and <c>rateTable</c> (required),
  /// <c>criteriaFile</c> (path, or the name of an installed file; default the alignment's own), <c>transitionTable</c> and
  /// <c>attainmentMethod</c> (needed when the file has several), <c>designSpeed</c> (default the alignment's own),
  /// <c>normalCrownSlope</c> and <c>shoulderSlope</c> (percent down from the crown, default the drawing's alignment
  /// settings), <c>percentOnTangent</c> (default 66.67) and <c>percentOnSpiral</c> (default 100), <c>highShoulder</c> (match
  /// or keep) and <c>lowShoulder</c> (follow or keep), <c>curves</c> (numbers, default all), <c>replaceExisting</c>, <c>dryRun</c>.
  /// Returns every curve with its rate and table row, the station table, <c>problems</c> and <c>warnings</c>. A dry run
  /// changes nothing; a write is one undo step, read back before it is kept, and is refused with nothing changed when there
  /// are problems or, without <c>replaceExisting</c>, superelevation already there. A file, table or speed that isn't
  /// given is asked for, never assumed. CIVIL3D.INVALID_INPUT, CIVIL3D.CONFLICT, CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  public static Task<object?> CalculateSuperelevationAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var replace = PluginRuntime.GetOptionalBool(parameters, "replaceExisting") ?? false;
    var wanted = PluginRuntime.GetParameter(parameters, "curves") is JsonArray numbers ? JsonRpcProtocol.PositiveIntegers(numbers, "curves").Select(number => (int)number).ToHashSet() : null;

    object? Calculate(Database database, Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction)
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var units = CivilObjectUtils.LinearUnits(database);
      var (file, criteria) = ReadCriteria(alignment, PluginRuntime.GetOptionalString(parameters, "criteriaFile"), units);
      var rateTable = Choose(parameters, "rateTable", criteria.RateTables, file, always: true);
      var transitionTable = Choose(parameters, "transitionTable", criteria.TransitionTables(rateTable), file);
      var method = Choose(parameters, "attainmentMethod", criteria.CrownedMethods, file);

      var settings = civilDoc.Settings.GetSettings<Autodesk.Civil.Settings.SettingsAlignment>().SuperelevationOptions;
      var crown = Percent(parameters, "normalCrownSlope", Math.Abs(settings.NormalLaneSlope.Value), 0.1, 10);
      var shoulder = Percent(parameters, "shoulderSlope", Math.Abs(settings.NormalShoulderSlope.Value), 0.1, 20);
      if (shoulder < crown)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"The shoulder slope ({shoulder} %) is flatter than the normal crown ({crown} %): give both as percents down from the crown, the shoulder at least as steep.");
      }

      var onTangent = Percent(parameters, "percentOnTangent", 200.0 / 3, 0, 100);
      var onSpiral = Percent(parameters, "percentOnSpiral", 100, 0, 100);
      var highMatches = Either(parameters, "highShoulder", "match", "keep");
      var lowFollows = Either(parameters, "lowShoulder", "follow", "keep");
      var givenSpeed = PluginRuntime.GetOptionalDouble(parameters, "designSpeed");

      var problems = new List<string>();
      var curveRows = new List<Dictionary<string, object?>>();
      var curves = new List<SuperelevationMath.Curve>();
      var arcs = ReadArcs(alignment);
      if (arcs.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Alignment '{alignmentName}' has no curves, so there is nothing to superelevate.");
      if (wanted?.FirstOrDefault(number => number > arcs.Count) is > 0 and var missing)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Alignment '{alignmentName}' has {arcs.Count} curve(s), so there is no curve {missing}.");
      }

      foreach (var (number, arc, spiralIn, spiralOut) in arcs)
      {
        var row = new Dictionary<string, object?>
        {
          ["curve"] = number, ["startStation"] = Math.Round(arc.StartStation, 4), ["endStation"] = Math.Round(arc.EndStation, 4), ["radius"] = Math.Round(arc.Radius, 4),
          ["turns"] = arc.Clockwise ? "right" : "left", ["spiralIn"] = spiralIn > 0 ? Math.Round(spiralIn, 4) : null, ["spiralOut"] = spiralOut > 0 ? Math.Round(spiralOut, 4) : null,
        };
        curveRows.Add(row);
        if (wanted?.Contains(number) == false)
        {
          row["result"] = "not asked for";
          continue;
        }

        SuperelevationRate rate;
        try
        {
          var speed = givenSpeed ?? SpeedFor(alignment, arc.StartStation, arc.EndStation);
          row["designSpeed"] = speed;
          rate = criteria.Rate(rateTable, transitionTable, speed, arc.Radius, crown);
        }
        catch (JsonRpcDispatchException exception)
        {
          row["result"] = "problem";
          problems.Add($"Curve {number}: {exception.Message}");
          continue;
        }

        row["result"] = rate.NormalCrown ? "normal crown, no superelevation needed" : "superelevated";
        row["tableRadius"] = rate.TableRadius;
        if (rate.NormalCrown) continue;
        row["fullSuperPercent"] = rate.Percent;
        row["transitionLength"] = rate.TransitionLength;
        curves.Add(new SuperelevationMath.Curve(number, arc.StartStation, arc.EndStation, arc.Clockwise, rate.Percent, rate.TransitionLength,
          (spiralIn > 0 ? onSpiral : onTangent) / 100, (spiralOut > 0 ? onSpiral : onTangent) / 100));
      }

      var road = new SuperelevationMath.Road(alignment.StartingStation, alignment.EndingStation, crown, shoulder, highMatches, lowFollows);
      var table = SuperelevationMath.Stations(road, curves, (curve, share) => criteria.Lengths(method, new Dictionary<char, double>
      {
        ['e'] = curve.Rate, ['c'] = crown, ['s'] = shoulder, ['t'] = curve.TransitionLength, ['p'] = share,
      }));
      problems.AddRange(table.Problems);
      var warnings = table.Warnings.ToList();
      foreach (var (number, _, spiralIn, spiralOut) in arcs)
      {
        if (curves.Find(curve => curve.Number == number) is not { } curve) continue;
        foreach (var (end, spiral, share) in new[] { ("into", spiralIn, curve.EntryShare), ("out of", spiralOut, curve.ExitShare) })
        {
          if (spiral > 0 && spiral < curve.TransitionLength * share - SuperelevationMath.Tolerance)
          {
            warnings.Add($"The spiral {end} curve {number} is {spiral:0.##} long, shorter than the {curve.TransitionLength * share:0.##} of runoff there, so the runoff reaches onto the tangent.");
          }
        }
      }

      var stations = alignment.SuperelevationCriticalStations;
      var present = stations.Cast<SuperelevationCriticalStation>().Count(station => !IsAlignmentEnd(station.StationType));
      var result = new Dictionary<string, object?>
      {
        ["alignmentName"] = alignmentName,
        ["dryRun"] = dryRun,
        ["written"] = false,
        ["criteriaFile"] = file,
        ["rateTable"] = rateTable,
        ["transitionTable"] = transitionTable,
        ["attainmentMethod"] = method,
        ["speedUnit"] = DesignMath.SpeedUnit(units),
        ["road"] = "undivided, crowned, turning about the centerline",
        ["normalCrownSlope"] = crown,
        ["shoulderSlope"] = shoulder,
        ["percentOnTangent"] = Math.Round(onTangent, 2),
        ["percentOnSpiral"] = Math.Round(onSpiral, 2),
        ["highShoulder"] = highMatches ? "match" : "keep",
        ["lowShoulder"] = lowFollows ? "follow" : "keep",
        ["curves"] = curveRows,
        ["problems"] = problems,
        ["warnings"] = warnings,
        ["existingStations"] = present,
        ["stations"] = curves.Count == 0 ? new List<Dictionary<string, object?>>() : table.Rows.Select(row => new Dictionary<string, object?>
        {
          ["station"] = Math.Round(row.Station, 4), ["type"] = row.Type, ["curve"] = row.Curve, ["region"] = row.Entry switch { true => "entry", false => "exit", _ => null },
          ["leftLane"] = Math.Round(row.LeftLane, 4), ["rightLane"] = Math.Round(row.RightLane, 4), ["leftShoulder"] = Math.Round(row.LeftShoulder, 4), ["rightShoulder"] = Math.Round(row.RightShoulder, 4),
        }).ToList(),
        ["basis"] = "Rates, transition lengths and formulas are the criteria file's. A radius between two table rows takes the steeper row. Stations are raw (no station equations); slopes are percent, negative down from the crown. An engineer reviews the result.",
      };
      if (dryRun) return result;

      if (problems.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Nothing was changed. {string.Join(" ", problems)} Give curves to calculate only some of them, or other values.");
      }

      if (curves.Count == 0)
      {
        CivilExecution.MarkRunKeptNothing();
        result["note"] = "No curve needs superelevation, so nothing was written.";
        return result;
      }

      if (present > 0 && !replace)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Alignment '{alignmentName}' already has superelevation ({present} critical stations). Nothing was changed. Ask the user, then give replaceExisting=true: it removes all of it, on every curve, before writing the new stations.");
      }

      CivilObjectUtils.RequireOwnGeometry(alignment);
      alignment.UpgradeOpen();
      for (var index = stations.Count - 1; index >= 0; index--)
      {
        if (!IsAlignmentEnd(stations[index].StationType)) stations.RemoveAt(index);
      }

      // All stations first: Civil 3D finds the alignment's own two ends only once there is another one (seen live 2026-12-30).
      var arcOf = curves.ToDictionary(curve => curve.Number);
      foreach (var row in table.Rows)
      {
        if (row is not { Entry: { } entry, Curve: { } number }) continue;
        try
        {
          AddStation(stations, row.Station, Enum.Parse<SuperelevationCriticalStationType>(row.Type),
            entry ? SuperelevationAttainmentRegionType.BeginingAttainmentRegion : SuperelevationAttainmentRegionType.EndingAttainmentRegion,
            arcOf[number].Start, arcOf[number].End);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D refused the {row.Type} station at {row.Station:0.###}: {exception.Message} Nothing was changed.");
        }
      }

      foreach (var row in table.Rows)
      {
        try
        {
          var critical = stations.GetCriticalStationAt(row.Station, StationTolerance)
            ?? throw new InvalidOperationException("it isn't there after it was added.");
          foreach (var (segment, percent) in Slopes(row)) critical.SetSlope(segment, percent / 100.0);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D refused the {row.Type} station at {row.Station:0.###}: {exception.Message} Nothing was changed.");
        }
      }

      // Read back what the corridor will use, at every station, before the write is kept.
      foreach (var row in table.Rows)
      {
        foreach (var (segment, percent) in Slopes(row))
        {
          var there = alignment.GetCrossSlopeAtStation(row.Station, segment, false) * 100;
          if (Math.Abs(there - percent) > 0.01)
          {
            throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D gives {there:0.###} % for {segment} at station {row.Station:0.###} where {percent:0.###} % was written. Nothing was changed.");
          }
        }
      }

      result["written"] = true;
      result["replacedStations"] = present;
      result["note"] = "Rebuild the corridors on this alignment to see it in their sections.";
      return result;
    }

    return dryRun
      ? CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) => Calculate(database, civilDoc, transaction))
      : CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) => Calculate(database, civilDoc, transaction));
  }

  private const double StationTolerance = 0.001;

  /// <summary>AASHTO's tables give transition lengths to the whole foot or metre, so half of one short is as the table has it.</summary>
  private const double LengthRounding = 0.5;

  /// <summary>
  /// Adds a critical station to the curve from <paramref name="start"/> to <paramref name="end"/>. Civil 3D gives a new
  /// station to the last curve that starts before it, so one ahead of its own curve went to the curve before; it stays
  /// with its curve when it is added inside it and then moved out (both seen live 2026-12-30).
  /// </summary>
  private static void AddStation(SuperelevationCriticalStationCollection stations, double station, SuperelevationCriticalStationType type,
    SuperelevationAttainmentRegionType region, double start, double end)
  {
    if (end - start < SuperelevationMath.Tolerance || (station > start + SuperelevationMath.Tolerance && station < end - SuperelevationMath.Tolerance))
    {
      stations.Add(station, type, region);
      return;
    }

    var spot = (start + end) / 2;
    for (var tries = 0; tries < 400 && stations.IsCriticalStation(spot, StationTolerance * 2); tries++) spot += (end - start) / 1000;
    stations.Add(spot, type, region);
    stations.GetCriticalStationAt(spot, StationTolerance).Station = station;
  }

  private static bool IsAlignmentEnd(SuperelevationCriticalStationType type) =>
    type is SuperelevationCriticalStationType.BeginAlignment or SuperelevationCriticalStationType.EndAlignment;

  /// <summary>An undivided road's four parts are Civil 3D's outside lanes and shoulders.</summary>
  private static (SuperelevationCrossSegmentType Segment, double Percent)[] Slopes(SuperelevationMath.Row row) =>
  [
    (SuperelevationCrossSegmentType.LeftOutLaneCrossSlope, row.LeftLane), (SuperelevationCrossSegmentType.RightOutLaneCrossSlope, row.RightLane),
    (SuperelevationCrossSegmentType.LeftOutShoulderCrossSlope, row.LeftShoulder), (SuperelevationCrossSegmentType.RightOutShoulderCrossSlope, row.RightShoulder),
  ];

  /// <summary>The alignment's arcs in station order, each with the length of the spiral touching it at either end (0: none).</summary>
  private static List<(int Number, AlignmentSubEntityArc Arc, double SpiralIn, double SpiralOut)> ReadArcs(Alignment alignment)
  {
    var pieces = new List<AlignmentSubEntity>();
    for (var index = 0; index < alignment.Entities.Count; index++)
    {
      var entity = alignment.Entities.GetEntityByOrder(index);
      for (var part = 0; part < entity.SubEntityCount; part++) pieces.Add(entity[part]);
    }

    double Spiral(int index) => index >= 0 && index < pieces.Count && pieces[index] is AlignmentSubEntitySpiral spiral ? spiral.Length : 0;
    return pieces.Select((piece, index) => (piece, index)).Where(item => item.piece is AlignmentSubEntityArc)
      .Select((item, order) => (order + 1, (AlignmentSubEntityArc)item.piece, Spiral(item.index - 1), Spiral(item.index + 1))).ToList();
  }

  /// <summary>The highest design speed the alignment has along a curve. CIVIL3D.INVALID_INPUT when it has none there.</summary>
  private static double SpeedFor(Alignment alignment, double start, double end)
  {
    var speeds = alignment.DesignSpeeds.Select(speed => (speed.Station, speed.Value)).OrderBy(speed => speed.Station).ToList();
    var along = speeds.Where(speed => speed.Station > start && speed.Station < end).Concat(speeds.Where(speed => speed.Station <= start).TakeLast(1)).ToList();
    return along.Count > 0 ? along.Max(speed => speed.Value)
      : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "The alignment has no design speed there: ask the user for it and give designSpeed (mph in a feet drawing, km/h in a metres one).");
  }

  /// <summary>
  /// The design criteria file: the one named (a path, or just the name of an installed one), else the alignment's own. One
  /// in the other units is refused, as is a drawing in neither feet nor metres. CIVIL3D.INVALID_INPUT lists what is
  /// installed when none is named or found.
  /// </summary>
  private static (string File, SuperelevationCriteria Criteria) ReadCriteria(Alignment alignment, string? given, string units)
  {
    if (units is not ("feet" or "meters"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Superelevation is worked out in feet or metres; this drawing's units are neither.");
    }

    var folder = units == "feet" ? "Imperial" : "Metric";
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", "C3D 2027");
    var every = !Directory.Exists(data) ? [] : Directory.GetDirectories(data)
      .SelectMany(language => new[] { folder, folder == "Imperial" ? "Metric" : "Imperial" }, (language, kind) => Path.Combine(language, "Data", "Corridor Design Standards", kind)).Where(Directory.Exists)
      .SelectMany(place => Directory.GetFiles(place, "*Roadway*.xml")).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToList();
    var installed = every.Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == folder).ToList();
    var name = string.IsNullOrWhiteSpace(given) ? alignment.CriteriaFileName : given;
    string Installed() => $"Installed: {(installed.Count == 0 ? "none found" : string.Join("; ", installed.Select(Path.GetFileName)))}.";
    if (string.IsNullOrWhiteSpace(name))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"The alignment names no design criteria file: ask the user which one the project uses and give criteriaFile. {Installed()}");
    }

    // An installed one, by name or full path; any other file only from where the plugin may read.
    var path = every.FirstOrDefault(file => file.Equals(name, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).Equals(name, StringComparison.OrdinalIgnoreCase))
      ?? (Path.GetFileName(name) != name ? FileBoundary.ResolveReferencePath(name, ".xml")
        : throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No installed {folder.ToLowerInvariant()} design criteria file is called '{name}'; give its full path. {Installed()}"));
    using var reader = File.OpenText(path);
    var criteria = SuperelevationCriteria.Parse(reader);
    if (criteria.Imperial != (units == "feet"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{Path.GetFileName(path)}' is in {(criteria.Imperial ? "feet and mph" : "metres and km/h")}, but the drawing is in {units}. {Installed()}");
    }

    return (path, criteria);
  }

  /// <summary>A name the file offers: the one given, or the only one there is (never with <paramref name="always"/>, for a choice
  /// that is the engineer's). CIVIL3D.INVALID_INPUT lists them otherwise.</summary>
  private static string Choose(JsonObject? parameters, string name, IReadOnlyList<string> offered, string file, bool always = false)
  {
    var given = PluginRuntime.GetOptionalString(parameters, name)?.Trim();
    var found = string.IsNullOrEmpty(given) ? (offered.Count == 1 && !always ? offered[0] : null) : offered.FirstOrDefault(item => item.Equals(given, StringComparison.OrdinalIgnoreCase));
    return found ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
      $"{(string.IsNullOrEmpty(given) ? $"Ask the user which {name} the project uses and give it" : $"There is no {name} '{given}'")}. {Path.GetFileName(file)} has: {(offered.Count == 0 ? "none that fits a crowned road" : string.Join("; ", offered))}.");
  }

  private static double Percent(JsonObject? parameters, string name, double otherwise, double least, double most)
  {
    var value = PluginRuntime.GetOptionalDouble(parameters, name) is { } given ? (least > 0 ? Math.Abs(given) : given) : otherwise;
    return value >= least && value <= most ? value
      : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} {value} is out of range: give it in percent, {least} to {most}.");
  }

  private static bool Either(JsonObject? parameters, string name, string yes, string no) =>
    PluginRuntime.GetOptionalString(parameters, name)?.Trim().ToLowerInvariant() switch
    {
      null or "" => true,
      var given when given == yes => true,
      var given when given == no => false,
      var given => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} '{given}' must be {yes} or {no}."),
    };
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
          if (region is not { } attainment)
          {
            stations.Add(station, stationType);
          }
          else
          {
            var entering = attainment == SuperelevationAttainmentRegionType.BeginingAttainmentRegion;
            var curves = alignment.SuperelevationCurves.Cast<SuperelevationCurve>().OrderBy(curve => curve.StartStation).ToList();
            var own = entering ? curves.FirstOrDefault(curve => curve.EndStation > station) : curves.LastOrDefault(curve => curve.StartStation < station);
            AddStation(stations, station, stationType, attainment, own?.StartStation ?? station, own?.EndStation ?? station);
          }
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
  /// without the stations a check needs is listed in <c>notChecked</c>, never passed. An alignment whose superelevation
  /// was never calculated lists every curve with 0 slopes, which passed the maximum check as a design (2026-12-29):
  /// refused as not calculated. The length checks need only the table already there (idea from the review of
  /// arihov/civil3d-mcp-bridge, MIT). CIVIL3D.INVALID_INPUT (nothing to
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
          $"Alignment '{alignmentName}' has no calculated superelevation to check: nothing was checked, which is not a pass. Calculate it first (civil3d_superelevation action=calculate, or Calculate/Edit Superelevation in Civil 3D).");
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

            if (checkRunoffLength && runoff < required - LengthRounding)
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
                if (runout < requiredRunout - LengthRounding)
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
        ["basis"] = checkRunoffLength || checkAttainmentLength ? DesignMath.AashtoBasis + " Runoff L_r = w n1 e_d b_w / Δ (Eq. 3-23), tangent runout L_t = (e_NC / e_d) L_r (Eq. 3-24), to the nearest whole foot or metre as in its tables." : null,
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
