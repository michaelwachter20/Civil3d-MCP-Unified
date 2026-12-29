// StormSewersCommands.cs - exportStormSewers (civil3d_pipe export_storm_sewers, src/tools/domains/pipeDomain.ts): whole
// gravity pipe networks to an .stm file for Autodesk's Storm Sewers, at a given path and without Civil 3D's two windows.
// Uses InternalC3DPipesToStmMigration, the class behind Civil 3D's own export: public but undocumented, so a release may
// change it; the file is checked before it counts. It writes to a temporary file first, and FileBoundary puts that in place
// (inside the export roots). Reads the drawing only.
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

internal static class StormSewersCommands
{
  /// <summary>
  /// Reads <c>outputPath</c> (required, .stm), <c>networkNames</c> (default: every gravity network with pipes) and
  /// <c>overwrite</c> (default false). CIVIL3D.OBJECT_NOT_FOUND for an unknown network, CIVIL3D.INVALID_INPUT when there is
  /// nothing to export, CIVIL3D.API_ERROR when Civil 3D wrote no file, and FileBoundary's errors for the path.
  /// </summary>
  public static Task<object?> ExportAsync(JsonObject? parameters)
  {
    var outputPath = PluginRuntime.GetRequiredString(parameters, "outputPath");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var names = (PluginRuntime.GetParameter(parameters, "networkNames") as JsonArray)?
      .Select(node => node?.GetValue<string>()).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).ToList() ?? new List<string>();
    FileBoundary.ResolveExportPath(outputPath, overwrite, ".stm"); // a bad path is refused before Civil 3D does any work

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var networks = (names.Count > 0
          ? names.Select(name => PipeNetworkCommands.FindPipeNetworkByName(civilDoc, transaction, name, OpenMode.ForRead))
          : civilDoc.GetPipeNetworkIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetRequiredObject<Network>(transaction, id, OpenMode.ForRead)))
        .DistinctBy(network => network.ObjectId).ToList();
      var empty = networks.Where(network => network.GetPipeIds().Count == 0).Select(network => network.Name).ToList();
      networks.RemoveAll(network => network.GetPipeIds().Count == 0);
      if (networks.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "There is no gravity pipe network with pipes to export.");

      var temporary = FileBoundary.NewTemporaryPath(".stm");
      try
      {
        var ids = new ObjectIdCollection(networks.Select(network => network.ObjectId).ToArray());
        var done = Autodesk.Civil.InternalC3DPipesToStmMigration.Migrate(database, temporary, ids);
        // Latin-1 gives every byte back as it was, whatever code page Civil 3D wrote.
        var text = File.Exists(temporary) ? File.ReadAllText(temporary, Encoding.Latin1) : string.Empty;
        if (!done || text.Trim().Length == 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", "Civil 3D wrote no Storm Sewers file for these networks. Use Output > Export to Storm Sewers. Nothing was written.");
        }

        var written = FileBoundary.WriteAllTextAtomic(outputPath, text, Encoding.Latin1, overwrite, ".stm");
        return new Dictionary<string, object?>
        {
          ["outputPath"] = written,
          ["networks"] = networks.Select(network => new Dictionary<string, object?>
          {
            ["name"] = network.Name,
            ["pipes"] = network.GetPipeIds().Count,
            ["structures"] = network.GetStructureIds().Count,
          }).ToList(),
          ["leftOut"] = empty.Count > 0 ? empty : null,
          ["bytes"] = text.Length,
        };
      }
      finally
      {
        FileBoundary.DeleteTemporaryFile(temporary);
      }
    });
  }
}