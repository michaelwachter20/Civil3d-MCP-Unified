// AcadPgpFile.cs - finds and reads the acad.pgp Civil 3D uses on this computer, for AcadCommandGuard: its external
// commands (they run Windows programs) and its aliases of blocked commands are refused by acad_command. Re-read when
// the file changes. Main thread only (HostApplicationServices.FindFile). Reads a file; never writes, never touches
// the drawing.
using Autodesk.AutoCAD.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>The blocked names from this computer's acad.pgp, cached by path and write time.</summary>
internal static class AcadPgpFile
{
  private static readonly object Sync = new();
  private static string? _path;
  private static DateTime _writeTime;
  private static HashSet<string> _blocked = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>
  /// External commands and aliases of blocked commands from the acad.pgp Civil 3D finds (AcadCommandGuard.ParsePgp).
  /// Empty when the file can't be found or read: the guard's fixed list still applies. Main thread only.
  /// </summary>
  public static HashSet<string> Blocked()
  {
    try
    {
      var database = App.DocumentManager.MdiActiveDocument?.Database ?? HostApplicationServices.WorkingDatabase;
      var path = HostApplicationServices.Current.FindFile("acad.pgp", database, FindFileHint.Default);
      if (string.IsNullOrEmpty(path) || !File.Exists(path)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      var writeTime = File.GetLastWriteTimeUtc(path);
      lock (Sync)
      {
        if (path == _path && writeTime == _writeTime) return _blocked;
        _blocked = AcadCommandGuard.ParsePgp(File.ReadLines(path));
        _path = path;
        _writeTime = writeTime;
        PluginLog.Info("AcadPgpFile", $"acad.pgp read: {_blocked.Count} external commands and aliases blocked.");
        return _blocked;
      }
    }
    catch (Exception exception)
    {
      PluginLog.Warn("AcadPgpFile", $"acad.pgp couldn't be read; the fixed list still applies: {exception.Message}");
      return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }
  }
}
