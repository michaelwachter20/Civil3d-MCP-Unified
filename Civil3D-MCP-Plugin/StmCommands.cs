// StmCommands.cs - starts Civil 3D's Hydraflow Storm Sewers (.STM) export/import dialogs and Analyze Gravity Network.
// Methods (CommandDispatcher.cs): exportStm, importStm, openStormSanitaryAnalysis, listSsaCapabilities. Caller:
// src/tools/domains/hydrologyDomain.ts (civil3d_hydrology). Each handler runs an AutoCAD command
// (AeccExportStormSewerData, AeccImportStormSewerData, AeccAnalyzeNetwork: the names in Civil 3D 2027's civil.cuix;
// 2026-12-03 review: the ExportSSA, ImportSSA and AnalyzeGravityNetwork used before aren't commands in 2027, so these
// calls failed) with Editor.CommandAsync inside CivilExecution.ExecuteInCommandContextAsync (the
// host gate, command context, the verified drawing) and answers when the user has closed its dialog; the user picks
// the file there. So no caller-supplied path is accepted (nothing to send through FileBoundary), and whatever the import
// or the analysis changes happens inside the request as one undo step, not behind the host gate's back.
using System.Text.Json.Nodes;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// Backend commands for Hydraflow Storm Sewers (.STM) export/import and Analyze Gravity Network.
/// Runs Civil 3D's built-in dialog commands through the host gate (Editor.CommandAsync in command context) and waits
/// for them.
/// </summary>
public static class StmCommands
{
  /// <summary>Export Data to Storm Sewers (civil.cuix macro AECC_ExportStormSewerData).</summary>
  private const string ExportCommand = "_AeccExportStormSewerData";

  /// <summary>Import Data From Storm Sewers (civil.cuix macro AECC_ImportStormSewerData).</summary>
  private const string ImportCommand = "_AeccImportStormSewerData";

  /// <summary>Analyze Gravity Network (civil.cuix macro AECC_ANALYZE_NETWORK).</summary>
  private const string AnalyzeCommand = "_AeccAnalyzeNetwork";

  // ──────────────────────────────────────────────
  //  Export to STM (Hydraflow Storm Sewers file)
  // ──────────────────────────────────────────────
  /// <summary><c>exportStm</c>: runs Export Data to Storm Sewers (<see cref="ExportCommand"/>), which opens Civil 3D's
  /// export dialog, and answers when the user has closed it (<see cref="RunDialogCommandAsync"/>). <c>filePath</c> must be absent (CIVIL3D.INVALID_INPUT otherwise:
  /// the dialog can't take one). Returns status "closed" and notes; the drawing isn't changed.
  /// CIVIL3D.COMMAND_FAILED when the command fails.</summary>
  public static Task<object?> ExportStmAsync(JsonObject? parameters)
  {
    var filePath = PluginRuntime.GetOptionalString(parameters, "filePath");
    if (!string.IsNullOrWhiteSpace(filePath))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        "Export Data to Storm Sewers is an interactive dialog and cannot bind a caller-supplied filePath. Omit filePath and choose the destination in Civil 3D.");
    }

    // Export Data to Storm Sewers opens Civil 3D's Hydraflow (.STM) export dialog.
    // The user chooses the destination in the dialog (a filePath was refused above).
    return RunDialogCommandAsync(ExportCommand, "Failed to run Export Data to Storm Sewers", () =>
      new Dictionary<string, object?>
      {
        ["command"] = ExportCommand,
        ["status"] = "closed",
        ["message"] = "The Export Data to Storm Sewers dialog was shown and closed; the .STM file is wherever the user saved it (or nowhere if they cancelled).",
        ["notes"] = new List<string>
        {
          "The export command opens a dialog for exporting pipe network and catchment data to a Hydraflow Storm Sewers (.STM) file.",
          "The export includes pipe sizes, invert elevations, structure data, and catchment parameters.",
          "After export, the .STM file can be opened in Hydraflow Storm Sewers for detailed analysis.",
        },
      });
  }

  // ──────────────────────────────────────────────
  //  Import from STM
  // ──────────────────────────────────────────────
  /// <summary><c>importStm</c>: runs Import Data From Storm Sewers (<see cref="ImportCommand"/>), which opens Civil 3D's import dialog; the user picks the .STM file and
  /// the import (which can change pipes and catchments) runs inside this request, through the host gate, and is one
  /// undo step (<see cref="RunDialogCommandAsync"/>). <c>filePath</c> must be absent (CIVIL3D.INVALID_INPUT).
  /// CIVIL3D.COMMAND_FAILED when the command fails.</summary>
  public static Task<object?> ImportStmAsync(JsonObject? parameters)
  {
    var filePath = PluginRuntime.GetOptionalString(parameters, "filePath");
    if (!string.IsNullOrWhiteSpace(filePath))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        "Import Data From Storm Sewers is an interactive dialog and cannot bind a caller-supplied filePath. Omit filePath and choose the source in Civil 3D.");
    }

    // Import Data From Storm Sewers opens Civil 3D's Hydraflow (.STM) import dialog.
    return RunDialogCommandAsync(ImportCommand, "Failed to run Import Data From Storm Sewers", () =>
      new Dictionary<string, object?>
      {
        ["command"] = ImportCommand,
        ["status"] = "closed",
        ["message"] = "The Import Data From Storm Sewers dialog was shown and closed. Whatever the user imported is in the drawing now (one undo step); check the pipes before relying on them.",
        ["notes"] = new List<string>
        {
          "The import command opens a dialog for importing Hydraflow Storm Sewers (.STM) analysis results back into Civil 3D.",
          "Imported data updates pipe network sizes, invert elevations, and catchment parameters.",
          "Part matching settings should be configured before importing to ensure correct pipe/structure mapping.",
        },
      });
  }

  // ──────────────────────────────────────────────
  //  Analyze Gravity Network (method name kept from Storm and Sanitary Analysis)
  // ──────────────────────────────────────────────
  /// <summary><c>openStormSanitaryAnalysis</c>: takes no file (<c>filePath</c> is CIVIL3D.INVALID_INPUT, as on the
  /// TypeScript side). Runs Analyze Gravity Network (<see cref="AnalyzeCommand"/>; no Storm and Sanitary Analysis
  /// command is in Civil 3D 2027's menus), the analysis dialog, which can resize pipes and change their results
  /// in the drawing) inside this request through the host gate, and answers status "closed" when the user has
  /// closed it (<see cref="RunDialogCommandAsync"/>). CIVIL3D.COMMAND_FAILED when the command fails.</summary>
  public static Task<object?> OpenStormSanitaryAnalysisAsync(JsonObject? parameters)
  {
    if (!string.IsNullOrWhiteSpace(PluginRuntime.GetOptionalString(parameters, "filePath")))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        "The analysis dialog works on the drawing's gravity networks and takes no file. Leave out filePath (to bring in an .stm file, use import_stm).");
    }

    return RunDialogCommandAsync(AnalyzeCommand, "Failed to run Analyze Gravity Network", () =>
      new Dictionary<string, object?>
      {
        ["command"] = AnalyzeCommand,
        ["status"] = "closed",
        ["message"] = "The gravity network analysis dialog was shown and closed. Anything it changed in the drawing is one undo step.",
        ["notes"] = new List<string>
        {
          "Use this to perform detailed hydraulic analysis of gravity pipe networks.",
          "The analysis includes HGL/EGL calculations, capacity checks, and flow routing.",
          "Results can be exported to .STM format for further analysis.",
        },
      }, enterOpensList: true);
  }

  /// <summary>
  /// Runs <paramref name="commandName"/> (a dialog command) through the host gate in command context with
  /// Editor.CommandAsync, as acad_command does, and answers with <paramref name="answer"/> once the command has ended:
  /// whatever it changes in the drawing happens inside this request, on the verified drawing, as one undo step, with
  /// no other request running meanwhile. While the user has the dialog open, other requests wait (or are refused as
  /// busy after a minute, HostGuard). CIVIL3D.COMMAND_FAILED, starting with <paramref name="failure"/>, when it fails.
  /// CommandAsync also comes back when the command stops at a command-line prompt; the analysis asks for a pipe network
  /// there, so it was called closed before any window was open (seen live 2026-12-31). <paramref name="enterOpensList"/>:
  /// Enter at that prompt opens the window. Any other prompt is left to the user, and waited for.
  /// </summary>
  private static async Task<object?> RunDialogCommandAsync(string commandName, string failure, Func<Dictionary<string, object?>> answer, bool enterOpensList = false)
  {
    await AiPermissions.RequireDrawingWriteAsync();
    return await CivilExecution.ExecuteInCommandContextAsync<object?>(async () =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      var (doc, _) = CivilExecution.GetVerifiedActiveDocuments();
      var started = DateTime.UtcNow;
      using var watch = ScriptChangeList.Start(doc.Database); // tells a finished window from an Esc
      bool Running() => (Convert.ToString(App.GetSystemVariable("CMDNAMES")) ?? string.Empty).Contains(commandName.TrimStart('_'), StringComparison.OrdinalIgnoreCase);
      try
      {
        await doc.Editor.CommandAsync(commandName);
        if (enterOpensList && Running()) await doc.Editor.CommandAsync(string.Empty);
        while (Running()) await doc.Editor.CommandAsync(Autodesk.AutoCAD.EditorInput.Editor.PauseToken);
      }
      catch (Autodesk.AutoCAD.Runtime.Exception exception) when (exception.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.UserBreak)
      {
        return Cancelled(commandName);
      }
      catch (System.Exception ex)
      {
        throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"{failure}: {ex.Message}");
      }

      return CommandLineMonitor.OutcomesSince(started).Any(one => one.Outcome == "cancelled" && commandName.EndsWith(one.Command.TrimStart('_'), StringComparison.OrdinalIgnoreCase))
        ? Cancelled(commandName)
        : WithChanges(answer(), watch?.ReadBack(ScriptChangeList.DefaultItems));
    });
  }

  /// <summary>
  /// Adds what changed in the drawing while the window was open. Civil 3D ends these commands the same way whether the
  /// user finished or pressed Esc (seen live 2026-12-31), so this is what tells them apart where the drawing changes; an
  /// export only writes a file, and shows nothing here.
  /// </summary>
  private static Dictionary<string, object?> WithChanges(Dictionary<string, object?> answer, Dictionary<string, object?>? changes)
  {
    int Count(string key) => changes?.GetValueOrDefault(key) is Dictionary<string, object?> group && group.GetValueOrDefault("count") is int count ? count : 0;
    if (changes == null || !changes.ContainsKey("added")) return answer; // the watching failed: say nothing about it
    var changed = Count("added") + Count("modified") + Count("erased") > 0;
    answer["drawingChanged"] = changed;
    if (changed) answer["changes"] = changes;
    if ((string?)answer["command"] == ExportCommand) return answer;
    answer["message"] += changed
      ? " The drawing changed while it was open (changes says what), so the user went through with something: tell them what changed."
      : " Nothing in the drawing changed, so the user backed out (Esc) or what they did changed nothing: ask them.";
    return answer;
  }

  private static Dictionary<string, object?> Cancelled(string commandName) => new()
  {
    ["command"] = commandName,
    ["status"] = "cancelled",
    ["message"] = "The user cancelled it in Civil 3D (Esc). Ask them before opening it again.",
  };

  // ──────────────────────────────────────────────
  //  List SSA Capabilities
  // ──────────────────────────────────────────────
  /// <summary><c>listSsaCapabilities</c>: a fixed description of the three operations above. Doesn't touch Civil 3D.</summary>
  public static Task<object?> ListSsaCapabilitiesAsync()
  {
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["domain"] = "storm_sanitary_analysis",
      ["operations"] = new List<Dictionary<string, object?>>
      {
        new()
        {
          ["name"] = "export_stm",
          ["command"] = ExportCommand,
          ["status"] = "implemented",
          ["description"] = "Exports pipe network and catchment data to Hydraflow Storm Sewers (.STM) file format.",
          ["dialogRequired"] = true,
        },
        new()
        {
          ["name"] = "import_stm",
          ["command"] = ImportCommand,
          ["status"] = "implemented",
          ["description"] = "Imports Hydraflow Storm Sewers results from an .STM file back into Civil 3D.",
          ["dialogRequired"] = true,
        },
        new()
        {
          ["name"] = "open_storm_sanitary_analysis",
          ["command"] = AnalyzeCommand,
          ["status"] = "implemented",
          ["description"] = "Runs Analyze Gravity Network (Civil 3D's hydraulic analysis, which can resize pipes and change inverts).",
          ["dialogRequired"] = true,
        },
      },
      ["notes"] = new List<string>
      {
        "STM import/export commands open dialogs that require user interaction for file selection.",
        "Part matching settings should be configured before importing STM data.",
      },
    });
  }
}
