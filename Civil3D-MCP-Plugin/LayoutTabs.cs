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
    ShowSheet(document, manager);
  }

  /// <summary>
  /// Zooms to the sheet when the tab opened looking nowhere near it. A sheet opened for the first time from code keeps the
  /// model's view (seen live 2026-12-31: a 12 x 9 sheet shown 126,392 wide, centred on the model's coordinates), so it
  /// looks empty to the user. A view the user could have left themselves is not touched (<see cref="SheetView.IsLost"/>),
  /// nor is a sheet that opens inside a viewport. Never throws: the tab has switched, and the view is only looks.
  /// </summary>
  /// <param name="document">The drawing whose tab is open.</param>
  /// <param name="manager">Its layouts.</param>
  /// <param name="fit">The sheet's size when the caller knows it: then it is fitted whatever the view shows. For a sheet
  /// just made from a template, which keeps the zoom the template was saved with and says it is 12 x 9 (Layout.Limits).</param>
  internal static void ShowSheet(Document document, LayoutManager manager, SheetBox? fit = null)
  {
    try
    {
      if (Convert.ToInt32(App.GetSystemVariable("TILEMODE"), CultureInfo.InvariantCulture) != 0 || InViewport()) return;
      SheetBox sheet, drawn;
      using (var transaction = document.Database.TransactionManager.StartOpenCloseTransaction())
      {
        var layout = (Layout)transaction.GetObject(manager.GetLayoutId(manager.CurrentLayout), OpenMode.ForRead);
        sheet = new SheetBox(layout.Limits.MinPoint.X, layout.Limits.MinPoint.Y, layout.Limits.MaxPoint.X, layout.Limits.MaxPoint.Y);
        drawn = new SheetBox(layout.Extents.MinPoint.X, layout.Extents.MinPoint.Y, layout.Extents.MaxPoint.X, layout.Extents.MaxPoint.Y);
        transaction.Commit();
      }

      if (fit is { HasSize: true } known) sheet = known;
      if (!sheet.HasSize) return;
      using var view = document.Editor.GetCurrentView();
      if (fit == null && !SheetView.IsLost(view.CenterPoint.X, view.CenterPoint.Y, view.Width, view.Height, sheet, drawn)) return;
      var (width, height) = SheetView.Fit(sheet, view.Width / view.Height);
      view.CenterPoint = new Autodesk.AutoCAD.Geometry.Point2d((sheet.MinX + sheet.MaxX) / 2, (sheet.MinY + sheet.MaxY) / 2);
      view.Width = width;
      view.Height = height;
      document.Editor.SetCurrentView(view);
    }
    catch (System.Exception exception)
    {
      PluginLog.Info("Layout", $"couldn't zoom to the sheet after switching to it: {exception.Message}");
    }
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
