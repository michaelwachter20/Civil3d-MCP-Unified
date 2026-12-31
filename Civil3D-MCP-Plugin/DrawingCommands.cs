// The drawing as a whole and the Civil 3D window: health, info, settings, selection, new/open/switch/save, undo/redo.
// JSON-RPC methods (CommandDispatcher): getCivil3DHealth, getDrawingInfo, getProjectContext, getDrawingSettings,
// newDrawing, openDrawing, listOpenDrawings, activateDrawing, saveDrawing, undoDrawing, redoDrawing,
// listCivilObjectTypes, getSelectedCivilObjectsInfo. Called by src/tools/domains/drawingRuntimeDomain.ts
// (civil3d_drawing), pluginDomain.ts (civil3d_health), the orchestrator (getProjectContext) and the approval policy,
// which fingerprints the drawing with getDrawingInfo.
// Reads use CivilExecution.ReadAsync; saveDrawing is a WriteAsync without view follow; new/open run in command context
// and list/switch on the main thread (they act on the document manager). Undo/redo only queue UNDO/MREDO on the command
// line; the undo guard (UndoGuard) refuses when the user has worked since the AI's last change. Health
// bypasses the host queue (tests/long_call_guard.test.ts checks it). Paths go through FileBoundary; the QNEW template
// is read with Civil3DCompatibility's COM access.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;
using System.Text.Json.Nodes;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods about the drawing as a whole and the Civil 3D window, behind civil3d_drawing
/// (src/tools/domains/drawingRuntimeDomain.ts: info, settings, new, open, save, undo, redo, list_open, switch,
/// selected_objects_info, list_object_types) and civil3d_health (pluginDomain.ts). The orchestrator's
/// ProjectContextService calls <c>getProjectContext</c>, and the approval policy fingerprints the active drawing with
/// <c>getDrawingInfo</c>, so that answer must stay stable for an unchanged drawing.
/// <para>
/// Most methods read through <c>CivilExecution.ReadAsync</c>. Opening, creating and switching drawings run through
/// <c>ExecuteDocumentOperationAsync</c> because they act on the document manager, not on
/// one drawing's database. Paths go through <c>FileBoundary</c>.
/// </para>
/// </summary>
public static class DrawingCommands
{
  /// <summary>
  /// The health answer for civil3d_health: Civil 3D and plugin versions, whether a drawing is open, the host queue
  /// (operation in progress, depth, capacity, current request and how long it has run), the user's active commands,
  /// memory use, the plugin log's path and health, and background job counts. Doesn't go through the host queue, and
  /// asks the main thread with a short timeout, so it answers within seconds even while Civil 3D is frozen on a long
  /// request. Asking AutoCAD directly from here blocked until the main thread was free, which is when it's needed most.
  /// </summary>
  public static async Task<object?> GetCivil3DHealthAsync()
  {
    var status = PluginRuntime.GetStatus();
    var process = System.Diagnostics.Process.GetCurrentProcess();
    var jobs = JobRegistry.GetStats();
    var responsive = true;
    try
    {
      (_lastVersion, _lastDrawingLoaded) = await CivilExecution.OnMainThreadAsync(
        // ACADVER ends with the licensee's company name in parentheses; report only the version.
        () => (System.Text.RegularExpressions.Regex.Replace(App.GetSystemVariable("ACADVER")?.ToString() ?? string.Empty, @"\s*\(.*\)\s*$", string.Empty),
          App.DocumentManager.MdiActiveDocument != null),
        TimeSpan.FromSeconds(3));
    }
    catch (TimeoutException)
    {
      responsive = false;
    }

    object response = new Dictionary<string, object?>
    {
      ["connected"] = true,
      ["authorized"] = true,
      ["sessionNumber"] = SessionAccess.SessionNumber,
      ["port"] = PluginRuntime.Port,
      ["protocol"] = SessionAccess.ProtocolVersion,
      ["passwordRequired"] = SessionPassword.IsSet,
      // What the user lets the AI do (ribbon; AiPermissions): read only, edit, or edit + C#, and whether paused.
      ["aiPermissions"] = AiPermissions.ToHealth(),
      ["mainThreadResponsive"] = responsive,
      ["note"] = responsive ? null : HealthNote(status),
      ["civil3dVersion"] = _lastVersion,
      ["pluginVersion"] = typeof(PluginEntry).Assembly.GetName().Version?.ToString(),
      // Which build is running: the version doesn't change between builds of one release, so a live test could
      // "confirm" a fix on an old install (review of lianzheduohuanxi/acad-mcp-loop, 2026-12-10). The live scripts
      // compare this with the DLL built from the source (scripts/live-plugin-guard.mjs).
      ["pluginFile"] = PluginFileInfo.Value,
      ["drawingLoaded"] = _lastDrawingLoaded,
      ["operationInProgress"] = status.OperationInProgress,
      ["currentOperation"] = status.CurrentOperation,
      ["queueDepth"] = status.QueueDepth,
      ["queueCapacity"] = status.QueueCapacity,
      ["currentOperationStartedAtUnixMs"] = status.CurrentOperationStartedAtUnixMs,
      ["currentRequestId"] = status.CurrentRequestId,
      ["activeCommands"] = CommandLineMonitor.ActiveCommandNames(),
      // Any modal window (main window disabled), else a Win32 dialog on the main thread.
      ["waitingDialog"] = WaitingDialog.ModalBlocker() ?? WaitingDialog.Title(),
      ["currentOperationDurationMs"] = status.CurrentOperationStartedAtUnixMs is long startedAt
        ? Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - startedAt)
        : null,
      // Calls that ended after their caller stopped waiting, and how (PluginRuntime.FinishedAfterCallerLeft): the
      // answer to an "outcome unknown".
      ["finishedAfterCallerLeft"] = PluginRuntime.FinishedAfterCallerLeft(),
      ["currentStage"] = status.CurrentStage,
      ["currentStageDurationMs"] = status.CurrentStageStartedAtUnixMs is long stageStartedAt
        ? Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stageStartedAt)
        : null,
      ["memoryUsageMb"] = Math.Round(process.PrivateMemorySize64 / 1024d / 1024d, 2),
      ["freeCommitMb"] = HostGuard.FreeCommitMb(),
      ["logFilePath"] = PluginLog.LogFilePath,
      ["fileLoggingHealthy"] = PluginLog.IsFileLoggingHealthy,
      ["fileLoggingError"] = PluginLog.LastFileError,
      ["jobs"] = new Dictionary<string, object?>
      {
        ["total"] = jobs.Total,
        ["running"] = jobs.Running,
        ["completed"] = jobs.Completed,
        ["failed"] = jobs.Failed,
        ["cancelled"] = jobs.Cancelled,
        ["capacity"] = jobs.Capacity,
        ["terminalRetentionMinutes"] = jobs.TerminalRetentionMinutes,
      },
    };

    return response;
  }

  /// <summary>SHA-256 and write time of the loaded plugin DLL, read once (the file doesn't change while it is loaded).</summary>
  private static readonly Lazy<Dictionary<string, object?>> PluginFileInfo = new(() =>
  {
    try
    {
      var path = typeof(PluginEntry).Assembly.Location;
      using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
      return new Dictionary<string, object?>
      {
        ["sha256"] = hash,
        ["builtUtc"] = File.GetLastWriteTimeUtc(path).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
      };
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
    {
      return new Dictionary<string, object?> { ["sha256"] = null, ["note"] = "The plugin file couldn't be read." };
    }
  });

  // The last answers from the main thread, for health to give while it can't be asked.
  private static string _lastVersion = string.Empty;
  private static bool _lastDrawingLoaded;

  /// <summary>The health note for an unresponsive main thread, naming the operation in progress when the plugin started one.</summary>
  private static string HealthNote(PluginStatus status)
  {
    var what = status.CurrentOperation is { } operation
      ? operation + (status.CurrentStage is { } stage ? $" ({stage})" : string.Empty)
      : "something the plugin didn't start, such as a command or a dialog";
    return $"Civil 3D's main thread didn't answer within 3 s: it's busy with {what}. It may show as Not Responding until that finishes. Wait, and don't end it.";
  }

  /// <summary>The active drawing's file, units, coordinate system code, unsaved-changes flag and object counts (see <see cref="BuildDrawingInfo"/>).</summary>
  public static Task<object?> GetDrawingInfoAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
      BuildDrawingInfo(doc, civilDoc, database, transaction));
  }

  /// <summary>Above this many model-space objects the summary counts types only: opening each for its layer takes too long.</summary>
  private const int SummaryLayerScanLimit = 200_000;

  /// <summary>
  /// summarizeDrawing: a picture of the whole drawing in about <c>budgetBytes</c> (default 4000, 1000-50000) of JSON,
  /// for a first look at a big drawing without listing it (idea from Jjo37/new-acad's summarizeDrawing, written for this
  /// plugin): units, coordinate system, extents; model-space object counts by type and by layer; the layer table's
  /// frozen/off/locked counts; Civil 3D objects (counts and the first names); xrefs and their status; layouts. When it
  /// doesn't fit, the longest lists are cut (layers first) and <c>trimmed</c> says what was cut, kept and total;
  /// <c>withinBudget</c> says whether it fits after that. Types are read from the object ids (cheap); layers need each
  /// object opened, so above 200,000 objects they're left out and the answer says so. Read only.
  /// </summary>
  public static Task<object?> SummarizeDrawingAsync(JsonObject? parameters)
  {
    var budget = Math.Clamp(PluginRuntime.GetOptionalInt(parameters, "budgetBytes") ?? 4000, 1000, 50_000);
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, CivilObjectUtils.GetModelSpaceBlockId(database, transaction), OpenMode.ForRead);
      var ids = modelSpace.Cast<ObjectId>().ToList();
      var byType = ids.GroupBy(id => id.ObjectClass.DxfName).OrderByDescending(group => group.Count())
        .Select(group => new Dictionary<string, object?> { ["type"] = group.Key, ["count"] = group.Count() }).ToList();
      List<Dictionary<string, object?>>? byLayer = null;
      if (ids.Count <= SummaryLayerScanLimit)
      {
        byLayer = ids.Select(id => (transaction.GetObject(id, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.Entity)?.Layer ?? "?")
          .GroupBy(layer => layer, StringComparer.OrdinalIgnoreCase).OrderByDescending(group => group.Count())
          .Select(group => new Dictionary<string, object?> { ["layer"] = group.Key, ["count"] = group.Count() }).ToList();
      }

      var layerTable = CivilObjectUtils.GetRequiredObject<LayerTable>(transaction, database.LayerTableId, OpenMode.ForRead);
      int layers = 0, frozen = 0, off = 0, locked = 0;
      foreach (ObjectId layerId in layerTable)
      {
        var layer = CivilObjectUtils.GetRequiredObject<LayerTableRecord>(transaction, layerId, OpenMode.ForRead);
        layers++;
        if (layer.IsFrozen) frozen++;
        if (layer.IsOff) off++;
        if (layer.IsLocked) locked++;
      }

      List<string> Names(IEnumerable<ObjectId> objectIds) => objectIds
        .Select(id => CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead)) ?? id.Handle.ToString()).ToList();
      var civil = new Dictionary<string, List<string>>
      {
        ["surfaces"] = Names(civilDoc.GetSurfaceIds().Cast<ObjectId>()),
        ["alignments"] = Names(civilDoc.GetAlignmentIds().Cast<ObjectId>()),
        ["corridors"] = Names(civilDoc.CorridorCollection.Cast<ObjectId>()),
        ["pipeNetworks"] = Names(civilDoc.GetPipeNetworkIds().Cast<ObjectId>()),
        ["pressureNetworks"] = Names(PressureNetworkCommands.GetPressureNetworkIds(civilDoc)),
        ["sites"] = Names(civilDoc.GetSiteIds().Cast<ObjectId>()),
        ["pointGroups"] = Names(civilDoc.PointGroups.Cast<ObjectId>()),
        ["assemblies"] = Names(civilDoc.AssemblyCollection.Cast<ObjectId>()),
      };
      // Counted before any names are cut: a cut list of names must not shrink the count (seen live: 4 surfaces read 2).
      var civilCounts = civil.ToDictionary(pair => pair.Key, pair => pair.Value.Count);

      var xrefs = new List<Dictionary<string, object?>>();
      try
      {
        using var graph = database.GetHostDwgXrefGraph(true);
        for (var index = 1; index < graph.NumNodes; index++)
        {
          var node = graph.GetXrefNode(index);
          xrefs.Add(new Dictionary<string, object?> { ["name"] = node.Name, ["status"] = node.XrefStatus.ToString() });
        }
      }
      catch (Autodesk.AutoCAD.Runtime.Exception)
      {
        // An xref graph that can't be read leaves the list empty; the audit (qc audit_drawing) says why.
      }

      var layouts = new List<string>();
      foreach (System.Collections.DictionaryEntry entry in CivilObjectUtils.GetRequiredObject<DBDictionary>(transaction, database.LayoutDictionaryId, OpenMode.ForRead))
      {
        if (!string.Equals((string)entry.Key, "Model", StringComparison.OrdinalIgnoreCase)) layouts.Add((string)entry.Key);
      }

      var trimmed = new List<Dictionary<string, object?>>();
      Dictionary<string, object?> Build() => new()
      {
        ["drawing"] = Path.GetFileName(doc.Name),
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["coordinateSystem"] = CoordinateSystemCommands.DrawingCode(civilDoc),
        ["extents"] = new Dictionary<string, object?>
        {
          ["min"] = new[] { Math.Round(database.Extmin.X, 3), Math.Round(database.Extmin.Y, 3) },
          ["max"] = new[] { Math.Round(database.Extmax.X, 3), Math.Round(database.Extmax.Y, 3) },
        },
        ["modelSpaceObjects"] = ids.Count,
        ["byType"] = byType,
        ["byLayer"] = byLayer,
        ["layerNote"] = byLayer == null ? $"{ids.Count} objects: per-layer counts left out (over {SummaryLayerScanLimit})." : null,
        ["layerTable"] = new Dictionary<string, object?> { ["layers"] = layers, ["frozen"] = frozen, ["off"] = off, ["locked"] = locked },
        ["civil"] = civil.ToDictionary(pair => pair.Key, pair => (object?)new Dictionary<string, object?> { ["count"] = civilCounts[pair.Key], ["names"] = pair.Value }),
        ["xrefs"] = xrefs,
        ["layouts"] = layouts,
        ["trimmed"] = trimmed,
      };

      int Size(object value) => System.Text.Json.JsonSerializer.Serialize(value).Length;
      var totals = new Dictionary<string, int>();
      void Halve<T>(string what, List<T>? list)
      {
        if (list == null || list.Count <= 1) return;
        if (!totals.ContainsKey(what)) totals[what] = list.Count;
        list.RemoveRange(Math.Max(1, list.Count / 2), list.Count - Math.Max(1, list.Count / 2));
      }

      var result = Build();
      for (var round = 0; round < 60 && Size(result) > budget; round++)
      {
        // Layers go first, then the longest list of names, then xrefs, layouts and types.
        var longestNames = civil.OrderByDescending(pair => pair.Value.Count).First();
        if (byLayer is { Count: > 5 }) Halve("byLayer", byLayer);
        else if (longestNames.Value.Count > 3) Halve($"civil.{longestNames.Key}.names", longestNames.Value);
        else if (xrefs.Count > 3) Halve("xrefs", xrefs);
        else if (layouts.Count > 3) Halve("layouts", layouts);
        else if (byType.Count > 5) Halve("byType", byType);
        else break;
        result = Build();
      }

      trimmed.Clear();
      var current = new Dictionary<string, int>
      {
        ["byLayer"] = byLayer?.Count ?? 0, ["xrefs"] = xrefs.Count, ["layouts"] = layouts.Count, ["byType"] = byType.Count,
      };
      foreach (var pair in civil) current[$"civil.{pair.Key}.names"] = pair.Value.Count;
      foreach (var (what, total) in totals)
      {
        trimmed.Add(new Dictionary<string, object?> { ["what"] = what, ["kept"] = current[what], ["total"] = total });
      }

      result["withinBudget"] = Size(result) <= budget;
      result["budgetBytes"] = budget;
      return result;
    });
  }

  /// <summary>
  /// Everything civil3d_orchestrate needs in one round trip: the drawing info, the object type list and the objects
  /// the user has selected (at most <c>selectedObjectLimit</c>, default 25, clamped to 1-100). Read only.
  /// </summary>
  public static Task<object?> GetProjectContextAsync(JsonObject? parameters)
  {
    var requestedLimit = PluginRuntime.GetOptionalInt(parameters, "selectedObjectLimit") ?? 25;
    var selectedObjectLimit = Math.Clamp(requestedLimit, 1, 100);

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var (selected, total) = BuildSelectedCivilObjects(doc, transaction, selectedObjectLimit);
      return new Dictionary<string, object?>
      {
        ["drawingInfo"] = BuildDrawingInfo(doc, civilDoc, database, transaction),
        ["objectTypes"] = BuildCivilObjectTypes(),
        ["selectedObjects"] = selected,
        // How many are selected in all: selectedObjects holds at most selectedObjectLimit of them.
        ["selectedTotal"] = total,
      };
    });
  }

  /// <summary>
  /// Drawing settings: coordinate system code, its category and datum, the current layer and the first style of
  /// each kind (surface, alignment, profile, pipe network; corridor is always null). Read only.
  /// </summary>
  // "dimensionScale" is the DIMSCALE system variable. It was called "scaleFactor", which reads like the coordinate
  // system's grid scale factor, so the name says what it is. NOTE: "coordinateZone" is the coordinate system's
  // category, and "elevationReference" is always null.
  public static Task<object?> GetDrawingSettingsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var currentLayer = CivilObjectUtils.GetRequiredObject<LayerTableRecord>(transaction, database.Clayer, OpenMode.ForRead);
      var coords = ReadCoordinateSystemFields(civilDoc);

      return new Dictionary<string, object?>
      {
        ["coordinateSystem"] = coords.code,
        ["coordinateZone"] = coords.zone,
        ["datum"] = coords.datum,
        ["dimensionScale"] = Convert.ToDouble(App.GetSystemVariable("DIMSCALE") ?? 1d),
        ["elevationReference"] = coords.verticalDatum,
        ["defaultLayer"] = currentLayer.Name,
        ["defaultStyles"] = new Dictionary<string, object?>
        {
          ["surface"] = LookupUtils.GetFirstStyleName(civilDoc.Styles.SurfaceStyles, transaction),
          ["alignment"] = LookupUtils.GetFirstStyleName(civilDoc.Styles.AlignmentStyles, transaction),
          ["profile"] = LookupUtils.GetFirstStyleName(civilDoc.Styles.ProfileStyles, transaction),
          ["corridor"] = null,
          ["pipeNetwork"] = PipeNetworkCommands.GetFirstPipeNetworkStyleName(civilDoc, transaction),
        },
      };
    });
  }

  /// <summary>
  /// Saves the active drawing to its own file, or with <c>saveAs</c> to a new <c>.dwg</c> path inside the allowed
  /// export folders (an existing file only with <c>overwrite: true</c>); with <c>copy: true</c> (needs saveAs) a copy
  /// is written and the user keeps working in the original, whose unsaved-changes state is left as it was. A drawing
  /// never saved needs <c>saveAs</c> (CIVIL3D.INVALID_INPUT otherwise). Saves in the current DWG version, under the
  /// document lock but outside any transaction: saving inside one let the commit afterwards mark the just-saved
  /// drawing as changed again. The answer's <c>verified</c> says the file was written now, and for a save that the
  /// drawing shows no unsaved changes, or for a copy that the drawing is still on its own file. FileBoundary's path and
  /// CIVIL3D.CONFLICT errors apply to saveAs. Saving in place is refused for a drawing open read-only or a read-only
  /// file (CIVIL3D.CONFLICT) and for a file that isn't a .dwg, such as a .dxf (CIVIL3D.INVALID_INPUT).
  /// </summary>
  public static async Task<object?> SaveDrawingAsync(JsonObject? parameters)
  {
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var copy = PluginRuntime.GetOptionalBool(parameters, "copy") ?? false;
    var saveAs = PluginRuntime.GetOptionalString(parameters, "saveAs");
    if (copy && string.IsNullOrWhiteSpace(saveAs))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "copy: true needs saveAs, the path of the copy.");
    }

    await AiPermissions.RequireDrawingWriteAsync();
    return await CivilExecution.ExecuteInCommandContextAsync<object?>(() =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      var (doc, _) = CivilExecution.GetVerifiedActiveDocuments();
      var database = doc.Database;
      // A drawing never saved reports its template as its file name: saving there would overwrite the template.
      if (string.IsNullOrWhiteSpace(saveAs) && !doc.IsNamedDrawing)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "This drawing has never been saved: give saveAs.");
      }

      var targetPath = string.IsNullOrWhiteSpace(saveAs) ? database.Filename : saveAs;
      if (string.IsNullOrWhiteSpace(targetPath))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "saveDrawing requires 'saveAs' when the drawing has not been saved yet.");
      }

      // Saving the active drawing is not an export conflict: its current file
      // necessarily exists. Boundary/overwrite checks apply only to Save As.
      targetPath = string.IsNullOrWhiteSpace(saveAs)
        ? Path.GetFullPath(targetPath)
        : FileBoundary.ResolveExportPath(targetPath, overwrite, ".dwg");
      if (!string.IsNullOrWhiteSpace(saveAs)) FileBoundary.RequireExistingFolder(targetPath);

      // 2026-12-03 review: an in-place save didn't check that the drawing may be saved there. A drawing opened read-only
      // (or a read-only file) is someone else's to change, and a .dxf would get DWG data under its .dxf name.
      if (string.IsNullOrWhiteSpace(saveAs))
      {
        if (doc.IsReadOnly || (File.Exists(targetPath) && new FileInfo(targetPath).IsReadOnly))
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
            $"'{targetPath}' is open read-only (or the file is read-only), so it can't be saved in place. Nothing was saved. Ask the user; with their go-ahead, save a copy with saveAs.");
        }

        if (!string.Equals(Path.GetExtension(targetPath), ".dwg", StringComparison.OrdinalIgnoreCase))
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"'{targetPath}' isn't a .dwg; saving it in place would write DWG data under that name. Nothing was saved. Give saveAs with a .dwg path.");
        }
      }

      using var documentLock = doc.LockDocument();
      var ownFile = database.Filename;
      var started = DateTime.UtcNow.AddSeconds(-2);
      if (copy)
      {
        // bBakAndRename false keeps the document on its own file (HorizunGroup/horizun-civil3d-mcp's live finding);
        // the unsaved-changes mark is put back as it was, since the user's drawing itself wasn't saved.
        var mark = ModifiedMarkGuard.Remember(database);
        database.SaveAs(targetPath, false, DwgVersion.Current, database.SecurityParameters);
        mark.RestoreIfNothingKept();
      }
      else
      {
        database.SaveAs(targetPath, true, DwgVersion.Current, database.SecurityParameters);
      }

      var file = new FileInfo(targetPath);
      var checks = new List<VerificationCheck>
      {
        VerificationCheck.Fact("file written now", file.Exists && file.Length > 0 && file.LastWriteTimeUtc >= started,
          "the file isn't there or wasn't written by this save"),
      };
      if (copy)
      {
        checks.Add(VerificationCheck.Text("drawing still on its own file", ownFile, database.Filename));
      }
      else
      {
        // After a save under a new name Civil 3D leaves its unsaved mark on, though the file has everything (seen live
        // 2026-12-29), and publishing right after then warned of unsaved changes (2026-12-31). Its own Save As clears
        // the mark, so this does too, once the file is there and the drawing is on it.
        if (!SheetSetCom.SameFile(ownFile, targetPath) && checks.All(check => check.Verified) && SheetSetCom.SameFile(database.Filename, targetPath))
          Autodesk.AutoCAD.Internal.Utils.SetDbmod(0, database);
        checks.Add(VerificationCheck.Fact("no unsaved changes after the save",
          !WriteSafety.HasUnsavedContent(), "Civil 3D still shows unsaved changes"));
      }

      var answer = new Dictionary<string, object?>
      {
        ["saved"] = true,
        ["copy"] = copy,
        ["filePath"] = targetPath,
        ["bytes"] = file.Exists ? file.Length : null,
        ["verified"] = VerificationVerdict.ToAnswer(checks),
      };
      if (VerificationVerdict.Status(checks) != "match")
      {
        answer["verificationWarning"] = "The save ran, but re-checking found something different (see verified.details).";
      }

      return Task.FromResult<object?>(answer);
    });
  }

  /// <summary>
  /// The template a person's New would start from: QNEW's, then Civil 3D's own. An empty template name gives a drawing
  /// with only Standard styles and no parts lists, where almost every style and pipe tool has nothing to work with.
  /// </summary>
  private static string? DefaultTemplate()
  {
    try
    {
      var files = Civil3DCompatibility.GetComProperty(App.Preferences, "Files");
      var chosen = Civil3DCompatibility.GetComProperty(files, "QNewTemplateFile") as string;
      if (!string.IsNullOrWhiteSpace(chosen) && File.Exists(chosen))
      {
        return chosen;
      }
    }
    catch (Exception exception)
    {
      PluginLog.Warn("DrawingCommands", $"Couldn't read the QNEW template: {exception.Message}");
    }

    var civil = Path.Combine(Convert.ToString(App.GetSystemVariable("LOCALROOTPREFIX")) ?? string.Empty, "Template", "_Autodesk Civil 3D (Imperial) NCS.dwt");
    return File.Exists(civil) ? civil : null;
  }

  /// <summary>Civil 3D's own template folder of this user ("...\enu\Template"), or null when it can't be read.</summary>
  private static string? TemplateFolder() =>
    Convert.ToString(App.GetSystemVariable("LOCALROOTPREFIX")) is { Length: > 0 } root ? Path.GetFullPath(Path.Combine(root, "Template")) : null;

  /// <summary>A .dwt that sits in the folder of AutoCAD's default template, or anywhere in Civil 3D's own template folder
  /// (Plan Production has the sheet templates): the program's own, so it needs no allowed root.</summary>
  private static bool IsProgramTemplate(string path)
  {
    if (!string.Equals(Path.GetExtension(path), ".dwt", StringComparison.OrdinalIgnoreCase)) return false;
    var full = Path.GetFullPath(path);
    if (TemplateFolder() is { } own && full.StartsWith(own + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
    var folder = Path.GetDirectoryName(DefaultTemplate() ?? string.Empty);
    return !string.IsNullOrWhiteSpace(folder)
      && string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// The full path of a template to read: a .dwt of the program's own, or a .dwt or .dwg in the folders allowed for
  /// reference files. A bare file name is looked for in Civil 3D's Plan Production templates (sheets along a road); when it
  /// isn't there CIVIL3D.OBJECT_NOT_FOUND names the ones that are. FileBoundary's errors otherwise.
  /// </summary>
  internal static string ResolveTemplatePath(string templatePath)
  {
    if (!Path.IsPathRooted(templatePath) && Path.GetFileName(templatePath) == templatePath && TemplateFolder() is { } own)
    {
      var folder = Path.Combine(own, "Plan Production");
      var named = Path.Combine(folder, Path.HasExtension(templatePath) ? templatePath : templatePath + ".dwt");
      if (!File.Exists(named))
      {
        var there = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.dwt").Select(Path.GetFileName).ToList() : new List<string?>();
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"'{templatePath}' isn't one of Civil 3D's Plan Production templates{(there.Count > 0 ? $" ({string.Join(", ", there)})" : string.Empty)}. Give one of those, or the full path of your own .dwt or .dwg.");
      }

      return named;
    }

    if (!IsProgramTemplate(templatePath)) return FileBoundary.ResolveReferencePath(templatePath, ".dwt", ".dwg");
    var full = Path.GetFullPath(templatePath);
    return File.Exists(full) ? full : throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Template file was not found: {full}");
  }

  /// <summary>
  /// Opens a new drawing tab, from <c>templatePath</c> (a <c>.dwt</c> or <c>.dwg</c> in the folders allowed for
  /// reference files, or a .dwt in the program's own template folder) or from the default template (QNEW's, else Civil
  /// 3D's), and makes it the active drawing, so later requests act on it. Returns its name and (empty until saved)
  /// file path. Doesn't change any existing drawing; FileBoundary's path errors apply to templatePath.
  /// </summary>
  public static async Task<object?> NewDrawingAsync(JsonObject? parameters)
  {
    var templatePath = PluginRuntime.GetOptionalString(parameters, "templatePath");
    if (!string.IsNullOrWhiteSpace(templatePath))
    {
      templatePath = IsProgramTemplate(templatePath) ? Path.GetFullPath(templatePath) : FileBoundary.ResolveReferencePath(templatePath, ".dwt", ".dwg");
    }

    AiPermissions.RequireEditLevel();
    return await CivilExecution.ExecuteDocumentOperationAsync<object?>(() =>
    {
      AiPermissions.RequireEditLevel(); // again: the user may have lowered the level while this waited
      var template = string.IsNullOrWhiteSpace(templatePath) ? DefaultTemplate() : templatePath;
      var createdDocument = WithProxyNoticeOff(() => App.DocumentManager.Add(template ?? string.Empty));

      App.DocumentManager.MdiActiveDocument = createdDocument;
      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["drawingName"] = createdDocument.Name,
        ["filePath"] = string.Empty,
        ["templatePath"] = template,
      });
    });
  }

  /// <summary>Opens a drawing from disk in a new tab, or makes it the active tab when it is open already. It is opened
  /// read-only when asked, or when someone else has it open: AutoCAD keeps the file in use and writes a .dwl lock file
  /// next to it that names who (shown as lockedBy). The path must be inside the allowed folders (CIVIL3D_FILE_ROOTS /
  /// CIVIL3D_IMPORT_ROOTS, default Documents), like every file the plugin reads. Reads <c>path</c> (required) and
  /// <c>readOnly</c>. Throws FileBoundary's path errors (an editable open is never from the shared knowledge folder)
  /// and CIVIL3D.FILE_IO_ERROR when Civil 3D can't open the file.</summary>
  public static async Task<object?> OpenDrawingAsync(JsonObject? parameters)
  {
    var readOnly = PluginRuntime.GetOptionalBool(parameters, "readOnly") ?? false;
    // Opened read-only, a drawing is only looked at: one of the user's standards in User Knowledge is fine then.
    var rawPath = PluginRuntime.GetRequiredString(parameters, "path");
    var path = readOnly
      ? FileBoundary.ResolveReferencePath(rawPath, ".dwg", ".dxf", ".dwt")
      : FileBoundary.ResolveImportPath(rawPath, ".dwg", ".dxf", ".dwt");
    if (!readOnly)
    {
      // An editable open is the start of changing a drawing; read-only opens stay allowed.
      AiPermissions.RequireEditLevel();
    }

    return await CivilExecution.ExecuteDocumentOperationAsync<object?>(() =>
    {
      if (!readOnly) AiPermissions.RequireEditLevel(); // again: the user may have lowered the level while this waited
      var manager = App.DocumentManager;
      foreach (Document open in manager)
      {
        if (string.Equals(open.Name, path, StringComparison.OrdinalIgnoreCase))
        {
          manager.MdiActiveDocument = open;
          return Task.FromResult<object?>(new Dictionary<string, object?>
          {
            ["drawingName"] = Path.GetFileName(open.Name),
            ["filePath"] = open.Name,
            ["alreadyOpen"] = true,
            ["readOnly"] = open.IsReadOnly,
          });
        }
      }

      string? lockedBy = null;
      if (!readOnly && InUseElsewhere(path, out lockedBy))
      {
        readOnly = true;
      }

      Document document;
      try
      {
        document = WithProxyNoticeOff(() => manager.Open(path, readOnly));
      }
      catch (Exception exception) when (exception is not JsonRpcDispatchException)
      {
        // A damaged drawing answers with Civil 3D's reason (seen 2026-12-11 on a corrupted copy: "Error Decrypting
        // Data"). One Civil 3D would offer to recover can answer "Invalid execution context" instead: recovery asks the
        // user, which it can't from the command context this runs in. Either way RECOVER is the user's next step.
        throw new JsonRpcDispatchException("CIVIL3D.FILE_IO_ERROR", $"Civil 3D couldn't open {Path.GetFileName(path)} ({exception.Message}). The drawing may be damaged: try RECOVER on it in Civil 3D.");
      }
      manager.MdiActiveDocument = document;
      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["drawingName"] = Path.GetFileName(document.Name),
        ["filePath"] = document.Name,
        ["alreadyOpen"] = false,
        ["readOnly"] = readOnly,
        ["lockedBy"] = lockedBy,
      });
    });
  }

  /// <summary>
  /// Runs <paramref name="open"/> (opening a drawing in the editor) with PROXYNOTICE at 0 and puts the user's value
  /// back after, whatever happens. With it at 1, a drawing holding objects of an application that isn't loaded opens a
  /// "Proxy Information" dialog that waits for the user and stalls the AI's request queue behind it. Idea from
  /// meococ/765T-Forge (MIT, ScopedSysvar.cs; written fresh, 2026-12-10). PROXYNOTICE is a user setting kept in the
  /// registry, so it is always restored; only the AI's own opens are quiet.
  /// </summary>
  private static T WithProxyNoticeOff<T>(Func<T> open)
  {
    object? previous = null;
    try { previous = App.GetSystemVariable("PROXYNOTICE"); App.SetSystemVariable("PROXYNOTICE", 0); }
    catch (Exception) { previous = null; } // can't read or set it: open as it is
    try
    {
      return open();
    }
    finally
    {
      if (previous != null)
      {
        try { App.SetSystemVariable("PROXYNOTICE", previous); }
        catch (Exception exception) { PluginLog.Warn("DrawingCommands", $"Couldn't put PROXYNOTICE back to {previous}: {exception.Message}"); }
      }
    }
  }

  /// <summary>True when another program (another person's AutoCAD) has the drawing open for writing; lockedBy is the
  /// user and computer named in its .dwl lock file, when there is one.</summary>
  private static bool InUseElsewhere(string path, out string? lockedBy)
  {
    lockedBy = null;
    try
    {
      // Read access that refuses to share writing: fails while another program (AutoCAD) has it open for writing.
      using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      return false;
    }
    catch (IOException)
    {
      var dwl = Path.ChangeExtension(path, ".dwl");
      try
      {
        if (File.Exists(dwl))
        {
          var lines = File.ReadAllLines(dwl).Select(line => line.Trim()).Where(line => line.Length > 0).Take(2).ToArray();
          lockedBy = lines.Length > 0 ? string.Join(" on ", lines) : null;
        }
      }
      catch (IOException)
      {
      }

      return true;
    }
    catch (UnauthorizedAccessException)
    {
      return true;
    }
  }

  /// <summary>Drawings open in this Civil 3D window, and which one is active.</summary>
  public static Task<object?> ListOpenDrawingsAsync()
  {
    return CivilExecution.ExecuteReadOnlyAsync<object?>(() => Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["drawings"] = ReferenceDrawing.ListOpen().Select(info => new Dictionary<string, object?>
      {
        ["name"] = info.Name,
        ["path"] = info.Path,
        ["active"] = info.Active,
      }).ToList(),
    }));
  }

  /// <summary>
  /// Makes another open drawing the active tab (<c>name</c>: file name, with or without .dwg, or full path). Doesn't
  /// change any drawing. CIVIL3D.OBJECT_NOT_FOUND when nothing matches, CIVIL3D.INVALID_INPUT when several do,
  /// CIVIL3D.HOST_BUSY when Civil 3D won't switch right now.
  /// </summary>
  public static Task<object?> ActivateDrawingAsync(JsonObject? parameters)
  {
    var wanted = PluginRuntime.GetRequiredString(parameters, "name").Trim();
    return CivilExecution.ExecuteReadOnlyAsync<object?>(() =>
    {
      var manager = App.DocumentManager;
      var matches = new List<Document>();
      foreach (Document document in manager)
      {
        var name = Path.GetFileName(document.Name);
        if (string.Equals(document.Name, wanted, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(name), Path.GetFileNameWithoutExtension(wanted), StringComparison.OrdinalIgnoreCase))
        {
          matches.Add(document);
        }
      }

      // A full path is exact: Phase 1\C-104.dwg and Phase 2\C-104.dwg share a name, not a file.
      var exact = matches.Where(document => string.Equals(document.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
      if (exact.Count == 1)
      {
        matches = exact;
      }

      if (matches.Count != 1)
      {
        var open = string.Join(", ", ReferenceDrawing.ListOpen().Select(info => info.Name));
        throw new JsonRpcDispatchException(
          matches.Count == 0 ? "CIVIL3D.OBJECT_NOT_FOUND" : "CIVIL3D.INVALID_INPUT",
          (matches.Count == 0 ? $"No open drawing named '{wanted}'." : $"'{wanted}' matches {matches.Count} open drawings; use the full path.") +
          $" Open drawings: {open}.");
      }

      var target = matches[0];
      var previous = manager.MdiActiveDocument;
      if (target != previous)
      {
        if (!manager.DocumentActivationEnabled)
        {
          throw new JsonRpcDispatchException("CIVIL3D.HOST_BUSY", "Civil 3D isn't allowing drawing switches right now (a command or dialog may be active). Finish it and try again.");
        }

        manager.MdiActiveDocument = target;
        if (manager.MdiActiveDocument != target)
        {
          throw new JsonRpcDispatchException("CIVIL3D.HOST_BUSY", $"Civil 3D didn't switch to '{Path.GetFileName(target.Name)}'. Finish any active command and try again.");
        }
      }

      return Task.FromResult<object?>(new Dictionary<string, object?>
      {
        ["active"] = Path.GetFileName(target.Name),
        ["path"] = target.Name,
        ["previous"] = previous == null ? null : Path.GetFileName(previous.Name),
        ["switched"] = target != previous,
      });
    });
  }

  /// <summary>
  /// Undoes the AI's last <c>steps</c> (default 1) changes in the active drawing by queuing <c>UNDO n</c>, where n
  /// counts the Civil 3D undo steps those changes take (a failed AI run left an empty one). UndoGuard refuses with
  /// CIVIL3D.CONFLICT when that would undo the user's work (a command, Ctrl+Z, or an edit without a command such as the
  /// Properties palette came after the AI's change), a change whose undo effect isn't known (it ran AutoCAD commands),
  /// or more changes than the AI made; <c>force</c> = true (the user agreed) undoes <c>steps</c> raw steps instead. A
  /// change to a surface that was already there needs <c>undoSurfaceEdits</c> = true (Civil 3D's undo of one crashed
  /// 2025). The command is queued, so it runs just after this answer, outside the host queue.
  /// </summary>
  public static async Task<object?> UndoDrawingAsync(JsonObject? parameters)
  {
    await AiPermissions.RequireDrawingWriteAsync();
    var steps = PluginRuntime.GetOptionalInt(parameters, "steps") ?? 1;
    var force = parameters?["force"]?.GetValue<bool>() ?? false;
    var undoSurfaceEdits = PluginRuntime.GetOptionalBool(parameters, "undoSurfaceEdits") ?? false;
    return await CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      if (force)
      {
        UndoGuard.ForcedUndo(doc, steps);
        return new Dictionary<string, object?> { ["steps"] = steps, ["action"] = "undo", ["forced"] = true };
      }

      var plan = UndoGuard.Plan(doc, steps, undoSurfaceEdits);
      var checkId = UndoGuard.StartUndo(doc, plan.Groups);
      // Survey writes change the survey database on disk, not the drawing: undo only uses up their (empty) steps. They
      // were listed as undone, though their data stayed (seen live 2026-12-10).
      var keptOnDisk = plan.Runs.Where(run => SurveyDiskMethods.Contains(run)).ToList();
      return new Dictionary<string, object?>
      {
        ["steps"] = steps,
        ["action"] = "undo",
        ["undoSteps"] = plan.Groups,
        ["undone"] = plan.Runs,
        ["aiChangesLeft"] = plan.Left,
        // The UNDO runs just after this answer; getUndoCheck(checkId) then says whether it took everything back.
        ["checkId"] = checkId,
        ["keptOnDisk"] = keptOnDisk.Count > 0 ? keptOnDisk : null,
        ["note"] = keptOnDisk.Count > 0
          ? $"{string.Join(", ", keptOnDisk)} changed the survey database on disk, which undo doesn't touch: those steps were used up, but their survey data is still there. Tell the user."
          : null,
      };
    });
  }

  /// <summary>
  /// getUndoCheck: the check of the AI's last undo (<c>checkId</c> from undoDrawing): once the queued UNDO has ended,
  /// whether every object the undone changes added is gone and every object they erased is back
  /// (UndoGuard.CheckResult); <c>done</c> false while it hasn't run yet. Read only. CIVIL3D.INVALID_INPUT for a check
  /// that isn't the drawing's last.
  /// </summary>
  public static Task<object?> GetUndoCheckAsync(JsonObject? parameters)
  {
    var checkId = PluginRuntime.GetOptionalInt(parameters, "checkId") ?? -1;
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
      (object?)UndoGuard.CheckResult(doc, checkId)
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No undo check {checkId} in this drawing (only the last undo's check is kept)."));
  }

  /// <summary>
  /// getUndoHistory (read only): Civil 3D's undo and redo lists for the active drawing, as the names its Undo and Redo
  /// drop-downs show (<c>undo</c>, <c>redo</c>, at most <c>limit</c>, default 30, with the totals), and which of the newest
  /// steps are the AI's own (UndoGuard.History). The names come from AutoCAD's undocumented Internal.Utils: when that
  /// fails they are null and the AI's own list still answers.
  /// </summary>
  public static Task<object?> GetUndoHistoryAsync(JsonObject? parameters)
  {
    var limit = Math.Clamp(PluginRuntime.GetOptionalInt(parameters, "limit") ?? 30, 1, 200);
    return CivilExecution.OnActiveDocumentAsync<object?>(doc =>
    {
      static List<string>? Names(Func<IEnumerable<string>?> read)
      {
        try { return read()?.Select(name => name?.Trim() ?? string.Empty).ToList(); }
        catch (Exception exception)
        {
          PluginLog.Warn("Undo", $"Couldn't read Civil 3D's undo list: {exception.Message}");
          return null;
        }
      }

      var undo = Names(Autodesk.AutoCAD.Internal.Utils.GetUndoHistory);
      var redo = Names(Autodesk.AutoCAD.Internal.Utils.GetRedoHistory);
      var answer = UndoGuard.History(doc);
      answer["undo"] = undo?.Take(limit).ToList();
      answer["undoSteps"] = undo?.Count;
      answer["redo"] = redo?.Take(limit).ToList();
      answer["redoSteps"] = redo?.Count;
      answer["note"] = "aiSteps are the AI's own steps since the user last worked in the drawing, newest first: action=undo takes back only those. An empty one is a step Civil 3D added for a request that kept nothing.";
      return answer;
    });
  }

  /// <summary>
  /// selectObjects: leaves the objects <c>handles</c> (up to 5000 of the active drawing) selected for the user, grips on, in
  /// place of what was selected; an empty list clears it. Changes nothing in the drawing. Outside command context on purpose:
  /// a selection made inside it is cleared when it ends. CIVIL3D.INVALID_INPUT for a handle that isn't a live object here.
  /// </summary>
  public static Task<object?> SelectObjectsAsync(JsonObject? parameters)
  {
    var handles = (PluginRuntime.GetParameter(parameters, "handles") as JsonArray)?.Select(node => node?.GetValue<string>() ?? string.Empty).ToList();
    if (handles is not { Count: <= 5000 }) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "handles must list 0 to 5000 object handles.");
    return CivilExecution.OnActiveDocumentAsync<object?>(doc =>
    {
      var ids = handles.Select(text =>
        long.TryParse(text.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var value)
          && doc.Database.TryGetObjectId(new Handle(value), out var id) && !id.IsNull && !id.IsErased
          ? id
          : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{text}' isn't the handle of an object in this drawing. The selection wasn't changed.")).Distinct().ToArray();
      doc.Editor.SetImpliedSelection(ids);
      var selected = ids.Length == 0 ? 0 : doc.Editor.SelectImplied().Value?.Count ?? 0;
      return new Dictionary<string, object?>
      {
        ["selected"] = selected,
        ["asked"] = ids.Length,
        ["note"] = selected < ids.Length ? "Not all of them could be selected: objects on another tab, or on a layer that is off or frozen, can't be." : null,
      };
    });
  }

  /// <summary>Plugin methods that write only the survey database on disk: undo uses up their step but keeps their data.</summary>
  private static readonly HashSet<string> SurveyDiskMethods = new(StringComparer.Ordinal)
  {
    "createSurveyDatabase", "createSurveyNetwork", "addSurveyPoint", "addSurveySetup", "createSurveyFigure", "addSurveyLandXmlPoints",
  };

  /// <summary>Redoes <c>steps</c> (default 1) undone steps by queuing <c>MREDO n</c> on the command line, like undo: REDO itself takes no count.</summary>
  public static async Task<object?> RedoDrawingAsync(JsonObject? parameters)
  {
    await AiPermissions.RequireDrawingWriteAsync();
    var steps = PluginRuntime.GetOptionalInt(parameters, "steps") ?? 1;
    return await CivilExecution.OnActiveDocumentAsync<object?>(doc =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      doc.SendStringToExecute($"_.MREDO {steps} ", true, false, false);
      return new Dictionary<string, object?>
      {
        ["steps"] = steps,
        ["action"] = "redo",
      };
    });
  }

  /// <summary>The fixed list of Civil 3D object types the tools know about; it doesn't look at the drawing.</summary>
  public static Task<object?> ListCivilObjectTypesAsync()
  {
    return Task.FromResult<object?>(BuildCivilObjectTypes());
  }

  /// <summary>
  /// The objects in the user's current (pickfirst) selection: <c>objects</c>, at most <c>limit</c> (default 100) rows
  /// of handle, .NET type name, name, description and layer; <c>total</c> selected, <c>returned</c> and
  /// <c>truncated</c>. It used to be the bare list, cut at 100 without a word, so 500 selected read as 100 (found by
  /// reviewing shtirlitsDva/cad-mcp). A block reference is named by its block, a dynamic block by its real name rather
  /// than the anonymous *U one. Read only; the selection is left as it is.
  /// </summary>
  public static Task<object?> GetSelectedCivilObjectsInfoAsync(JsonObject? parameters)
  {
    var limit = PluginRuntime.GetOptionalInt(parameters, "limit") ?? 100;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var (rows, total) = BuildSelectedCivilObjects(doc, transaction, limit);
      return new Dictionary<string, object?>
      {
        ["objects"] = rows,
        ["total"] = total,
        ["returned"] = rows.Count,
        ["truncated"] = rows.Count < total,
      };
    });
  }

  /// <summary>
  /// The getDrawingInfo answer: file name and path, coordinate system code, linear and angular units, whether there
  /// are unsaved changes (DBMOD) and counts of surfaces, alignments, profiles, corridors, pipe networks, COGO points
  /// and parcels. <c>projectName</c> is always null.
  /// </summary>
  private static Dictionary<string, object?> BuildDrawingInfo(
    Document doc,
    CivilDocument civilDoc,
    Database database,
    Transaction transaction)
  {
    // Content only: a zoom or pan sets DBMOD's view bits, which made a saved drawing read as unsaved and, as this is in
    // the approval's fingerprint, cancelled approvals (audit 2026-12-22).
    var unsavedChanges = WriteSafety.HasUnsavedContent();
    var angularUnits = CivilObjectUtils.AngularUnits(Convert.ToInt16(App.GetSystemVariable("AUNITS") ?? 0));
    var coordinateSystemCode = ReadCoordinateSystemCode(civilDoc);

    return new Dictionary<string, object?>
    {
      // A new drawing's Database.Filename is the template it came from, so a named drawing is asked about directly.
      ["fileName"] = Path.GetFileName(doc.Name),
      ["filePath"] = doc.IsNamedDrawing ? database.Filename : string.Empty,
      ["coordinateSystem"] = coordinateSystemCode,
      ["linearUnits"] = CivilObjectUtils.LinearUnits(database),
      ["angularUnits"] = angularUnits,
      ["unsavedChanges"] = unsavedChanges,
      // Open read-only: changes can be made but only kept with Save As under a new name. Reported so the AI says so
      // before changing it, rather than refusing edits (a read-only go-by edited and saved as a copy is a real
      // workflow) (2026-12-04, from the review of ed-fos/autocad-mcp).
      ["readOnly"] = doc.IsReadOnly,
      // The user's own edits since the drawing opened (UndoGuard.UserEditCount): part of the approval fingerprint.
      ["userEdits"] = UndoGuard.UserEditCount(doc),
      ["objectCounts"] = new Dictionary<string, object?>
      {
        ["surfaces"] = civilDoc.GetSurfaceIds().Count,
        ["alignments"] = civilDoc.GetAlignmentIds().Count,
        ["profiles"] = CountProfiles(civilDoc, transaction),
        ["corridors"] = civilDoc.CorridorCollection.Count,
        ["pipeNetworks"] = PipeNetworkCommands.CountPipeNetworks(civilDoc),
        ["points"] = civilDoc.CogoPoints.Count,
        ["parcels"] = CountParcels(civilDoc, transaction),
      },
      ["drawingName"] = doc.Name,
      ["projectName"] = null,
      ["units"] = CivilObjectUtils.LinearUnits(database),
    };
  }

  /// <summary>The fixed list of object type names returned by listCivilObjectTypes and getProjectContext.</summary>
  private static object[] BuildCivilObjectTypes() =>
  [
    "Alignment",
    "Surface",
    "Profile",
    "Corridor",
    "CogoPoint",
    "SampleLineGroup",
    "FeatureLine",
    "Parcel",
    "PipeNetwork",
  ];

  /// <summary>
  /// The pickfirst selection (Editor.SelectImplied) as handle, type, name, description and layer rows, at most
  /// <paramref name="limit"/>, with how many are selected in all.
  /// </summary>
  private static (List<Dictionary<string, object?>> Rows, int Total) BuildSelectedCivilObjects(
    Document doc,
    Transaction transaction,
    int limit)
  {
    var result = new List<Dictionary<string, object?>>();
    var selection = doc.Editor.SelectImplied();
    if (selection.Status != PromptStatus.OK || selection.Value == null)
    {
      return (result, 0);
    }

    var ids = selection.Value.GetObjectIds();
    foreach (var objectId in ids.Take(Math.Max(0, limit)))
    {
      var dbObject = transaction.GetObject(objectId, OpenMode.ForRead);
      if (dbObject == null)
      {
        continue;
      }

      result.Add(new Dictionary<string, object?>
      {
        ["handle"] = dbObject.Handle.ToString(),
        ["objectType"] = dbObject.GetType().Name,
        ["name"] = dbObject is BlockReference block ? BlockName(block, transaction) : CivilObjectUtils.GetName(dbObject),
        ["description"] = CivilObjectUtils.GetStringProperty(dbObject, "Description"),
        ["layer"] = (dbObject as Autodesk.AutoCAD.DatabaseServices.Entity)?.Layer,
      });
    }

    return (result, ids.Length);
  }

  /// <summary>A block reference's block name; for a dynamic block the name the user knows (its DynamicBlockTableRecord),
  /// not the anonymous *U block the reference points at.</summary>
  internal static string BlockName(BlockReference block, Transaction transaction)
  {
    var recordId = block.IsDynamicBlock ? block.DynamicBlockTableRecord : block.BlockTableRecord;
    return ((BlockTableRecord)transaction.GetObject(recordId, OpenMode.ForRead)).Name;
  }

  /// <summary>Profiles on all alignments together.</summary>
  private static int CountProfiles(CivilDocument civilDoc, Transaction transaction)
  {
    var count = 0;
    foreach (ObjectId objectId in civilDoc.GetAlignmentIds())
    {
      var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, objectId, OpenMode.ForRead);
      count += alignment.GetProfileIds().Count;
    }

    return count;
  }

  /// <summary>Parcels in all sites together.</summary>
  private static int CountParcels(CivilDocument civilDoc, Transaction transaction)
  {
    var count = 0;

    foreach (ObjectId siteId in civilDoc.GetSiteIds())
    {
      var site = CivilObjectUtils.GetRequiredObject<Site>(transaction, siteId, OpenMode.ForRead);
      count += site.GetParcelIds().Count;
    }

    return count;
  }

  // Single-field coordinate system code (for getDrawingInfo).
  internal static string? ReadCoordinateSystemCode(CivilDocument civilDoc)
  {
    return ReadCoordinateSystemFields(civilDoc).code;
  }

  /// <summary>
  /// The drawing's coordinate system code from its unit and zone settings, with the category and datum Civil 3D's
  /// coordinate system library has for it; all null when the drawing has none (an empty code or ".", read as
  /// CoordinateSystemCommands.DrawingCode reads it, so getDrawingInfo and getCoordinateSystemInfo agree). The vertical
  /// datum isn't read.
  /// </summary>
  private static (string? code, string? zone, string? datum, string? verticalDatum) ReadCoordinateSystemFields(CivilDocument civilDoc)
  {
    var code = CoordinateSystemCommands.DrawingCode(civilDoc);
    if (code == null)
    {
      return (null, null, null, null);
    }

    var coordinateSystem = SettingsUnitZone.GetCoordinateSystemByCode(code);
    return (code, coordinateSystem.Category, coordinateSystem.Datum, null);
  }
}
