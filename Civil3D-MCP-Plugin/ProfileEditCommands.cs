// Profile editing and profile view handlers for civil3d_profile (src/tools/domains/profileDomain.ts); pipeDomain.ts's
// automate_profile_view also calls profileViewCreate.
// JSON-RPC methods: profileAddPvi, profileAddPvis, profileDeletePvi, profileAddCurve, profileSetGrade, profileViewCreate,
// profileViewBandSet (writes, CivilExecution.WriteAsync: command context, document lock, one transaction, one undo
// step); profileGetElevation (same as ProfileCommands.getProfileElevation) and profileCheckKValues (reads,
// CivilExecution.ReadAsync: main thread, no undo step). MinimumK (AASHTO K tables) and DrawingLengthUnits (the drawing's
// length unit, converted by SightMath) are also used by SightDistanceCommands. Entity indexes are by station, as
// ProfileCommands.EntitiesByStation numbers them for getProfile. Alignments and profiles are found by name through
// CivilObjectUtils, styles through LookupUtils. Curve properties in the K check are read late-bound through
// CivilObjectUtils. No file access.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;

namespace Civil3DMcpPlugin;

/// <summary>
/// Editing commands for Civil 3D vertical profiles and profile views:
/// add_pvi, delete_pvi, add_curve, set_grade, get_elevation,
/// check_k_values, profile_view_create, profile_view_band_set.
/// </summary>
public static class ProfileEditCommands
{
  // ─── profileAddPvi ────────────────────────────────────────────────────────

  /// <summary>
  /// profileAddPvi (changes the drawing, one undo step): adds a PVI at <c>station</c> and <c>elevation</c> to profile
  /// <c>profileName</c> of <c>alignmentName</c> (all required). A station before the profile's first PVI is added by
  /// prepending a fixed tangent to it (Civil 3D's AddPVI refuses those). Returns the values, success, and a note for
  /// the first PVI of an empty profile (it shows once a second one makes a tangent). Throws
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown alignment or profile, CIVIL3D.INVALID_INPUT for a station off the
  /// alignment or one Civil 3D refuses, CIVIL3D.CONFLICT when a PVI is already within 0.001 of the station.
  /// </summary>
  public static Task<object?> AddPviAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var elevation = PluginRuntime.GetRequiredDouble(parameters, "elevation");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(profile);

      // Civil 3D says only "Value does not fall within the expected range" for all of these.
      AlignmentCommands.RequireStation(alignment, station);
      foreach (var (pviStation, pviElevation) in PviPoints(profile))
      {
        if (Math.Abs(pviStation - station) < 0.001)
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Profile '{profile.Name}' already has a PVI at station {pviStation}, elevation {pviElevation}.");
        }
      }

      var hasGeometry = profile.Entities.Count > 0;
      string? note = null;
      try
      {
        if (hasGeometry && station < profile.StartingStation)
        {
          // AddPVI only inserts between or after PVIs; a tangent to the first PVI extends the profile backwards.
          profile.Entities.AddFixedTangent(
            new Point2d(station, elevation),
            new Point2d(profile.StartingStation, profile.ElevationAt(profile.StartingStation)));
        }
        else
        {
          profile.PVIs.AddPVI(station, elevation);
          if (!hasGeometry && profile.Entities.Count == 0)
          {
            note = "This is the profile's first PVI: Civil 3D keeps it but lists it (and draws the profile) only once a second PVI makes a tangent.";
          }
        }
      }
      catch (ArgumentException exception)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Civil 3D refused a PVI at station {station}, elevation {elevation} on profile '{profile.Name}' ({exception.Message}). "
          + $"The profile runs from {profile.StartingStation} to {profile.EndingStation}; a PVI may already be at that station.");
      }

      if (note == null)
      {
        // A lone first PVI isn't listed until a second one exists, so only a profile with geometry can be checked.
        PostCommitVerification.ExpectFact<Profile>(profile.ObjectId, $"PVI at station {station}, elevation {elevation}",
          p => PviPoints(p).Any(point => Math.Abs(point.Station - station) < 0.001 && Math.Abs(point.Elevation - elevation) < 0.001));
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["station"] = station,
        ["elevation"] = elevation,
        ["success"] = true,
        ["note"] = note,
      };
    });
  }

  // ─── profileAddPvis ───────────────────────────────────────────────────────

  /// <summary>
  /// profileAddPvis (changes the drawing, one undo step): adds every row of <c>pvis</c> [{station, elevation,
  /// curveLength?}] to profile <c>profileName</c> of <c>alignmentName</c>, then a symmetric parabola of
  /// <c>curveLength</c> at each row that has one (idea from Jjo37/new-acad). Every row is checked before anything is
  /// added (StationMath.PviBatchProblems: stations on the alignment, no two PVIs together, curves only at interior PVIs
  /// and not overlapping), so a bad row changes nothing. Stations before the profile's start are added by prepending a
  /// tangent, as profileAddPvi does. Returns the PVIs and curves added and the profile's new ends; verified after the
  /// commit. CIVIL3D.INVALID_INPUT lists every problem; CIVIL3D.API_ERROR when Civil 3D still refuses a curve (an
  /// existing curve next to it, for example), which rolls the whole batch back.
  /// </summary>
  public static Task<object?> AddPvisAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    if (PluginRuntime.GetParameter(parameters, "pvis") is not JsonArray rowsNode || rowsNode.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "pvis is required: an array of {station, elevation, curveLength?}.");
    }

    var rows = new List<(double Station, double Elevation, double? CurveLength)>();
    for (var index = 0; index < rowsNode.Count; index++)
    {
      if (rowsNode[index] is not JsonObject row
          || row["station"] is not JsonValue stationValue || !stationValue.TryGetValue<double>(out var station)
          || row["elevation"] is not JsonValue elevationValue || !elevationValue.TryGetValue<double>(out var elevation))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"pvis[{index}] needs numeric station and elevation.");
      }

      double? curveLength = row["curveLength"] is JsonValue curveValue && curveValue.TryGetValue<double>(out var length) ? length : null;
      rows.Add((station, elevation, curveLength));
    }

    rows = rows.OrderBy(row => row.Station).ToList();
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(profile);

      var problems = new List<string>();
      foreach (var row in rows)
      {
        if (row.Station < alignment.StartingStation - 1e-6 || row.Station > alignment.EndingStation + 1e-6)
        {
          problems.Add($"Station {row.Station} is off alignment '{alignment.Name}' ({alignment.StartingStation} to {alignment.EndingStation}).");
        }
      }

      problems.AddRange(StationMath.PviBatchProblems(
        PviPoints(profile).Select(point => point.Station).ToList(),
        rows.Select(row => (row.Station, row.CurveLength)).ToList()));
      if (problems.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Nothing was added: " + string.Join(" ", problems));
      }

      foreach (var (station, elevation, _) in rows)
      {
        try
        {
          if (profile.Entities.Count > 0 && station < profile.StartingStation)
          {
            profile.Entities.AddFixedTangent(new Point2d(station, elevation), new Point2d(profile.StartingStation, profile.ElevationAt(profile.StartingStation)));
          }
          else
          {
            profile.PVIs.AddPVI(station, elevation);
          }
        }
        catch (ArgumentException exception)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Civil 3D refused the PVI at station {station}, elevation {elevation} ({exception.Message}); nothing was added.");
        }
      }

      var curves = new List<Dictionary<string, object?>>();
      foreach (var (station, _, curveLength) in rows)
      {
        if (curveLength is not { } length) continue;
        var pvi = FindPviNearStation(profile.PVIs, station)
          ?? throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"The PVI just added at station {station} wasn't found for its curve; nothing was added.");
        try
        {
          profile.Entities.AddFreeSymmetricParabolaByPVIAndCurveLength(pvi, length);
        }
        catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or ArgumentException)
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
            $"Civil 3D refused the {length} curve at station {station} ({exception.Message}); check curves already on the profile next to it. Nothing was added.");
        }

        curves.Add(new Dictionary<string, object?> { ["station"] = station, ["length"] = length });
      }

      // The saved profile's PVIs are read once for all the rows, not once per row.
      List<(double Station, double Elevation)>? saved = null;
      foreach (var (station, elevation, _) in rows)
      {
        PostCommitVerification.ExpectFact<Profile>(profile.ObjectId, $"PVI at station {station}, elevation {elevation}",
          p => (saved ??= PviPoints(p)).Any(point => Math.Abs(point.Station - station) < 0.001 && Math.Abs(point.Elevation - elevation) < 0.001));
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["pvisAdded"] = rows.Count,
        ["curvesAdded"] = curves,
        ["startStation"] = profile.Entities.Count > 0 ? profile.StartingStation : null,
        ["endStation"] = profile.Entities.Count > 0 ? profile.EndingStation : null,
        ["success"] = true,
      };
    });
  }

  /// <summary>
  /// The profile's PVIs as (station, elevation): <c>Profile.PVIs</c> plus the two ends of its geometry. Right after a
  /// change made in an earlier request the PVIs collection can lag behind (the PVI at the start was missing), while
  /// the entities are current; interior entity ends are left out, since a curve's ends (BVC/EVC) aren't PVIs.
  /// Also includes a lone first PVI, which has no entity yet.
  /// </summary>
  private static List<(double Station, double Elevation)> PviPoints(Profile profile)
  {
    var points = new List<(double Station, double Elevation)>();
    void Add(double station, double elevation)
    {
      if (!points.Any(point => Math.Abs(point.Station - station) < 0.001))
      {
        points.Add((station, elevation));
      }
    }

    var entities = profile.Entities.Cast<ProfileEntity>().OrderBy(entity => entity.StartStation).ToList();
    if (entities.Count > 0)
    {
      Add(entities[0].StartStation, entities[0].StartElevation);
      Add(entities[^1].EndStation, entities[^1].EndElevation);
    }

    foreach (ProfilePVI pvi in profile.PVIs)
    {
      Add(pvi.RawStation, pvi.Elevation);
    }

    return points;
  }

  // ─── profileDeletePvi ─────────────────────────────────────────────────────

  /// <summary>profileDeletePvi (changes the drawing, one undo step): removes the PVI within 1 unit of
  /// <c>station</c> (with <c>alignmentName</c> and <c>profileName</c>, all required). Throws CIVIL3D.OBJECT_NOT_FOUND
  /// for an unknown alignment or profile, or when no PVI is that close (naming the nearest).</summary>
  public static Task<object?> DeletePviAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(profile);

      var targetPvi = FindPviNearStation(profile.PVIs, station)
        ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No PVI found near station {station} in profile '{profileName}'.");
      profile.PVIs.RemoveAt(targetPvi.RawStation, targetPvi.Elevation);

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["station"] = station,
        ["success"] = true,
      };
    });
  }

  // ─── profileAddCurve ──────────────────────────────────────────────────────

  /// <summary>profileAddCurve (changes the drawing, one undo step): adds a free symmetric parabola of
  /// <c>length</c> at the PVI within 1 unit of <c>pviStation</c> (with <c>alignmentName</c>, <c>profileName</c>; all
  /// required). <c>curveType</c> other than symmetric_parabola (the default) and a length that isn't positive are
  /// refused with CIVIL3D.INVALID_INPUT. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown alignment, profile or PVI,
  /// CIVIL3D.API_ERROR when Civil 3D can't fit the curve.</summary>
  public static Task<object?> AddCurveAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var pviStation = PluginRuntime.GetRequiredDouble(parameters, "pviStation");
    var length = PluginRuntime.GetRequiredDouble(parameters, "length");
    var curveType = PluginRuntime.GetOptionalString(parameters, "curveType") ?? "symmetric_parabola";
    if (!(length > 0) || double.IsInfinity(length))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"length must be a positive curve length in drawing units, not {length}.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(profile);

      if (!string.Equals(curveType, "symmetric_parabola", StringComparison.OrdinalIgnoreCase))
      {
        // 2026-12-03 review: a value the caller can change is INVALID_INPUT, not API_ERROR.
        throw new JsonRpcDispatchException(
          "CIVIL3D.INVALID_INPUT",
          $"Curve type '{curveType}' is not implemented. Civil 3D's typed API path currently supports symmetric_parabola only.");
      }

      var targetPvi = FindPviNearStation(profile.PVIs, pviStation);
      if (targetPvi == null)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.OBJECT_NOT_FOUND",
          $"No PVI found near station {pviStation} in profile '{profileName}'.");
      }

      // 2026-12-03 review: Civil 3D's refusal (a curve already at the PVI, a length that overlaps the next curve or
      // runs past a profile end, the first or last PVI) came back as an internal error.
      try
      {
        profile.Entities.AddFreeSymmetricParabolaByPVIAndCurveLength(targetPvi, length);
      }
      catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or ArgumentException or InvalidOperationException)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.API_ERROR",
          $"Civil 3D could not add a {length} long curve at the PVI at station {targetPvi.RawStation} of profile '{profile.Name}' ({exception.Message}). " +
          "Check that the PVI is an interior one with no curve on it already, and that the curve fits between its neighbouring PVIs and curves (try a shorter length). Nothing was changed.");
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["pviStation"] = pviStation,
        ["curveLength"] = length,
        ["curveType"] = curveType,
        ["success"] = true,
      };
    });
  }

  // ─── profileSetGrade ──────────────────────────────────────────────────────

  /// <summary>
  /// profileSetGrade (changes the drawing, one undo step): gives tangent <c>entityIndex</c> of the profile the
  /// <c>grade</c> (a fraction, 0.02 = 2%) by moving the elevation of the PVI at its down-station end; the next
  /// tangent's grade changes with it. All of <c>alignmentName</c>, <c>profileName</c>, <c>entityIndex</c>,
  /// <c>grade</c> are required. The index counts the entities by station, as getProfile numbers them
  /// (ProfileCommands.EntitiesByStation), not in Civil 3D's own order. Returns the PVI station and its previous and new elevation. Throws CIVIL3D.INVALID_INPUT for a grade above 1 in
  /// size, an index out of range or an entity that is a curve, CIVIL3D.API_ERROR when no PVIs are found at its ends.
  /// </summary>
  public static Task<object?> SetGradeAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var entityIndex = PluginRuntime.GetRequiredInt(parameters, "entityIndex"); // 2026-12-03 review: a whole number, not a truncated double
    var grade = PluginRuntime.GetRequiredDouble(parameters, "grade");

    if (Math.Abs(grade) > 1)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Grade is a fraction, as get shows it: 2% is 0.02, not {grade}.");
    }

    // A tangent's grade can't be set directly (Civil 3D keeps it read-only): it comes from the PVIs at its ends, so the
    // PVI up station stays and the one down station moves. The next tangent's grade changes with it.
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(profile);
      var entities = ProfileCommands.EntitiesByStation(profile);
      if (entityIndex < 0 || entityIndex >= entities.Count)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Entity index {entityIndex} is out of range: profile '{profile.Name}' has {entities.Count} entities.");
      }

      if (entities[entityIndex] is not ProfileTangent tangent)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Entity {entityIndex} of profile '{profile.Name}' is a curve: a grade belongs to a tangent.");
      }

      var pvis = profile.PVIs.Cast<ProfilePVI>().OrderBy(pvi => pvi.RawStation).ToList();
      var before = pvis.LastOrDefault(pvi => pvi.RawStation <= tangent.StartStation + 0.001);
      var after = pvis.FirstOrDefault(pvi => pvi.RawStation >= tangent.EndStation - 0.001);
      if (before == null || after == null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"No PVIs found at the ends of entity {entityIndex} of profile '{profile.Name}'.");
      }

      var previousElevation = after.Elevation;
      var elevation = before.Elevation + grade * (after.RawStation - before.RawStation);
      after.Elevation = elevation;
      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["entityIndex"] = entityIndex,
        ["grade"] = grade,
        ["pviStation"] = after.RawStation,
        ["previousElevation"] = previousElevation,
        ["elevation"] = elevation,
        ["success"] = true,
      };
    });
  }

  // ─── profileGetElevation ──────────────────────────────────────────────────

  /// <summary>
  /// profileGetElevation: the same read as ProfileCommands.GetProfileElevationAsync (getProfileElevation), with the
  /// same parameters, answer and errors, under its own method name for the profile editing actions.
  /// </summary>
  public static Task<object?> GetElevationAsync(JsonObject? parameters)
  {
    return ProfileCommands.GetProfileElevationAsync(parameters);
  }

  // ─── profileCheckKValues ──────────────────────────────────────────────────

  /// <summary>
  /// profileCheckKValues (read-only): for each vertical curve of the profile, K = length / |grade change in %| against
  /// the AASHTO stopping-sight-distance minimum for <c>designSpeed</c>: km/h and the metric table in a metric drawing
  /// (metres, millimetres, centimetres...), else mph and the feet table, the minimum converted to the drawing's length
  /// units (<see cref="DrawingLengthUnits"/>). <c>alignmentName</c>, <c>profileName</c>, <c>designSpeed</c> required;
  /// a speed that isn't positive is CIVIL3D.INVALID_INPUT. Returns the minimums, one row per curve (sag when the grade
  /// rises, else crest; <c>entityIndex</c> numbered by station as getProfile shows it), allPass and, for a speed off the
  /// end of AASHTO's table, a <c>note</c>. Throws
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown alignment or profile.
  /// </summary>
  public static Task<object?> CheckKValuesAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var designSpeed = PluginRuntime.GetRequiredDouble(parameters, "designSpeed");
    if (!(designSpeed > 0) || double.IsInfinity(designSpeed))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"designSpeed must be a positive number (mph in a foot drawing, km/h in a metric one), not {designSpeed}.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForRead);

      // K is length per percent of grade change, so the table follows the drawing's units: mph and the feet table, or
      // km/h and the metre table, then converted to the drawing's own length unit (13 m/% is 13000 in millimetres).
      // Both are stopping sight distance values (AASHTO Green Book 2011, Exhibits 3-72 and 3-75).
      var units = DrawingLengthUnits(database, civilDoc);
      var metric = units.Metric;
      var (tableSag, tableCrest) = MinimumK(designSpeed, metric);
      var kSagMin = SightMath.KInDrawingUnits(tableSag, metric, units.PerMetre);
      var kCrestMin = SightMath.KInDrawingUnits(tableCrest, metric, units.PerMetre);

      var results = new List<Dictionary<string, object?>>();
      var index = 0;
      foreach (var entity in ProfileCommands.EntitiesByStation(profile))
      {
        var entityType = entity?.GetType().Name ?? string.Empty;
        var isCurve = entityType.ToLowerInvariant().Contains("parabola")
          || entityType.ToLowerInvariant().Contains("circular")
          || entityType.ToLowerInvariant().Contains("curve");
        if (!isCurve)
        {
          index++;
          continue;
        }

        var curveLength = CivilObjectUtils.GetPropertyValue<double?>(entity, "Length") ?? 0;
        var gradeIn = CivilObjectUtils.GetPropertyValue<double?>(entity, "GradeIn")
          ?? CivilObjectUtils.GetPropertyValue<double?>(entity, "StartGrade") ?? 0;
        var gradeOut = CivilObjectUtils.GetPropertyValue<double?>(entity, "GradeOut")
          ?? CivilObjectUtils.GetPropertyValue<double?>(entity, "EndGrade") ?? 0;
        // Civil 3D gives grades as ratios (0.02 = 2%); K is per percent.
        var algebraicDiff = Math.Abs(gradeOut - gradeIn) * 100;
        var kValue = algebraicDiff > 1e-10 ? curveLength / algebraicDiff : double.PositiveInfinity;

        var isSag = gradeOut > gradeIn;
        var requiredK = isSag ? kSagMin : kCrestMin;
        var passes = SightMath.MeetsK(kValue, requiredK);

        results.Add(new Dictionary<string, object?>
        {
          ["entityIndex"] = index,
          ["curveType"] = isSag ? "sag" : "crest",
          ["curveLength"] = curveLength,
          ["gradeIn"] = gradeIn,
          ["gradeOut"] = gradeOut,
          ["algebraicDifference"] = algebraicDiff,
          ["kValue"] = double.IsPositiveInfinity(kValue) ? null : (object?)kValue,
          ["requiredK"] = requiredK,
          ["passes"] = passes,
        });
        index++;
      }

      // Null with no curves: there was nothing to pass or fail (it read "All 0 vertical curve(s) meet minimum K").
      bool? allPass = results.Count == 0 ? null : results.All(r => (bool)(r["passes"] ?? false));
      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["designSpeed"] = designSpeed,
        ["designSpeedUnits"] = metric ? "km/h" : "mph",
        ["drawingUnits"] = units.Name,
        ["kUnits"] = units.PerMetre == null
          ? $"{(metric ? "metres" : "feet")} per percent (the drawing's units are not set, so not converted)"
          : $"{units.Name} per percent",
        ["kSagMinimum"] = kSagMin,
        ["kCrestMinimum"] = kCrestMin,
        ["curves"] = results,
        ["allPass"] = allPass,
        ["summary"] = allPass == null
          ? "This profile has no vertical curves, so there was no K to check."
          : allPass == true
          ? $"All {results.Count} vertical curve(s) meet minimum K values for {designSpeed} design speed."
          : $"{results.Count(r => !(bool)(r["passes"] ?? false))} of {results.Count} curve(s) fail minimum K value requirements.",
        ["note"] = MinimumKNote(designSpeed, metric),
      };
    });
  }

  // ─── profileViewCreate ────────────────────────────────────────────────────

  /// <summary>
  /// profileViewCreate (changes the drawing, one undo step): a profile view <c>profileViewName</c> of
  /// <c>alignmentName</c> at <c>insertX</c>/<c>insertY</c> (all required), with optional <c>style</c>,
  /// <c>bandSet</c> and <c>layer</c> (defaults: the drawing's Civil 3D settings, as LookupUtils gives them; for the
  /// band set its default, else the first). Its bands get their profiles and labels (<see cref="ProfileViewBands"/>;
  /// <c>bandGroundProfile</c> / <c>bandDesignProfile</c> name them). Returns profileViewName, handle, alignmentName, the
  /// insertion point and the bands. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown alignment, style, band set, profile
  /// or layer, CIVIL3D.INVALID_INPUT when no band set is named and the drawing has none.
  /// </summary>
  public static Task<object?> ProfileViewCreateAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileViewName = PluginRuntime.GetRequiredString(parameters, "profileViewName");
    var insertX = PluginRuntime.GetRequiredDouble(parameters, "insertX");
    var insertY = PluginRuntime.GetRequiredDouble(parameters, "insertY");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var insertionPoint = new Point3d(insertX, insertY, 0);

      var styleId = LookupUtils.GetProfileViewStyleId(
        civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "style"));
      var bandSetName = PluginRuntime.GetOptionalString(parameters, "bandSet");
      // With no band set named, the drawing's default one (else its first); a drawing with none can't make a
      // profile view this way.
      var bandSetId = string.IsNullOrWhiteSpace(bandSetName)
        ? LookupUtils.GetDefaultProfileViewBandSetId(civilDoc, transaction)
        : LookupUtils.GetProfileViewBandSetId(civilDoc, transaction, bandSetName);
      if (bandSetId.IsNull)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.INVALID_INPUT",
          "The drawing has no profile view band set styles, so no band set could be chosen. Import or create a band set style (e.g. from the drawing's template) and pass its name as bandSet.");
      }

      // Read before creating, so an unknown layer is refused before anything is made. ProfileView.Create itself
      // puts the view on the current layer, not the drawing's profile view layer.
      var layerId = LookupUtils.GetObjectLayerId(
        civilDoc, database, transaction, PluginRuntime.GetOptionalString(parameters, "layer"), SettingsObjectLayerType.ProfileView);
      var pvId = ProfileView.Create(alignment.ObjectId, insertionPoint, profileViewName, bandSetId, styleId);
      var profileView = CivilObjectUtils.GetRequiredObject<ProfileView>(transaction, pvId, OpenMode.ForWrite);
      CivilObjectUtils.RequireAskedName(profileView, profileViewName, "profile view");
      profileView.LayerId = layerId;
      var (bands, bandNote) = ProfileViewBands.Fill(transaction, profileView, bandSetId,
        PluginRuntime.GetOptionalString(parameters, "bandGroundProfile"), PluginRuntime.GetOptionalString(parameters, "bandDesignProfile"));

      return new Dictionary<string, object?>
      {
        ["profileViewName"] = profileView.Name,
        ["handle"] = CivilObjectUtils.GetHandle(profileView),
        ["alignmentName"] = alignment.Name,
        ["insertX"] = insertX,
        ["insertY"] = insertY,
        ["bands"] = bands,
        ["bandNote"] = bandNote,
        ["success"] = true,
      };
    });
  }

  // ─── profileViewBandSet ───────────────────────────────────────────────────

  /// <summary>profileViewBandSet (changes the drawing, one undo step): imports band set style <c>bandSetName</c> into
  /// the model-space profile view <c>profileViewName</c> (both required) and gives its bands their profiles and labels
  /// (<see cref="ProfileViewBands"/>; <c>bandGroundProfile</c> / <c>bandDesignProfile</c> name them). Returns the bands.
  /// Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown view, band set or profile.</summary>
  public static Task<object?> ProfileViewBandSetAsync(JsonObject? parameters)
  {
    var profileViewName = PluginRuntime.GetRequiredString(parameters, "profileViewName");
    var bandSetName = PluginRuntime.GetRequiredString(parameters, "bandSetName");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var profileView = FindProfileViewByName(civilDoc, transaction, profileViewName);
      var writeView = CivilObjectUtils.GetRequiredObject<ProfileView>(
        transaction, profileView.ObjectId, OpenMode.ForWrite);

      var bandSetId = LookupUtils.GetProfileViewBandSetId(civilDoc, transaction, bandSetName);

      writeView.Bands.ImportBandSetStyle(bandSetId);
      var (bands, bandNote) = ProfileViewBands.Fill(transaction, writeView, bandSetId,
        PluginRuntime.GetOptionalString(parameters, "bandGroundProfile"), PluginRuntime.GetOptionalString(parameters, "bandDesignProfile"));

      return new Dictionary<string, object?>
      {
        ["profileViewName"] = profileView.Name,
        ["bandSetName"] = bandSetName,
        ["bands"] = bands,
        ["bandNote"] = bandNote,
        ["success"] = true,
      };
    });
  }

  // ─── Private helpers ─────────────────────────────────────────────────────

  /// <summary>The profile view named <paramref name="name"/> (ignoring case) in model space, open for read;
  /// CIVIL3D.OBJECT_NOT_FOUND otherwise.</summary>
  internal static ProfileView FindProfileViewByName(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction,
    string name)
  {
    // Profile views live in model space; enumerate all ProfileView objects
    var database = CivilObjectUtils.GetDatabase(civilDoc);
    var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(
      transaction, database.BlockTableId, OpenMode.ForRead);
    var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(
      transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForRead);

    // 2026-12-03 review: the class is checked on the id, so only profile views are opened (it opened every entity).
    var profileViewClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(ProfileView));
    foreach (ObjectId objectId in modelSpace)
    {
      if (!objectId.ObjectClass.IsDerivedFrom(profileViewClass)) continue;
      var obj = transaction.GetObject(objectId, OpenMode.ForRead);
      if (obj is ProfileView pv
        && string.Equals(pv.Name, name, StringComparison.OrdinalIgnoreCase))
      {
        return pv;
      }
    }

    throw LookupUtils.NotFound("Profile view", name,
      LookupUtils.NamesOf(transaction, modelSpace.Cast<ObjectId>().Where(id => id.ObjectClass.IsDerivedFrom(profileViewClass))), "in model space");
  }

  /// <summary>
  /// The PVI at a station, within <see cref="PviTolerance"/> drawing units. Further off is an error, not the nearest
  /// one: "delete the PVI at 500" must not delete the one at 1000. Null only when the profile has no PVIs; throws
  /// CIVIL3D.OBJECT_NOT_FOUND naming the nearest when none is close enough.
  /// </summary>
  private static ProfilePVI? FindPviNearStation(ProfilePVICollection pvis, double targetStation)
  {
    ProfilePVI? closest = null;
    var minDist = double.MaxValue;

    foreach (ProfilePVI pvi in pvis)
    {
      var dist = Math.Abs(pvi.RawStation - targetStation);
      if (dist < minDist)
      {
        minDist = dist;
        closest = pvi;
      }
    }

    if (closest != null && minDist > PviTolerance)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.OBJECT_NOT_FOUND",
        $"No PVI at station {targetStation}: the nearest is at {closest.RawStation}.");
    }

    return closest;
  }

  private const double PviTolerance = 1.0;

  /// <summary>
  /// The drawing's length unit for K and speed checks (also SightDistanceCommands): its name, one metre in it (null
  /// when unknown) and whether it is metric (SightMath.UnitsPerMetre / IsMetricUnits). From
  /// CivilObjectUtils.UnitsName, as the rest of the plugin reads units: Civil 3D's own drawing unit, refined by INSUNITS.
  /// A metric drawing is any metric unit, not only metres.
  /// </summary>
  internal static (string Name, double? PerMetre, bool Metric) DrawingLengthUnits(
    Database database,
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc)
  {
    _ = civilDoc;   // kept for the callers; UnitsName finds the database's Civil 3D document itself
    var name = CivilObjectUtils.UnitsName(database);
    return (name, SightMath.UnitsPerMetre(name), SightMath.IsMetricUnits(name));
  }

  /// <summary>The stopping sight distance K for a design speed: km/h and metres, or mph and feet. Interpolated
  /// between table speeds; below or above the table it takes the first or last row (<see cref="MinimumKNote"/>).</summary>
  internal static (double Sag, double Crest) MinimumK(double designSpeed, bool metric) =>
    LookupKValues(metric ? BuildAashtoKTableMetric() : BuildAashtoKTableImperial(), designSpeed);

  /// <summary>Says that <see cref="MinimumK"/> took the table's first or last row for this speed; null when it is on the table.</summary>
  internal static string? MinimumKNote(double designSpeed, bool metric)
  {
    var table = metric ? BuildAashtoKTableMetric() : BuildAashtoKTableImperial();
    return SightMath.OffTableNote(designSpeed, table[0].speed, table[^1].speed, metric ? "km/h" : "mph", "minimum K");
  }

  /// <summary>AASHTO minimum K for stopping sight distance, metric: (km/h, sag, crest), K in metres per percent.</summary>
  private static List<(double speed, double kSag, double kCrest)> BuildAashtoKTableMetric() =>
  [
    (20, 3, 1),
    (30, 6, 2),
    (40, 9, 4),
    (50, 13, 7),
    (60, 18, 11),
    (70, 23, 17),
    (80, 30, 26),
    (90, 38, 39),
    (100, 45, 52),
    (110, 55, 74),
    (120, 63, 95),
    (130, 73, 124),
  ];

  /// <summary>AASHTO minimum K for stopping sight distance, US customary: (mph, sag, crest), K in feet per percent.</summary>
  private static List<(double speed, double kSag, double kCrest)> BuildAashtoKTableImperial() =>
  [
    (15, 10, 3),
    (20, 17, 7),
    (25, 26, 12),
    (30, 37, 19),
    (35, 49, 29),
    (40, 64, 44),
    (45, 79, 61),
    (50, 96, 84),
    (55, 115, 114),
    (60, 136, 151),
    (65, 157, 193),
    (70, 181, 247),
    (75, 206, 312),
    (80, 231, 384),
  ];

  /// <summary>The row within 0.5 of the speed, else linear interpolation between the rows around it, else the
  /// table's first or last row.</summary>
  private static (double kSag, double kCrest) LookupKValues(
    List<(double speed, double kSag, double kCrest)> table,
    double designSpeed)
  {
    // Find exact match first
    var exact = table.FirstOrDefault(t => Math.Abs(t.speed - designSpeed) < 0.5);
    if (exact != default)
    {
      return (exact.kSag, exact.kCrest);
    }

    // Interpolate between nearest values
    var lower = table.LastOrDefault(t => t.speed <= designSpeed);
    var upper = table.FirstOrDefault(t => t.speed > designSpeed);

    if (lower == default)
    {
      return (table[0].kSag, table[0].kCrest);
    }

    if (upper == default)
    {
      return (table[^1].kSag, table[^1].kCrest);
    }

    var ratio = (designSpeed - lower.speed) / (upper.speed - lower.speed);
    return (
      lower.kSag + ratio * (upper.kSag - lower.kSag),
      lower.kCrest + ratio * (upper.kCrest - lower.kCrest));
  }
}
