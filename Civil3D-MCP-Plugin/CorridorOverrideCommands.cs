// CorridorOverrideCommands.cs - a subassembly parameter changed at single stations of a corridor (what the Corridor
// Section Editor does by hand), for civil3d_corridor overrides_get and overrides_set
// (src/tools/domains/corridorDomain.ts). JSON-RPC methods: getCorridorOverrides (read) and setCorridorOverrides (one
// write, one rebuild). A change over a length of road is a transition (CorridorTransitionCommands.cs), which follows
// the design; an override stays as it is when the design changes. The idea is from the reviews of medmonie's and
// new-acad's servers; written fresh on AppliedSubassembly's parameters.
using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Reads and makes per-station parameter overrides of a corridor.</summary>
public static class CorridorOverrideCommands
{
  /// <summary>
  /// getCorridorOverrides (read only): the stations of baseline <c>baselineIndex</c> (default 0) of corridor
  /// <c>corridorName</c> (required) that have an override, by region, and whether it is a parameter or the shape itself
  /// (points or links moved by hand). With <c>station</c> also every subassembly of the section built there, with its
  /// parameters: the value used, the design value (null while it is overridden: Civil 3D doesn't give it then), whether it
  /// is overridden and its comment. The station must be one
  /// the corridor has a section at. CIVIL3D.CONFLICT for an out-of-date corridor.
  /// </summary>
  public static Task<object?> GetCorridorOverridesAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var station = PluginRuntime.GetOptionalDouble(parameters, "station");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CorridorFieldCommands.BuiltCorridor(civilDoc, transaction, corridorName);
      var baseline = CorridorEditingCommands.GetBaseline(corridor, baselineIndex);
      List<Dictionary<string, object?>>? section = null;
      if (station is { } asked)
      {
        section = SectionsAt(baseline, asked).SelectMany(found => found.Section.GetAppliedSubassemblies().Cast<AppliedSubassembly>().Select(part => new Dictionary<string, object?>
        {
          ["regionIndex"] = found.Region,
          ["subassembly"] = NameOf(transaction, part),
          ["parameters"] = part.Parameters.Select(Describe).ToList(),
        })).ToList();
      }

      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["baselineIndex"] = baselineIndex,
        ["baseline"] = baseline.Name,
        ["regions"] = Overridden(baseline),
        ["station"] = station,
        ["subassemblies"] = section,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = (station is { } at && Joint(baseline, at) ? JointNote + " " : string.Empty)
          + "An override keeps its value when the design changes, until it is cleared (overrides_set with clear, or clearStations).",
      };
    });
  }

  /// <summary>
  /// setCorridorOverrides: parameters of corridor <c>corridorName</c> (required) changed at single stations of baseline
  /// <c>baselineIndex</c> (default 0). <c>overrides</c> [{station, subassembly, parameter, value, comment, regionIndex}] sets a value,
  /// or with <c>clear</c> true puts the design value back; <c>clearStations</c> takes away every override at those
  /// stations, ones made by hand included. Each station must be one the corridor has a section at (region_edit
  /// addStations adds one). The corridor is rebuilt once and every value is read back: when Civil 3D didn't keep one,
  /// nothing is changed and the refusal names it. All or nothing, one undo step.
  /// </summary>
  public static Task<object?> SetCorridorOverridesAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var changes = ReadChanges(PluginRuntime.GetParameter(parameters, "overrides") as JsonArray);
    var clearStations = (PluginRuntime.GetParameter(parameters, "clearStations") as JsonArray)?
      .Select((node, index) => node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
        ? number : throw Bad($"clearStations[{index}] must be a station."))
      .ToList() ?? new List<double>();
    if (changes.Count == 0 && clearStations.Count == 0) throw Bad("Give overrides (what to change at which station) or clearStations (stations to put back to the design).");
    if (changes.FirstOrDefault(change => clearStations.Any(item => Same(item, change.Station))) is { } both)
    {
      throw Bad($"Station {both.Station:0.###} is in overrides and in clearStations: clear it in a call of its own first.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CorridorFieldCommands.BuiltCorridor(civilDoc, transaction, corridorName);
      CivilObjectUtils.RequireOwnGeometry(corridor);
      CivilObjectUtils.RequireEditable(corridor, transaction);
      CorridorAssemblies.RequireFiles(transaction, corridor, CorridorEditingCommands.AllowMissingFiles(parameters));
      corridor.UpgradeOpen();
      var baseline = CorridorEditingCommands.GetBaseline(corridor, baselineIndex);
      var addedStations = MoveInsideJoints(corridor, baseline, changes);
      var cleared = new List<double>();
      var touched = new HashSet<int>();
      var shapes = changes.Select(change => change.Station).Distinct().ToDictionary(station => station, station => Shape(baseline, station));
      foreach (var station in clearStations)
      {
        // Two regions can meet at a station and each have an override there: both go.
        var found = baseline.BaselineRegions.Cast<BaselineRegion>()
          .SelectMany((region, index) => region.GetOverriddenStations().Where(item => Same(item.Station, station)).Select(item => (Region: region, Index: index, item.Station))).ToList();
        if (found.Count == 0) throw Bad($"Station {station:0.###} has no override on baseline '{baseline.Name}'. Stations with one: {Stations(baseline)}. Nothing was changed.");
        foreach (var item in found)
        {
          item.Region.RemoveOverriddenStation(item.Station);
          touched.Add(item.Index);
        }

        cleared.Add(found[0].Station);
      }

      var done = new List<Dictionary<string, object?>>();
      var values = changes.Select(change => Plain(Find(transaction, baseline, change).Parameter.ValueAsObject)).ToList();
      var overridden = changes.Select(change => Find(transaction, baseline, change).Parameter.IsOverriden).ToList();
      StartAgain(transaction, baseline, changes);
      foreach (var change in changes)
      {
        var (parameter, regionIndex) = Find(transaction, baseline, change);
        touched.Add(regionIndex);
        var before = values[done.Count];
        if (!change.Clear) SetValue(parameter, change);
        else if (parameter.IsOverriden) parameter.ClearOverride();
        if (change.Comment != null && !change.Clear) parameter.Comment = change.Comment;
        done.Add(new Dictionary<string, object?>
        {
          ["station"] = change.Station,
          ["regionIndex"] = regionIndex,
          ["subassembly"] = change.Subassembly,
          ["parameter"] = parameter.KeyName,
          ["before"] = before,
          ["designValue"] = overridden[done.Count] ? null : Plain(parameter.DesignValueAsObject),
        });
      }

      // Civil 3D keeps an override without counting it as a change, and Rebuild leaves a corridor that isn't out of date
      // as it is: the value was stored and the section stayed the old shape (seen live 2026-12-31). Taking a region out of
      // the rebuild and back in marks it, and changes nothing else.
      foreach (var region in baseline.BaselineRegions.Cast<BaselineRegion>().Where((_, index) => touched.Contains(index)))
      {
        if (!region.NeedsProcessing) throw Bad($"Region '{region.Name}' is turned off in the corridor, so nothing in it is built. Turn it on in Corridor Properties first. Nothing was changed.");
        region.NeedsProcessing = false;
        region.NeedsProcessing = true;
      }

      corridor.Rebuild();

      // Read back after the rebuild, which is what would drop an override.
      for (var index = 0; index < changes.Count; index++)
      {
        var change = changes[index];
        var (parameter, _) = Find(transaction, baseline, change);
        done[index]["value"] = Plain(parameter.ValueAsObject);
        done[index]["overridden"] = parameter.IsOverriden;
        done[index]["shapeChanged"] = Shape(baseline, change.Station) != shapes[change.Station];
        if (parameter.IsOverriden == change.Clear || (!change.Clear && !Matches(parameter.ValueAsObject, change.Value!)))
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
            $"Civil 3D didn't keep {(change.Clear ? "the design value" : "the override")} of {parameter.KeyName} on '{change.Subassembly}' at station {change.Station:0.###} through the rebuild, so nothing was changed. "
            + "The Corridor Section Editor may take it by hand; for a change over a length, use transitions_set.");
        }
      }

      if (cleared.FirstOrDefault(station => baseline.BaselineRegions.Cast<BaselineRegion>().Any(region => region.GetOverriddenStations().Any(found => Same(found.Station, station))), double.NaN) is var still && !double.IsNaN(still))
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D still has an override at station {still:0.###} after clearing it, so nothing was changed.");
      }

      var expected = Overridden(baseline).Sum(region => ((List<Dictionary<string, object?>>)region["stations"]!).Count);
      PostCommitVerification.ExpectFact<Corridor>(corridor.ObjectId, $"{expected} station(s) with an override",
        saved => baselineIndex < saved.Baselines.Count
          && saved.Baselines[baselineIndex].BaselineRegions.Cast<BaselineRegion>().Sum(region => region.GetOverriddenStations().Length) == expected);
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["baseline"] = baseline.Name,
        ["changed"] = done,
        ["addedStations"] = addedStations.Count > 0 ? addedStations : null,
        ["clearedStations"] = cleared,
        ["regions"] = Overridden(baseline),
        ["note"] = (addedStations.Count > 0 ? $"A section was added {InsideJoint} inside the region at addedStations, because the joint itself has only the other region's section; the change is there. " : "")
          + (changes.Any(change => Joint(baseline, change.Station)) ? JointNote + " " : "")
          + (done.Any(row => row["shapeChanged"] is false) ? "Where shapeChanged is false the section looks as it did before: the value may be the same, or not used there. " : "")
          + "The corridor was rebuilt. An override stays at its value when the design changes: tell the user which stations have one. For a change over a length of road, a transition follows the design (transitions_set).",
      };
    });
  }

  /// <summary>One asked-for change: a value, or the design value back.</summary>
  private sealed record Change(double Station, string Subassembly, string Parameter, JsonValue? Value, bool Clear, string? Comment, int? Region, bool NextToJoint);

  private static JsonRpcDispatchException Bad(string message) => new("CIVIL3D.INVALID_INPUT", message);

  /// <summary>Whether two stations are the same section (Civil 3D's processed stations carry rounding).</summary>
  private static bool Same(double one, double other) => Math.Abs(one - other) <= 1e-3;

  private static List<Change> ReadChanges(JsonArray? rows)
  {
    var changes = new List<Change>();
    if (rows is { Count: > 200 }) throw Bad("overrides takes at most 200 rows in one call.");
    for (var index = 0; index < (rows?.Count ?? 0); index++)
    {
      if (rows![index] is not JsonObject row) throw Bad($"overrides[{index}] must be an object.");
      var clear = PluginRuntime.GetOptionalBool(row, "clear") ?? false;
      var value = row["value"] as JsonValue;
      if (clear == (value != null)) throw Bad($"overrides[{index}] needs a value, or clear=true to put the design value back (not both).");
      changes.Add(new Change(PluginRuntime.GetRequiredDouble(row, "station"), PluginRuntime.GetRequiredString(row, "subassembly"),
        PluginRuntime.GetRequiredString(row, "parameter"), value, clear, PluginRuntime.GetOptionalString(row, "comment"), PluginRuntime.GetOptionalInt(row, "regionIndex"), PluginRuntime.GetOptionalBool(row, "nextToJoint") ?? false));
    }

    return changes;
  }

  /// <summary>Every point of the section(s) at a station, as text to compare: whether a change reached the shape.</summary>
  private static string Shape(Baseline baseline, double station) => string.Join(";", SectionsAt(baseline, station)
    .SelectMany(found => found.Section.Points.Cast<CalculatedPoint>())
    .Select(point => point.StationOffsetElevationToBaseline).Select(at => FormattableString.Invariant($"{at.Y:0.####},{at.Z:0.####}")));

  /// <summary>
  /// The section built at a station of the baseline, with the index of the region whose assembly made it; or a refusal
  /// naming the nearest stations. Where two regions meet, Civil 3D's API gives one section, the first region's, for both
  /// of them, whether or not they use the same assembly (seen live 2026-12-31): it is listed once, for its own region.
  /// </summary>
  private static List<(int Region, AppliedAssembly Section)> SectionsAt(Baseline baseline, double station)
  {
    var all = new List<double>();
    var sections = new List<(int Region, bool Own, AppliedAssembly Section)>();
    var index = 0;
    foreach (BaselineRegion region in baseline.BaselineRegions)
    {
      foreach (var (built, section) in CorridorCommands.RegionSections(baseline, region))
      {
        if (Same(built, station) && section() is { } found) sections.Add((index, found.AssemblyId == region.AssemblyId, found));
        all.Add(built);
      }

      index++;
    }

    if (sections.Count > 0)
    {
      return sections.OrderByDescending(item => item.Own).ThenBy(item => item.Region).DistinctBy(item => item.Section.AssemblyId)
        .Select(item => (item.Region, item.Section)).ToList();
    }

    var near = all.Distinct().OrderBy(item => Math.Abs(item - station)).Take(4).OrderBy(item => item).Select(item => item.ToString("0.###", CultureInfo.InvariantCulture));
    throw Bad($"The corridor has no section at station {station:0.###} on baseline '{baseline.Name}' (nearest: {string.Join(", ", near)}). Use one of those, or add the station with region_edit addStations.");
  }

  private const string JointNote = "Where two regions meet, Civil 3D has one section for both, made by the first region's assembly: a change there is listed under both.";

  /// <summary>How far inside its region a section goes next to a joint. Civil 3D drops one at 0.01 (seen live 2026-12-31).</summary>
  private const double InsideJoint = 0.1;

  /// <summary>
  /// For a change with nextToJoint at a station where its region (regionIndex) meets another and the section is the other
  /// one's: moves the change to a section just inside its own region, added when there is none. Returns those added.
  /// </summary>
  private static List<double> MoveInsideJoints(Corridor corridor, Baseline baseline, List<Change> changes)
  {
    var added = new List<double>();
    var regions = baseline.BaselineRegions.Cast<BaselineRegion>().ToList();
    for (var index = 0; index < changes.Count; index++)
    {
      var change = changes[index];
      if (!change.NextToJoint) continue;
      if (change.Region is not { } wanted) throw Bad($"nextToJoint at station {change.Station:0.###} needs regionIndex: which side of the joint to change. Nothing was changed.");
      var has = SectionsAt(baseline, change.Station).Select(found => found.Region).ToList();
      if (has.Contains(wanted)) continue; // the region has the section itself
      if (wanted < 0 || wanted >= regions.Count) throw NotOfRegion(baseline, change.Station, wanted, has);
      var region = regions[wanted];
      var atStart = Same(region.StartStation, change.Station);
      if (!atStart && !Same(region.EndStation, change.Station)) throw NotOfRegion(baseline, change.Station, wanted, has);
      if (region.EndStation - region.StartStation < 3 * InsideJoint) throw Bad($"Region {wanted} is too short for a section next to its end. Nothing was changed.");
      var station = change.Station + (atStart ? InsideJoint : -InsideJoint);
      var near = region.SortedStations().Where(item => !Same(item, change.Station) && Math.Abs(item - station) <= 0.02).ToList();
      if (near.Count > 0)
      {
        station = near[0];
      }
      else if (!added.Any(item => Same(item, station)))
      {
        region.AddStation(station, "Next to the joint");
        added.Add(station);
      }

      changes[index] = change with { Station = station };
    }

    if (added.Count > 0) corridor.Rebuild();
    return added;
  }

  /// <summary>
  /// Takes the overrides off every station that is about to change and already has some, and puts the ones that stay back.
  /// Civil 3D's undo of a changed override (its Ctrl+Z too) leaves the same value on another subassembly of the section, not
  /// yet drawn, and the next rebuild draws it: the other lane got the width (seen live 2026-12-31). Taken off and made again,
  /// the undo is right. A station whose shape was moved by hand is left as it is, because that can't be put back from here.
  /// </summary>
  private static void StartAgain(Transaction transaction, Baseline baseline, List<Change> changes)
  {
    var regions = baseline.BaselineRegions.Cast<BaselineRegion>().ToList();
    foreach (var (station, index) in changes.Select(change => (change.Station, Find(transaction, baseline, change).Region)).Distinct().ToList())
    {
      var has = regions[index].GetOverriddenStations().Where(item => Same(item.Station, station)).ToList();
      if (has.Count == 0 || has.Any(item => item.IsGeometryOverridden)) continue;
      List<AppliedSubassembly> Parts() => SectionsAt(baseline, station).Where(found => found.Region == index)
        .SelectMany(found => found.Section.GetAppliedSubassemblies().Cast<AppliedSubassembly>()).ToList();
      var stay = Parts().SelectMany((part, place) => part.Parameters.Where(parameter => parameter.IsOverriden)
        .Select(parameter => (Place: place, parameter.KeyName, Value: parameter.ValueAsObject, parameter.Comment, Name: NameOf(transaction, part), Label: parameter.DisplayName)))
        .Where(kept => !changes.Any(change => Same(change.Station, station) && string.Equals(change.Subassembly, kept.Name, StringComparison.OrdinalIgnoreCase)
          && (string.Equals(change.Parameter, kept.KeyName, StringComparison.OrdinalIgnoreCase) || string.Equals(change.Parameter, kept.Label, StringComparison.OrdinalIgnoreCase)))).ToList();
      foreach (var item in has) regions[index].RemoveOverriddenStation(item.Station);
      foreach (var kept in stay)
      {
        var parameter = Parts()[kept.Place].Parameters.First(item => item.KeyName == kept.KeyName);
        switch (parameter)
        {
          case AppliedSubassemblyParam<double> number: number.Value = (double)kept.Value; break;
          case AppliedSubassemblyParam<int> whole: whole.Value = (int)kept.Value; break;
          case AppliedSubassemblyParam<bool> yesNo: yesNo.Value = (bool)kept.Value; break;
          case AppliedSubassemblyParam<string> text: text.Value = (string)kept.Value; break;
          default: throw Bad($"Station {station:0.###} also has an override of {kept.KeyName} on '{kept.Name}', of a kind that can't be kept from here. Change this station in the Corridor Section Editor. Nothing was changed.");
        }

        if (!string.IsNullOrEmpty(kept.Comment)) parameter.Comment = kept.Comment;
      }
    }
  }

  /// <summary>Whether two regions of the baseline both have a section at a station.</summary>
  private static bool Joint(Baseline baseline, double station) =>
    baseline.BaselineRegions.Cast<BaselineRegion>().Count(region => region.SortedStations().Any(item => Same(item, station))) > 1;

  /// <summary>Why a region asked for has no section of its own at a station.</summary>
  private static JsonRpcDispatchException NotOfRegion(Baseline baseline, double station, int asked, IEnumerable<int> has)
  {
    var regions = baseline.BaselineRegions.Cast<BaselineRegion>().ToList();
    if (asked < 0 || asked >= regions.Count) return Bad($"Baseline '{baseline.Name}' has no region {asked} (0 to {regions.Count - 1}).");
    var own = regions[asked].SortedStations().Where(item => !Same(item, station)).OrderBy(item => Math.Abs(item - station)).Take(1).ToList();
    return Bad($"The section at station {station:0.###} belongs to region {string.Join(" and ", has)}, not {asked}. "
      + (regions[asked].SortedStations().Any(item => Same(item, station)) ? "Where two regions meet, Civil 3D has one section for both, made by the first region's assembly; nextToJoint=true changes a section just inside this region instead. " : string.Empty)
      + (own.Count > 0 ? $"Region {asked}'s nearest section of its own is at {own[0].ToString("0.###", CultureInfo.InvariantCulture)}. " : string.Empty) + "Nothing was changed.");
  }

  private static (IAppliedSubassemblyParam Parameter, int Region) Find(Transaction transaction, Baseline baseline, Change change)
  {
    var parts = SectionsAt(baseline, change.Station).Where(found => change.Region == null || found.Region == change.Region)
      .SelectMany(found => found.Section.GetAppliedSubassemblies().Cast<AppliedSubassembly>().Select(part => (Name: NameOf(transaction, part), Part: part, found.Region))).ToList();
    if (parts.Count == 0) throw NotOfRegion(baseline, change.Station, change.Region ?? 0, SectionsAt(baseline, change.Station).Select(found => found.Region));
    var named = parts.Where(part => string.Equals(part.Name, change.Subassembly, StringComparison.OrdinalIgnoreCase)).ToList();
    if (named.Count == 0) throw LookupUtils.NotFound("Subassembly", change.Subassembly, parts.Select(part => part.Name), $"in the section at station {change.Station:0.###}");
    if (named.Select(item => item.Region).Distinct().ToList() is { Count: > 1 } shared)
    {
      throw Bad($"Regions {string.Join(" and ", shared)} meet at station {change.Station:0.###} and both have '{change.Subassembly}': say which one with regionIndex.");
    }

    if (named.Count > 1) throw Bad($"The section at station {change.Station:0.###} has {named.Count} subassemblies named '{change.Subassembly}': give them different names first.");
    var known = named[0].Part.Parameters;
    var parameter = known.FirstOrDefault(item => string.Equals(item.KeyName, change.Parameter, StringComparison.OrdinalIgnoreCase))
      ?? known.FirstOrDefault(item => string.Equals(item.DisplayName, change.Parameter, StringComparison.OrdinalIgnoreCase))
      ?? throw LookupUtils.NotFound("Parameter", change.Parameter, known.Select(item => item.KeyName), $"on subassembly '{named[0].Name}'");
    return (parameter, named[0].Region);
  }

  private static string NameOf(Transaction transaction, AppliedSubassembly part) =>
    part.SubassemblyId.IsNull || part.SubassemblyId.IsErased ? "(subassembly no longer in the drawing)"
      : CivilObjectUtils.GetRequiredObject<Subassembly>(transaction, part.SubassemblyId, OpenMode.ForRead).Name;

  /// <summary>Sets the value in the parameter's own type; CIVIL3D.INVALID_INPUT when the value isn't of that type.</summary>
  private static void SetValue(IAppliedSubassemblyParam parameter, Change change)
  {
    switch (parameter)
    {
      case AppliedSubassemblyParam<double> number when change.Value!.TryGetValue<double>(out var value) && double.IsFinite(value): number.Value = value; break;
      case AppliedSubassemblyParam<int> whole when change.Value!.TryGetValue<double>(out var value) && value == Math.Floor(value) && Math.Abs(value) < int.MaxValue: whole.Value = (int)value; break;
      case AppliedSubassemblyParam<bool> yesNo when change.Value!.TryGetValue<bool>(out var value): yesNo.Value = value; break;
      case AppliedSubassemblyParam<string> text when change.Value!.TryGetValue<string>(out var value): text.Value = value; break;
      default:
        throw Bad($"{parameter.KeyName} on '{change.Subassembly}' takes a {TypeName(parameter)}, not {change.Value!.ToJsonString()}. Nothing was changed.");
    }
  }

  private static string TypeName(IAppliedSubassemblyParam parameter) => parameter.ValueType switch
  {
    var type when type == typeof(double) => "number",
    var type when type == typeof(int) => "whole number",
    var type when type == typeof(bool) => "true or false",
    var type when type == typeof(string) => "text",
    var type => type?.Name ?? "value of a kind this can't set",
  };

  private static bool Matches(object? kept, JsonValue asked) => kept switch
  {
    double number => asked.TryGetValue<double>(out var value) && Math.Abs(number - value) <= 1e-6 * Math.Max(1, Math.Abs(value)),
    int whole => asked.TryGetValue<double>(out var value) && whole == value,
    bool yesNo => asked.TryGetValue<bool>(out var value) && yesNo == value,
    string text => asked.TryGetValue<string>(out var value) && text == value,
    _ => false,
  };

  private static Dictionary<string, object?> Describe(IAppliedSubassemblyParam parameter) => new()
  {
    ["parameter"] = parameter.KeyName,
    ["label"] = parameter.DisplayName,
    ["value"] = Plain(parameter.ValueAsObject),
    // Once a value is overridden, Civil 3D gives the override here too (seen live 2026-12-31).
    ["designValue"] = parameter.IsOverriden ? null : Plain(parameter.DesignValueAsObject),
    ["overridden"] = parameter.IsOverriden,
    ["comment"] = string.IsNullOrWhiteSpace(parameter.Comment) ? null : parameter.Comment,
  };

  private static object? Plain(object? value) => value switch
  {
    null => null,
    double number => double.IsFinite(number) ? Math.Round(number, 6) : null,
    int or bool or string => value,
    _ => value.ToString(),
  };

  private static List<Dictionary<string, object?>> Overridden(Baseline baseline) =>
    baseline.BaselineRegions.Cast<BaselineRegion>().Select((region, index) => new Dictionary<string, object?>
    {
      ["regionIndex"] = index,
      ["name"] = region.Name,
      ["stations"] = region.GetOverriddenStations().Select(item => new Dictionary<string, object?>
      {
        ["station"] = Math.Round(item.Station, 4),
        ["parameter"] = item.IsParameterOverridden,
        ["shape"] = item.IsGeometryOverridden,
      }).ToList(),
    }).ToList();

  private static string Stations(Baseline baseline)
  {
    var stations = baseline.BaselineRegions.Cast<BaselineRegion>().SelectMany(region => region.GetOverriddenStations())
      .Select(item => item.Station.ToString("0.###", CultureInfo.InvariantCulture)).Take(30).ToList();
    return stations.Count == 0 ? "none" : string.Join(", ", stations);
  }
}
