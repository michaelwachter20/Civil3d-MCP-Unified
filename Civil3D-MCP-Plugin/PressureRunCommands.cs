// PressureRunCommands.cs - pressure pipe runs laid at a set depth of cover, for civil3d_pipe add_pressure_run and
// set_pressure_cover (src/tools/domains/pipeDomain.ts). JSON-RPC methods: addPressureRun, setPressureNetworkCover.
// A pressure network has no cover setting, but a pipe run has: PipeRuns.createPipeRun lays one at a depth of cover, and
// PressurePipeRun.FollowProfile moves one that is there to a depth below a profile, here the ground along the run.
// Both were checked live 2026-12-31 on a plane: every pipe at exactly the cover asked for, its parts kept.
// Writes are CivilExecution.WriteAsync (one undo step). No files.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>Lays pressure pipe runs at a depth of cover and moves existing runs to another one.</summary>
public static class PressureRunCommands
{
  /// <summary>Most pipes named one by one in an answer.</summary>
  private const int MaxListed = 100;

  /// <summary>
  /// addPressureRun (one undo step): a new pipe run <c>runName</c> in pressure network <c>networkName</c>, with pipe
  /// part <c>partName</c> of its parts list, along <c>points</c> ({x, y}, 2 to 500) or the polyline <c>polylineHandle</c>
  /// (which stays), <c>cover</c> below the network's reference surface. Civil 3D makes the run's alignment and profile and,
  /// unless <c>addBends</c> is false, bends from the parts list. Returns every new pipe's cover read back.
  /// CIVIL3D.INVALID_INPUT without a reference surface, for a bad path or cover; CIVIL3D.CONFLICT for a name in use.
  /// </summary>
  public static Task<object?> AddPressureRunAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var runName = PluginRuntime.GetRequiredString(parameters, "runName").Trim();
    var partName = PluginRuntime.GetRequiredString(parameters, "partName");
    var cover = Cover(parameters);
    var addBends = PluginRuntime.GetOptionalBool(parameters, "addBends") ?? true;
    var handle = PluginRuntime.GetOptionalString(parameters, "polylineHandle");
    var points = (PluginRuntime.GetParameter(parameters, "points") as JsonArray)?.OfType<JsonObject>()
      .Select(point => new Point2d(PluginRuntime.GetRequiredDouble(point, "x"), PluginRuntime.GetRequiredDouble(point, "y"))).ToList();
    if (points == null == string.IsNullOrWhiteSpace(handle)) throw Invalid("Give points ({x, y}, in order) or polylineHandle, one of the two.");
    if (points is { Count: < 2 or > 500 }) throw Invalid("points must hold 2 to 500 {x, y}.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = Network(civilDoc, transaction, networkName);
      var surface = Ground(transaction, network, networkName);
      if (Runs(network).Any(run => string.Equals(run.Name, runName, StringComparison.OrdinalIgnoreCase)))
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Pressure network '{networkName}' already has a pipe run '{runName}'. Nothing was changed.");
      var part = PressureNetworkCommands.FindPressurePart(transaction, network.PartsListId, partName, PressurePartType.PressurePipe);

      Polyline path;
      if (points != null)
      {
        path = new Polyline();
        foreach (var point in points)
        {
          if (path.NumberOfVertices > 0 && path.GetPoint2dAt(path.NumberOfVertices - 1).GetDistanceTo(point) < 1e-6) throw Invalid($"points has ({point.X}, {point.Y}) twice in a row. Nothing was changed.");
          path.AddVertexAt(path.NumberOfVertices, point, 0, 0, 0);
        }

        var modelSpace = (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForWrite);
        modelSpace.AppendEntity(path);
        transaction.AddNewlyCreatedDBObject(path, true);
      }
      else
      {
        path = ByHandle(database, transaction, handle!) as Polyline
          ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No polyline has handle {handle}. It must be an ordinary (2D) polyline in this drawing.");
        if (path.Closed) throw Invalid("The polyline is closed; a pipe run needs an open one. Nothing was changed.");
      }

      RequireGround(surface, path);
      var before = network.GetPipeIds().Cast<ObjectId>().ToHashSet();
      network.PipeRuns.createPipeRun(runName, path, part, cover, addBends);
      if (points != null) path.Erase(); // the run has its own alignment by now
      var created = network.GetPipeIds().Cast<ObjectId>().Where(id => !before.Contains(id)).ToList();
      if (created.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", "Civil 3D made no pipe along that path, so nothing was changed.");
      var pipes = created.Select(id => Read(transaction, id)).ToList();
      PostCommitVerification.ExpectFact<PressurePipeNetwork>(network.ObjectId, $"pipe run '{runName}'", saved => Runs(saved).Any(run => run.Name == runName));
      return new Dictionary<string, object?>
      {
        ["networkName"] = network.Name,
        ["runName"] = runName,
        ["created"] = true,
        ["cover"] = cover,
        ["surface"] = surface.Name,
        ["pipeCount"] = pipes.Count,
        ["pipes"] = pipes.Take(MaxListed).Select(pipe => pipe.ToJson(null)).ToList(),
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["warnings"] = Warnings(pipes, cover),
        ["note"] = "The run doesn't follow the ground when the surface changes; set_pressure_cover makes it follow.",
      };
    });
  }

  /// <summary>
  /// setPressureNetworkCover (one undo step): moves the pipe runs of pressure network <c>networkName</c>, all or those in
  /// <c>runNames</c>, to <c>cover</c> below the network's reference surface. Each run is made to follow a surface profile
  /// along its own alignment, made here (named after the run) unless it follows one of that surface already; it goes on
  /// following when the surface changes. <c>coverAt</c> says where the cover is held: bends (default) or
  /// cut_length (closest to uneven ground). Between those places pipes are straight, so each pipe's cover is read back,
  /// before and after. Pipes outside every run aren't moved and are listed.
  /// CIVIL3D.INVALID_INPUT without a reference surface or a run; CIVIL3D.OBJECT_NOT_FOUND for an unknown run.
  /// </summary>
  public static Task<object?> SetPressureNetworkCoverAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var cover = Cover(parameters);
    var coverAt = PluginRuntime.GetOptionalString(parameters, "coverAt") ?? "bends";
    var kind = coverAt switch
    {
      "bends" => PressurePipeRunVerticalOffsetType.OffsetAtBends,
      "cut_length" => PressurePipeRunVerticalOffsetType.CutLength,
      _ => throw Invalid("coverAt must be bends or cut_length."),
    };
    var wanted = (PluginRuntime.GetParameter(parameters, "runNames") as JsonArray)?.Select(node => node?.ToString().Trim() ?? "").Where(name => name.Length > 0).ToList();

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = Network(civilDoc, transaction, networkName);
      var surface = Ground(transaction, network, networkName);
      var all = Runs(network).ToList();
      if (all.Count == 0) throw Invalid($"Pressure network '{networkName}' has no pipe run, and only runs can be moved to a cover. add_pressure_run makes one at the cover asked for. Nothing was changed.");
      var runs = wanted is not { Count: > 0 } ? all : wanted.Distinct(StringComparer.OrdinalIgnoreCase).Select(name =>
        all.Find(run => string.Equals(run.Name, name, StringComparison.OrdinalIgnoreCase)) ?? throw LookupUtils.NotFound("Pipe run", name, all.Select(run => run.Name), $"in pressure network '{networkName}'")).ToList();

      var ofRuns = runs.Select(run => (Run: run, Pipes: PipesOf(run))).ToList();
      var before = ofRuns.SelectMany(item => item.Pipes).Distinct().ToDictionary(id => id, id => Read(transaction, id));
      foreach (var (run, _) in ofRuns)
      {
        var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, run.AlignmentId, OpenMode.ForRead);
        run.FollowProfile(GroundProfile(civilDoc, database, transaction, alignment, surface, run), kind, cover, true);
      }

      var results = new List<Dictionary<string, object?>>();
      var after = new List<PipeCover>();
      foreach (var (run, pipeIds) in ofRuns)
      {
        var now = pipeIds.Where(id => !id.IsErased).Select(id => Read(transaction, id)).ToList();
        after.AddRange(now);
        results.Add(new Dictionary<string, object?>
        {
          ["runName"] = run.Name,
          ["followsProfile"] = CivilObjectUtils.GetRequiredObject<Profile>(transaction, run.ReferenceProfileId, OpenMode.ForRead).Name,
          ["pipes"] = now.Take(MaxListed).Select(pipe => pipe.ToJson(before.GetValueOrDefault(pipe.Id))).ToList(),
        });
      }

      var inRuns = all.SelectMany(PipesOf).ToHashSet();
      var outside = network.GetPipeIds().Cast<ObjectId>().Where(id => !inRuns.Contains(id)).Select(id => Read(transaction, id).Name).ToList();
      PostCommitVerification.ExpectFact<PressurePipeNetwork>(network.ObjectId, $"{runs.Count} run(s) at cover {cover}",
        saved => Runs(saved).Where(run => runs.Any(item => item.Name == run.Name)).All(run => Math.Abs(run.VerticalOffset - cover) < 1e-6));
      return new Dictionary<string, object?>
      {
        ["networkName"] = network.Name,
        ["cover"] = cover,
        ["coverAt"] = coverAt,
        ["surface"] = surface.Name,
        ["runs"] = results,
        ["notInARun"] = outside.Count > 0 ? outside.Take(MaxListed).ToList() : null,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["warnings"] = Warnings(after, cover),
        ["note"] = "The runs now follow the ground: when the surface changes, they move with it. Fittings and services at their ends aren't checked: look at the profile."
          + (outside.Count > 0 ? " The pipes in notInARun belong to no pipe run and weren't moved." : string.Empty),
      };
    });
  }

  /// <summary>One pipe's cover; null where Civil 3D has none (a pipe beside the surface).</summary>
  private sealed record PipeCover(ObjectId Id, string Name, string Handle, double? Least, double? Most)
  {
    public Dictionary<string, object?> ToJson(PipeCover? before) => new()
    {
      ["name"] = Name,
      ["handle"] = Handle,
      ["minimumCover"] = Least,
      ["maximumCover"] = Most,
      ["minimumCoverBefore"] = before?.Least,
      ["maximumCoverBefore"] = before?.Most,
    };
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);

  private static double Cover(JsonObject? parameters)
  {
    var cover = PluginRuntime.GetRequiredDouble(parameters, "cover");
    return double.IsFinite(cover) && cover > 0 ? cover : throw Invalid("cover must be above 0: how far the top of the pipe is below the ground, in drawing units.");
  }

  private static PressurePipeNetwork Network(CivilDocument civilDoc, Transaction transaction, string name) =>
    (PressurePipeNetwork)PressureNetworkCommands.FindPressureNetworkByName(civilDoc, transaction, name, OpenMode.ForWrite);

  private static IEnumerable<PressurePipeRun> Runs(PressurePipeNetwork network) => network.PipeRuns.Cast<PressurePipeRun>();

  private static List<ObjectId> PipesOf(PressurePipeRun run)
  {
    var pipeClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(PressurePipe));
    return run.GetPartIds().Cast<ObjectId>().Where(id => id.ObjectClass.IsDerivedFrom(pipeClass)).ToList();
  }

  /// <summary>The network's reference surface: the ground its cover is measured from.</summary>
  private static Autodesk.Civil.DatabaseServices.Surface Ground(Transaction transaction, PressurePipeNetwork network, string networkName)
  {
    ObjectId id;
    try { id = network.ReferenceSurfaceId; }
    catch (System.Exception) { id = ObjectId.Null; } // a network that never had one throws instead of answering null
    if (id.IsNull) throw Invalid($"Pressure network '{networkName}' has no reference surface, so there is no ground to measure cover from. The user sets it in Pipe Network Properties, or give referenceSurface when making the network. Nothing was changed.");
    return CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Surface>(transaction, id, OpenMode.ForRead);
  }

  /// <summary>Refuses a path with a vertex beside the surface: there is no cover to lay it at there.</summary>
  private static void RequireGround(Autodesk.Civil.DatabaseServices.Surface surface, Polyline path)
  {
    for (var index = 0; index < path.NumberOfVertices; index++)
    {
      var point = path.GetPoint3dAt(index);
      if (GroundAt(surface, point.X, point.Y) == null)
        throw Invalid($"Point {index + 1} of the path ({point.X:0.###}, {point.Y:0.###}) isn't on surface '{surface.Name}', the network's reference surface. Nothing was changed.");
    }
  }

  private static double? GroundAt(Autodesk.Civil.DatabaseServices.Surface surface, double x, double y)
  {
    try { return surface.FindElevationAtXY(x, y); }
    catch (System.Exception) { return null; } // beside the surface
  }

  private static AcDbObject? ByHandle(Database database, Transaction transaction, string text) =>
    long.TryParse(text.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var value) && database.TryGetObjectId(new Handle(value), out var id) && !id.IsErased
      ? transaction.GetObject(id, OpenMode.ForRead) : null;

  private static PipeCover Read(Transaction transaction, ObjectId id)
  {
    var pipe = CivilObjectUtils.GetRequiredObject<PressurePipe>(transaction, id, OpenMode.ForRead);
    double? Value(Func<double> read)
    {
      try { return read() is var value && double.IsFinite(value) ? Math.Round(value, 4) : null; }
      catch (System.Exception) { return null; }
    }

    return new PipeCover(id, pipe.Name, CivilObjectUtils.GetHandle(pipe), Value(() => pipe.MinimumCover), Value(() => pipe.MaximumCover));
  }

  /// <summary>The ground along the run: the surface profile it follows already when that lies on this surface, else a new one.</summary>
  private static ObjectId GroundProfile(CivilDocument civilDoc, Database database, Transaction transaction, Alignment alignment, Autodesk.Civil.DatabaseServices.Surface surface, PressurePipeRun run)
  {
    if (!run.ReferenceProfileId.IsNull && transaction.GetObject(run.ReferenceProfileId, OpenMode.ForRead) is Profile follows
      && follows.ProfileType == ProfileType.EG && follows.DataSourceId == surface.ObjectId && follows.Offset == 0) return follows.ObjectId;

    var used = alignment.GetProfileIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead).Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var name = $"{run.Name} - {surface.Name}";
    for (var number = 2; used.Contains(name); number++) name = $"{run.Name} - {surface.Name} ({number})";
    var id = Profile.CreateFromSurface(name, alignment.ObjectId, surface.ObjectId,
      LookupUtils.GetObjectLayerId(civilDoc, database, transaction, null, SettingsObjectLayerType.Profile),
      LookupUtils.GetProfileStyleId(civilDoc, transaction, null), LookupUtils.GetProfileLabelSetId(civilDoc, transaction, null));
    var made = CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead);
    if (made.EndingStation - made.StartingStation < alignment.Length - 0.1)
      throw Invalid($"Pipe run '{run.Name}' goes past the edge of surface '{surface.Name}', so there is no ground to follow all along it. Nothing was changed.");
    return id;
  }

  private static List<string>? Warnings(List<PipeCover> pipes, double cover)
  {
    var warnings = new List<string>();
    var shallow = pipes.Where(pipe => pipe.Least < cover - 0.01).ToList();
    if (shallow.Count > 0)
      warnings.Add($"{shallow.Count} pipe(s) have less than {cover} of cover somewhere, because the ground isn't even between the places where the cover is held: {string.Join(", ", shallow.Take(12).Select(pipe => $"{pipe.Name} {pipe.Least:0.##}"))}. set_pressure_cover with a deeper cover, or coverAt=cut_length, brings them down.");
    var unknown = pipes.Count(pipe => pipe.Least == null);
    if (unknown > 0) warnings.Add($"Civil 3D gives no cover for {unknown} pipe(s): they may leave the surface.");
    return warnings.Count > 0 ? warnings : null;
  }
}