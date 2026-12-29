// CorridorAssemblies.cs - what the corridor handlers need to know about the assemblies behind a corridor: subassemblies
// whose package file Civil 3D can't find (a rebuild silently drops those parts from the corridor), and which corridors
// use an assembly that was just changed. Used by CorridorCommands, CorridorEditingCommands and AssemblyCreationCommands.
// Idea from nezolder/civil3d-mcp-roslyn (MIT, live on Civil 3D 2025.2.6); written fresh, 2026-12-29.
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using CivilAssembly = Autodesk.Civil.DatabaseServices.Assembly;

namespace Civil3DMcpPlugin;

/// <summary>Missing subassembly files, and the corridors that use an assembly.</summary>
internal static class CorridorAssemblies
{
  /// <summary>The assembly of every region of the corridor, each once.</summary>
  private static IEnumerable<ObjectId> AssemblyIds(Corridor corridor) =>
    corridor.Baselines.Cast<Baseline>()
      .SelectMany(baseline => baseline.BaselineRegions.Cast<BaselineRegion>())
      .Select(region => region.AssemblyId)
      .Where(id => !id.IsNull && !id.IsErased)
      .Distinct();

  /// <summary>
  /// The files Civil 3D can't find for the subassemblies of these assemblies (offset assemblies included), as rows of
  /// file, assembly and subassembly names. Empty when all are there. Subassembly Composer packages (.pkt) are the usual
  /// case: they are read from where they were imported from.
  /// </summary>
  internal static List<Dictionary<string, object?>> MissingFiles(Transaction transaction, IEnumerable<ObjectId> assemblyIds)
  {
    var rows = new List<Dictionary<string, object?>>();
    foreach (var assemblyId in assemblyIds)
    {
      if (transaction.GetObject(assemblyId, OpenMode.ForRead) is not CivilAssembly assembly) continue;
      var parts = assembly.Groups.Cast<AssemblyGroup>()
        .Concat(assembly.OffsetAssemblies.Cast<OffsetAssembly>().SelectMany(offset => offset.Groups.Cast<AssemblyGroup>()))
        .SelectMany(group => group.GetSubassemblyIds().Cast<ObjectId>())
        .Where(id => !id.IsNull && !id.IsErased)
        .Distinct()
        .Select(id => transaction.GetObject(id, OpenMode.ForRead))
        .OfType<Subassembly>()
        .Where(part => part.Status == SubassemblyStatus.FileNotFound);
      foreach (var file in parts.GroupBy(part => part.GeometryGenerator?.ProjectOrAssemblyName is { Length: > 0 } path ? path : part.Name, StringComparer.OrdinalIgnoreCase))
      {
        rows.Add(new Dictionary<string, object?>
        {
          ["file"] = file.Key,
          ["assembly"] = assembly.Name,
          ["subassemblies"] = file.Select(part => part.Name).ToList(),
        });
      }
    }

    return rows;
  }

  /// <summary>The missing files of a corridor's assemblies; none for a data reference, which is built in its own drawing.</summary>
  internal static List<Dictionary<string, object?>> MissingFiles(Transaction transaction, Corridor corridor) =>
    corridor.IsReferenceObject ? new() : MissingFiles(transaction, AssemblyIds(corridor));

  /// <summary>
  /// Refuses a rebuild while a subassembly's file is missing (CIVIL3D.CONFLICT, naming the files), unless
  /// <paramref name="allow"/>: Civil 3D rebuilds without those parts and reports success. <paramref name="also"/> is an
  /// assembly about to be used, <paramref name="leavingOut"/> a region about to be deleted. Call before changing anything.
  /// </summary>
  internal static void RequireFiles(Transaction transaction, Corridor corridor, bool allow, ObjectId? also = null, BaselineRegion? leavingOut = null)
  {
    if (allow || corridor.IsReferenceObject) return;
    var ids = corridor.Baselines.Cast<Baseline>()
      .SelectMany(baseline => baseline.BaselineRegions.Cast<BaselineRegion>())
      .Where(region => leavingOut == null || region.RegionGUID != leavingOut.RegionGUID)
      .Select(region => region.AssemblyId);
    if (also is { } extra) ids = ids.Append(extra);
    RequireFiles(transaction, ids.Where(id => !id.IsNull && !id.IsErased).Distinct(), $"Corridor '{corridor.Name}'");
  }

  /// <summary>As above for one assembly a new corridor will use.</summary>
  internal static void RequireFiles(Transaction transaction, ObjectId assemblyId, bool allow, string what)
  {
    if (!allow) RequireFiles(transaction, new[] { assemblyId }, what);
  }

  private static void RequireFiles(Transaction transaction, IEnumerable<ObjectId> assemblyIds, string what)
  {
    var missing = MissingFiles(transaction, assemblyIds);
    if (missing.Count == 0) return;
    var files = string.Join("; ", missing.Take(10).Select(row => $"{row["file"]} (assembly '{row["assembly"]}': {string.Join(", ", (List<string>)row["subassemblies"]!)})"));
    throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
      $"{what} wasn't built and nothing was changed: Civil 3D can't find the file of some of its subassemblies, and a rebuild would leave those parts out of the corridor. Missing: {files}. " +
      "Tell the user. Once the file is back, close and open the drawing again (Civil 3D remembers a file it didn't find). To build without those parts anyway, pass allowMissingSubassemblyFiles=true.");
  }

  /// <summary>The names of the corridors (data references left out) with a region that uses the assembly.</summary>
  internal static List<string> CorridorsUsing(CivilDocument civilDoc, Transaction transaction, ObjectId assemblyId) =>
    civilDoc.CorridorCollection.Cast<ObjectId>()
      .Select(id => CivilObjectUtils.GetRequiredObject<Corridor>(transaction, id, OpenMode.ForRead))
      .Where(corridor => !corridor.IsReferenceObject && AssemblyIds(corridor).Contains(assemblyId))
      .Select(corridor => corridor.Name)
      .ToList();

  /// <summary>The names of the corridors (data references left out) with this profile as a baseline's profile or a target.</summary>
  internal static List<string> CorridorsOnProfile(CivilDocument civilDoc, Transaction transaction, ObjectId profileId) =>
    civilDoc.CorridorCollection.Cast<ObjectId>()
      .Select(id => CivilObjectUtils.GetRequiredObject<Corridor>(transaction, id, OpenMode.ForRead))
      .Where(corridor => !corridor.IsReferenceObject && corridor.Baselines.Cast<Baseline>().Any(baseline => baseline.ProfileId == profileId
        || baseline.BaselineRegions.Cast<BaselineRegion>().Any(region => region.GetTargets().Any(target => target.TargetIds.Contains(profileId)))))
      .Select(corridor => corridor.Name)
      .ToList();
}
