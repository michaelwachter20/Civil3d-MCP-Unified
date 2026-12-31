// CorridorTransitionCommands.cs - parameter transitions of a corridor (a lane's width or slope changing from one station
// to another) and many regions at once, for civil3d_corridor transitions_get, transitions_set and regions_add
// (src/tools/domains/corridorDomain.ts). JSON-RPC methods: getCorridorTransitions (read), setCorridorTransitions and
// addCorridorRegions (CivilExecution.WriteAsync, one rebuild, one undo step). The region checks are the ones
// CorridorEditingCommands uses for a single region.
// Ideas from the 2026-12-29 reviews (transitions: arihov, nezolder; regions from a table: Jjo37/new-acad); written fresh.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using CivilAssembly = Autodesk.Civil.DatabaseServices.Assembly;

namespace Civil3DMcpPlugin;

/// <summary>Reads and writes corridor transitions, and adds regions from a table.</summary>
public static class CorridorTransitionCommands
{
  /// <summary>
  /// getCorridorTransitions: the transition sets of baseline <c>baselineIndex</c> (default 0) of corridor
  /// <c>corridorName</c> (required), each with its subassembly and its parameter changes by station; and, per region, the
  /// subassemblies with the parameters a transition can change and their values now. Read only.
  /// </summary>
  public static Task<object?> GetCorridorTransitionsAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);
      var baseline = CorridorEditingCommands.GetBaseline(corridor, baselineIndex);
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["baselineIndex"] = baselineIndex,
        ["baseline"] = baseline.Name,
        ["transitionSets"] = baseline.getTransitions().Select(Describe).ToList(),
        ["regions"] = baseline.BaselineRegions.Cast<BaselineRegion>().Select((region, index) => new Dictionary<string, object?>
        {
          ["regionIndex"] = index,
          ["name"] = region.Name,
          ["startStation"] = region.StartStation,
          ["endStation"] = region.EndStation,
          ["subassemblies"] = Subassemblies(transaction, region).Select(item => new Dictionary<string, object?>
          {
            ["name"] = item.Name,
            ["parameters"] = item.ParamsDouble.ToDictionary(parameter => parameter.Key, parameter => (object?)Math.Round(parameter.Value, 6)),
          }).ToList(),
        }).ToList(),
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  /// <summary>
  /// setCorridorTransitions: one transition set for subassembly <c>subassemblyName</c> of corridor <c>corridorName</c>
  /// (both required): <c>transitions</c> [{parameter, startStation, endStation, startValue, endValue, type}], where type
  /// is linear (default), bay_taper, cubic_in, cubic_out, parabolic_in, parabolic_out or reverse_parabolic. The set is
  /// called <c>setName</c> and replaces one of the same name; without setName it is the subassembly's name with
  /// " transition", which never replaces a set that is there. Every other set stays. <c>remove</c> [names] takes sets out (with no transitions, that is all it does). Values are in the
  /// parameter's own unit, as transitions_get shows it now. Each transition must lie in one region that has the
  /// subassembly. Rebuilds the corridor once. CIVIL3D.INVALID_INPUT names what is wrong before anything changes.
  /// </summary>
  public static Task<object?> SetCorridorTransitionsAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var subassemblyName = PluginRuntime.GetOptionalString(parameters, "subassemblyName");
    var rows = ReadTransitions(PluginRuntime.GetParameter(parameters, "transitions") as JsonArray);
    var remove = (PluginRuntime.GetParameter(parameters, "remove") as JsonArray)?.Select(node => node?.GetValue<string>() ?? "").Where(name => name.Length > 0).ToList() ?? new List<string>();
    if (rows.Count == 0 && remove.Count == 0) throw Bad("Give transitions (what changes where), or remove (names of sets to take out).");
    if (rows.Count > 0 && string.IsNullOrWhiteSpace(subassemblyName)) throw Bad("subassemblyName is required with transitions.");
    var givenName = PluginRuntime.GetOptionalString(parameters, "setName");
    var setName = givenName ?? subassemblyName + " transition";

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForRead);
      CivilObjectUtils.RequireOwnGeometry(corridor);
      CivilObjectUtils.RequireEditable(corridor, transaction);
      CorridorAssemblies.RequireFiles(transaction, corridor, CorridorEditingCommands.AllowMissingFiles(parameters));
      corridor.UpgradeOpen();
      var baseline = CorridorEditingCommands.GetBaseline(corridor, baselineIndex);
      var sets = baseline.getTransitions();
      foreach (var name in remove)
      {
        if (sets.All(set => !Same(set.Name, name))) throw LookupUtils.NotFound("Transition set", name, sets.Select(set => set.Name), $"on baseline '{baseline.Name}'");
      }

      var old = rows.Count > 0 ? sets.FirstOrDefault(set => Same(set.Name, setName) && !remove.Any(name => Same(set.Name, name))) : null;
      if (old != null && givenName == null)
      {
        var there = string.Join("; ", Enumerable.Range(0, old.TransitionCount).Select(old.GetTransitionAt).Select(item => item.HasStartStation && item.HasEndStation ? $"{item.ParameterName} from {item.StartStation:0.##} to {item.EndStation:0.##}" : item.ParameterName));
        throw Bad($"The baseline already has a transition set '{old.Name}' ({there}). To add another, give setName a new name; to replace that one, give setName '{old.Name}' with every transition it should have. Nothing was changed.");
      }

      var replaced = old == null ? null : Describe(old);
      var kept = sets.Where(set => !remove.Any(name => Same(set.Name, name)) && !(rows.Count > 0 && Same(set.Name, setName))).ToList();
      Dictionary<string, object?>? made = null;
      if (rows.Count > 0)
      {
        var region = RegionOf(baseline, rows);
        var subassemblies = Subassemblies(transaction, region).ToList();
        var subassembly = subassemblies.FirstOrDefault(item => Same(item.Name, subassemblyName!))
          ?? throw LookupUtils.NotFound("Subassembly", subassemblyName!, subassemblies.Select(item => item.Name), $"in the assembly of region '{region.Name}'");
        var known = subassembly.ParamsDouble.Select(parameter => parameter.Key).ToList();
        var set = new CorridorTransitionSet(setName, region, subassembly.Name, CorridorTransitionNameType.SubassemblyName);
        foreach (var row in rows)
        {
          var parameter = known.FirstOrDefault(key => Same(key, row.Parameter)) ?? throw LookupUtils.NotFound("Parameter", row.Parameter, known, $"on subassembly '{subassembly.Name}'");
          var transition = set.AddTransition(parameter);
          transition.StartStation = row.Start;
          transition.EndStation = row.End;
          transition.StartValue = row.From;
          transition.EndValue = row.To;
          transition.TransitionType = row.Type;
        }

        kept.Add(set);
        made = Describe(set);
      }

      baseline.SetTransitions(kept);
      corridor.Rebuild();
      var expected = kept.Count;
      PostCommitVerification.ExpectFact<Corridor>(corridor.ObjectId, $"the baseline has {expected} transition set(s)",
        saved => baselineIndex < saved.Baselines.Count && saved.Baselines[baselineIndex].getTransitions().Count == expected);
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["baseline"] = baseline.Name,
        ["set"] = made,
        ["replaced"] = replaced != null,
        ["replacedSet"] = replaced,
        ["removed"] = remove,
        ["transitionSets"] = baseline.getTransitions().Select(Describe).ToList(),
        ["note"] = (replaced == null ? "" : $"The set '{setName}' that was there is gone (replacedSet shows it). ") + "The corridor was rebuilt. Check a section inside the transition with section_at (exactStation=true).",
      };
    });
  }

  private sealed record Row(string Parameter, double Start, double End, double From, double To, CorridorTransitionType Type);

  private static readonly Dictionary<string, CorridorTransitionType> Types = new(StringComparer.OrdinalIgnoreCase)
  {
    ["linear"] = CorridorTransitionType.Linear, ["bay_taper"] = CorridorTransitionType.BayTaper,
    ["cubic_in"] = CorridorTransitionType.CubicIn, ["cubic_out"] = CorridorTransitionType.CubicOut,
    ["parabolic_in"] = CorridorTransitionType.ParabolicIn, ["parabolic_out"] = CorridorTransitionType.ParabolicOut,
    ["reverse_parabolic"] = CorridorTransitionType.ReverseParabolic,
  };

  private static JsonRpcDispatchException Bad(string message) => new("CIVIL3D.INVALID_INPUT", message);

  private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

  private static List<Row> ReadTransitions(JsonArray? array)
  {
    var rows = new List<Row>();
    for (var index = 0; index < (array?.Count ?? 0); index++)
    {
      if (array![index] is not JsonObject item) throw Bad($"transitions[{index}] must be an object.");
      double Number(string name) => item[name] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
        ? number : throw Bad($"transitions[{index}] needs {name} as a number.");
      var parameter = item["parameter"] is JsonValue text && text.TryGetValue<string>(out var words) && words.Trim().Length > 0
        ? words.Trim() : throw Bad($"transitions[{index}] needs parameter (transitions_get lists them).");
      var typeText = item["type"] is JsonValue kind && kind.TryGetValue<string>(out var given) ? given : "linear";
      if (!Types.TryGetValue(typeText, out var type)) throw Bad($"transitions[{index}].type must be one of {string.Join(", ", Types.Keys)}.");
      var row = new Row(parameter, Number("startStation"), Number("endStation"), Number("startValue"), Number("endValue"), type);
      if (!(row.End > row.Start)) throw Bad($"transitions[{index}]: endStation ({row.End}) must be greater than startStation ({row.Start}).");
      if (rows.FirstOrDefault(other => Same(other.Parameter, row.Parameter) && row.Start < other.End - 1e-6 && row.End > other.Start + 1e-6) is { } clash)
      {
        throw Bad($"transitions[{index}] ({row.Start:0.###} to {row.End:0.###}) overlaps another transition of {row.Parameter} ({clash.Start:0.###} to {clash.End:0.###}).");
      }

      rows.Add(row);
    }

    return rows;
  }

  /// <summary>The one region every transition lies in: a set belongs to a single region.</summary>
  private static BaselineRegion RegionOf(Baseline baseline, List<Row> rows)
  {
    double from = rows.Min(row => row.Start), to = rows.Max(row => row.End);
    var regions = baseline.BaselineRegions.Cast<BaselineRegion>().ToList();
    return regions.FirstOrDefault(region => from >= region.StartStation - 1e-3 && to <= region.EndStation + 1e-3)
      ?? throw Bad($"No region of baseline '{baseline.Name}' holds all of {from:0.###} to {to:0.###}. Regions: "
        + string.Join("; ", regions.Select(region => $"{region.Name} {region.StartStation:0.###} to {region.EndStation:0.###}"))
        + ". Set the transitions of each region in a call of its own, with its own setName. Nothing was changed.");
  }

  private static IEnumerable<Subassembly> Subassemblies(Transaction transaction, BaselineRegion region)
  {
    if (region.AssemblyId.IsNull || region.AssemblyId.IsErased) return Enumerable.Empty<Subassembly>();
    return CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, region.AssemblyId, OpenMode.ForRead)
      .Groups.Cast<AssemblyGroup>().SelectMany(group => group.GetSubassemblyIds().Cast<ObjectId>())
      .Select(id => CivilObjectUtils.GetRequiredObject<Subassembly>(transaction, id, OpenMode.ForRead));
  }

  private static Dictionary<string, object?> Describe(CorridorTransitionSet set) => new()
  {
    ["name"] = set.Name,
    ["subassembly"] = set.SubassemblyName,
    ["transitions"] = Enumerable.Range(0, set.TransitionCount).Select(set.GetTransitionAt).Select(transition => new Dictionary<string, object?>
    {
      ["parameter"] = transition.ParameterName,
      ["startStation"] = transition.HasStartStation ? transition.StartStation : null,
      ["endStation"] = transition.HasEndStation ? transition.EndStation : null,
      ["startValue"] = transition.StartValue,
      ["endValue"] = transition.EndValue,
      ["type"] = Types.FirstOrDefault(pair => pair.Value == transition.TransitionType).Key ?? transition.TransitionType.ToString(),
    }).ToList(),
  };

  // -------------------------------------------------------------------------
  // Regions from a table
  // -------------------------------------------------------------------------

  /// <summary>
  /// addCorridorRegions: every row of <c>regions</c> [{assemblyName, startStation, endStation, regionName, frequency,
  /// frequencyAtCurves, frequencyAlongProfileCurves, frequencyAlongSpirals}] (1 to 200) as a region of baseline
  /// <c>baselineIndex</c> (default 0) of corridor <c>corridorName</c>, with one rebuild at the end, where adding them one
  /// by one rebuilds each time. All or nothing: a bad row is named and leaves the corridor as it was. The same rules as a
  /// single region (on the baseline, not over another).
  /// </summary>
  public static Task<object?> AddCorridorRegionsAsync(JsonObject? parameters)
  {
    var corridorName = PluginRuntime.GetRequiredString(parameters, "corridorName");
    var baselineIndex = PluginRuntime.GetOptionalInt(parameters, "baselineIndex") ?? 0;
    var rows = PluginRuntime.GetParameter(parameters, "regions") as JsonArray;
    if (rows == null || rows.Count is 0 or > 200) throw Bad("regions must have 1 to 200 rows.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var corridor = CivilObjectUtils.FindCorridorByName(civilDoc, transaction, corridorName, OpenMode.ForWrite);
      var baseline = CorridorEditingCommands.GetBaseline(corridor, baselineIndex);
      var names = new HashSet<string>(baseline.BaselineRegions.Cast<BaselineRegion>().Select(existing => existing.Name), StringComparer.OrdinalIgnoreCase);
      var added = new List<string>();
      for (var index = 0; index < rows.Count; index++)
      {
        try
        {
          var row = rows[index] as JsonObject ?? throw Bad("must be an object.");
          var assemblyId = CorridorEditingCommands.FindAssemblyId(civilDoc, transaction, PluginRuntime.GetRequiredString(row, "assemblyName"));
          CorridorAssemblies.RequireFiles(transaction, corridor, CorridorEditingCommands.AllowMissingFiles(parameters), also: assemblyId);
          var frequency = PluginRuntime.GetOptionalDouble(row, "frequency") ?? 10.0;
          var atCurves = PluginRuntime.GetOptionalDouble(row, "frequencyAtCurves") ?? frequency;
          var alongProfile = PluginRuntime.GetOptionalDouble(row, "frequencyAlongProfileCurves") ?? frequency;
          var alongSpirals = PluginRuntime.GetOptionalDouble(row, "frequencyAlongSpirals");
          CorridorEditingCommands.RequireSpacing(frequency, atCurves, alongProfile, alongSpirals);
          var (from, to) = CorridorEditingCommands.CheckedRange(baseline, baselineIndex, corridor.Name,
            PluginRuntime.GetRequiredDouble(row, "startStation"), PluginRuntime.GetRequiredDouble(row, "endStation"), self: null);
          CorridorEditingCommands.RequireSectionCount(from, to, frequency, atCurves, alongProfile, alongSpirals);
          var name = PluginRuntime.GetOptionalString(row, "regionName");
          if (name == null)
          {
            var number = baseline.BaselineRegions.Count + 1;
            while (names.Contains($"Region {number}")) number++;
            name = $"Region {number}";
          }

          if (!names.Add(name)) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"a region named '{name}' is already on the baseline.");
          var region = baseline.BaselineRegions.Add(name, assemblyId, from, to);
          region.AppliedAssemblySetting.FrequencyAlongTangents = frequency;
          region.AppliedAssemblySetting.FrequencyAlongCurves = atCurves;
          region.AppliedAssemblySetting.FrequencyAlongProfileCurves = alongProfile;
          if (alongSpirals is { } spirals) region.AppliedAssemblySetting.FrequencyAlongSpirals = spirals;
          added.Add(region.Name);
        }
        catch (JsonRpcDispatchException exception)
        {
          throw new JsonRpcDispatchException(exception.Code, $"regions[{index}]: {exception.Message} None of the {rows.Count} regions was added.");
        }
      }

      corridor.Rebuild();
      var total = baseline.BaselineRegions.Count;
      PostCommitVerification.ExpectFact<Corridor>(corridor.ObjectId, $"the baseline has {total} regions",
        saved => baselineIndex < saved.Baselines.Count && saved.Baselines[baselineIndex].BaselineRegions.Count == total);
      return new Dictionary<string, object?>
      {
        ["corridorName"] = corridor.Name,
        ["baselineIndex"] = baselineIndex,
        ["added"] = added.Count,
        ["regions"] = baseline.BaselineRegions.Cast<BaselineRegion>().Select((region, index) => new Dictionary<string, object?>
        {
          ["regionIndex"] = index,
          ["name"] = region.Name,
          ["assemblyName"] = CivilObjectUtils.GetRequiredObject<CivilAssembly>(transaction, region.AssemblyId, OpenMode.ForRead).Name,
          ["startStation"] = region.StartStation,
          ["endStation"] = region.EndStation,
          ["new"] = added.Contains(region.Name),
        }).ToList(),
        ["note"] = "One rebuild for all of them." + CorridorEditingCommands.ListOrderNote(baseline),
      };
    });
  }
}
