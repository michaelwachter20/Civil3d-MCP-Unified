// Gravity pipe network handlers. JSON-RPC methods (CommandDispatcher.cs): listPipeNetworks, getPipeNetwork, getPipe,
// getStructure, checkPipeNetworkInterference, createPipeNetwork, addPipeToNetwork, resizePipeInNetwork,
// addStructureToNetwork, listPipePartsCatalog.
// Callers: civil3d_pipe (src/tools/domains/pipeDomain.ts: list, get, get_pipe, get_structure, check_interference,
// create, add_pipe, add_structure, catalog_list, and the composed size_network / automate_profile_view), and
// workflowDomain.ts's pipe_network_design (getPipeNetwork, listPipePartsCatalog, resizePipeInNetwork). In-process,
// DrawingCommands and SurfaceCommands use CountPipeNetworks, GetFirstPipeNetworkStyleName and NetworksOnSurface.
// Reads run in CivilExecution.ReadAsync (main thread, no undo step); create, add and resize run in
// CivilExecution.WriteAsync (command context, document lock, one transaction, one undo step), so a refused write
// leaves nothing behind. No file access. Late-bound member lookups go through Civil3DCompatibility only.
using System.Collections;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods for gravity pipe networks behind civil3d_pipe (src/tools/domains/pipeDomain.ts): list and
/// inspect networks, pipes and structures, create a network, add structures and pipes, resize a pipe, and list the
/// parts catalog. Pressure networks are in PressureNetworkCommands, hydraulics in PipeHydraulicsCommands.
///
/// Parts are chosen by their exact size name in the network's parts list (FindPartForNetwork), so list the catalog
/// first. A pipe's end points are on its centerline: pipe data gives the centerline elevations plus inverts worked out
/// from them (PipeHydraulicsCommands.InvertIn/InvertOut), because the managed Pipe API doesn't expose endpoint inverts.
/// Networks come from CivilDocument.GetPipeNetworkIds(); only the network style collection is read late-bound by
/// member name. Names (networks, pipes, structures, parts lists, styles) match case-insensitively. Lookups that fail
/// throw CIVIL3D.OBJECT_NOT_FOUND; missing or bad arguments throw CIVIL3D.INVALID_INPUT.
/// </summary>
public static class PipeNetworkCommands
{
  /// <summary>Every gravity network with its pipe and structure counts and reference surface. No parameters; read
  /// only.</summary>
  public static Task<object?> ListPipeNetworksAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var networks = EnumeratePipeNetworks(civilDoc, transaction, OpenMode.ForRead)
        .Select(network => ToPipeNetworkSummary(network, transaction))
        .ToList();

      return new Dictionary<string, object?>
      {
        ["networks"] = networks,
      };
    });
  }

  /// <summary>Network <c>name</c> in full: parts list, style, reference surface and alignment, and every pipe and
  /// structure (the shape pipeDomain.ts's size_network and automate_profile_view read). <c>name</c> is required. Read
  /// only; an unknown network is CIVIL3D.OBJECT_NOT_FOUND.</summary>
  public static Task<object?> GetPipeNetworkAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = FindPipeNetworkByName(civilDoc, transaction, name, OpenMode.ForRead);
      return ToPipeNetworkDetail(network, transaction);
    });
  }

  /// <summary>One pipe (<c>pipeName</c> in <c>networkName</c>): structures at each end, 3D length, inner diameter,
  /// slope, material, centerline elevations and inverts. Both names are required. Read only; an unknown network or
  /// pipe is CIVIL3D.OBJECT_NOT_FOUND.</summary>
  public static Task<object?> GetPipeAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var pipeName = PluginRuntime.GetRequiredString(parameters, "pipeName");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForRead);
      var pipe = FindPipeByName(network, transaction, pipeName, OpenMode.ForRead);
      return ToPipeData(pipe, transaction);
    });
  }

  /// <summary>One structure (<c>structureName</c> in <c>networkName</c>): type, rim and sump elevations, location and
  /// connected pipes. Both names are required. Read only; an unknown network or structure is
  /// CIVIL3D.OBJECT_NOT_FOUND.</summary>
  public static Task<object?> GetStructureAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var structureName = PluginRuntime.GetRequiredString(parameters, "structureName");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForRead);
      var structure = FindStructureByName(network, transaction, structureName, OpenMode.ForRead);
      return ToStructureData(structure, transaction);
    });
  }

  /// <summary>
  /// Checks network <c>networkName</c> against <c>targetName</c> (<c>targetType</c>):
  /// <list type="bullet">
  /// <item><c>pipe_network</c>: every pipe of one against every pipe of the other, the clearance between their
  /// outsides (the 3D distance between centerlines less half of each pipe's larger outside size, PipeMath.SegmentDistance;
  /// <see cref="HalfExtent"/>). A pair closer
  /// than <c>minClearance</c> (drawing units, default 0: touching or crossing) is a conflict.</item>
  /// <item><c>surface</c>: the cover over each pipe (surface elevation less the pipe's outside top, from its outside
  /// height), sampled along it
  /// every <c>sampleSpacing</c> drawing units (default 5; PipeMath.SampleParameters). A pipe with less cover than
  /// <c>minClearance</c> anywhere (default 0: out of the ground) is a conflict, at its worst sample. Points off the
  /// surface are skipped and counted; a pipe wholly off it isn't checked at all and is named in <c>notChecked</c>.</item>
  /// </list>
  /// Pipes only; structures aren't checked. The answer lists each conflict with where it is, the first
  /// <see cref="MaxConflictsListed"/> of them (<c>totalConflicts</c> counts all, <c>conflictsOmitted</c> the rest).
  /// Read only.
  /// <c>networkName</c>, <c>targetType</c> and <c>targetName</c> are required; another <c>targetType</c> is
  /// CIVIL3D.INVALID_INPUT, and an unknown network or surface is CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  public static Task<object?> CheckPipeNetworkInterferenceAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var targetType = PluginRuntime.GetRequiredString(parameters, "targetType");
    var targetName = PluginRuntime.GetRequiredString(parameters, "targetName");
    var minClearance = PluginRuntime.GetOptionalDouble(parameters, "minClearance") ?? 0.0;
    var sampleSpacing = PluginRuntime.GetOptionalDouble(parameters, "sampleSpacing") ?? 5.0;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForRead);
      var pipes = network.GetPipeIds().Cast<ObjectId>()
        .Select(id => CivilObjectUtils.GetRequiredObject<Pipe>(transaction, id, OpenMode.ForRead)).ToList();
      var conflicts = new List<Dictionary<string, object?>>();
      var checkedCount = 0;
      var offSurface = 0;
      var notChecked = new List<string>();
      var totalConflicts = 0;

      if (string.Equals(targetType, "pipe_network", StringComparison.OrdinalIgnoreCase))
      {
        var other = FindPipeNetworkByName(civilDoc, transaction, targetName, OpenMode.ForRead);
        var otherPipes = other.GetPipeIds().Cast<ObjectId>()
          .Select(id => CivilObjectUtils.GetRequiredObject<Pipe>(transaction, id, OpenMode.ForRead)).ToList();
        var sameNetwork = network.ObjectId == other.ObjectId;
        for (var i = 0; i < pipes.Count; i++)
        {
          for (var j = sameNetwork ? i + 1 : 0; j < otherPipes.Count; j++)
          {
            var a = pipes[i];
            var b = otherPipes[j];
            // Pipes joined at a structure share an end there; that isn't a clash.
            if (sameNetwork && SharesStructure(a, b)) continue;
            checkedCount++;
            var (distance, onA, onB) = PipeMath.SegmentDistance(
              (a.StartPoint.X, a.StartPoint.Y, a.StartPoint.Z), (a.EndPoint.X, a.EndPoint.Y, a.EndPoint.Z),
              (b.StartPoint.X, b.StartPoint.Y, b.StartPoint.Z), (b.EndPoint.X, b.EndPoint.Y, b.EndPoint.Z));
            var clearance = distance - HalfExtent(a) - HalfExtent(b);
            if (clearance < minClearance)
            {
              totalConflicts++;
              if (conflicts.Count >= MaxConflictsListed) continue;
              var at = a.StartPoint + (a.EndPoint - a.StartPoint) * onA;
              conflicts.Add(new Dictionary<string, object?>
              {
                ["pipe"] = a.Name,
                ["otherPipe"] = b.Name,
                ["otherNetwork"] = other.Name,
                ["clearance"] = Math.Round(clearance, 4),
                ["location"] = new[] { Math.Round(at.X, 3), Math.Round(at.Y, 3), Math.Round(at.Z, 3) },
                ["kind"] = clearance < 0 ? "overlap" : "too close",
              });
            }
          }
        }
      }
      else if (string.Equals(targetType, "surface", StringComparison.OrdinalIgnoreCase))
      {
        var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, targetName, OpenMode.ForRead);
        foreach (var pipe in pipes)
        {
          var start = pipe.StartPoint;
          var end = pipe.EndPoint;
          var horizontal = Math.Sqrt((end.X - start.X) * (end.X - start.X) + (end.Y - start.Y) * (end.Y - start.Y));
          double? worst = null;
          Point3d worstAt = start;
          foreach (var t in PipeMath.SampleParameters(horizontal, sampleSpacing))
          {
            var at = start + (end - start) * t;
            double ground;
            try
            {
              ground = surface.FindElevationAtXY(at.X, at.Y);
            }
            catch (Autodesk.Civil.PointNotOnEntityException)
            {
              offSurface++;
              continue;
            }

            var cover = ground - (at.Z + HalfHeight(pipe));
            if (worst == null || cover < worst)
            {
              worst = cover;
              worstAt = at;
            }
          }

          // Counted as checked before, so a network beside the surface read as clear (audit 2026-12-22).
          if (worst == null)
          {
            notChecked.Add(pipe.Name);
            continue;
          }

          checkedCount++;
          if (worst is double least && least < minClearance)
          {
            totalConflicts++;
            if (conflicts.Count >= MaxConflictsListed) continue;
            conflicts.Add(new Dictionary<string, object?>
            {
              ["pipe"] = pipe.Name,
              ["surface"] = targetName,
              ["cover"] = Math.Round(least, 4),
              ["location"] = new[] { Math.Round(worstAt.X, 3), Math.Round(worstAt.Y, 3), Math.Round(worstAt.Z, 3) },
              ["kind"] = least < 0 ? "above the surface" : "too little cover",
            });
          }
        }
      }
      else
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unsupported targetType '{targetType}'.");
      }

      return new Dictionary<string, object?>
      {
        ["networkName"] = networkName,
        ["targetType"] = targetType,
        ["targetName"] = targetName,
        ["minClearance"] = minClearance,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["checked"] = checkedCount,
        ["samplesOffSurface"] = offSurface,
        ["notCheckedCount"] = notChecked.Count,
        ["notChecked"] = notChecked.Take(100).ToList(),
        ["interferences"] = conflicts,
        ["totalConflicts"] = totalConflicts,
        ["conflictsOmitted"] = totalConflicts - conflicts.Count,
        ["note"] = "Pipes only (outside sizes: a box or elliptical pipe's outside height for cover, the larger of its height and width for clearance); structures aren't checked."
          + (totalConflicts > conflicts.Count ? $" Only the first {MaxConflictsListed} conflicts are listed." : string.Empty)
          + (notChecked.Count > 0 ? $" {notChecked.Count} pipe(s) lie wholly off the surface and weren't checked." : string.Empty),
      };
    });
  }

  /// <summary>The most conflicts one interference check lists; the rest are counted (2026-12-03 review: a network
  /// against itself with a large clearance listed every pair, an answer in the hundreds of thousands of rows).</summary>
  private const int MaxConflictsListed = 500;

  /// <summary>Half a pipe's outside height, for its top above the centerline: a box or elliptical pipe's height, not its
  /// width (2026-12-03 review: OuterDiameterOrWidth is the width), falling back to the width when no height is given.</summary>
  private static double HalfHeight(Pipe pipe) => (pipe.OuterHeight > 0 ? pipe.OuterHeight : pipe.OuterDiameterOrWidth) / 2.0;

  /// <summary>Half the larger of a pipe's outside height and width: the centerline distance this never misses a clash
  /// for, whichever way two pipes pass (a box's flat side may report a little early).</summary>
  private static double HalfExtent(Pipe pipe) => Math.Max(pipe.OuterHeight, pipe.OuterDiameterOrWidth) / 2.0;

  /// <summary>True when two pipes of one network meet at a structure (an end of each at the same structure).</summary>
  private static bool SharesStructure(Pipe a, Pipe b)
  {
    var ends = new[] { a.StartStructureId, a.EndStructureId }.Where(id => !id.IsNull);
    return ends.Any(id => id == b.StartStructureId || id == b.EndStructureId);
  }

  /// <summary>
  /// Creates gravity network <c>name</c> with parts list <c>partsList</c> (required), and optional <c>layer</c>,
  /// <c>style</c> (not applied when not found, which is always the case in Civil 3D 2027: the answer's
  /// <c>styleApplied</c> false and <c>warning</c> say so), <c>referenceSurface</c> and <c>referenceAlignment</c>. Civil 3D may adjust
  /// the name if it is taken; the answer gives the name actually used. Changes the drawing (one undo step).
  /// Throws CIVIL3D.CONFLICT when a network of that name already exists, and CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// parts list, reference surface or reference alignment.
  /// </summary>
  public static Task<object?> CreatePipeNetworkAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var partsListName = PluginRuntime.GetRequiredString(parameters, "partsList");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      foreach (ObjectId existingId in civilDoc.GetPipeNetworkIds())
      {
        if (string.Equals(CivilObjectUtils.GetRequiredObject<Network>(transaction, existingId, OpenMode.ForRead).Name, name, StringComparison.OrdinalIgnoreCase))
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"A pipe network named '{name}' already exists.");
        }
      }

      var networkId = CreatePipeNetwork(civilDoc, name);
      var network = CivilObjectUtils.GetRequiredObject<Network>(transaction, networkId, OpenMode.ForWrite);

      var layerName = PluginRuntime.GetOptionalString(parameters, "layer");
      if (!string.IsNullOrWhiteSpace(layerName) && network is Autodesk.AutoCAD.DatabaseServices.Entity entity)
      {
        entity.Layer = layerName;
      }

      var partsListId = FindPartsListId(civilDoc, transaction, partsListName);
      network.PartsListId = partsListId;

      // 2026-12-03 review: Civil 3D 2027 has no pipe network style collection, so the style was never found and was
      // dropped while the answer said "created" with no word about it. It is still tried (a later release may have
      // one), and the answer says when it wasn't applied.
      var styleName = PluginRuntime.GetOptionalString(parameters, "style");
      string? styleWarning = null;
      if (!string.IsNullOrWhiteSpace(styleName))
      {
        var styleId = FindStyleId(civilDoc, transaction, styleName!, "PipeNetworkStyles", "NetworkStyles");
        if (styleId != ObjectId.Null)
        {
          network.StyleId = styleId;
        }
        else
        {
          styleWarning = $"Style '{styleName}' wasn't applied: a pipe network has no style of its own in Civil 3D; pipes and structures take their styles from the parts list (or set them per part).";
        }
      }

      var referenceSurface = PluginRuntime.GetOptionalString(parameters, "referenceSurface");
      if (!string.IsNullOrWhiteSpace(referenceSurface))
      {
        var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, referenceSurface!, OpenMode.ForRead);
        network.ReferenceSurfaceId = surface.ObjectId;
      }

      var referenceAlignment = PluginRuntime.GetOptionalString(parameters, "referenceAlignment");
      if (!string.IsNullOrWhiteSpace(referenceAlignment))
      {
        var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, referenceAlignment!);
        network.ReferenceAlignmentId = alignment.ObjectId;
      }

      return new Dictionary<string, object?>
      {
        ["name"] = CivilObjectUtils.GetName(network) ?? name,
        ["handle"] = CivilObjectUtils.GetHandle(network),
        ["partsList"] = ResolveObjectName(transaction, partsListId),
        ["created"] = true,
        ["styleApplied"] = string.IsNullOrWhiteSpace(styleName) ? null : styleWarning == null,
        ["warning"] = styleWarning,
      };
    });
  }

  /// <summary>Adds a structure of size <c>partName</c> to <c>networkName</c> at (<c>x</c>, <c>y</c>) (all required),
  /// with optional <c>name</c>, <c>rimElevation</c> and <c>sumpDepth</c> below the rim (default 0), without applying
  /// the network's design rules. With no <c>rimElevation</c> the rim is the network's reference surface at (x, y); a
  /// network without one, or a point off it, is CIVIL3D.INVALID_INPUT. An unknown network or part size is
  /// CIVIL3D.OBJECT_NOT_FOUND. Changes the drawing (one undo step).</summary>
  public static Task<object?> AddStructureToNetworkAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");
    var partName = PluginRuntime.GetRequiredString(parameters, "partName");
    var requestedRim = PluginRuntime.GetOptionalDouble(parameters, "rimElevation");
    var sumpDepth = PluginRuntime.GetOptionalDouble(parameters, "sumpDepth") ?? 0.0;
    var structureName = PluginRuntime.GetOptionalString(parameters, "name");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForWrite);

      // Rim 0 would be a structure hundreds of feet underground, so with no rim the surface decides, or the caller.
      var rimElevation = requestedRim ?? RimFromSurface(network, transaction, x, y);
      var location = new Point3d(x, y, rimElevation);
      var createdStructureId = AddStructureToNetwork(network, transaction, location, partName, rimElevation, sumpDepth);
      var structure = CivilObjectUtils.GetRequiredObject<Structure>(transaction, createdStructureId, OpenMode.ForWrite);
      if (requestedRim.HasValue)
      {
        // A network with a reference surface moves the rim back to the surface unless told not to.
        structure.AutomaticRimSurfaceAdjustment = false;
        structure.RimElevation = rimElevation;
        structure.RimToSumpHeight = sumpDepth;
      }

      if (!string.IsNullOrWhiteSpace(structureName))
      {
        structure.Name = structureName;
        PostCommitVerification.ExpectText<Structure>(createdStructureId, "structure name", structureName!, s => s.Name, exactCase: true);
      }

      // Re-read after the commit: Civil 3D can move the rim afterwards (seen live, 108.99 asked, 112.26 kept).
      PostCommitVerification.ExpectNumber<Structure>(createdStructureId, "rim elevation", rimElevation, s => s.RimElevation, 0.001);
      if (requestedRim.HasValue)
      {
        PostCommitVerification.ExpectNumber<Structure>(createdStructureId, "rim to sump height", sumpDepth, s => s.RimToSumpHeight, 0.001);
      }

      return new Dictionary<string, object?>
      {
        ["networkName"] = CivilObjectUtils.GetName(network) ?? networkName,
        ["structure"] = ToStructureData(structure, transaction),
        ["added"] = true,
        ["note"] = sumpDepth <= 0
          ? "The structure has no depth yet (sump at rim): give sumpDepth, or connect pipes and resize it."
          : null,
      };
    });
  }

  /// <summary>
  /// Adds a straight pipe of size <c>partName</c> from <c>startPoint</c> to <c>endPoint</c>, or from/to the named
  /// <c>startStructure</c> / <c>endStructure</c> (connected to them); an end with neither is refused rather than
  /// placed at the origin. Design rules aren't applied. With <c>diameter</c>, a part whose inner diameter differs is
  /// refused, and because the write's transaction then isn't committed, no pipe is left behind.
  /// <c>networkName</c> and <c>partName</c> are required; <c>name</c> is optional. Points are {x, y, z} objects and z
  /// is required. Refusals are CIVIL3D.INVALID_INPUT; an unknown network, structure or part size is
  /// CIVIL3D.OBJECT_NOT_FOUND. Changes the drawing (one undo step).
  /// </summary>
  public static Task<object?> AddPipeToNetworkAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var partName = PluginRuntime.GetRequiredString(parameters, "partName");
    var diameter = PluginRuntime.GetOptionalDouble(parameters, "diameter");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForWrite);
      var startStructureName = PluginRuntime.GetOptionalString(parameters, "startStructure");
      var endStructureName = PluginRuntime.GetOptionalString(parameters, "endStructure");
      var startStructureId = !string.IsNullOrWhiteSpace(startStructureName)
        ? FindStructureByName(network, transaction, startStructureName!, OpenMode.ForRead).ObjectId
        : ObjectId.Null;
      var endStructureId = !string.IsNullOrWhiteSpace(endStructureName)
        ? FindStructureByName(network, transaction, endStructureName!, OpenMode.ForRead).ObjectId
        : ObjectId.Null;

      var startPoint = ReadPoint(parameters, "startPoint");
      var endPoint = ReadPoint(parameters, "endPoint");
      var pipeName = PluginRuntime.GetOptionalString(parameters, "name");
      var createdPipeId = AddPipeToNetwork(network, transaction, partName, diameter, startPoint, endPoint, startStructureId, endStructureId);
      var pipe = CivilObjectUtils.GetRequiredObject<Pipe>(transaction, createdPipeId, OpenMode.ForWrite);
      if (!string.IsNullOrWhiteSpace(pipeName))
      {
        pipe.Name = pipeName;
        PostCommitVerification.ExpectText<Pipe>(createdPipeId, "pipe name", pipeName!, p => p.Name, exactCase: true);
      }

      if (!startStructureId.IsNull)
      {
        PostCommitVerification.ExpectFact<Pipe>(createdPipeId, $"connected at start to {startStructureName}", p => p.StartStructureId == startStructureId);
      }

      if (!endStructureId.IsNull)
      {
        PostCommitVerification.ExpectFact<Pipe>(createdPipeId, $"connected at end to {endStructureName}", p => p.EndStructureId == endStructureId);
      }

      return new Dictionary<string, object?>
      {
        ["networkName"] = CivilObjectUtils.GetName(network) ?? networkName,
        ["pipe"] = ToPipeData(pipe, transaction),
        ["added"] = true,
      };
    });
  }

  /// <summary>
  /// Changes pipe <c>pipeName</c> to part size <c>newPartName</c> (from the parts list) and/or to inner diameter
  /// <c>newDiameter</c> (drawing units, the exact size, not the closest). When both are given, the part swap happens
  /// first and the diameter is applied after it. <c>networkName</c> and <c>pipeName</c> are required; with neither
  /// change given the call is CIVIL3D.INVALID_INPUT before the drawing is touched. An unknown network, pipe or part
  /// size is CIVIL3D.OBJECT_NOT_FOUND. Changes the drawing (one undo step); the answer echoes the request, not the
  /// pipe's new size.
  /// </summary>
  public static Task<object?> ResizePipeInNetworkAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var pipeName = PluginRuntime.GetRequiredString(parameters, "pipeName");
    var newPartName = PluginRuntime.GetOptionalString(parameters, "newPartName");
    var newDiameter = PluginRuntime.GetOptionalDouble(parameters, "newDiameter");

    if (string.IsNullOrWhiteSpace(newPartName) && !newDiameter.HasValue)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Either 'newPartName' or 'newDiameter' is required.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForWrite);
      var pipe = FindPipeByName(network, transaction, pipeName, OpenMode.ForWrite);

      if (!string.IsNullOrWhiteSpace(newPartName))
      {
        var part = FindPartForNetwork(network, transaction, newPartName!, DomainType.Pipe);
        pipe.SwapPartFamilyAndSize(part.FamilyId, part.SizeId);
      }

      if (newDiameter.HasValue)
      {
        pipe.ResizeByInnerDiameterOrWidth(newDiameter.Value, useClosestSize: false);
        // The answer echoes the request; the re-read says whether the pipe really has that size.
        PostCommitVerification.ExpectNumber<Pipe>(pipe.ObjectId, "inner diameter", newDiameter.Value, p => p.InnerDiameterOrWidth, 1e-4);
      }

      if (!string.IsNullOrWhiteSpace(newPartName))
      {
        PostCommitVerification.ExpectText<Pipe>(pipe.ObjectId, "part size", newPartName!, p => p.PartSizeName);
      }

      return new Dictionary<string, object?>
      {
        ["networkName"] = networkName,
        ["pipeName"] = pipeName,
        ["newPartName"] = newPartName,
        ["newDiameter"] = newDiameter,
        ["resized"] = true,
      };
    });
  }

  /// <summary>Every gravity parts list (or just optional <c>partsList</c>) with its part size names, the names partName
  /// takes, and every pressure parts list (<c>pressurePartsLists</c>: name, and the part descriptions add_pressure_pipe,
  /// add_pressure_fitting and add_pressure_appurtenance take, by kind). <c>pipeParts</c> are the pipe sizes alone
  /// (size_network picks from them: from the whole list it could pick a manhole). <c>includeSizes</c> true adds
  /// <c>sizes</c>: each gravity part size's dimensions with the units its catalog keeps them in, which need not be the
  /// drawing's (idea from the review of Jjo37/new-acad). Read only; an unknown <c>partsList</c> gives
  /// empty lists, not an error.</summary>
  public static Task<object?> ListPipePartsCatalogAsync(JsonObject? parameters)
  {
    var partsListName = PluginRuntime.GetOptionalString(parameters, "partsList");
    var includeSizes = PluginRuntime.GetOptionalBool(parameters, "includeSizes") ?? false;
    bool Wanted(string? name) => string.IsNullOrWhiteSpace(partsListName) || string.Equals(name, partsListName, StringComparison.OrdinalIgnoreCase);

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var partsLists = EnumeratePartsLists(civilDoc, transaction)
        .OfType<PartsList>()
        .Where(partsList => Wanted(CivilObjectUtils.GetName(partsList)))
        .Select(partsList => new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(partsList),
          ["handle"] = partsList is AcDbObject dbObject ? CivilObjectUtils.GetHandle(dbObject) : null,
          ["parts"] = EnumeratePartNames(partsList, transaction).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name).ToList(),
          ["pipeParts"] = EnumeratePartNames(partsList, transaction, DomainType.Pipe).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name).ToList(),
          ["sizes"] = includeSizes ? CatalogSizes(partsList, transaction) : null,
        })
        .ToList();

      // Pressure parts lists aren't in the gravity collection; a drawing made from a template has "Water" and the
      // like, which create_pressure_network needs by name.
      var pressureLists = new List<Dictionary<string, object?>>();
      foreach (ObjectId listId in PressurePartList.GetAvailablePartLists(database))
      {
        var list = CivilObjectUtils.GetRequiredObject<PressurePartList>(transaction, listId, OpenMode.ForRead);
        if (!Wanted(list.Name)) continue;
        List<string> Descriptions(params PressurePartType[] types) => types
          .SelectMany(type => list.GetParts(type))
          .Where(part => part.IsValid)
          .Select(part => part.Description)
          .Distinct(StringComparer.OrdinalIgnoreCase)
          .OrderBy(name => name)
          .ToList();
        pressureLists.Add(new Dictionary<string, object?>
        {
          ["name"] = list.Name,
          ["handle"] = CivilObjectUtils.GetHandle(list),
          ["pipes"] = Descriptions(PressurePartType.PressurePipe),
          ["fittings"] = Descriptions(PressurePartType.Elbow, PressurePartType.Tee, PressurePartType.Wye, PressurePartType.Cross,
            PressurePartType.Cap, PressurePartType.Coupling, PressurePartType.Plug, PressurePartType.Reducer),
          ["appurtenances"] = Descriptions(PressurePartType.Valve, PressurePartType.Pump, PressurePartType.Hydrant),
        });
      }

      return new Dictionary<string, object?>
      {
        ["partsLists"] = partsLists,
        ["pressurePartsLists"] = pressureLists,
        ["drawingUnits"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  /// <summary>The number of gravity networks, for getDrawingInfo's object counts.</summary>
  public static int CountPipeNetworks(object civilDoc)
  {
    return ((CivilDocument)civilDoc).GetPipeNetworkIds().Count;
  }

  /// <summary>The first pipe network style's name (or null), for DrawingCommands' style summary. The collection is
  /// read late-bound because its property name differs between releases.</summary>
  public static string? GetFirstPipeNetworkStyleName(object civilDoc, Transaction transaction)
  {
    var styles = ((CivilDocument)civilDoc).Styles;
    var collection = Civil3DCompatibility.GetPropertyValue(styles, "PipeNetworkStyles")
      ?? Civil3DCompatibility.GetPropertyValue(styles, "NetworkStyles");
    return LookupUtils.GetFirstStyleName(collection, transaction);
  }

  /// <summary>Every gravity network in the drawing, opened in <paramref name="openMode"/>.</summary>
  private static IEnumerable<Network> EnumeratePipeNetworks(object civilDoc, Transaction transaction, OpenMode openMode)
  {
    foreach (ObjectId objectId in ((CivilDocument)civilDoc).GetPipeNetworkIds())
    {
      yield return CivilObjectUtils.GetRequiredObject<Network>(transaction, objectId, openMode);
    }
  }

  /// <summary>The gravity network named <paramref name="name"/> (case-insensitive), or CIVIL3D.OBJECT_NOT_FOUND.</summary>
  internal static Network FindPipeNetworkByName(object civilDoc, Transaction transaction, string name, OpenMode openMode)
  {
    // 2026-12-03 review (here and in FindPipeByName / FindStructureByName): search with every object open for read
    // and upgrade only the match, instead of opening every network, pipe or structure for write.
    foreach (var network in EnumeratePipeNetworks(civilDoc, transaction, OpenMode.ForRead))
    {
      if (string.Equals(CivilObjectUtils.GetName(network), name, StringComparison.OrdinalIgnoreCase))
      {
        if (openMode == OpenMode.ForWrite) network.UpgradeOpen();
        return network;
      }
    }

    throw LookupUtils.NotFound("Pipe network", name,
      EnumeratePipeNetworks(civilDoc, transaction, OpenMode.ForRead).Select(network => network.Name));
  }

  /// <summary>The pipe of this network named <paramref name="pipeName"/> (case-insensitive), or
  /// CIVIL3D.OBJECT_NOT_FOUND.</summary>
  internal static Pipe FindPipeByName(Network network, Transaction transaction, string pipeName, OpenMode openMode)
  {
    foreach (ObjectId objectId in network.GetPipeIds())
    {
      var pipe = CivilObjectUtils.GetRequiredObject<Pipe>(transaction, objectId, OpenMode.ForRead);
      if (string.Equals(pipe.Name, pipeName, StringComparison.OrdinalIgnoreCase))
      {
        if (openMode == OpenMode.ForWrite) pipe.UpgradeOpen();
        return pipe;
      }
    }

    throw LookupUtils.NotFound("Pipe", pipeName, LookupUtils.NamesOf(transaction, network.GetPipeIds()), $"in network '{network.Name}'");
  }

  /// <summary>The structure of this network named <paramref name="structureName"/> (case-insensitive), or
  /// CIVIL3D.OBJECT_NOT_FOUND.</summary>
  internal static Structure FindStructureByName(Network network, Transaction transaction, string structureName, OpenMode openMode)
  {
    foreach (ObjectId objectId in network.GetStructureIds())
    {
      var structure = CivilObjectUtils.GetRequiredObject<Structure>(transaction, objectId, OpenMode.ForRead);
      if (string.Equals(structure.Name, structureName, StringComparison.OrdinalIgnoreCase))
      {
        if (openMode == OpenMode.ForWrite) structure.UpgradeOpen();
        return structure;
      }
    }

    throw LookupUtils.NotFound("Structure", structureName, LookupUtils.NamesOf(transaction, network.GetStructureIds()), $"in network '{network.Name}'");
  }

  /// <summary>The pipe networks that take this surface as their reference.</summary>
  internal static List<string> NetworksOnSurface(object civilDoc, Transaction transaction, ObjectId surfaceId)
  {
    return EnumeratePipeNetworks(civilDoc, transaction, OpenMode.ForRead)
      .Where(network => Reference(() => network.ReferenceSurfaceId) == surfaceId)
      .Select(network => network.Name)
      .ToList();
  }

  /// <summary>A network's reference surface or alignment; Civil 3D throws on these when none was ever set.</summary>
  internal static ObjectId Reference(Func<ObjectId> read)
  {
    try
    {
      return read();
    }
    catch (Exception exception) when (exception.GetType().Name == "CivilException")
    {
      return ObjectId.Null;
    }
  }

  /// <summary>One row of listPipeNetworks: name, handle, pipe and structure counts, reference surface.</summary>
  private static Dictionary<string, object?> ToPipeNetworkSummary(Network network, Transaction transaction)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = network.Name,
      ["handle"] = CivilObjectUtils.GetHandle(network),
      ["pipeCount"] = network.GetPipeIds().Count,
      ["structureCount"] = network.GetStructureIds().Count,
      ["surface"] = ResolveObjectName(transaction, Reference(() => network.ReferenceSurfaceId)),
    };
  }

  /// <summary>The getPipeNetwork answer: the network's settings and units, with every pipe (ToPipeData) and structure
  /// (ToStructureData).</summary>
  private static Dictionary<string, object?> ToPipeNetworkDetail(Network network, Transaction transaction)
  {
    var pipes = network.GetPipeIds().Cast<ObjectId>()
      .Select(objectId => ToPipeData(CivilObjectUtils.GetRequiredObject<Pipe>(transaction, objectId, OpenMode.ForRead), transaction))
      .ToList();
    var structures = network.GetStructureIds().Cast<ObjectId>()
      .Select(objectId => ToStructureData(CivilObjectUtils.GetRequiredObject<Structure>(transaction, objectId, OpenMode.ForRead), transaction))
      .ToList();

    return new Dictionary<string, object?>
    {
      ["name"] = network.Name,
      ["handle"] = CivilObjectUtils.GetHandle(network),
      ["partsList"] = ResolveObjectName(transaction, network.PartsListId),
      // A network has no style of its own: Entity.StyleName throws on it.
      ["style"] = string.Empty,
      ["referenceSurface"] = ResolveObjectName(transaction, Reference(() => network.ReferenceSurfaceId)),
      ["referenceAlignment"] = ResolveObjectName(transaction, Reference(() => network.ReferenceAlignmentId)),
      ["units"] = CivilObjectUtils.LinearUnits(network.Database),
      ["pipes"] = pipes,
      ["structures"] = structures,
    };
  }

  /// <summary>A pipe as JSON: end structures, 3D length, inner diameter, the slope as a ratio and in percent (both the
  /// fall from start to end, positive downhill toward the end), part size, material, centerline elevations and
  /// inverts.</summary>
  private static Dictionary<string, object?> ToPipeData(Pipe pipe, Transaction transaction)
  {
    var slopePercent = PipeMath.SlopePercent(pipe.StartPoint.X, pipe.StartPoint.Y, pipe.StartPoint.Z,
      pipe.EndPoint.X, pipe.EndPoint.Y, pipe.EndPoint.Z);
    return new Dictionary<string, object?>
    {
      ["name"] = pipe.Name,
      ["handle"] = CivilObjectUtils.GetHandle(pipe),
      ["startStructure"] = ResolveObjectName(transaction, pipe.StartStructureId),
      ["endStructure"] = ResolveObjectName(transaction, pipe.EndStructureId),
      ["length"] = pipe.Length3D,
      ["diameter"] = pipe.InnerDiameterOrWidth,
      // "slope" was Civil 3D's Pipe.Slope, the slope's absolute value as a ratio (as Autodesk documents it; seen live
      // 2026-12-11: reversing a pipe kept +0.0427), next to slopePercent, signed, so a pipe rising toward its end gave
      // +0.094 beside -9.41 (2026-12-04). Both are now the signed fall from the pipe's ends.
      ["slope"] = slopePercent is { } percent ? percent / 100.0 : null,
      // In percent from the pipe's ends (PipeMath.SlopePercent), what the sizing uses.
      ["slopePercent"] = slopePercent,
      ["partSizeName"] = pipe.PartSizeName,
      ["material"] = pipe.Material,
      ["centerlineStartElevation"] = pipe.StartPoint.Z,
      ["centerlineEndElevation"] = pipe.EndPoint.Z,
      ["invertIn"] = PipeHydraulicsCommands.InvertIn(pipe),
      ["invertOut"] = PipeHydraulicsCommands.InvertOut(pipe),
    };
  }

  /// <summary>A structure as JSON: part type, rim and sump elevations, x and y, and connected pipe names (or handles).
  /// </summary>
  private static Dictionary<string, object?> ToStructureData(Structure structure, Transaction transaction)
  {
    var connectedPipeIds = Enumerable.Range(0, structure.ConnectedPipesCount)
      .Select(index => Civil3DCompatibility.GetIndexedPropertyValue(structure, "ConnectedPipe", index))
      .OfType<ObjectId>();

    return new Dictionary<string, object?>
    {
      ["name"] = structure.Name,
      ["handle"] = CivilObjectUtils.GetHandle(structure),
      ["type"] = structure.PartType.ToString(),
      ["rimElevation"] = structure.RimElevation,
      ["sumpElevation"] = structure.SumpElevation,
      ["x"] = structure.Location.X,
      ["y"] = structure.Location.Y,
      ["connectedPipes"] = connectedPipeIds.Select(objectId => ResolveObjectName(transaction, objectId) ?? objectId.Handle.ToString()).ToList(),
    };
  }

  /// <summary>Creates an empty gravity network; Network.Create takes the name by ref and may change it.</summary>
  private static ObjectId CreatePipeNetwork(object civilDoc, string name)
  {
    var requestedName = name;
    return Network.Create((CivilDocument)civilDoc, ref requestedName);
  }

  /// <summary>The network's reference surface elevation at (x, y), for a structure added without a rim. No reference
  /// surface, or a point off it, is CIVIL3D.INVALID_INPUT asking for rimElevation.</summary>
  private static double RimFromSurface(Network network, Transaction transaction, double x, double y)
  {
    if (Reference(() => network.ReferenceSurfaceId).IsNull)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Give rimElevation: network '{network.Name}' has no reference surface to take it from.");
    }

    var surface = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Surface>(transaction, Reference(() => network.ReferenceSurfaceId), OpenMode.ForRead);
    try
    {
      return surface.FindElevationAtXY(x, y);
    }
    catch (Exception exception) when (exception.GetType().Name == "PointNotOnEntityException")
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Give rimElevation: ({x}, {y}) is off reference surface '{surface.Name}'.");
    }
  }

  /// <summary>Adds a structure of part size <paramref name="partName"/> at <paramref name="location"/> with design
  /// rules off, then sets its rim and rim-to-sump height. Returns the new structure's id.</summary>
  private static ObjectId AddStructureToNetwork(Network network, Transaction transaction, Point3d location, string partName, double rimElevation, double sumpDepth)
  {
    var part = FindPartForNetwork(network, transaction, partName, DomainType.Structure);
    var createdId = ObjectId.Null;
    network.AddStructure(part.FamilyId, part.SizeId, location, 0.0, ref createdId, applyRules: false);
    var structure = CivilObjectUtils.GetRequiredObject<Structure>(transaction, createdId, OpenMode.ForWrite);
    try
    {
      structure.RimElevation = rimElevation;
      structure.RimToSumpHeight = sumpDepth;
    }
    catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or InvalidOperationException or ArgumentException)
    {
      // A null structure or other non-junction part has no rim or sump of its own (it follows its pipes); Civil 3D's
      // refusal came back as an internal error.
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Structure part '{partName}' takes no rim or sump (a null or non-junction structure follows its pipes): use a junction structure part such as a manhole, or leave it to the pipes. ({exception.Message})");
    }

    return createdId;
  }

  /// <summary>
  /// Adds a straight pipe with design rules off. An end without a point starts on its structure's sump and is raised
  /// half the inner height to the centerline; an end with neither point nor structure is CIVIL3D.INVALID_INPUT. The
  /// ends are then connected to the named structures. A part whose inner diameter isn't <paramref name="diameter"/>
  /// (within 0.1 %, PipeMath.SameDiameter)
  /// throws CIVIL3D.INVALID_INPUT after the pipe was added, which rolls the whole write back. Returns the pipe's id.
  /// </summary>
  private static ObjectId AddPipeToNetwork(Network network, Transaction transaction, string partName, double? diameter, Point3d? startPoint, Point3d? endPoint, ObjectId startStructureId, ObjectId endStructureId)
  {
    var start = startPoint ?? GetStructureLocation(transaction, startStructureId, "start");
    var end = endPoint ?? GetStructureLocation(transaction, endStructureId, "end");
    var part = FindPartForNetwork(network, transaction, partName, DomainType.Pipe);
    var createdId = ObjectId.Null;
    network.AddLinePipe(part.FamilyId, part.SizeId, new LineSegment3d(start, end), ref createdId, applyRules: false);
    var pipe = CivilObjectUtils.GetRequiredObject<Pipe>(transaction, createdId, OpenMode.ForWrite);

    // An end taken from a structure lies on its sump, invert on the sump: its end points are the pipe's centerline.
    var halfHeight = pipe.InnerHeight / 2;
    if (startPoint == null)
      pipe.StartPoint = start + new Vector3d(0, 0, halfHeight);
    if (endPoint == null)
      pipe.EndPoint = end + new Vector3d(0, 0, halfHeight);

    // Forcing a connection moves the structure to the pipe, rim and all, so only an end the caller placed is forced.
    if (startStructureId != ObjectId.Null)
      pipe.ConnectToStructure(ConnectorPositionType.Start, startStructureId, force: startPoint != null);
    if (endStructureId != ObjectId.Null)
      pipe.ConnectToStructure(ConnectorPositionType.End, endStructureId, force: endPoint != null);
    if (diameter.HasValue && !PipeMath.SameDiameter(pipe.InnerDiameterOrWidth, diameter.Value))   // within 0.1 % (2026-12-03 review)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Part size '{partName}' has inner diameter/width {pipe.InnerDiameterOrWidth}, not the requested {diameter.Value}. The pipe was not committed.");
    return createdId;
  }

  /// <summary>A property or field read by name through Civil3DCompatibility (null when neither exists).</summary>
  private static object? GetNamedMemberValue(object? value, string memberName)
  {
    return Civil3DCompatibility.GetPropertyValue(value, memberName)
      ?? Civil3DCompatibility.GetFieldValue(value, memberName);
  }

  /// <summary>An object's name, or null for a null id or an object that can't be opened.</summary>
  private static string? ResolveObjectName(Transaction transaction, ObjectId objectId)
  {
    if (objectId == ObjectId.Null)
    {
      return null;
    }

    try
    {
      var dbObject = transaction.GetObject(objectId, OpenMode.ForRead);
      return CivilObjectUtils.GetName(dbObject);
    }
    catch
    {
      return null;
    }
  }

  /// <summary>Parameter <paramref name="parameterName"/> as a point {x, y, z}, or null when it isn't an object. A
  /// missing or non-numeric x, y or z is CIVIL3D.INVALID_INPUT: elevation 0 is never assumed.</summary>
  private static Point3d? ReadPoint(JsonObject? parameters, string parameterName)
  {
    if (PluginRuntime.GetParameter(parameters, parameterName) is not JsonObject pointNode)
    {
      return null;
    }

    double Coordinate(string axis, string missing) =>
      pointNode[axis] is JsonValue value && value.TryGetValue<double>(out var number)
        ? number
        : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", missing);
    var x = Coordinate("x", $"{parameterName}.x is required as a number.");
    var y = Coordinate("y", $"{parameterName}.y is required as a number.");
    var z = Coordinate("z", $"{parameterName}.z is required as a number; elevation 0 will not be assumed.");
    return new Point3d(x, y, z);
  }

  /// <summary>The style named <paramref name="styleName"/> in the first of the named style collections that has it,
  /// read late-bound; ObjectId.Null (not an error) when none has it.</summary>
  private static ObjectId FindStyleId(object civilDoc, Transaction transaction, string styleName, params string[] collectionNames)
  {
    var styles = GetNamedMemberValue(civilDoc, "Styles");
    if (styles == null)
    {
      return ObjectId.Null;
    }

    foreach (var collectionName in collectionNames)
    {
      var collection = GetNamedMemberValue(styles, collectionName);
      foreach (var objectId in CivilObjectUtils.ToObjectIds(collection))
      {
        if (objectId == ObjectId.Null)
        {
          continue;
        }

        var style = transaction.GetObject(objectId, OpenMode.ForRead);
        if (string.Equals(CivilObjectUtils.GetName(style), styleName, StringComparison.OrdinalIgnoreCase))
        {
          return objectId;
        }
      }
    }

    return ObjectId.Null;
  }

  /// <summary>The id of the parts list named <paramref name="partsListName"/>, or CIVIL3D.OBJECT_NOT_FOUND.</summary>
  private static ObjectId FindPartsListId(object civilDoc, Transaction transaction, string partsListName)
  {
    foreach (var partsList in EnumeratePartsLists(civilDoc, transaction))
    {
      if (string.Equals(CivilObjectUtils.GetName(partsList), partsListName, StringComparison.OrdinalIgnoreCase) && partsList is AcDbObject dbObject)
      {
        return dbObject.ObjectId;
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Parts list '{partsListName}' was not found.");
  }

  /// <summary>Every parts list in the drawing (Styles.PartsListSet), opened for read.</summary>
  private static IEnumerable<object> EnumeratePartsLists(object civilDoc, Transaction transaction)
  {
    foreach (ObjectId objectId in ((CivilDocument)civilDoc).Styles.PartsListSet)
    {
      yield return transaction.GetObject(objectId, OpenMode.ForRead)!;
    }
  }

  /// <summary>Every part size name in a parts list (of one <paramref name="domain"/>, pipes or structures, when given):
  /// the names partName takes.</summary>
  private static IEnumerable<string> EnumeratePartNames(PartsList partsList, Transaction transaction, DomainType? domain = null)
  {
    var familyIds = domain is DomainType kind
      ? partsList.GetPartFamilyIdsByDomain(kind).Cast<ObjectId>()
      : Enumerable.Range(0, partsList.PartFamilyCount).Select(index => partsList[index]);
    foreach (var familyId in familyIds)
    {
      var family = CivilObjectUtils.GetRequiredObject<PartFamily>(transaction, familyId, OpenMode.ForRead);
      for (var sizeIndex = 0; sizeIndex < family.PartSizeCount; sizeIndex++)
      {
        yield return CivilObjectUtils.GetRequiredObject<PartSize>(transaction, family[sizeIndex], OpenMode.ForRead).Name;
      }
    }
  }

  /// <summary>
  /// Each part size of a gravity parts list with its family and its main dimensions as the catalog gives them: value and
  /// units (inches or millimetres, whatever the drawing is in). A dimension a part hasn't got is left out.
  /// </summary>
  private static List<Dictionary<string, object?>> CatalogSizes(PartsList partsList, Transaction transaction)
  {
    var wanted = new (PartContextType Context, string Name)[]
    {
      (PartContextType.PipeInnerDiameter, "innerDiameter"), (PartContextType.PipeInnerWidth, "innerWidth"), (PartContextType.PipeInnerHeight, "innerHeight"),
      (PartContextType.WallThickness, "wallThickness"), (PartContextType.StructDiameter, "structureDiameter"), (PartContextType.StructInnerDiameter, "structureInnerDiameter"),
      (PartContextType.StructLength, "structureLength"), (PartContextType.StructWidth, "structureWidth"),
    };
    var sizes = new List<Dictionary<string, object?>>();
    foreach (var domain in new[] { DomainType.Pipe, DomainType.Structure })
    {
      foreach (ObjectId familyId in partsList.GetPartFamilyIdsByDomain(domain))
      {
        var family = CivilObjectUtils.GetRequiredObject<PartFamily>(transaction, familyId, OpenMode.ForRead);
        for (var index = 0; index < family.PartSizeCount; index++)
        {
          var size = CivilObjectUtils.GetRequiredObject<PartSize>(transaction, family[index], OpenMode.ForRead);
          var dimensions = new Dictionary<string, object?>();
          var fields = size.SizeDataRecord?.GetAllDataFields() ?? Array.Empty<PartDataField>();
          foreach (var (context, name) in wanted)
          {
            if (fields.FirstOrDefault(field => field.Context == context) is not { } found) continue;
            dimensions[name] = new Dictionary<string, object?> { ["value"] = found.Value is double number ? Math.Round(number, 6) : found.Value?.ToString(), ["units"] = found.Units };
          }

          sizes.Add(new Dictionary<string, object?>
          {
            ["name"] = size.Name,
            ["family"] = family.Description,
            ["kind"] = domain == DomainType.Pipe ? "pipe" : "structure",
            ["dimensions"] = dimensions,
          });
        }
      }
    }

    return sizes;
  }

  private readonly record struct NetworkPartIds(ObjectId FamilyId, ObjectId SizeId);

  /// <summary>
  /// The family and size ids for <paramref name="partName"/> in the network's parts list: an exact (case-insensitive)
  /// size name, or the family name when the family has only one size. A network without a parts list, or a name not
  /// found, is CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  private static NetworkPartIds FindPartForNetwork(Network network, Transaction transaction, string partName, DomainType domain)
  {
    if (network.PartsListId.IsNull)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Pipe network '{network.Name}' does not have a parts list assigned.");
    }

    var partsList = CivilObjectUtils.GetRequiredObject<PartsList>(transaction, network.PartsListId, OpenMode.ForRead);
    foreach (ObjectId familyId in partsList.GetPartFamilyIdsByDomain(domain))
    {
      var family = CivilObjectUtils.GetRequiredObject<PartFamily>(transaction, familyId, OpenMode.ForRead);
      for (var index = 0; index < family.PartSizeCount; index++)
      {
        var sizeId = family[index];
        var size = transaction.GetObject(sizeId, OpenMode.ForRead);
        var sizeName = CivilObjectUtils.GetName(size) ?? CivilObjectUtils.GetStringProperty(size, "Description");
        if (string.Equals(sizeName, partName, StringComparison.OrdinalIgnoreCase)
          || (family.PartSizeCount == 1 && string.Equals(family.Name, partName, StringComparison.OrdinalIgnoreCase)))
          return new NetworkPartIds(familyId, sizeId);
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Exact {domain} size '{partName}' was not found in the parts list for network '{network.Name}'.");
  }

  /// <summary>A structure's x and y at its sump elevation, for a pipe end placed on it. A null id means the caller gave
  /// neither a point nor a structure for that end: CIVIL3D.INVALID_INPUT.</summary>
  private static Point3d GetStructureLocation(Transaction transaction, ObjectId structureId, string endpointName)
  {
    if (structureId.IsNull)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Provide {endpointName}Point or {endpointName}Structure; an origin point will not be assumed.");
    var structure = CivilObjectUtils.GetRequiredObject<Structure>(transaction, structureId, OpenMode.ForRead);
    return new Point3d(structure.Location.X, structure.Location.Y, structure.SumpElevation);
  }
}
