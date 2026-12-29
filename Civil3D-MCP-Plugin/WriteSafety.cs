// WriteSafety.cs - the optional checks before an AI-written write runs (civil3d_execute, civil3d_script action=run):
// refuse while the drawing has unsaved changes (requireSaved), and copy the saved DWG to the plugin's own backup folder
// first (backup). ScriptEngine.RunFromRequestAsync calls Apply inside the host gate, on the main thread, before the
// script's undo group and transaction start, so a refusal changes nothing. Also echoes the call's description on the
// command line, so the person at the computer sees what the AI is about to do.
// Backups go only to %LOCALAPPDATA%\Civil3DMcpPlugin\backups on this computer (never next to the drawing, which may be
// on a network share), through FileBoundary; only the plugin's own copies there are ever removed.
// Ideas from nezolder/civil3d-mcp-roslyn (MIT: requireClean, backup with reuse and thinning, description echo); written
// for this plugin, with a smaller rule set.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>What a write asked for: <c>requireSaved</c>, <c>backup</c> and its one-line description.</summary>
internal sealed record WriteSafetyOptions(bool RequireSaved, bool Backup, string? Description)
{
  /// <summary>No checks, no backup, no echo (reads, MCPRUN).</summary>
  public static readonly WriteSafetyOptions None = new(false, false, null);
}

/// <summary>What the checks found and did, returned with the run as <c>safety</c>.</summary>
internal sealed record WriteSafetyReport(int? UnsavedFlagsBefore, string? BackupPath, bool BackupReused, int BackupsRemoved)
{
  /// <summary>The JSON for the run's answer.</summary>
  public Dictionary<string, object?> ToJson() => new()
  {
    ["unsavedChangesBefore"] = UnsavedFlagsBefore is int flags ? flags != 0 : null,
    ["backupPath"] = BackupPath,
    ["backupReused"] = BackupPath != null ? BackupReused : null,
    ["backupsRemoved"] = BackupsRemoved > 0 ? BackupsRemoved : null,
  };
}

/// <summary>
/// The optional safety steps before a write. Main thread only (reads DBMOD and the document). Every refusal is thrown
/// before the script runs, so the drawing is unchanged.
/// </summary>
internal static class WriteSafety
{

  /// <summary>How many copies of one drawing the backup folder keeps (CIVIL3D_BACKUP_KEEP, 1-100, default 5).</summary>
  internal static int KeepPerDrawing
  {
    get
    {
      var raw = Environment.GetEnvironmentVariable("CIVIL3D_BACKUP_KEEP");
      return int.TryParse(raw, out var keep) && keep is >= 1 and <= 100 ? keep : 5;
    }
  }

  /// <summary>The plugin's own backup folder on this computer.</summary>
  internal static string BackupDirectory => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Civil3DMcpPlugin", "backups");

  /// <summary>
  /// Reads <c>requireSaved</c>, <c>backup</c> and <c>description</c> from a write request. A backup is a copy of the saved
  /// file, so it brings requireSaved along unless the request sets requireSaved to false on purpose.
  /// </summary>
  public static WriteSafetyOptions Read(JsonObject? parameters)
  {
    var backup = PluginRuntime.GetOptionalBool(parameters, "backup") ?? false;
    var requireSaved = PluginRuntime.GetOptionalBool(parameters, "requireSaved") ?? backup;
    return new WriteSafetyOptions(requireSaved, backup, PluginRuntime.GetOptionalString(parameters, "description"));
  }

  /// <summary>
  /// Runs the asked-for steps on <paramref name="document"/>: echo the description, refuse unsaved changes
  /// (CIVIL3D.DRAWING_NOT_SAVED), back the saved file up (CIVIL3D.DRAWING_NOT_SAVED for a drawing never saved,
  /// CIVIL3D.FILE_IO_ERROR when the copy fails). Returns what it did, or null when nothing was asked.
  /// </summary>
  public static WriteSafetyReport? Apply(Document document, WriteSafetyOptions options)
  {
    Echo(document, options.Description);
    if (!options.RequireSaved && !options.Backup)
    {
      return null;
    }

    var flags = UnsavedContentFlags();
    if (options.RequireSaved && flags != 0)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.DRAWING_NOT_SAVED",
        (flags == null
          ? "It couldn't be read whether the drawing has unsaved changes, so nothing was run."
          : $"The drawing has unsaved changes (DBMOD {flags.Value.ToString(CultureInfo.InvariantCulture)}), so nothing was run."
            + ((flags.Value & (UnsavedContent.Objects | UnsavedContent.Variables | UnsavedContent.Fields)) == 0 ? " Only a view on this sheet changed (a zoom or pan, perhaps inside a viewport)." : string.Empty)) +
        (options.Backup ? " A backup copies the saved file, which wouldn't have them." : string.Empty) +
        " Ask the user to save the drawing first, then call again; or call without requireSaved if working on the unsaved state is intended.");
    }

    string? backupPath = null;
    var reused = false;
    var removed = 0;
    if (options.Backup)
    {
      (backupPath, reused, removed) = Backup(document);
    }

    return new WriteSafetyReport(flags, backupPath, reused, removed);
  }

  /// <summary>The DBMOD bits a backup or a requireSaved write would lose (0 when saved; on a sheet a changed view counts,
  /// see <see cref="UnsavedContent"/>), or null when DBMOD can't be read.</summary>
  private static int? UnsavedContentFlags()
  {
    try
    {
      return UnsavedContent.BeforeWrite(Convert.ToInt32(App.GetSystemVariable("DBMOD"), CultureInfo.InvariantCulture), OnModelTab());
    }
    catch (Exception)
    {
      return null;
    }
  }

  /// <summary>Whether the active drawing has unsaved content (<see cref="UnsavedContent.Reported"/>): objects, variables,
  /// fields, or on a sheet a changed viewport window; a plain zoom doesn't count.</summary>
  internal static bool HasUnsavedContent() =>
    UnsavedContent.Reported(Convert.ToInt32(App.GetSystemVariable("DBMOD") ?? 0, CultureInfo.InvariantCulture), OnModelTab()) != 0;

  /// <summary>Whether the model tab is current; false (a sheet, where more counts as unsaved) when it can't be read.</summary>
  private static bool OnModelTab()
  {
    try
    {
      return Convert.ToInt32(App.GetSystemVariable("TILEMODE"), CultureInfo.InvariantCulture) == 1;
    }
    catch (Exception)
    {
      return false;
    }
  }

  /// <summary>
  /// Copies the drawing's saved file to <c>&lt;name&gt;.&lt;path tag&gt;.&lt;yyyyMMdd-HHmmss&gt;.dwg</c> in <see cref="BackupDirectory"/>,
  /// unless the newest copy already has the file's size and last-write time (then that copy is named, reused). After a
  /// new copy, the oldest copies of the same drawing beyond <see cref="KeepPerDrawing"/> are removed.
  /// </summary>
  private static (string Path, bool Reused, int Removed) Backup(Document document)
  {
    var source = document.Database.Filename;
    var named = false;
    try
    {
      named = Convert.ToInt16(App.GetSystemVariable("DWGTITLED"), CultureInfo.InvariantCulture) != 0;
    }
    catch (Exception)
    {
      // Unknown counts as not named.
    }

    if (!named || string.IsNullOrWhiteSpace(source) || !File.Exists(source))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.DRAWING_NOT_SAVED",
        "The drawing has never been saved, so there is no file to back up. Nothing was run. Ask the user to save it once first.");
    }

    // The name plus a short hash of the full path: two drawings of the same name in different folders keep separate copies.
    var drawingName = $"{Path.GetFileNameWithoutExtension(source)}.{PathTag(source)}";
    var sourceInfo = new FileInfo(source);
    var copies = CopiesOf(drawingName);
    var newest = copies.FirstOrDefault();
    if (newest != null && newest.Length == sourceInfo.Length && newest.LastWriteTimeUtc == sourceInfo.LastWriteTimeUtc)
    {
      return (newest.FullName, true, 0);
    }

    var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    var fileName = $"{drawingName}.{stamp}{Path.GetExtension(source)}";
    var path = FileBoundary.CopyFileIntoDirectoryAtomic(source, BackupDirectory, fileName);
    PluginLog.Info("WriteSafety", $"Backed up {drawingName} to {path}");

    var removed = 0;
    foreach (var old in CopiesOf(drawingName).Skip(KeepPerDrawing))
    {
      try
      {
        if (FileBoundary.DeleteFileWithinDirectory(BackupDirectory, old.Name)) removed++;
      }
      catch (JsonRpcDispatchException exception)
      {
        PluginLog.Warn("WriteSafety", $"Couldn't remove old backup {old.Name}: {exception.Message}");
      }
    }

    return (path, false, removed);
  }

  /// <summary>First 8 hex digits of the SHA-256 of the drawing's full path (case-insensitive).</summary>
  internal static string PathTag(string path) => Convert.ToHexString(
    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())))[..8].ToLowerInvariant();

  /// <summary>The plugin's own copies of one drawing in the backup folder, newest first (by the stamp in the name).</summary>
  private static List<FileInfo> CopiesOf(string drawingName)
  {
    var directory = new DirectoryInfo(BackupDirectory);
    if (!directory.Exists) return new List<FileInfo>();
    var pattern = new Regex("^" + Regex.Escape(drawingName) + @"\.\d{8}-\d{6}\.dw[gt]$", RegexOptions.IgnoreCase);
    return directory.EnumerateFiles()
      .Where(file => pattern.IsMatch(file.Name))
      .OrderByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
      .ToList();
  }

  /// <summary>Shows the AI's one-line description on the command line before the change. A message that can't be shown
  /// never stops the write.</summary>
  private static void Echo(Document document, string? description)
  {
    if (string.IsNullOrWhiteSpace(description)) return;
    try
    {
      var line = Regex.Replace(description, @"[\s\p{C}]+", " ").Trim();
      if (line.Length > 200) line = line[..200] + "...";
      document.Editor.WriteMessage($"\n[AI] {line}\n");
    }
    catch (Exception)
    {
      // Only a courtesy to the person at the computer.
    }
  }
}
