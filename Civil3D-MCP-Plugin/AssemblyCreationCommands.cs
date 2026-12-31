// Corridor assemblies: list, inspect, create, add stock subassemblies, edit or delete a subassembly.
// JSON-RPC methods (CommandDispatcher): listAssemblies, getAssembly, createAssembly, createSubassembly, editAssembly.
// Called by src/tools/domains/assemblyDomain.ts (civil3d_assembly).
// listAssemblies/getAssembly use CivilExecution.ReadAsync; createAssembly, createSubassembly and editAssembly use
// WriteAsync (one undo step; a thrown error leaves the transaction uncommitted, so nothing changes). Subassemblies
// come from Civil 3D's stock catalog (ImportStockSubassembly); their parameters live in ParamsDouble/Long/String.
// Late-bound property access for non-stock subassemblies goes through Civil3DCompatibility. No file access.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>
/// Assembly operations implemented with the documented Civil 3D API.
/// Dynamic stock-subassembly parameters are the only compatibility access.
/// </summary>
public static class AssemblyCreationCommands
{
  // A stock subassembly's Side parameter.
  private const int SideRight = 0;
  private const int SideLeft = 1;

  /// <summary>
  /// listAssemblies: every assembly (name, handle, subassembly count, type) with the corridors whose regions use it
  /// (<c>usedByCorridors</c>). Read only; no parameters.
  /// </summary>
  public static Task<object?> ListAssembliesAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var regions = new List<(ObjectId Assembly, string Corridor)>();
      foreach (ObjectId corridorId in civilDoc.CorridorCollection)
      {
        var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForRead);
        foreach (var baseline in corridor.Baselines)
        {
          foreach (BaselineRegion region in baseline.BaselineRegions)
          {
            regions.Add((region.AssemblyId, corridor.Name));
          }
        }
      }

      var assemblies = civilDoc.AssemblyCollection
        .Select(id => CivilObjectUtils.GetRequiredObject<Assembly>(transaction, id, OpenMode.ForRead))
        .Select(assembly =>
        {
          var summary = ToAssemblySummary(assembly);
          summary["usedByCorridors"] = regions.Where(region => region.Assembly == assembly.ObjectId).Select(region => region.Corridor).Distinct().ToList();
          return summary;
        })
        .ToList();

      return new Dictionary<string, object?> { ["assemblies"] = assemblies };
    });
  }

  /// <summary>
  /// getAssembly: assembly <c>name</c> (required) with style, type, its subassemblies (name, handle, type, side,
  /// parameters) and the corridors that use it. Read only. CIVIL3D.OBJECT_NOT_FOUND for an unknown assembly.
  /// </summary>
  public static Task<object?> GetAssemblyAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, name, OpenMode.ForRead);
      var usedByCorridors = new List<string>();

      foreach (ObjectId corridorId in civilDoc.CorridorCollection)
      {
        var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForRead);
        foreach (Baseline baseline in corridor.Baselines)
        {
          foreach (BaselineRegion region in baseline.BaselineRegions)
          {
            if (region.AssemblyId == assembly.ObjectId && !usedByCorridors.Contains(corridor.Name))
              usedByCorridors.Add(corridor.Name);
          }
        }
      }

      return new Dictionary<string, object?>
      {
        ["name"] = assembly.Name,
        ["handle"] = CivilObjectUtils.GetHandle(assembly),
        ["subassemblyCount"] = GetSubassemblyIds(assembly).Count,
        ["style"] = GetStyleName(assembly, transaction) ?? string.Empty,
        ["type"] = assembly.Type.ToString(),
        ["subassemblies"] = GetSubassemblies(assembly, transaction),
        ["usedByCorridors"] = usedByCorridors,
      };
    });
  }

  /// <summary>
  /// createAssembly: adds an empty assembly <c>name</c> at (<c>insertX</c>, <c>insertY</c>) of type
  /// <c>assemblyType</c> (an AssemblyType enum name, case-insensitive), all required, with optional
  /// <c>description</c>. Changes the drawing. CIVIL3D.INVALID_INPUT for an unknown assembly type (the message lists
  /// the valid ones), CIVIL3D.CONFLICT for a name already taken.
  /// </summary>
  public static Task<object?> CreateAssemblyAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var insertX = PluginRuntime.GetRequiredDouble(parameters, "insertX");
    var insertY = PluginRuntime.GetRequiredDouble(parameters, "insertY");
    var description = PluginRuntime.GetOptionalString(parameters, "description") ?? string.Empty;
    var assemblyTypeText = PluginRuntime.GetRequiredString(parameters, "assemblyType");
    // 2026-12-03 review: Enum.TryParse also takes numbers, so "99" became an AssemblyType no name stands for. Only a
    // defined name is accepted.
    if (!Enum.TryParse<AssemblyType>(assemblyTypeText, ignoreCase: true, out var assemblyType)
      || !Enum.IsDefined(assemblyType)
      || assemblyTypeText.Trim().Length == 0 || char.IsDigit(assemblyTypeText.Trim()[0]) || assemblyTypeText.Trim()[0] is '-' or '+')
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        $"Invalid assemblyType '{assemblyTypeText}'. Use {string.Join(", ", Enum.GetNames<AssemblyType>())}.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // Civil 3D answers a taken name with a bare ArgumentException; say what it is.
      foreach (ObjectId existingId in civilDoc.AssemblyCollection)
      {
        var existing = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, existingId, OpenMode.ForRead);
        if (string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"An assembly named '{existing.Name}' is already in this drawing; pick another name.");
        }
      }

      var assemblyId = civilDoc.AssemblyCollection.Add(name, assemblyType, new Point3d(insertX, insertY, 0));
      var assembly = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, assemblyId, OpenMode.ForWrite);
      assembly.Description = description;

      return new Dictionary<string, object?>
      {
        ["name"] = assembly.Name,
        ["handle"] = CivilObjectUtils.GetHandle(assembly),
        ["insertX"] = insertX,
        ["insertY"] = insertY,
        ["assemblyType"] = assembly.Type.ToString(),
        ["created"] = true,
      };
    });
  }

  /// <summary>
  /// createSubassembly: imports stock subassembly <c>subassemblyType</c> (e.g. BasicLane or Subassembly.BasicLane) on
  /// <c>side</c> Left, Right or Both (one per side) and attaches it to assembly <c>assemblyName</c> (all required).
  /// Like clicking the marker in Civil 3D, it hooks onto the outer top point of the last subassembly already on that
  /// side (a ditch after a lane), or to the assembly's baseline point when that side has none or <c>attach</c> is
  /// "baseline". Optional <c>parameters</c> object sets its stock parameters (Width, Slope...). Each is named
  /// "&lt;type&gt; - &lt;side&gt;" (with " (2)", " (3)" ... when taken). Changes the drawing. Returns each one's name, handle,
  /// side and what it was attached to. Throws CIVIL3D.INVALID_INPUT for a bad side or attach, or a parameter the
  /// subassembly doesn't have (message lists its parameters), CIVIL3D.API_ERROR when it has no Side parameter,
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown assembly.
  /// </summary>
  public static Task<object?> CreateSubassemblyAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var subassemblyType = PluginRuntime.GetRequiredString(parameters, "subassemblyType");
    var side = PluginRuntime.GetRequiredString(parameters, "side");
    if (!new[] { "Left", "Right", "Both" }.Contains(side, StringComparer.OrdinalIgnoreCase))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "side must be Left, Right, or Both.");
    var attach = PluginRuntime.GetOptionalString(parameters, "attach") ?? "outer";
    if (!new[] { "outer", "baseline" }.Contains(attach, StringComparer.OrdinalIgnoreCase))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "attach must be outer (the default: after the last subassembly on that side) or baseline.");

    var subParams = ReadParameters(parameters?["parameters"] as JsonObject);
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForWrite);
      var requestedSides = side.Equals("Both", StringComparison.OrdinalIgnoreCase)
        ? new[] { "Left", "Right" }
        : new[] { side };
      var created = new List<Dictionary<string, object?>>();

      foreach (var requestedSide in requestedSides)
      {
        var sideValue = requestedSide.Equals("Left", StringComparison.OrdinalIgnoreCase) ? SideLeft : SideRight;
        // Found before the new one is added, so it isn't its own hook.
        var hook = attach.Equals("outer", StringComparison.OrdinalIgnoreCase)
          ? OuterHookPoint(assembly, transaction, sideValue)
          : null;
        var shortType = subassemblyType.Contains('.') ? subassemblyType[(subassemblyType.LastIndexOf('.') + 1)..] : subassemblyType;
        var subassemblyName = UniqueSubassemblyName(civilDoc, transaction, $"{shortType} - {(sideValue == SideLeft ? "Left" : "Right")}");
        // The stock catalog's macros are "Subassembly.BasicLane"; the short name is what people write.
        var macro = subassemblyType.Contains('.') ? subassemblyType : "Subassembly." + subassemblyType;
        var subassemblyId = civilDoc.SubassemblyCollection.ImportStockSubassembly(
          subassemblyName,
          macro,
          assembly.Location);
        var subassembly = CivilObjectUtils.GetRequiredObject<Subassembly>(transaction, subassemblyId, OpenMode.ForWrite);
        var sideParameter = subassembly.ParamsLong.FirstOrDefault(parameter => parameter.Key == "Side");
        if (sideParameter == null)
        {
          throw new JsonRpcDispatchException(
            "CIVIL3D.API_ERROR",
            $"Stock subassembly '{subassemblyType}' has no Side parameter. No implicit side was assumed.");
        }

        sideParameter.Value = sideValue;
        var unknown = subParams.Keys.Except(ApplySubassemblyParameters(subassembly, subParams), StringComparer.OrdinalIgnoreCase).ToList();
        if (unknown.Count > 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Stock subassembly '{subassemblyType}' has no parameter {string.Join(", ", unknown)}. Its parameters: {string.Join(", ", ParameterValues(subassembly).Keys)}.");
        }

        var addedId = subassemblyId;
        PostCommitVerification.ExpectFact<Assembly>(assembly.ObjectId, $"{subassemblyName} is part of {assembly.Name}",
          a => a.Groups.Cast<AssemblyGroup>().Any(group => group.GetSubassemblyIds().Cast<ObjectId>().Contains(addedId)));
        string attachedTo;
        if (hook != null)
        {
          assembly.AddSubassembly(subassemblyId, hook.Value.Point);
          attachedTo = $"{hook.Value.Owner}, point {hook.Value.Point.Index} (offset {hook.Value.Point.Offset:0.###})";
        }
        else
        {
          assembly.AddSubassembly(subassemblyId);
          attachedTo = "the assembly's baseline point (a new group)";
        }

        created.Add(new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(subassembly) ?? subassemblyName,
          ["handle"] = CivilObjectUtils.GetHandle(subassembly),
          ["side"] = sideValue == SideLeft ? "Left" : "Right",
          ["attachedTo"] = attachedTo,
        });
      }

      return new Dictionary<string, object?>
      {
        ["assemblyName"] = assemblyName,
        ["subassemblyType"] = subassemblyType,
        ["subassemblies"] = created,
        ["added"] = true,
      };
    });
  }

  /// <summary>
  /// The path when it is one of the parts Civil 3D 2027 itself installs (its Subassemblies or Assemblies folder), which
  /// may be read though it is outside the folders allowed for the user's files, as its design criteria files are
  /// (SuperelevationCommands). Null for anything else: FileBoundary decides then.
  /// </summary>
  private static string? Installed(string given, string kind, string extension)
  {
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", "C3D 2027");
    if (!Path.IsPathFullyQualified(given) || !Directory.Exists(data)) return null;
    var full = Path.GetFullPath(given);
    return Directory.GetDirectories(data).Select(language => Path.Combine(language, kind)).Where(Directory.Exists)
      .SelectMany(folder => Directory.GetFiles(folder, "*" + extension, SearchOption.AllDirectories))
      .FirstOrDefault(file => string.Equals(file, full, StringComparison.OrdinalIgnoreCase));
  }

  /// <summary>
  /// importSubassembly: brings in a Subassembly Composer part from <c>filePath</c> (.pkt) and hooks it onto assembly
  /// <c>assemblyName</c> (both required) on <c>side</c> Left or Right, as createSubassembly does (<c>attach</c> outer |
  /// baseline, optional <c>parameters</c>). <c>name</c> defaults to the file's name with the side; a part with no side
  /// of its own is placed as it is, and the answer says so. One undo step. The .pkt has to stay where Civil 3D can find
  /// it for the corridor to rebuild on another PC. CIVIL3D.OBJECT_NOT_FOUND, CIVIL3D.INVALID_INPUT and the file
  /// boundary's path errors; CIVIL3D.API_ERROR when Civil 3D can't read the file.
  /// </summary>
  public static Task<object?> ImportSubassemblyAsync(JsonObject? parameters)
  {
    var path = Installed(PluginRuntime.GetRequiredString(parameters, "filePath"), "Subassemblies", ".pkt")
      ?? FileBoundary.ResolveImportPath(PluginRuntime.GetRequiredString(parameters, "filePath"), ".pkt");
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var side = PluginRuntime.GetRequiredString(parameters, "side");
    var name = PluginRuntime.GetOptionalString(parameters, "name");
    var attach = PluginRuntime.GetOptionalString(parameters, "attach") ?? "outer";
    if (!new[] { "Left", "Right" }.Contains(side, StringComparer.OrdinalIgnoreCase)) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "side must be Left or Right.");
    if (!new[] { "outer", "baseline" }.Contains(attach, StringComparer.OrdinalIgnoreCase)) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "attach must be outer or baseline.");
    var values = ReadParameters(parameters?["parameters"] as JsonObject);
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForWrite);
      var left = side.Equals("Left", StringComparison.OrdinalIgnoreCase);
      var hook = attach.Equals("outer", StringComparison.OrdinalIgnoreCase) ? OuterHookPoint(assembly, transaction, left ? SideLeft : SideRight) : null;
      var partName = UniqueSubassemblyName(civilDoc, transaction, name ?? $"{Path.GetFileNameWithoutExtension(path)} - {(left ? "Left" : "Right")}");
      ObjectId partId;
      try
      {
        partId = civilDoc.SubassemblyCollection.ImportSACSubassembly(partName, path, assembly.Location);
      }
      catch (Exception exception) when (exception is not JsonRpcDispatchException)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D couldn't bring in {Path.GetFileName(path)}: {exception.Message} Check that it opens in Subassembly Composer. Nothing was changed.");
      }

      var part = CivilObjectUtils.GetRequiredObject<Subassembly>(transaction, partId, OpenMode.ForWrite);
      var hasSide = part.HasSide;
      if (hasSide) part.Side = left ? SubassemblySideType.Left : SubassemblySideType.Right;
      var unknown = values.Keys.Except(ApplySubassemblyParameters(part, values), StringComparer.OrdinalIgnoreCase).ToList();
      if (unknown.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"The part has no parameter {string.Join(", ", unknown)}. Its parameters: {string.Join(", ", ParameterValues(part).Keys)}. Nothing was changed.");
      }

      if (hook != null) assembly.AddSubassembly(partId, hook.Value.Point);
      else assembly.AddSubassembly(partId);
      PostCommitVerification.ExpectFact<Assembly>(assembly.ObjectId, $"{partName} is part of {assembly.Name}",
        saved => saved.Groups.Cast<AssemblyGroup>().Any(group => group.GetSubassemblyIds().Cast<ObjectId>().Contains(partId)));
      return new Dictionary<string, object?>
      {
        ["assemblyName"] = assembly.Name,
        ["name"] = part.Name,
        ["handle"] = CivilObjectUtils.GetHandle(part),
        ["filePath"] = path,
        ["side"] = hasSide ? (left ? "Left" : "Right") : null,
        ["attachedTo"] = hook != null ? $"{hook.Value.Owner}, point {hook.Value.Point.Index} (offset {hook.Value.Point.Offset:0.###})" : "the assembly's baseline point (a new group)",
        ["parameters"] = ParameterValues(part),
        ["note"] = (hasSide ? "" : "This part has no side setting, so it is drawn the way it was made. ")
          + "Keep the .pkt file: Civil 3D needs it to rebuild the corridor, on another PC too.",
      };
    });
  }

  /// <summary>
  /// importAssembly: copies assembly <c>sourceAssembly</c> out of another drawing or template <c>filePath</c> (.dwg or
  /// .dwt, only read, never opened in the editor) into this drawing at (<c>insertX</c>, <c>insertY</c>) as <c>name</c>
  /// (default the same name). With no <c>sourceAssembly</c>, the file's only assembly; with several it is refused,
  /// listing them. One undo step. CIVIL3D.CONFLICT when the name is taken here.
  /// </summary>
  public static Task<object?> ImportAssemblyAsync(JsonObject? parameters)
  {
    var path = Installed(PluginRuntime.GetRequiredString(parameters, "filePath"), "Assemblies", ".dwg")
      ?? FileBoundary.ResolveReferencePath(PluginRuntime.GetRequiredString(parameters, "filePath"), ".dwg", ".dwt");
    var sourceName = PluginRuntime.GetOptionalString(parameters, "sourceAssembly");
    var name = PluginRuntime.GetOptionalString(parameters, "name");
    var insertX = PluginRuntime.GetRequiredDouble(parameters, "insertX");
    var insertY = PluginRuntime.GetRequiredDouble(parameters, "insertY");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      using var source = new Database(false, true);
      source.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);
      source.CloseInput(true);
      List<string> available;
      using (var reader = source.TransactionManager.StartTransaction())
      {
        available = LookupUtils.NamesOf(reader, CivilDocument.GetCivilDocument(source).AssemblyCollection);
        reader.Commit();
      }

      var file = Path.GetFileName(path);
      if (available.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"{file} has no assemblies.");
      if (sourceName == null && available.Count > 1) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{file} has {available.Count} assemblies; give sourceAssembly: {string.Join(", ", available)}.");
      var wanted = sourceName == null ? available[0] : available.FirstOrDefault(item => string.Equals(item, sourceName, StringComparison.OrdinalIgnoreCase))
        ?? throw LookupUtils.NotFound("Assembly", sourceName, available, $"in {file}");
      var target = name ?? wanted;
      if (LookupUtils.NamesOf(transaction, civilDoc.AssemblyCollection).FirstOrDefault(item => string.Equals(item, target, StringComparison.OrdinalIgnoreCase)) is { } taken)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"An assembly named '{taken}' is already in this drawing; give another name.");
      }

      var id = civilDoc.AssemblyCollection.ImportAssembly(target, source, wanted, new Point3d(insertX, insertY, 0));
      var assembly = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, id, OpenMode.ForRead);
      return new Dictionary<string, object?>
      {
        ["name"] = assembly.Name,
        ["handle"] = CivilObjectUtils.GetHandle(assembly),
        ["sourceAssembly"] = wanted,
        ["filePath"] = path,
        ["insertX"] = insertX,
        ["insertY"] = insertY,
        ["subassemblies"] = GetSubassemblies(assembly, transaction),
      };
    });
  }

  /// <summary>
  /// The point a new subassembly on side <paramref name="sideValue"/> hooks onto, as Civil 3D's own "click the marker"
  /// does: the outermost point (smallest offset on the left, largest on the right; the higher one on a tie, so the top
  /// of a lane, not its subbase) of the last subassembly on that side, walking back along the chain past ones that
  /// have no points yet (a side slope draws its points only once it has a target). Null when the side has none: the
  /// caller then starts a new group at the baseline point.
  /// </summary>
  private static (Autodesk.Civil.DatabaseServices.Point Point, string Owner)? OuterHookPoint(Assembly assembly, Transaction transaction, int sideValue)
  {
    (Autodesk.Civil.DatabaseServices.Point Point, string Owner)? found = null;
    foreach (AssemblyGroup group in assembly.Groups)
    {
      foreach (ObjectId subassemblyId in group.GetSubassemblyIds())
      {
        var subassembly = CivilObjectUtils.GetRequiredObject<Subassembly>(transaction, subassemblyId, OpenMode.ForRead);
        if (subassembly.ParamsLong.FirstOrDefault(parameter => parameter.Key == "Side")?.Value != sideValue)
        {
          continue;
        }

        var points = subassembly.Points.Cast<Autodesk.Civil.DatabaseServices.Point>().ToList();
        if (points.Count == 0)
        {
          continue;
        }

        var outer = sideValue == SideLeft
          ? points.OrderBy(point => point.Offset).ThenByDescending(point => point.Elevation).First()
          : points.OrderByDescending(point => point.Offset).ThenByDescending(point => point.Elevation).First();
        found = (outer, subassembly.Name);
      }
    }

    return found;
  }

  /// <summary><paramref name="baseName"/> if no subassembly in the drawing has it, else the first free
  /// "<paramref name="baseName"/> (2)", "(3)", ... (names are unique per drawing).</summary>
  private static string UniqueSubassemblyName(CivilDocument civilDoc, Transaction transaction, string baseName)
  {
    var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (ObjectId subassemblyId in civilDoc.SubassemblyCollection)
    {
      taken.Add(CivilObjectUtils.GetRequiredObject<Subassembly>(transaction, subassemblyId, OpenMode.ForRead).Name);
    }

    if (!taken.Contains(baseName))
    {
      return baseName;
    }

    for (var number = 2; ; number++)
    {
      var candidate = $"{baseName} ({number})";
      if (!taken.Contains(candidate))
      {
        return candidate;
      }
    }
  }

  /// <summary>
  /// editAssembly on assembly <c>assemblyName</c> (required). Without <c>subassemblyName</c>: lists its subassemblies
  /// as a read (CivilExecution.ReadAsync: no undo step, the view doesn't move). With it, a write (one undo step):
  /// <c>delete</c> true erases that subassembly; otherwise the <c>parameters</c> object sets its stock parameters or
  /// properties. A change names the corridors that use the assembly (<c>corridorsToRebuild</c>): they keep the old shape
  /// until rebuilt. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown assembly or subassembly, CIVIL3D.INVALID_INPUT when any
  /// parameter couldn't be written (nothing is committed).
  /// </summary>
  public static Task<object?> EditAssemblyAsync(JsonObject? parameters)
  {
    var assemblyName = PluginRuntime.GetRequiredString(parameters, "assemblyName");
    var subassemblyName = PluginRuntime.GetOptionalString(parameters, "subassemblyName");
    var deleteSubassembly = PluginRuntime.GetOptionalBool(parameters, "delete") ?? false;
    var editParameters = ReadParameters(parameters?["parameters"] as JsonObject);

    if (string.IsNullOrWhiteSpace(subassemblyName))
    {
      // Only a listing: a write here added an empty undo step and moved the view for nothing.
      return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
      {
        var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, OpenMode.ForRead);
        var subassemblies = GetSubassemblyIds(assembly)
          .Select(id => CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead))
          .Select(ToSubassemblySummary)
          .ToList();
        return new Dictionary<string, object?>
        {
          ["assemblyName"] = assemblyName,
          ["subassemblyCount"] = subassemblies.Count,
          ["subassemblies"] = subassemblies,
        };
      });
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var openMode = deleteSubassembly || editParameters.Count > 0 ? OpenMode.ForWrite : OpenMode.ForRead;
      var assembly = FindAssemblyByName(civilDoc, transaction, assemblyName, openMode);
      var subassemblyIds = GetSubassemblyIds(assembly);

      var targetId = subassemblyIds.FirstOrDefault(id =>
      {
        var candidate = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead);
        return string.Equals(CivilObjectUtils.GetName(candidate), subassemblyName, StringComparison.OrdinalIgnoreCase);
      });
      if (targetId.IsNull)
        throw LookupUtils.NotFound("Subassembly", subassemblyName!, LookupUtils.NamesOf(transaction, subassemblyIds), $"in assembly '{assemblyName}'");

      var target = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, targetId, OpenMode.ForWrite);
      if (deleteSubassembly)
      {
        target.Erase();
        var corridorsLeft = CorridorAssemblies.CorridorsUsing(civilDoc, transaction, assembly.ObjectId);
        return new Dictionary<string, object?>
        {
          ["assemblyName"] = assemblyName,
          ["subassemblyName"] = subassemblyName,
          ["deleted"] = true,
          ["corridorsToRebuild"] = corridorsLeft,
          ["note"] = RebuildNote(corridorsLeft),
        };
      }

      var updated = ApplySubassemblyParameters(target, editParameters);
      if (editParameters.Count > 0 && updated.Count != editParameters.Count)
      {
        var missing = editParameters.Keys.Except(updated, StringComparer.OrdinalIgnoreCase);
        throw new JsonRpcDispatchException(
          "CIVIL3D.INVALID_INPUT",
          $"Subassembly parameters were not writable: {string.Join(", ", missing)}. The transaction was not committed.");
      }

      var corridors = updated.Count > 0 ? CorridorAssemblies.CorridorsUsing(civilDoc, transaction, assembly.ObjectId) : new List<string>();
      return new Dictionary<string, object?>
      {
        ["assemblyName"] = assemblyName,
        ["subassemblyName"] = subassemblyName,
        ["updatedParameters"] = updated,
        ["updated"] = updated.Count > 0,
        ["corridorsToRebuild"] = corridors,
        ["note"] = RebuildNote(corridors),
      };
    });
  }

  /// <summary>What to do about the corridors that use a changed assembly; null when none does.</summary>
  private static string? RebuildNote(List<string> corridors) => corridors.Count == 0
    ? null
    : $"Corridor(s) {string.Join(", ", corridors)} use this assembly and still have the old shape: rebuild them now (civil3d_corridor action=rebuild), and read or measure them only after that.";

  /// <summary>A JSON object of parameter values as a case-insensitive dictionary: numbers as double, booleans, everything else as text.</summary>
  private static Dictionary<string, object?> ReadParameters(JsonObject? values)
  {
    var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    if (values == null) return result;
    foreach (var pair in values)
      result[pair.Key] = pair.Value?.GetValueKind() switch
      {
        System.Text.Json.JsonValueKind.Number => pair.Value.GetValue<double>(),
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        _ => pair.Value?.ToString(),
      };
    return result;
  }

  /// <summary>The assembly named <paramref name="name"/> (case-insensitive). CIVIL3D.OBJECT_NOT_FOUND when there is none.</summary>
  private static Assembly FindAssemblyByName(
    CivilDocument civilDocument,
    Transaction transaction,
    string name,
    OpenMode openMode)
  {
    foreach (ObjectId id in civilDocument.AssemblyCollection)
    {
      var assembly = CivilObjectUtils.GetRequiredObject<Assembly>(transaction, id, openMode);
      if (string.Equals(assembly.Name, name, StringComparison.OrdinalIgnoreCase))
        return assembly;
    }
    throw LookupUtils.NotFound("Assembly", name, LookupUtils.NamesOf(transaction, civilDocument.AssemblyCollection));
  }

  /// <summary>Every subassembly in the assembly's groups, without duplicates.</summary>
  private static List<ObjectId> GetSubassemblyIds(Assembly assembly)
  {
    return assembly.Groups
      .SelectMany(group => group.GetSubassemblyIds().Cast<ObjectId>())
      .Where(id => !id.IsNull)
      .Distinct()
      .ToList();
  }

  /// <summary>
  /// Writes each value as a stock parameter, else as a property (late-bound). Returns the keys that were written;
  /// the caller compares them with what was asked.
  /// </summary>
  private static List<string> ApplySubassemblyParameters(AcDbObject subassembly, IReadOnlyDictionary<string, object?> parameters)
  {
    var updated = new List<string>();
    foreach (var pair in parameters)
    {
      if (subassembly is Subassembly stock && SetStockParameter(stock, pair.Key, pair.Value))
        updated.Add(pair.Key);
      else if (Civil3DCompatibility.TrySetProperty(subassembly, pair.Key, pair.Value))
        updated.Add(pair.Key);
    }
    return updated;
  }

  /// <summary>Sets one of a stock subassembly's own parameters (Width, Slope...), which live in its Params lists, not in properties.</summary>
  private static bool SetStockParameter(Subassembly subassembly, string key, object? value)
  {
    var number = subassembly.ParamsDouble.FirstOrDefault(parameter => string.Equals(parameter.Key, key, StringComparison.OrdinalIgnoreCase));
    if (number != null)
    {
      number.Value = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
      return true;
    }

    var whole = subassembly.ParamsLong.FirstOrDefault(parameter => string.Equals(parameter.Key, key, StringComparison.OrdinalIgnoreCase));
    if (whole != null)
    {
      whole.Value = Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
      return true;
    }

    var text = subassembly.ParamsString.FirstOrDefault(parameter => string.Equals(parameter.Key, key, StringComparison.OrdinalIgnoreCase));
    if (text != null)
    {
      text.Value = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
      return true;
    }

    // Yes/no parameters (ParamsBool) were never looked at, so the AI was told such a parameter doesn't exist
    // (civil3dfactory review 2026-12-10).
    var flag = subassembly.ParamsBool.FirstOrDefault(parameter => string.Equals(parameter.Key, key, StringComparison.OrdinalIgnoreCase));
    if (flag != null)
    {
      flag.Value = Convert.ToBoolean(value, System.Globalization.CultureInfo.InvariantCulture);
      return true;
    }

    return false;
  }

  /// <summary>All of a stock subassembly's parameters (double, long, string and yes/no) by key.</summary>
  private static Dictionary<string, object?> ParameterValues(Subassembly subassembly)
  {
    var values = new Dictionary<string, object?>();
    foreach (var parameter in subassembly.ParamsDouble) values[parameter.Key] = parameter.Value;
    foreach (var parameter in subassembly.ParamsLong) values[parameter.Key] = parameter.Value;
    foreach (var parameter in subassembly.ParamsString) values[parameter.Key] = parameter.Value;
    foreach (var parameter in subassembly.ParamsBool) values[parameter.Key] = parameter.Value;
    return values;
  }

  private static string? GetStyleName(Assembly assembly, Transaction transaction)
  {
    if (assembly.StyleId.IsNull) return null;
    return CivilObjectUtils.GetName(transaction.GetObject(assembly.StyleId, OpenMode.ForRead));
  }

  private static List<Dictionary<string, object?>> GetSubassemblies(Assembly assembly, Transaction transaction)
  {
    return GetSubassemblyIds(assembly)
      .Select(id => CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, id, OpenMode.ForRead))
      .Select(ToSubassemblySummary)
      .ToList();
  }

  /// <summary>
  /// A subassembly as the answer shape. Stock ones report their Side parameter and Params lists; anything else falls
  /// back to late-bound Side and readable scalar properties.
  /// </summary>
  private static Dictionary<string, object?> ToSubassemblySummary(AcDbObject subassembly)
  {
    if (subassembly is Subassembly stock)
    {
      var side = stock.ParamsLong.FirstOrDefault(parameter => parameter.Key == "Side")?.Value;
      return new Dictionary<string, object?>
      {
        ["name"] = stock.Name,
        ["handle"] = CivilObjectUtils.GetHandle(stock),
        ["type"] = stock.GetType().Name,
        ["className"] = stock.GetType().Name,
        ["side"] = side == SideLeft ? "left" : side == SideRight ? "right" : "none",
        ["parameters"] = ParameterValues(stock),
      };
    }

    return new Dictionary<string, object?>
    {
      ["name"] = CivilObjectUtils.GetName(subassembly) ?? subassembly.Handle.ToString(),
      ["handle"] = CivilObjectUtils.GetHandle(subassembly),
      ["type"] = subassembly.GetType().Name,
      ["className"] = subassembly.GetType().Name,
      ["side"] = Civil3DCompatibility.GetPropertyValue(subassembly, "Side")?.ToString()?.ToLowerInvariant() ?? "none",
      ["parameters"] = Civil3DCompatibility.GetReadableScalarProperties(subassembly),
    };
  }

  private static Dictionary<string, object?> ToAssemblySummary(Assembly assembly)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = assembly.Name,
      ["handle"] = CivilObjectUtils.GetHandle(assembly),
      ["subassemblyCount"] = GetSubassemblyIds(assembly).Count,
      ["type"] = assembly.Type.ToString(),
    };
  }
}
