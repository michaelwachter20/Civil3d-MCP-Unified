// CorridorEarthworkCommands.cs - earthwork of a corridor against the ground with no corridor surface, for civil3d_corridor
// earthwork_by_code (src/tools/domains/corridorDomain.ts). JSON-RPC method: getCorridorEarthwork, a read
// (CivilExecution.ReadAsync). At every section the corridor was built at, the links of one code (Datum, Top...) are the
// design line and the ground surface is cut along the same section; EarthworkMath gives the areas and the volumes. The
// idea is from the review of datatodecisions2026/civil3d-mcp (no license, so the idea only); written fresh.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Average-end-area earthwork between a corridor's own links and a ground surface.</summary>
public static class CorridorEarthworkCommands
{
  /// <summary>
  /// getCorridorEarthwork (read only): cut and fill between <c>groundSurface</c> and the links with code
  /// <c>linkCode</c> of corridor <c>corridorName</c> (all required), by average end area between the sections Civil 3D
  /// built, region by region (nothing is carried across a gap between regions). <c>baselineName</c> picks a baseline
  /// (default all), <c>startStation</c> / <c>endStation</c> keep only sections in that range, <c>cutFactor</c> and
  /// <c>fillFactor</c> (default 1) weight the mass ordinate and <c>includeStations</c> (default true) returns the rows.
  /// Only the width the links cover is counted. Where two links of the code are over each other the lower one counts,
  /// and such sections are listed. CIVIL3D.CONFLICT for an out-of-date corridor, CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// corridor, surface or link code, CIVIL3D.INVALID_INPUT for a range with fewer than two sections.
  /// </summary>
  public static Task<object?> GetCorridorEarthworkAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var linkCode = PluginRuntime.GetRequiredString(parameters, "linkCode");
    var groundName = PluginRuntime.GetRequiredString(parameters, "groundSurface");
    var baselineName = PluginRuntime.GetOptionalString(parameters, "baselineName");
    var startStation = PluginRuntime.GetOptionalDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetOptionalDouble(parameters, "endStation");
    var cutFactor = PluginRuntime.GetOptionalDouble(parameters, "cutFactor") ?? 1.0;
    var fillFactor = PluginRuntime.GetOptionalDouble(parameters, "fillFactor") ?? 1.0;
    var includeStations = PluginRuntime.GetOptionalBool(parameters, "includeStations") ?? true;
    if (!(cutFactor > 0) || !(fillFactor > 0)) throw Bad("cutFactor and fillFactor must be above 0.");
    if (startStation is { } a && endStation is { } b && !(b > a)) throw Bad($"endStation ({b}) must be after startStation ({a}).");

    // Taken here: the main-thread callback doesn't see the request's context.
    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CorridorFieldCommands.BuiltCorridor(civilDoc, transaction, corridorName);
      var ground = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, groundName, OpenMode.ForRead);
      var codes = corridor.GetLinkCodes() ?? Array.Empty<string>();
      var code = codes.FirstOrDefault(item => string.Equals(item, linkCode, StringComparison.OrdinalIgnoreCase))
        ?? throw LookupUtils.NotFound("Link code", linkCode, codes, $"in corridor '{corridor.Name}'");

      var regions = new List<Dictionary<string, object?>>();
      var rows = new List<(string Baseline, string Region, EarthworkRow Row)>();
      var skipped = new List<string>();
      var partial = new List<string>();
      var overlapping = new List<string>();
      double cut = 0, fill = 0;
      foreach (var baseline in CorridorFieldCommands.Baselines(corridor, baselineName))
      {
        foreach (BaselineRegion region in baseline.BaselineRegions)
        {
          var where = $"{baseline.Name} / {region.Name}";
          // An offset assembly that follows its own alignment measures from that one, so its links can't be placed here.
          var ownAlignment = region.OffsetBaselines.Cast<OffsetBaseline>().Any(offset => offset.BaselineType == CorridorBaselineType.OffsetBaseline);
          var built = CorridorCommands.RegionSections(baseline, region)
            .Where(item => (startStation is not { } from || item.Station >= from - 1e-6) && (endStation is not { } to || item.Station <= to + 1e-6))
            .ToList();
          if (built.Count < 2)
          {
            if (region.EndStation >= (startStation ?? double.MinValue) && region.StartStation <= (endStation ?? double.MaxValue))
            {
              skipped.Add($"{where}: fewer than two sections in the range");
            }

            continue;
          }

          var areas = new StationAreas?[built.Count];
          for (var i = 0; i < built.Count; i++)
          {
            cancellation.ThrowIfCancellationRequested();
            var section = built[i].Section();
            // Where two regions meet Civil 3D may answer with the other region's section: filled in from inside below.
            if ((i == 0 || i == built.Count - 1) && section.AssemblyId != region.AssemblyId) continue;
            var links = Links(section, code, baseline, ownAlignment, out var notPlaced);
            var at = $"{where} at {built[i].Station:0.###}";
            if (notPlaced > 0) skipped.Add($"{at}: {notPlaced} link(s) of an offset assembly on its own alignment");
            if (links.Count == 0)
            {
              areas[i] = new StationAreas(built[i].Station, 0, 0);
              continue;
            }

            var from = links.Min(link => link.From.Offset);
            var to = links.Max(link => link.To.Offset);
            var left = baseline.StationOffsetElevationToXYZ(new Point3d(built[i].Station, from, 0));
            var right = baseline.StationOffsetElevationToXYZ(new Point3d(built[i].Station, to, 0));
            var line = QuantityCommands.SectionLine(ground, left, right, -from);
            var found = EarthworkMath.LinkAreas(line, links);
            if (found.Overlap > 1e-6) overlapping.Add(at);
            if (found.LinkWidth - found.CoveredWidth > Math.Max(0.01, found.LinkWidth * 1e-4)) partial.Add(at);
            areas[i] = new StationAreas(built[i].Station, found.Cut, found.Fill);
          }

          for (var end = 0; end < built.Count; end += built.Count - 1)
          {
            var inside = areas[end == 0 ? 1 : end - 1];
            if (areas[end] == null && inside != null) areas[end] = inside with { Station = built[end].Station };
          }

          var read = areas.Where(item => item != null).Select(item => item!).ToList();
          if (read.Count < 2) { skipped.Add($"{where}: Civil 3D gave the neighbouring region's sections"); continue; }
          var regionRows = EarthworkMath.AverageEndArea(read, cutFactor, fillFactor);
          var last = regionRows[^1];
          rows.AddRange(regionRows.Select(row => (baseline.Name, region.Name, row with
          {
            CumulativeCut = cut + row.CumulativeCut,
            CumulativeFill = fill + row.CumulativeFill,
            MassOrdinate = (cut + row.CumulativeCut) * cutFactor - (fill + row.CumulativeFill) * fillFactor,
          })));
          cut += last.CumulativeCut;
          fill += last.CumulativeFill;
          regions.Add(new Dictionary<string, object?>
          {
            ["baseline"] = baseline.Name,
            ["region"] = region.Name,
            ["startStation"] = read[0].Station,
            ["endStation"] = read[^1].Station,
            ["sections"] = read.Count,
            ["cut"] = Math.Round(last.CumulativeCut, 3),
            ["fill"] = Math.Round(last.CumulativeFill, 3),
          });
        }
      }

      if (rows.Count == 0)
      {
        throw Bad($"There aren't two built sections to work between{(skipped.Count > 0 ? $" ({string.Join("; ", skipped.Take(5))})" : "")}. The corridor's regions and their section spacing are in civil3d_corridor action=get.");
      }

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["linkCode"] = code,
        ["groundSurface"] = ground.Name,
        ["method"] = "average_end_area",
        ["totalCut"] = Math.Round(cut, 3),
        ["totalFill"] = Math.Round(fill, 3),
        ["net"] = Math.Round(cut - fill, 3),
        ["cutFactor"] = cutFactor,
        ["fillFactor"] = fillFactor,
        ["adjustedNet"] = Math.Round(cut * cutFactor - fill * fillFactor, 3),
        ["volumeUnits"] = CivilObjectUtils.VolumeUnits(database),
        ["regions"] = regions,
        ["partialSections"] = partial.Count,
        ["partialSectionsAt"] = partial.Take(50).ToList(),
        ["overlappingSectionsAt"] = overlapping.Take(50).ToList(),
        ["skipped"] = skipped.Count > 0 ? skipped.Take(50).ToList() : null,
        ["note"] = $"Cut is ground above the {code} links, fill below them, between the sections the corridor was built at; no curve correction."
          + (partial.Count > 0 ? $" At {partial.Count} section(s) the ground doesn't reach across all of the links; only the covered part is counted." : string.Empty)
          + (overlapping.Count > 0 ? $" At {overlapping.Count} section(s) links of this code are over each other; the lower one was used." : string.Empty),
        ["stations"] = includeStations
          ? rows.Select(item => new Dictionary<string, object?>
            {
              ["baseline"] = item.Baseline,
              ["region"] = item.Region,
              ["station"] = Math.Round(item.Row.Station, 4),
              ["cutArea"] = Math.Round(item.Row.CutArea, 4),
              ["fillArea"] = Math.Round(item.Row.FillArea, 4),
              ["cutVolume"] = Math.Round(item.Row.CutVolume, 3),
              ["fillVolume"] = Math.Round(item.Row.FillVolume, 3),
              ["cumulativeCut"] = Math.Round(item.Row.CumulativeCut, 3),
              ["cumulativeFill"] = Math.Round(item.Row.CumulativeFill, 3),
              ["massOrdinate"] = Math.Round(item.Row.MassOrdinate, 3),
            }).ToList()
          : null,
      };
    });
  }

  /// <summary>
  /// The links of one code in a section as segments from left to right (offset, elevation); a vertical one has no width
  /// and is left out. A point of an offset assembly gives its height above the baseline, not its elevation
  /// (CorridorCommands.GetCorridorSectionAsync), so it is placed from the baseline; on its own alignment it can't be.
  /// </summary>
  private static List<SectionLink> Links(AppliedAssembly section, string code, Baseline baseline, bool ownAlignment, out int notPlaced)
  {
    var links = new List<SectionLink>();
    notPlaced = 0;
    foreach (CalculatedLink link in section.GetLinksByCode(code))
    {
      var points = new List<(double Offset, double Elevation)>();
      var placed = true;
      foreach (CalculatedPoint point in link.CalculatedPoints)
      {
        var soe = point.StationOffsetElevationToBaseline;
        var place = point.XYZ;
        if (Math.Abs(place.X - soe.X) <= 1e-6)
        {
          if (ownAlignment) { placed = false; break; }
          place = baseline.StationOffsetElevationToXYZ(soe);
        }

        points.Add((soe.Y, place.Z));
      }

      if (!placed) { notPlaced++; continue; }
      for (var i = 1; i < points.Count; i++)
      {
        var (one, other) = points[i - 1].Offset <= points[i].Offset ? (points[i - 1], points[i]) : (points[i], points[i - 1]);
        if (other.Offset - one.Offset > 1e-9) links.Add(new SectionLink(one, other));
      }
    }

    return links;
  }

  private static JsonRpcDispatchException Bad(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
