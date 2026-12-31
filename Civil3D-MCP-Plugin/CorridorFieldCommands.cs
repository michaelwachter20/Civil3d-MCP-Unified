// CorridorFieldCommands.cs - a corridor's design taken to the field and back, for civil3d_corridor stakeout_list and
// edge_check (src/tools/domains/corridorDomain.ts). JSON-RPC methods: getCorridorStakeout (the points of chosen codes by
// station, as an answer and a CSV) and checkCorridorEdge (survey shots against a design line, across and in height).
// Both only read the drawing, COGO points included; no point is made, moved or changed. A CSV goes through FileBoundary.
// Ideas from the 2026-12-29 review of nezolder/civil3d-mcp-roslyn (MIT); written fresh.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Stakeout lists from a corridor and the check of a built edge against it.</summary>
public static class CorridorFieldCommands
{
  private const int MaxPoints = 50_000;

  /// <summary>
  /// getCorridorStakeout: every point of corridor <c>corridorName</c> with one of the point codes <c>codes</c> (both
  /// required; * and ? allowed), at the stations Civil 3D built, from <c>startStation</c> to <c>endStation</c>:
  /// northing, easting, elevation, code, station and offset from the baseline. <c>baselineName</c> picks a baseline
  /// (default all). <c>interval</c> keeps only stations that are a multiple of it, and lists the ones the corridor has no
  /// section at. <c>outputPath</c> writes them as a CSV (number, northing, easting, elevation, description), numbered
  /// from <c>startNumber</c> (default 1); the numbers are for the file only. <c>limit</c> (default 200) rows in the
  /// answer; the file has them all. CIVIL3D.CONFLICT for an out-of-date corridor.
  /// </summary>
  public static Task<object?> GetCorridorStakeoutAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineName = PluginRuntime.GetOptionalString(parameters, "baselineName");
    var codes = Strings(parameters, "codes");
    var startStation = PluginRuntime.GetOptionalDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetOptionalDouble(parameters, "endStation");
    var interval = PluginRuntime.GetOptionalDouble(parameters, "interval");
    var outputPath = PluginRuntime.GetOptionalString(parameters, "outputPath");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var startNumber = PluginRuntime.GetOptionalInt(parameters, "startNumber") ?? 1;
    var limit = Math.Clamp(PluginRuntime.GetOptionalInt(parameters, "limit") ?? 200, 1, 5000);
    if (interval is <= 0) throw Bad("interval must be above 0.");
    if (outputPath != null) FileBoundary.ResolveExportPath(outputPath, overwrite, ".csv", ".txt");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = BuiltCorridor(civilDoc, transaction, corridorName);
      var matches = codes.Select(Pattern).ToList();
      var seenCodes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
      var rows = new List<(string Baseline, double Station, double Offset, string Code, Point3d Place)>();
      var seen = new HashSet<(long, long, long, string)>();
      var missing = new List<string>();
      var notPlaced = 0;
      var stationNotes = StationNotes(transaction, Baselines(corridor, baselineName));
      foreach (var baseline in Baselines(corridor, baselineName))
      {
        var built = baseline.SortedStations();
        bool Wanted(double station) => (startStation is not { } from || station >= from - 1e-4) && (endStation is not { } to || station <= to + 1e-4)
          && (interval is not { } step || Math.Abs(station / step - Math.Round(station / step)) * step <= 1e-3);
        if (interval is { } every)
        {
          var first = Math.Ceiling(Math.Max(startStation ?? double.MinValue, baseline.StartStation) / every - 1e-9) * every;
          var last = Math.Min(endStation ?? double.MaxValue, baseline.EndStation) + 1e-6;
          if ((last - first) / every > 100_000) throw Bad($"interval {every} gives more than 100,000 stations.");
          for (var k = 0; first + k * every <= last; k++)
          {
            var station = first + k * every;
            if (!built.Any(item => Math.Abs(item - station) <= 1e-3)) missing.Add(station.ToString("0.###", CultureInfo.InvariantCulture));
          }
        }

        foreach (BaselineRegion region in baseline.BaselineRegions)
        {
          // An offset assembly on its own alignment measures from that one, so its points can't be placed from here.
          var ownAlignment = region.OffsetBaselines.Cast<OffsetBaseline>().Any(offset => offset.BaselineType == CorridorBaselineType.OffsetBaseline);
          foreach (var (station, section) in CorridorCommands.RegionSections(baseline, region))
          {
            if (!Wanted(station)) continue;
            foreach (CalculatedPoint point in section().Points)
            {
              var names = point.CorridorCodes.Cast<object>().Select(code => code?.ToString() ?? "").Where(code => code.Length > 0).ToList();
              seenCodes.UnionWith(names);
              var code = names.FirstOrDefault(name => matches.Any(match => match.IsMatch(name)));
              if (code == null) continue;
              var soe = point.StationOffsetElevationToBaseline;
              var place = point.XYZ;
              if (Math.Abs(place.X - soe.X) <= 1e-6)
              {
                if (ownAlignment) { notPlaced++; continue; }
                place = baseline.StationOffsetElevationToXYZ(soe);
              }

              // Where two regions meet both give the point; it is staked once.
              if (!seen.Add(((long)Math.Round(place.X * 1e4), (long)Math.Round(place.Y * 1e4), (long)Math.Round(place.Z * 1e4), code))) continue;
              rows.Add((baseline.Name, station, soe.Y, code, place));
              if (rows.Count > MaxPoints) throw Bad($"That is more than {MaxPoints:N0} points: narrow it with codes, startStation, endStation or interval.");
            }
          }
        }
      }

      if (rows.Count == 0)
      {
        if (notPlaced > 0) throw Bad($"The {notPlaced} point(s) with code {string.Join(" or ", codes)} belong to an offset assembly on its own alignment, which this list can't place. section_at shows them.");
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", seenCodes.Count == 0
          ? $"Corridor '{corridor.Name}' has no built section in that range{(interval != null ? " at a multiple of interval" : "")}."
          : $"No point there has code {string.Join(" or ", codes)}. The point codes it has: {string.Join(", ", seenCodes)}.");
      }

      rows = rows.OrderBy(row => row.Baseline, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.Station).ThenBy(row => row.Offset).ToList();
      string? file = null;
      if (outputPath != null)
      {
        var text = new StringBuilder("Point,Northing,Easting,Elevation,Description\r\n");
        for (var index = 0; index < rows.Count; index++)
        {
          var row = rows[index];
          text.Append(CultureInfo.InvariantCulture,
            $"{startNumber + index},{row.Place.Y:0.0000},{row.Place.X:0.0000},{row.Place.Z:0.0000},{Csv($"{row.Code} {(stationNotes.ContainsKey(row.Baseline) ? "RAW STA" : "STA")} {row.Station.ToString("0.##", CultureInfo.InvariantCulture)} OFF {row.Offset.ToString("0.##", CultureInfo.InvariantCulture)}")}\r\n");
        }

        file = FileBoundary.WriteAllTextAtomic(outputPath, text.ToString(), new UTF8Encoding(false), overwrite, ".csv", ".txt");
      }

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["points"] = rows.Count,
        ["rows"] = rows.Take(limit).Select((row, index) => new Dictionary<string, object?>
        {
          ["number"] = startNumber + index,
          ["code"] = row.Code,
          ["station"] = Math.Round(row.Station, 4),
          ["offset"] = Math.Round(row.Offset, 4),
          ["northing"] = Math.Round(row.Place.Y, 4),
          ["easting"] = Math.Round(row.Place.X, 4),
          ["elevation"] = Math.Round(row.Place.Z, 4),
          ["baseline"] = row.Baseline,
        }).ToList(),
        ["rowsCut"] = Math.Max(0, rows.Count - limit),
        ["outputPath"] = file,
        ["stationsWithoutSection"] = missing.Take(100).ToList(),
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = "Design points at the stations the corridor was built at; no COGO point was made."
          + (missing.Count > 0 ? $" {missing.Count} station(s) at that interval have no section (add them with region_edit addStations)." : "")
          + (notPlaced > 0 ? $" {notPlaced} point(s) of an offset assembly on its own alignment were left out." : "")
          + string.Concat(stationNotes.Values.Distinct().Select(note => " " + note)) + (stationNotes.Count > 0 && file != null ? " The file says RAW STA for them." : ""),
      };
    });
  }

  /// <summary>
  /// checkCorridorEdge: survey shots against the design line of code <c>code</c> of corridor <c>corridorName</c>
  /// (required). The shots are a <c>pointGroup</c>, or <c>points</c> [{x, y, z, label}]. Each is compared with the
  /// nearest spot in plan on that feature line: <c>across</c> (how far off it is sideways, positive = farther from the
  /// baseline than designed) and <c>up</c> (built minus design height there), against <c>horizontalTolerance</c> and
  /// <c>tolerance</c> (height), both optional. <c>maxDistance</c> leaves out shots farther than that from the line, and
  /// shots past the line's end are never compared; both are listed. Reads only.
  /// </summary>
  public static Task<object?> CheckCorridorEdgeAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var code = PluginRuntime.GetRequiredString(parameters, "code");
    var baselineName = PluginRuntime.GetOptionalString(parameters, "baselineName");
    var groupName = PluginRuntime.GetOptionalString(parameters, "pointGroup");
    var points = PluginRuntime.GetParameter(parameters, "points") as JsonArray;
    var tolerance = PluginRuntime.GetOptionalDouble(parameters, "tolerance");
    var horizontalTolerance = PluginRuntime.GetOptionalDouble(parameters, "horizontalTolerance");
    var maxDistance = PluginRuntime.GetOptionalDouble(parameters, "maxDistance");
    var limit = Math.Clamp(PluginRuntime.GetOptionalInt(parameters, "limit") ?? 200, 1, 5000);
    if (groupName == null == (points == null)) throw Bad("Give the shots one way: pointGroup, or points [{x, y, z}].");
    if (tolerance is < 0 || horizontalTolerance is < 0 || maxDistance is <= 0) throw Bad("Tolerances can't be negative, and maxDistance must be above 0.");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = BuiltCorridor(civilDoc, transaction, corridorName);
      var lines = new List<IReadOnlyList<(double X, double Y, double Z)>>();
      var details = new List<(string Baseline, List<(double Station, double Offset)> Points)>();
      var available = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var baseline in Baselines(corridor, baselineName))
      {
        foreach (var featureLines in new[] { baseline.MainBaselineFeatureLines }.Concat(baseline.OffsetBaselineFeatureLinesCol.Cast<BaselineFeatureLines>()))
        {
          available.UnionWith(featureLines.FeatureLineCollectionMap.CodeNames());
          foreach (FeatureLineCollection collection in featureLines.FeatureLineCollectionMap)
          {
            foreach (CorridorFeatureLine line in collection)
            {
              if (!string.Equals(line.CodeName, code, StringComparison.OrdinalIgnoreCase)) continue;
              var part = new List<(double, double, double)>();
              var where = new List<(double, double)>();
              foreach (FeatureLinePoint point in line.FeatureLinePoints)
              {
                part.Add((point.XYZ.X, point.XYZ.Y, point.XYZ.Z));
                where.Add((point.Station, point.Offset));
                // A break ends the drawn line here; the next point starts another piece.
                if (!point.IsBreak) continue;
                lines.Add(part);
                details.Add((baseline.Name, where));
                part = new List<(double, double, double)>();
                where = new List<(double, double)>();
              }

              lines.Add(part);
              details.Add((baseline.Name, where));
            }
          }
        }
      }

      if (!lines.Any(line => line.Count > 1)) throw LookupUtils.NotFound("Feature line code", code, available, $"on corridor '{corridor.Name}'");
      var shots = groupName != null ? GroupShots(civilDoc, transaction, groupName) : ReadShots(points!);
      var rows = new List<Dictionary<string, object?>>();
      var left = new List<Dictionary<string, object?>>();
      var up = new List<DeviationSample>();
      var across = new List<DeviationSample>();
      int failedUp = 0, failedAcross = 0, failed = 0;
      foreach (var (label, x, y, z) in shots)
      {
        var spot = FieldMath.Nearest(lines, x, y)!;
        var why = !double.IsFinite(z) || z <= -99_999 ? "the shot has no elevation"
          : spot.PastEnd ? "past the end of the design line"
          : maxDistance is { } most && spot.Distance > most ? $"{spot.Distance:0.###} from the design line, over maxDistance" : null;
        if (why != null)
        {
          left.Add(new Dictionary<string, object?> { ["label"] = label, ["x"] = x, ["y"] = y, ["reason"] = why });
          continue;
        }

        var (baseline, stations) = details[spot.Line];
        double Between(Func<(double Station, double Offset), double> read) =>
          read(stations[spot.Segment]) + spot.Along * (read(stations[spot.Segment + 1]) - read(stations[spot.Segment]));
        var designOffset = Between(item => item.Offset);
        var sign = OutsideSign(lines[spot.Line], spot, x, y, designOffset);
        var sideways = sign * spot.Distance;
        var height = z - spot.Z;
        var badUp = tolerance is { } vertical && Math.Abs(height) > vertical + 1e-9;
        var badAcross = horizontalTolerance is { } horizontal && spot.Distance > horizontal + 1e-9;
        failedUp += badUp ? 1 : 0;
        failedAcross += badAcross ? 1 : 0;
        failed += badUp || badAcross ? 1 : 0;
        up.Add(new DeviationSample(label, x, y, spot.Z, z, null));
        across.Add(new DeviationSample(label, x, y, 0, sideways, null));
        rows.Add(new Dictionary<string, object?>
        {
          ["label"] = label,
          ["station"] = Math.Round(Between(item => item.Station), 3),
          ["across"] = Math.Round(sideways, 4),
          ["up"] = Math.Round(height, 4),
          ["builtElevation"] = Math.Round(z, 4),
          ["designElevation"] = Math.Round(spot.Z, 4),
          ["designOffset"] = Math.Round(designOffset, 4),
          ["baseline"] = baseline,
          ["ok"] = tolerance == null && horizontalTolerance == null ? null : !(badUp || badAcross),
        });
      }

      Dictionary<string, object?>? Statistics(List<DeviationSample> samples, double? limitValue)
      {
        if (samples.Count == 0) return null;
        var summary = DeviationMath.Summarize(samples, limitValue ?? double.MaxValue, 0);
        return new Dictionary<string, object?>
        {
          ["minimum"] = Rounded(summary.Minimum), ["maximum"] = Rounded(summary.Maximum), ["mean"] = Rounded(summary.Mean),
          ["rmse"] = Rounded(summary.Rmse), ["tolerance"] = limitValue, ["overTolerance"] = limitValue == null ? null : samples == up ? failedUp : failedAcross,
        };
      }

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["code"] = code,
        ["shots"] = shots.Count,
        ["compared"] = rows.Count,
        ["failed"] = tolerance == null && horizontalTolerance == null ? null : failed,
        ["up"] = Statistics(up, tolerance),
        ["across"] = Statistics(across, horizontalTolerance),
        ["rows"] = rows.OrderByDescending(row => row["ok"] is false).Take(limit).ToList(),
        ["rowsCut"] = Math.Max(0, rows.Count - limit),
        ["notCompared"] = left.Take(100).ToList(),
        ["notComparedCount"] = left.Count,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = "up = built minus design height at the nearest spot on the design line; across = distance from it in plan, positive when the shot is farther from the baseline than designed. "
          + "Compared with the corridor as it was last built; between its sections the design line is straight. The points were only read."
          + string.Concat(StationNotes(transaction, Baselines(corridor, baselineName)).Values.Distinct().Select(note => " " + note)),
      };
    });
  }

  /// <summary>+1 when the shot is on the side of the line away from the baseline, -1 toward it: the design line's own
  /// direction runs up-station, so its right side is outward on the right of the baseline and inward on the left.</summary>
  private static double OutsideSign(IReadOnlyList<(double X, double Y, double Z)> line, NearestSpot spot, double x, double y, double designOffset)
  {
    // A line on the baseline itself (a crown): either side is farther from it.
    if (Math.Abs(designOffset) < 1e-6) return 1;
    var (ax, ay, _) = line[spot.Segment];
    var (bx, by, _) = line[spot.Segment + 1];
    var right = (bx - ax) * (y - ay) - (by - ay) * (x - ax) < 0;
    return right == designOffset >= 0 ? 1 : -1;
  }

  private static double? Rounded(double? value) => value is { } number ? Math.Round(number, 4) : null;

  /// <summary>A corridor whose sections match its design, or CIVIL3D.CONFLICT asking for a rebuild.</summary>
  internal static Corridor BuiltCorridor(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, string name)
  {
    var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, name, OpenMode.ForRead);
    if (corridor.IsOutOfDate)
    {
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Corridor '{corridor.Name}' is out of date, so its points may not match its design: rebuild it first (civil3d_corridor action=rebuild).");
    }

    return corridor;
  }

  /// <summary>For each baseline whose alignment has station equations, the note that stations here are raw ones: a list
  /// taken to the field must not pass for the stations on the plans.</summary>
  private static Dictionary<string, string> StationNotes(Transaction transaction, IEnumerable<Baseline> baselines)
  {
    var notes = new Dictionary<string, string>();
    foreach (var baseline in baselines)
    {
      if (baseline.AlignmentId.IsNull || transaction.GetObject(baseline.AlignmentId, OpenMode.ForRead) is not Alignment alignment) continue;
      if (AlignmentCommands.RawStationNote(alignment) is { } note) notes[baseline.Name] = note;
    }

    return notes;
  }

  internal static List<Baseline> Baselines(Corridor corridor, string? name)
  {
    var all = corridor.Baselines.Cast<Baseline>().ToList();
    if (string.IsNullOrWhiteSpace(name)) return all;
    var one = all.Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
    return one.Count > 0 ? one : throw LookupUtils.NotFound("Baseline", name, all.Select(item => item.Name), $"on corridor '{corridor.Name}'");
  }

  private static List<(string Label, double X, double Y, double Z)> GroupShots(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, string groupName)
  {
    var numbers = PointCommands.GetPointNumbersForGroup(civilDoc, transaction, groupName);
    var shots = PointCommands.EnumeratePoints(civilDoc, transaction).Where(point => numbers.Contains(point.PointNumber)).OrderBy(point => point.PointNumber)
      .Select(point => (point.PointNumber.ToString(CultureInfo.InvariantCulture), point.Easting, point.Northing, point.Elevation)).ToList();
    return shots.Count > 0 ? shots : throw Bad($"Point group '{groupName}' has no points.");
  }

  private static List<(string Label, double X, double Y, double Z)> ReadShots(JsonArray points)
  {
    if (points.Count is 0 or > 10_000) throw Bad("points must have 1 to 10,000 entries.");
    return points.Select((node, index) =>
    {
      double Number(string name) => node is JsonObject item && item[name] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
        ? number : throw Bad($"points[{index}] needs {name} as a number.");
      var label = (node as JsonObject)?["label"] is JsonValue text && text.TryGetValue<string>(out var words) ? words : (index + 1).ToString(CultureInfo.InvariantCulture);
      return (label, Number("x"), Number("y"), Number("z"));
    }).ToList();
  }

  private static List<string> Strings(JsonObject? parameters, string name)
  {
    var items = (PluginRuntime.GetParameter(parameters, name) as JsonArray)?.Select(node => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "")
      .Where(text => text.Length > 0).ToList();
    return items is { Count: > 0 } ? items : throw Bad($"{name} is required: at least one point code (section_at shows a corridor's codes).");
  }

  private static System.Text.RegularExpressions.Regex Pattern(string text) =>
    new("^" + System.Text.RegularExpressions.Regex.Escape(text).Replace("\\*", ".*").Replace("\\?", ".") + "$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

  private static string Csv(string text) => text.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";

  private static JsonRpcDispatchException Bad(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
