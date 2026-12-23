// LayoutTabs.cs - the only place the plugin switches the current tab (model or a sheet). It steps out of the active sheet
// viewport first, because switching from inside one can freeze Civil 3D for good (see SwitchTo). Used by
// PlanProductionCommands (a viewport's own sheet opened for a moment), ScriptContext.SwitchTab (AI scripts; the raw
// setters are refused by ScriptSandbox and ScriptSymbolCheck) and acad_command (LeaveViewport before a LAYOUT, CTAB or
// TILEMODE command, AcadCommandGuard.SwitchesTab). tests/tab_switch.test.ts fails when another file sets CurrentLayout.
using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>Switches the current tab safely. Main thread only, with the document locked (or in command context).</summary>
internal static class LayoutTabs
{
  /// <summary>
  /// Makes <paramref name="layoutName"/> ("Model" or a sheet) the current tab; nothing happens when it already is.
  /// Steps out to paper space first. Found live 2026-12-23 (2027.1.1): switching while a sheet viewport was active hung
  /// Civil 3D twice (two single ones had worked, so it is intermittent), with the same stack both times: the main thread
  /// loops forever in LayoutManager.set_CurrentLayout -> Map 3D's viewport reactor -> acedQueueAutoRegen ->
  /// CAcLayoutManager::doDelayedVPUpdate -> openLayout. No time limit can stop that. Both were in a drawing whose
  /// viewports have a Map 3D north arrow (AcMapMapViewportDbObject); 240 such switches in one without them were fine,
  /// and so were 120 from paper space in the drawing that hung. Throws CIVIL3D.OBJECT_NOT_FOUND for an
  /// unknown tab and CIVIL3D.API_ERROR when the viewport can't be left; the tab isn't switched then.
  /// </summary>
  public static void SwitchTo(Document document, string layoutName)
  {
    var manager = LayoutManager.Current;
    if (string.Equals(manager.CurrentLayout, layoutName, StringComparison.OrdinalIgnoreCase)) return;
    if (!manager.LayoutExists(layoutName))
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"The drawing has no layout tab named '{layoutName}'. The tab wasn't switched.");
    }

    LeaveViewport(document);
    manager.CurrentLayout = layoutName;
  }

  /// <summary>
  /// Steps out of the active sheet viewport to paper space; nothing to do on the model tab or already in paper space.
  /// Throws CIVIL3D.API_ERROR when Civil 3D stays in the viewport, so the caller doesn't switch tabs from there.
  /// </summary>
  public static void LeaveViewport(Document document)
  {
    if (!InViewport()) return;
    document.Editor.SwitchToPaperSpace();
    if (InViewport())
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
        "Civil 3D didn't leave the active sheet viewport, and switching tabs from inside one can freeze it, so the tab wasn't switched. " +
        "Ask the user to double-click outside the viewport (or type PSPACE), then try again.");
    }
  }

  /// <summary>Whether a viewport on a sheet is active: a layout tab (TILEMODE 0) with CVPORT above 1 (1 is the sheet itself).</summary>
  private static bool InViewport() =>
    Convert.ToInt32(App.GetSystemVariable("TILEMODE"), CultureInfo.InvariantCulture) == 0 &&
    Convert.ToInt32(App.GetSystemVariable("CVPORT"), CultureInfo.InvariantCulture) > 1;
}
