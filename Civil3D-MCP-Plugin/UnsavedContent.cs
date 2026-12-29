// UnsavedContent.cs - which bits of AutoCAD's DBMOD (what changed since the last save) count as unsaved work. Used by
// WriteSafety (requireSaved, backup), getDrawingInfo, saveDrawing's check and sheet_set_create. No Autodesk types, so
// tests/FileBoundaryHarness checks it. The rule that a sheet's views count follows nezolder/civil3d-mcp-roslyn (MIT);
// written fresh, 2026-12-29.
namespace Civil3DMcpPlugin;

/// <summary>
/// Reads DBMOD. Its bits: 1 objects, 4 drawing variables, 8 windows, 16 views, 32 fields. On the model tab a changed
/// window or view is only a zoom. On a sheet it can be a viewport's view, which is part of the sheet, so it counts:
/// leaving both out everywhere (until 2026-12-29) called a sheet with a changed viewport saved, and a backup missed it.
/// </summary>
internal static class UnsavedContent
{
  internal const int Objects = 1;
  internal const int Variables = 4;
  internal const int Windows = 8;
  internal const int Views = 16;
  internal const int Fields = 32;

  /// <summary>The bits reported as unsaved changes (getDrawingInfo, which is in the approval's fingerprint): on a sheet the
  /// window bit counts, the view bit doesn't, so zooming around a sheet doesn't cancel approvals.</summary>
  internal static int Reported(int dbmod, bool onModelTab) =>
    dbmod & (Objects | Variables | Fields | (onModelTab ? 0 : Windows));

  /// <summary>The bits that stop a write that asked for a saved drawing or a backup: on a sheet the view bit too, since a
  /// needless refusal costs a save and a missed one costs work.</summary>
  internal static int BeforeWrite(int dbmod, bool onModelTab) =>
    dbmod & (Objects | Variables | Fields | (onModelTab ? 0 : Windows | Views));
}
