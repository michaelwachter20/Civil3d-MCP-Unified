// ProfilePviEditCommands.cs - profileEditPvis (civil3d_profile action=edit_pvis, src/tools/domains/profileDomain.ts):
// raises, lowers or moves the PVIs a design profile already has. The profile stays the same object, so its labels, its
// profile views and the corridors on it stay connected; deleting and adding PVIs again lost the curves. One
// CivilExecution.WriteAsync (one undo step). The layout check is StationMath.PviLayout (no Autodesk types, tested by
// tests/FileBoundaryHarness). Idea and the facts on curves from nezolder/civil3d-mcp-roslyn (MIT, live on Civil 3D
// 2025.2.6); written fresh, 2026-12-29. No file access.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Editing a design profile's existing PVIs in place.</summary>
public static class ProfilePviEditCommands
{
  /// <summary>Largest difference between what was planned and what Civil 3D reads back.</summary>
  private const double Exact = 0.0005;

  /// <summary>One PVI as it is now. <c>Length</c> or <c>K</c> (per percent) says what its curve keeps when a tangent moves;
  /// <c>Other</c> marks a curve that isn't a free symmetric parabola set by length or K; <c>CivilK</c> is Civil 3D's own
  /// K, to make the curve again.</summary>
  private sealed record Pvi(double Station, double Elevation, double? Length, double? K, double CivilK, bool Other, double CurveStart, double CurveEnd)
  {
    public bool HasCurve => Other || Length.HasValue || K.HasValue;
  }

  /// <summary>
  /// profileEditPvis (changes the drawing, one undo step): edits the PVIs of design profile <c>profileName</c> of
  /// <c>alignmentName</c> (both required). <c>edits</c> is [{station, newStation?, elevation?, raiseBy?}], station being
  /// a present PVI's (within 1 unit; raw stations); <c>raiseBy</c> with optional <c>startStation</c>/<c>endStation</c>
  /// raises every PVI in that range (negative lowers). A curve keeps its length, or its K when it was set by K. Everything
  /// is checked first (no PVI past its neighbour, curves still fit, stations on the alignment) and read back before the
  /// commit, so a refusal changes nothing. Answers each PVI's old and new values, curves whose length changed, and the
  /// corridors to rebuild. CIVIL3D.INVALID_INPUT for nothing to do, a bad row, a profile that isn't a design profile, a
  /// layout that doesn't work or an unusual curve next to an edited PVI; CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// alignment, profile or PVI; CIVIL3D.READ_ONLY_OBJECT for a data reference; CIVIL3D.API_ERROR when Civil 3D refuses
  /// or the profile reads back differently (rolled back).
  /// </summary>
  public static Task<object?> EditPvisAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var profileName = PluginRuntime.GetRequiredString(parameters, "profileName");
    var raiseBy = PluginRuntime.GetOptionalDouble(parameters, "raiseBy");
    var raiseFrom = PluginRuntime.GetOptionalDouble(parameters, "startStation");
    var raiseTo = PluginRuntime.GetOptionalDouble(parameters, "endStation");
    var rows = ReadEdits(PluginRuntime.GetParameter(parameters, "edits") as JsonArray);
    if (rows.Count == 0 && raiseBy is null or 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Nothing to edit: give edits [{station, newStation?, elevation?, raiseBy?}], or raiseBy (with startStation/endStation for part of the profile).");
    }

    if (raiseBy is null && (raiseFrom ?? raiseTo) is not null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "startStation and endStation only limit raiseBy, which isn't given: leave them out, or give raiseBy.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var profile = CivilObjectUtils.FindProfileByName(alignment, transaction, profileName, OpenMode.ForWrite);
      CivilObjectUtils.RequireOwnGeometry(profile);
      if (profile.ProfileType != ProfileType.FG)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Profile '{profile.Name}' is not a design (layout) profile but {profile.ProfileType}: its shape comes from what it was made from, so its PVIs can't be edited.");
      }

      var now = ReadPvis(profile);
      if (now.Count < 2)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Profile '{profile.Name}' has fewer than two PVIs: add them with add_pvis.");
      }

      RequireCurrentPvis(profile, now);

      var plan = now.Select(pvi => (pvi.Station, pvi.Elevation)).ToArray();
      foreach (var row in rows)
      {
        var index = IndexAt(now, row.Station);
        if (plan[index] != (now[index].Station, now[index].Elevation))
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Two edits name the PVI at station {now[index].Station:0.###}. Nothing was changed.");
        }

        plan[index] = (row.NewStation ?? now[index].Station, (row.Elevation ?? now[index].Elevation) + (row.RaiseBy ?? 0));
      }

      if (raiseBy is { } raise)
      {
        for (var i = 0; i < now.Count; i++)
        {
          if (now[i].Station >= (raiseFrom ?? double.MinValue) - Exact && now[i].Station <= (raiseTo ?? double.MaxValue) + Exact) plan[i].Elevation += raise;
        }
      }

      var edited = Enumerable.Range(0, now.Count).Where(i => plan[i] != (now[i].Station, now[i].Elevation)).ToList();
      if (edited.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "The edits change nothing: no PVI is in the range, or every value is already there.");
      }

      var problems = new List<string>();
      foreach (var i in edited)
      {
        if (plan[i].Station < alignment.StartingStation - 1e-6 || plan[i].Station > alignment.EndingStation + 1e-6)
        {
          problems.Add($"Station {plan[i].Station} is off alignment '{alignment.Name}' ({alignment.StartingStation} to {alignment.EndingStation}).");
        }
      }

      // A PVI's edit changes the grades of its two tangents, and with them the curves at its neighbours.
      var touched = edited.SelectMany(i => new[] { i - 1, i, i + 1 }).Where(i => i >= 0 && i < now.Count).Distinct().OrderBy(i => i).ToList();
      problems.AddRange(touched.Where(i => now[i].Other).Select(i =>
        $"The curve at station {now[i].Station:0.###} isn't a symmetric parabola set by length or K, so its new shape can't be worked out: edit it in Civil 3D."));
      var layout = StationMath.PviLayout(now.Select((pvi, i) => (plan[i].Station, plan[i].Elevation, pvi.Other ? pvi.CurveEnd - pvi.CurveStart : pvi.Length, pvi.K)).ToList());
      problems.AddRange(layout.Problems);
      if (problems.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Nothing was changed: " + string.Join(" ", problems));
      }

      Apply(profile, now, plan, edited, touched);
      RequireAsPlanned(profile, now, plan, layout.Lengths);

      List<Pvi>? committed = null; // read once for all the checks
      foreach (var i in edited)
      {
        var (station, elevation) = plan[i];
        PostCommitVerification.ExpectFact<Profile>(profile.ObjectId, $"PVI at station {station:0.###}, elevation {elevation:0.###}",
          saved => (committed ??= ReadPvis(saved)).Any(pvi => Math.Abs(pvi.Station - station) < 0.001 && Math.Abs(pvi.Elevation - elevation) < 0.001));
      }

      var corridors = CorridorAssemblies.CorridorsOnProfile(civilDoc, transaction, profile.ObjectId);
      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["profileName"] = profile.Name,
        ["pvisEdited"] = edited.Select(i => new Dictionary<string, object?>
        {
          ["station"] = plan[i].Station,
          ["elevation"] = plan[i].Elevation,
          ["previousStation"] = now[i].Station,
          ["previousElevation"] = now[i].Elevation,
        }).ToList(),
        ["curvesChanged"] = touched
          .Where(i => now[i].HasCurve && Math.Abs(layout.Lengths[i]!.Value - (now[i].CurveEnd - now[i].CurveStart)) > Exact)
          .Select(i => new Dictionary<string, object?>
          {
            ["station"] = plan[i].Station,
            ["length"] = Math.Round(layout.Lengths[i]!.Value, 4),
            ["previousLength"] = Math.Round(now[i].CurveEnd - now[i].CurveStart, 4),
            ["keeps"] = "K",
          }).ToList(),
        ["startStation"] = profile.StartingStation,
        ["endStation"] = profile.EndingStation,
        ["corridorsToRebuild"] = corridors,
        ["note"] = corridors.Count > 0
          ? $"Corridor(s) {string.Join(", ", corridors)} follow this profile and still have the old heights: rebuild them now (civil3d_corridor action=rebuild)."
          : null,
        ["stationNote"] = AlignmentCommands.RawStationNote(alignment),
        ["success"] = true,
      };
    });
  }

  /// <summary>The rows of <c>edits</c>, each with a station and at least one change; CIVIL3D.INVALID_INPUT otherwise.</summary>
  private static List<(double Station, double? NewStation, double? Elevation, double? RaiseBy)> ReadEdits(JsonArray? edits)
  {
    var rows = new List<(double, double?, double?, double?)>();
    for (var index = 0; index < (edits?.Count ?? 0); index++)
    {
      double? Number(string key) => (edits![index] as JsonObject)?[key] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;
      var (newStation, elevation, raise) = (Number("newStation"), Number("elevation"), Number("raiseBy"));
      if (Number("station") is not { } station || newStation == null && elevation == null && raise == null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"edits[{index}] needs a numeric station and at least one of newStation, elevation or raiseBy.");
      }

      if (elevation != null && raise != null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"edits[{index}] has both elevation and raiseBy: give one of them.");
      }

      rows.Add((station, newStation, elevation, raise));
    }

    return rows;
  }

  /// <summary>The profile's PVIs in station order with what each curve keeps.</summary>
  private static List<Pvi> ReadPvis(Profile profile)
  {
    var pvis = new List<Pvi>();
    foreach (ProfilePVI pvi in profile.PVIs)
    {
      if (pvi.VerticalCurve is not { } curve)
      {
        pvis.Add(new Pvi(pvi.RawStation, pvi.Elevation, null, null, 0, false, pvi.RawStation, pvi.RawStation));
        continue;
      }

      var length = curve.EndStation - curve.StartStation;
      double? byLength = null, byK = null;
      var civilK = 0.0;
      if (curve is ProfileParabolaSymmetric parabola && curve.Constraint1 == ProfileEntityConstraintType.Free)
      {
        civilK = parabola.K;
        var change = Math.Abs(parabola.GradeOut - parabola.GradeIn) * 100;
        if (curve.Constraint2 == EntityVerticalConstraintType.CurveLength) byLength = length;
        else if (curve.Constraint2 is EntityVerticalConstraintType.KValue or EntityVerticalConstraintType.Radius && change > 1e-9) byK = length / change;
      }

      pvis.Add(new Pvi(pvi.RawStation, pvi.Elevation, byLength, byK, civilK, byLength == null && byK == null, curve.StartStation, curve.EndStation));
    }

    return pvis.OrderBy(pvi => pvi.Station).ToList();
  }

  /// <summary>
  /// Refuses when Civil 3D's PVI list lacks an end of the profile. Right after an earlier change the list can lag behind
  /// the geometry (ProfileEditCommands.PviPoints), and an edit would then leave that PVI out without a word.
  /// </summary>
  private static void RequireCurrentPvis(Profile profile, IReadOnlyList<Pvi> pvis)
  {
    var entities = profile.Entities.Cast<ProfileEntity>().ToList();
    if (entities.Count == 0) return;
    var (start, end) = (entities.Min(entity => entity.StartStation), entities.Max(entity => entity.EndStation));
    if (Math.Abs(pvis[0].Station - start) > 0.001 || Math.Abs(pvis[^1].Station - end) > 0.001)
    {
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
        $"Civil 3D's list of PVIs for profile '{profile.Name}' ({pvis[0].Station:0.###} to {pvis[^1].Station:0.###}) hasn't caught up with its geometry ({start:0.###} to {end:0.###}) after an earlier change. " +
        "Nothing was changed: run it again; if it says the same, regenerate the drawing (REGEN) first.");
    }
  }

  /// <summary>The PVI within 1 unit of <paramref name="station"/>, as the other PVI edits take it; CIVIL3D.OBJECT_NOT_FOUND naming the nearest.</summary>
  private static int IndexAt(IReadOnlyList<Pvi> pvis, double station)
  {
    var nearest = Enumerable.Range(0, pvis.Count).OrderBy(i => Math.Abs(pvis[i].Station - station)).First();
    return Math.Abs(pvis[nearest].Station - station) <= 1.0
      ? nearest
      : throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No PVI at station {station}: the nearest is at {pvis[nearest].Station:0.###}. Nothing was changed.");
  }

  /// <summary>
  /// Makes the edits. One PVI raised or lowered is set directly. With more, or a move, a step on the way may not fit the
  /// curves although the result does, so the curves next to the edited PVIs are taken out first and made again after.
  /// PVIs moving up-station go from the last one, then those moving down-station from the first: Civil 3D silently
  /// reorders a PVI that passes another.
  /// </summary>
  private static void Apply(Profile profile, IReadOnlyList<Pvi> now, IReadOnlyList<(double Station, double Elevation)> plan, IReadOnlyList<int> edited, IReadOnlyList<int> touched)
  {
    var moved = edited.Where(i => plan[i].Station != now[i].Station).ToList();
    var remade = edited.Count > 1 || moved.Count > 0 ? touched.Where(i => now[i].HasCurve).ToList() : new List<int>();
    var step = string.Empty;
    try
    {
      foreach (var i in remade)
      {
        step = $"take out the curve at station {now[i].Station:0.###}";
        profile.Entities.Remove(At(profile, now[i].Station).VerticalCurve);
      }

      foreach (var i in moved.Where(i => plan[i].Station > now[i].Station).Reverse().Concat(moved.Where(i => plan[i].Station < now[i].Station)))
      {
        step = $"move the PVI from station {now[i].Station:0.###} to {plan[i].Station:0.###}";
        At(profile, now[i].Station).RawStation = plan[i].Station;
      }

      foreach (var i in edited.Where(i => plan[i].Elevation != now[i].Elevation))
      {
        step = $"set the PVI at station {plan[i].Station:0.###} to elevation {plan[i].Elevation:0.###}";
        At(profile, plan[i].Station).Elevation = plan[i].Elevation;
      }

      foreach (var i in remade)
      {
        step = $"make the curve at station {plan[i].Station:0.###} again";
        if (now[i].Length is { } length) profile.Entities.AddFreeSymmetricParabolaByPVIAndCurveLength(At(profile, plan[i].Station), length);
        else profile.Entities.AddFreeSymmetricParabolaByPVIAndK(At(profile, plan[i].Station), now[i].CivilK);
      }
    }
    catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or ArgumentException or InvalidOperationException)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D refused to {step} ({exception.Message}). Nothing was changed.");
    }
  }

  private static ProfilePVI At(Profile profile, double station)
  {
    var nearest = profile.PVIs.Cast<ProfilePVI>().OrderBy(pvi => Math.Abs(pvi.RawStation - station)).FirstOrDefault();
    return nearest != null && Math.Abs(nearest.RawStation - station) <= Exact
      ? nearest
      : throw new InvalidOperationException($"the PVI at station {station:0.###} wasn't found while editing");
  }

  /// <summary>Reads the profile back and refuses (rolling the edit back) when it isn't the planned layout.</summary>
  private static void RequireAsPlanned(Profile profile, IReadOnlyList<Pvi> before, IReadOnlyList<(double Station, double Elevation)> plan, IReadOnlyList<double?> lengths)
  {
    var after = ReadPvis(profile);
    string? wrong = after.Count != plan.Count ? $"it has {after.Count} PVIs instead of {plan.Count}" : null;
    for (var i = 0; wrong == null && i < plan.Count; i++)
    {
      if (Math.Abs(after[i].Station - plan[i].Station) > Exact || Math.Abs(after[i].Elevation - plan[i].Elevation) > Exact)
      {
        wrong = $"the PVI at station {plan[i].Station:0.###}, elevation {plan[i].Elevation:0.###} is at {after[i].Station:0.###}, {after[i].Elevation:0.###}";
      }
      else if (after[i].HasCurve != before[i].HasCurve
        || lengths[i] is { } length && Math.Abs(after[i].CurveEnd - after[i].CurveStart - length) > Math.Max(0.01, length * 1e-4))
      {
        wrong = $"the curve at station {plan[i].Station:0.###} is {after[i].CurveEnd - after[i].CurveStart:0.###} long instead of {lengths[i] ?? 0:0.###}";
      }
    }

    if (wrong != null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D didn't make profile '{profile.Name}' as asked ({wrong}), so nothing was changed. Try fewer PVIs at a time.");
    }
  }
}
