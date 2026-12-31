// IntersectionCreator.cs - makes an intersection of two roads, for civil3d_intersection action=create (JSON-RPC
// createIntersection). The API can read intersections but not make one, so this runs Civil 3D's own Create Intersection
// with its window filled in out of sight (WizardDriver). Worked out live on 2027 (2026-12-31):
//   - the widths, slopes, curb radius and whether to make a corridor come from the drawing's command settings
//     (SettingsCmdCreateIntersection), which are set for this one run and put back;
//   - at a crossing the command asks which road is the main one, and takes the alignment as an object; at a T it doesn't
//     ask, because the road that runs through has to be it;
//   - it bends the side road's design profile near the crossing to meet the main road's crown, without a word. So the
//     profile is compared before and after, and the answer says what changed.
// One undo step, taken back when it fails (WizardCommand). What was made is read back.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;

namespace Civil3DMcpPlugin;

/// <summary>Runs Create Intersection for the AI and checks what came of it.</summary>
internal static class IntersectionCreator
{
  private const string Title = "Create Intersection";
  private const double Tolerance = 0.01;

  /// <summary>
  /// createIntersection (changes the drawing, one undo step): the intersection of <c>mainRoadAlignment</c>, which runs
  /// through, and <c>intersectingRoadAlignment</c>, which crosses it or ends on it. <c>x</c>, <c>y</c> pick the crossing
  /// when they meet more than once. Optional: <c>name</c>; <c>crowns</c> main_road (default: the side road is bent to
  /// the main road's crown) or all; edge of pavement widths <c>mainLeftWidth</c>, <c>mainRightWidth</c>,
  /// <c>sideLeftWidth</c>, <c>sideRightWidth</c>; <c>curbRadius</c>; cross slopes <c>mainSlopePercent</c>,
  /// <c>sideSlopePercent</c> (minus falls to the outside); <c>createCorridor</c> (default true: with Civil 3D's own
  /// intersection assemblies, daylighting to <c>surfaceName</c>). What isn't given is the drawing's own setting.
  /// Returns what was made and how the side road's profile changed. CIVIL3D.INVALID_INPUT for roads that don't meet, a road
  /// without a design profile or a main road that ends there; CIVIL3D.CONFLICT for a name in use or an intersection
  /// already there; CIVIL3D.COMMAND_FAILED when Civil 3D made none.
  /// </summary>
  public static async Task<object?> CreateAsync(JsonObject? parameters)
  {
    var mainName = PluginRuntime.GetRequiredString(parameters, "mainRoadAlignment");
    var sideName = PluginRuntime.GetRequiredString(parameters, "intersectingRoadAlignment");
    var name = PluginRuntime.GetOptionalString(parameters, "name")?.Trim();
    var crowns = PluginRuntime.GetOptionalString(parameters, "crowns") ?? "main_road";
    if (crowns is not ("main_road" or "all")) throw Invalid("crowns must be main_road or all.");
    var createCorridor = PluginRuntime.GetOptionalBool(parameters, "createCorridor") ?? true;
    var surfaceName = PluginRuntime.GetOptionalString(parameters, "surfaceName")?.Trim();
    if (!createCorridor && surfaceName != null) throw Invalid("surfaceName is what the corridor daylights to; it needs createCorridor=true.");
    var (x, y) = (PluginRuntime.GetOptionalDouble(parameters, "x"), PluginRuntime.GetOptionalDouble(parameters, "y"));
    if (x.HasValue != y.HasValue) throw Invalid("Give x and y together.");
    double? Positive(double? value, string key) => value is not { } given ? null
      : double.IsFinite(given) && given > 0 ? given : throw Invalid($"{key} must be above 0.");
    double? Slope(double? value, string key) => value is not { } given ? null
      : Math.Abs(given) <= 20 ? given / 100 : throw Invalid($"{key} is a percent, like -2; {given} is too steep.");
    var mainLeft = Positive(PluginRuntime.GetOptionalDouble(parameters, "mainLeftWidth"), "mainLeftWidth");
    var mainRight = Positive(PluginRuntime.GetOptionalDouble(parameters, "mainRightWidth"), "mainRightWidth");
    var sideLeft = Positive(PluginRuntime.GetOptionalDouble(parameters, "sideLeftWidth"), "sideLeftWidth");
    var sideRight = Positive(PluginRuntime.GetOptionalDouble(parameters, "sideRightWidth"), "sideRightWidth");
    var radius = Positive(PluginRuntime.GetOptionalDouble(parameters, "curbRadius"), "curbRadius");
    var mainSlope = Slope(PluginRuntime.GetOptionalDouble(parameters, "mainSlopePercent"), "mainSlopePercent");
    var sideSlope = Slope(PluginRuntime.GetOptionalDouble(parameters, "sideSlopePercent"), "sideSlopePercent");

    return await WizardCommand.RunAsync(async (document, civilDoc, _) =>
    {
      var database = document.Database;
      ObjectId mainId, sideId;
      Point3d crossing;
      bool tee;
      List<(double Station, double Elevation)> sideBefore;
      ObjectId sideProfileId;
      HashSet<ObjectId> before, corridorsBefore;
      using (var reading = database.TransactionManager.StartOpenCloseTransaction())
      {
        var main = CivilObjectUtils.FindAlignmentByName(civilDoc, reading, mainName);
        var side = CivilObjectUtils.FindAlignmentByName(civilDoc, reading, sideName);
        (mainId, sideId) = (main.ObjectId, side.ObjectId);
        if (mainId == sideId) throw Invalid("The two roads are the same alignment.");
        crossing = Crossing(main, side, x is { } atX ? new Point3d(atX, y!.Value, 0) : null);
        if (EndsAt(main, crossing)) throw Invalid($"'{main.Name}' ends at the crossing, so it can't be the main road there: the main road has to run through. Swap the two roads, or lengthen it.");
        tee = EndsAt(side, crossing);
        DesignProfile(reading, main);
        sideProfileId = DesignProfile(reading, side);
        sideBefore = Shape(reading, sideProfileId);
        before = civilDoc.GetIntersectionIds().Cast<ObjectId>().ToHashSet();
        corridorsBefore = civilDoc.CorridorCollection.Cast<ObjectId>().ToHashSet();
        foreach (var id in before)
        {
          var other = CivilObjectUtils.GetRequiredObject<Intersection>(reading, id, OpenMode.ForRead);
          if (Flat(other.Location).DistanceTo(crossing) < 1) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Intersection '{other.Name}' is already at that crossing.");
          if (name != null && string.Equals(other.Name, name, StringComparison.OrdinalIgnoreCase)) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"There is already an intersection named '{name}'.");
        }

        if (createCorridor) surfaceName = Ground(civilDoc, reading, surfaceName);
      }

      var settings = civilDoc.Settings.GetSettings<SettingsCmdCreateIntersection>();
      var kept = Set(database, settings, crowns == "all", createCorridor, mainLeft, mainRight, sideLeft, sideRight, radius, mainSlope, sideSlope);
      try
      {
        var point = crossing.TransformBy(document.Editor.CurrentUserCoordinateSystem.Inverse());
        var command = new List<object> { "AeccCreateIntersection", point };
        if (!tee) command.Add(mainId);
        await WizardCommand.DriveAsync(document, Title, window =>
        {
          if (!string.IsNullOrEmpty(name)) window.Type(1340, 0, name);
          if (!createCorridor) return;
          window.Next("Geometry Details");
          window.Next("Corridor Regions");
          window.Choose(1237, 1, surfaceName!);
        }, "Civil 3D made no intersection", command.ToArray());
      }
      finally
      {
        try { WizardCommand.Change(database, _ => kept()); }
        catch (System.Exception exception) { PluginLog.Warn("Intersection", $"The command settings couldn't be put back: {exception.Message}"); }
      }

      using var transaction = database.TransactionManager.StartOpenCloseTransaction();
      var made = civilDoc.GetIntersectionIds().Cast<ObjectId>().Where(id => !before.Contains(id)).Select(id => CivilObjectUtils.GetRequiredObject<Intersection>(transaction, id, OpenMode.ForRead)).FirstOrDefault()
        ?? throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", "Civil 3D closed its window but made no intersection.");
      var roads = made.IntersectionRoads.ToList();
      if (roads.ElementAtOrDefault(0)?.CenterlineAlignmentId != mainId || roads.ElementAtOrDefault(1)?.CenterlineAlignmentId != sideId)
        throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"Civil 3D made an intersection of other roads than '{mainName}' (main) and '{sideName}'.");
      if (createCorridor && made.CorridorId.IsNull) throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", "Civil 3D made the intersection without the corridor.");

      var sideAfter = Shape(transaction, sideProfileId);
      var bent = !sideBefore.SequenceEqual(sideAfter);
      string? NameOf(ObjectId? id) => id is not { IsNull: false } real ? null : CivilObjectUtils.GetName(transaction.GetObject(real, OpenMode.ForRead));
      return new Dictionary<string, object?>
      {
        ["created"] = true,
        ["name"] = made.Name,
        ["handle"] = CivilObjectUtils.GetHandle(made),
        ["x"] = made.Location.X,
        ["y"] = made.Location.Y,
        ["kind"] = tee ? "T" : "crossing",
        ["mainRoadAlignment"] = NameOf(roads[0].CenterlineAlignmentId),
        ["mainRoadProfile"] = NameOf(roads[0].CenterlineProfileId),
        ["intersectingRoadAlignment"] = NameOf(roads[1].CenterlineAlignmentId),
        ["intersectingRoadProfile"] = NameOf(roads[1].CenterlineProfileId),
        ["edges"] = roads.SelectMany(road => new[] { NameOf(road.OffsetLeftAlignmentId), NameOf(road.OffsetRightAlignmentId) }).Where(edge => edge != null).ToList(),
        ["curbReturns"] = made.IntersectionRegions.Select(region => NameOf(region.CurbReturnAlignmentId)).Where(curb => curb != null).ToList(),
        ["corridor"] = NameOf(made.CorridorId),
        ["daylightSurface"] = createCorridor ? surfaceName : null,
        ["sideProfileChanged"] = bent ? new Dictionary<string, object?> { ["profile"] = NameOf(sideProfileId), ["pvisBefore"] = Pvis(sideBefore), ["pvisAfter"] = Pvis(sideAfter) } : null,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = (bent ? "Civil 3D changed the side road's design profile near the crossing to meet the main road (sideProfileChanged): tell the user. " : string.Empty)
          + (createCorridor ? $"The corridor is new, with Civil 3D's own intersection assemblies, not the user's typical sections: they check it before using quantities from it.{(civilDoc.CorridorCollection.Count > 1 ? " Other corridors along these roads still run through the intersection until their regions are cut back." : string.Empty)}" : "Only the edges, curb returns and their profiles were made, no corridor."),
      };
    });
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);

  private static Point3d Flat(Point3d point) => new(point.X, point.Y, 0);

  /// <summary>Where the two roads meet; the one nearest <paramref name="near"/> when they do more than once.</summary>
  private static Point3d Crossing(Alignment main, Alignment side, Point3d? near)
  {
    using var hits = new Point3dCollection();
    main.IntersectWith(side, Intersect.OnBothOperands, new Plane(), hits, IntPtr.Zero, IntPtr.Zero);
    var found = hits.Cast<Point3d>().Select(Flat).ToList();
    // An end that only just reaches the other road can be missed by IntersectWith.
    foreach (var end in new[] { side.StartPoint, side.EndPoint }.Select(Flat))
    {
      if (Flat(main.GetClosestPointTo(end, Vector3d.ZAxis, false)).DistanceTo(end) < Tolerance) found.Add(end);
    }

    found = found.Aggregate(new List<Point3d>(), (kept, one) => { if (!kept.Exists(other => other.DistanceTo(one) < 0.1)) kept.Add(one); return kept; });
    string List() => string.Join(", ", found.Take(10).Select(one => FormattableString.Invariant($"({one.X:0.##}, {one.Y:0.##})")));
    if (found.Count == 0) throw Invalid($"'{main.Name}' and '{side.Name}' don't meet in plan. A side road that stops short has to be lengthened to the main road's centerline first.");
    if (near is not { } wanted) return found.Count == 1 ? found[0] : throw Invalid($"The two roads meet {found.Count} times: say which with x and y: {List()}.");
    var best = found.MinBy(one => one.DistanceTo(wanted));
    return best.DistanceTo(wanted) < 5 ? best : throw Invalid($"The two roads don't meet at ({wanted.X:0.##}, {wanted.Y:0.##}). They meet at {List()}.");
  }

  private static bool EndsAt(Alignment road, Point3d point) =>
    Flat(road.StartPoint).DistanceTo(point) < Tolerance || Flat(road.EndPoint).DistanceTo(point) < Tolerance;

  /// <summary>The road's design profile: Civil 3D takes the first one, so with several it isn't clear which that is.</summary>
  private static ObjectId DesignProfile(Transaction transaction, Alignment road)
  {
    var design = road.GetProfileIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead)).Where(profile => profile.ProfileType == ProfileType.FG).ToList();
    return design.Count switch
    {
      0 => throw Invalid($"'{road.Name}' has no design profile, and an intersection needs one on both roads."),
      1 => design[0].ObjectId,
      _ => throw Invalid($"'{road.Name}' has {design.Count} design profiles ({string.Join(", ", design.Select(profile => profile.Name))}), and which one Civil 3D would use can't be chosen from here. The user makes this one with Create Intersection (Home tab), or removes the others."),
    };
  }

  private static List<(double Station, double Elevation)> Shape(Transaction transaction, ObjectId profileId) =>
    CivilObjectUtils.GetRequiredObject<Profile>(transaction, profileId, OpenMode.ForRead).PVIs.Cast<ProfilePVI>().Select(pvi => (Math.Round(pvi.RawStation, 3), Math.Round(pvi.Elevation, 3))).ToList();

  private static List<string> Pvis(List<(double Station, double Elevation)> shape) =>
    shape.Take(40).Select(pvi => FormattableString.Invariant($"{pvi.Station:0.##} at {pvi.Elevation:0.##}")).ToList();

  /// <summary>The surface to daylight to: the one named, or the only one.</summary>
  private static string Ground(CivilDocument civilDoc, Transaction transaction, string? wanted)
  {
    if (wanted != null) return CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, wanted, OpenMode.ForRead).Name;
    var all = civilDoc.GetSurfaceIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead)) ?? "").ToList();
    return all.Count switch
    {
      1 => all[0],
      0 => throw Invalid("The corridor needs a surface to daylight to, and the drawing has none. createCorridor=false makes the intersection without a corridor."),
      _ => throw Invalid($"Say which surface the corridor daylights to with surfaceName: {string.Join(", ", all.Take(20))}."),
    };
  }

  /// <summary>Sets what was given in the command's settings and returns what puts the old values back.</summary>
  private static Action Set(Database database, SettingsCmdCreateIntersection settings, bool allCrowns, bool corridor,
    double? mainLeft, double? mainRight, double? sideLeft, double? sideRight, double? radius, double? mainSlope, double? sideSlope)
  {
    var back = new List<Action>();
    WizardCommand.Change(database, _ =>
    {
      void Number(PropertyDouble property, double? value)
      {
        if (value is not { } given) return;
        var old = property.Value;
        back.Add(() => property.Value = old);
        property.Value = given;
      }

      void Flag(PropertyBoolean property, bool value)
      {
        var old = property.Value;
        back.Add(() => property.Value = old);
        property.Value = value;
      }

      var options = settings.IntersectionOptions;
      var type = options.IntersectionType.Value;
      back.Add(() => options.IntersectionType.Value = type);
      options.IntersectionType.Value = allCrowns ? IntersectionCorridorType.AllCrownsMaintained : IntersectionCorridorType.PrimaryRoadCrownMaintained;
      Flag(options.CreateIntersectionCorridors, corridor);
      Flag(options.CreateCurbReturnAlignments, true);
      Flag(options.CreateCurbReturnProfiles, true);
      Number(settings.Offsets.PrimaryRoadLeftOffset, mainLeft);
      Number(settings.Offsets.PrimaryRoadRightOffset, mainRight);
      Number(settings.Offsets.SecondaryRoadLeftOffset, sideLeft);
      Number(settings.Offsets.SecondaryRoadRightOffset, sideRight);
      Number(settings.CrossSlopes.PrimaryRoadLeftCrossSlope, mainSlope);
      Number(settings.CrossSlopes.PrimaryRoadRightCrossSlope, mainSlope);
      Number(settings.CrossSlopes.SecondaryRoadLeftCrossSlope, sideSlope);
      Number(settings.CrossSlopes.SecondaryRoadRightCrossSlope, sideSlope);
      if (radius is null) return;
      var curb = settings.CurbReturnParameters.CurbReturnType.Value;
      back.Add(() => settings.CurbReturnParameters.CurbReturnType.Value = curb);
      settings.CurbReturnParameters.CurbReturnType.Value = CurbReturnType.CircularFillet;
      Number(settings.CurbReturnParameters.CircularFilletRadius, radius);
    });
    return () => back.ForEach(one => one());
  }
}