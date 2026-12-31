// ViewportCommands.cs - changes to sheet viewports and layout tabs that are already there, and points between a sheet and
// the drawing. JSON-RPC methods (CommandDispatcher): editSheetView, editLayout, convertSheetPoints, called by
// src/tools/domains/planProductionDomain.ts (sheet_view_edit, layout_edit, sheet_points). A viewport is changed with its
// layout open for the moment (PlanProductionCommands.WithLayoutCurrent): changed otherwise, AutoCAD puts the layout's old
// view back the next time it is opened, and won't turn a viewport on at all. New viewports: createSheetView.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin;

internal static class ViewportCommands
{
  /// <summary>
  /// editSheetView (changes the drawing, one undo step): the model viewport <c>viewportHandle</c> of <c>layoutName</c>
  /// (required; the layout's only one when no handle is given). Everything else is optional and what isn't given stays:
  /// <c>on</c>; <c>worldX</c>/<c>worldY</c> (the drawing point in its middle); <c>twistDegrees</c> (the view turned about its
  /// middle, counterclockwise); <c>scale</c> (as people say it); <c>centerX</c>/<c>centerY</c>, <c>width</c>, <c>height</c>
  /// (sheet units); <c>freezeLayers</c>/<c>thawLayers</c> (in this viewport only); <c>locked</c>. Resizing keeps the scale.
  /// Returns the viewport before and after. CIVIL3D.INVALID_INPUT when nothing to change is given, for a bad number, half
  /// of a pair, a layer in both lists or a view that isn't a plan view; CIVIL3D.OBJECT_NOT_FOUND for an unknown layout or layer.
  /// </summary>
  public static Task<object?> EditSheetViewAsync(JsonObject? parameters)
  {
    var layoutName = PluginRuntime.GetRequiredString(parameters, "layoutName");
    var handle = PluginRuntime.GetOptionalString(parameters, "viewportHandle");
    var on = PluginRuntime.GetOptionalBool(parameters, "on");
    var locked = PluginRuntime.GetOptionalBool(parameters, "locked");
    var worldX = Number(parameters, "worldX");
    var worldY = Number(parameters, "worldY");
    var twistDegrees = Number(parameters, "twistDegrees");
    var scale = Number(parameters, "scale", positive: true);
    var centerX = Number(parameters, "centerX");
    var centerY = Number(parameters, "centerY");
    var width = Number(parameters, "width", positive: true);
    var height = Number(parameters, "height", positive: true);
    var freeze = Names(parameters, "freezeLayers");
    var thaw = Names(parameters, "thawLayers");
    if (worldX.HasValue != worldY.HasValue) throw Invalid("Give worldX and worldY together.");
    if (freeze.Intersect(thaw, StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } both) throw Invalid($"Layer '{both}' is in both freezeLayers and thawLayers.");
    if (on is null && locked is null && worldX is null && twistDegrees is null && scale is null && centerX is null && centerY is null && width is null && height is null && freeze.Count + thaw.Count == 0)
    {
      throw Invalid("Give at least one thing to change: on, worldX and worldY, twistDegrees, scale, centerX, centerY, width, height, freezeLayers, thawLayers or locked.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var layout = PlanProductionCommands.FindLayoutByName(database, transaction, layoutName);
      var viewport = PlanProductionCommands.FindViewport(database, transaction, layout, handle);
      var aims = worldX.HasValue || twistDegrees.HasValue;
      if (aims) RequirePlan(viewport);
      var freezeIds = freeze.Select(name => LookupUtils.GetLayerId(database, transaction, name)).ToList();
      var thawIds = thaw.Select(name => LookupUtils.GetLayerId(database, transaction, name)).ToList();
      var before = Describe(transaction, viewport);
      var wasLocked = viewport.Locked;
      var scaleSet = scale is { } asked ? PlanProductionCommands.ViewportScale(CivilObjectUtils.UnitsName(database), layout.PlotPaperUnits, asked) : ((double CustomScale, string Means)?)null;
      string? annotationScale = null;

      PlanProductionCommands.WithLayoutCurrent(layout.LayoutName, () =>
      {
        viewport.UpgradeOpen();
        viewport.Locked = false;
        var view = View(viewport);
        var keptScale = scaleSet?.CustomScale ?? view.Scale;
        if (centerX.HasValue || centerY.HasValue) viewport.CenterPoint = new Point3d(centerX ?? view.PaperX, centerY ?? view.PaperY, viewport.CenterPoint.Z);
        if (width is { } wide) viewport.Width = wide;
        if (height is { } high) viewport.Height = high;
        if (aims)
        {
          // Aimed by its target with the view centre on it, as createSheetView does: a turned view's own centre is in turned axes.
          var (x, y) = worldX is { } wx ? (wx, worldY!.Value) : view.ToWorld(view.PaperX, view.PaperY);
          if (twistDegrees is { } degrees) viewport.TwistAngle = ((degrees % 360 + 360) % 360) * Math.PI / 180;
          viewport.ViewTarget = new Point3d(x, y, 0);
          viewport.ViewCenter = new Point2d(0, 0);
        }

        // Last of the view: a new height or target would change the scale.
        if (scaleSet.HasValue || height.HasValue || aims) viewport.CustomScale = keptScale;
        if (scaleSet is { } set) annotationScale = PlanProductionCommands.SetAnnotationScale(database, viewport, set.CustomScale, set.Means);
        if (freezeIds.Count > 0) viewport.FreezeLayersInViewport(freezeIds.GetEnumerator());
        if (thawIds.Count > 0) viewport.ThawLayersInViewport(thawIds.GetEnumerator());
        if (on is { } turned) viewport.On = turned;
        viewport.Locked = locked ?? wasLocked;
        if (viewport.On) viewport.UpdateDisplay();
      });

      var after = View(viewport);
      PostCommitVerification.ExpectFact<Viewport>(viewport.ObjectId, "the viewport as set", kept =>
      {
        var now = View(kept);
        return Math.Abs(now.Scale - after.Scale) <= after.Scale * 1e-6 && Math.Abs(Math.Sin((now.Twist - after.Twist) / 2)) < 1e-6
          && now.ToPaper(after.TargetX, after.TargetY) is var spot && Math.Abs(spot.X - after.PaperX) + Math.Abs(spot.Y - after.PaperY) < (aims ? 1e-3 : double.MaxValue)
          && (on is null || kept.On == on);
      });

      return new Dictionary<string, object?>
      {
        ["layoutName"] = layout.LayoutName,
        ["handle"] = viewport.Handle.ToString(),
        ["before"] = before,
        ["after"] = Describe(transaction, viewport),
        ["scaleMeans"] = scaleSet?.Means,
        ["annotationScale"] = annotationScale,
        ["frozen"] = freeze.Count > 0 ? freeze : null,
        ["thawed"] = thaw.Count > 0 ? thaw : null,
        ["warning"] = OffSheet(layout, viewport),
      };
    });
  }

  /// <summary>
  /// editLayout (changes the drawing, one undo step): renames layout tab <c>layoutName</c> to <c>newName</c> and/or moves it to
  /// <c>position</c> (1 = the first sheet tab, after Model). Returns the tabs in order. CIVIL3D.CONFLICT for a name in use,
  /// CIVIL3D.INVALID_INPUT for Model, nothing to change or a position outside the tabs.
  /// </summary>
  public static Task<object?> EditLayoutAsync(JsonObject? parameters)
  {
    var layoutName = PluginRuntime.GetRequiredString(parameters, "layoutName");
    var newName = PluginRuntime.GetOptionalString(parameters, "newName")?.Trim();
    var position = PluginRuntime.GetOptionalInt(parameters, "position");
    if (string.IsNullOrEmpty(newName) && position is null) throw Invalid("Give newName, position or both.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var layout = PlanProductionCommands.FindLayoutByName(database, transaction, layoutName);
      if (layout.ModelType) throw Invalid("The Model tab can't be renamed or moved.");
      var tabs = Tabs(database, transaction);
      if (position is { } place && (place < 1 || place > tabs.Count)) throw Invalid($"position must be 1 to {tabs.Count}: the drawing has {tabs.Count} layout tabs.");
      var oldName = layout.LayoutName;
      var renames = !string.IsNullOrEmpty(newName) && !string.Equals(newName, oldName, StringComparison.Ordinal);
      if (renames)
      {
        if (string.Equals(newName, "Model", StringComparison.OrdinalIgnoreCase) || tabs.Any(tab => tab.ObjectId != layout.ObjectId && string.Equals(tab.LayoutName, newName, StringComparison.OrdinalIgnoreCase)))
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"There is already a layout tab named '{newName}'. Nothing was changed.");
        }

        LayoutManager.Current.RenameLayout(oldName, newName!);
      }

      if (position is { } wanted && tabs.FindIndex(tab => tab.ObjectId == layout.ObjectId) != wanted - 1)
      {
        var order = tabs.Where(tab => tab.ObjectId != layout.ObjectId).ToList();
        order.Insert(wanted - 1, layout);
        for (var index = 0; index < order.Count; index++)
        {
          if (order[index].TabOrder == index + 1) continue;
          if (!order[index].IsWriteEnabled) order[index].UpgradeOpen();
          order[index].TabOrder = index + 1;
        }
      }

      return new Dictionary<string, object?>
      {
        ["layoutName"] = layout.LayoutName,
        ["wasNamed"] = renames ? oldName : null,
        ["tabs"] = Tabs(database, transaction).Select(tab => tab.LayoutName).ToList(),
        ["note"] = renames ? "A sheet set finds its sheets by layout name: a sheet that uses this layout must be pointed at the new name in Sheet Set Manager." : null,
      };
    });
  }

  /// <summary>
  /// convertSheetPoints (read only): <c>points</c> ({x, y}, at most 5000) through a layout's model viewport, <c>to</c>
  /// "paper" (drawing to sheet) or "world" (sheet to drawing), with whether each lands inside the viewport. Same choice of
  /// viewport as editSheetView. CIVIL3D.INVALID_INPUT for a view that isn't a plan view.
  /// </summary>
  public static Task<object?> ConvertSheetPointsAsync(JsonObject? parameters)
  {
    var layoutName = PluginRuntime.GetRequiredString(parameters, "layoutName");
    var handle = PluginRuntime.GetOptionalString(parameters, "viewportHandle");
    var to = PluginRuntime.GetOptionalString(parameters, "to") ?? "paper";
    if (to is not ("paper" or "world")) throw Invalid("to must be paper or world.");
    var points = (PluginRuntime.GetParameter(parameters, "points") as JsonArray)?.OfType<JsonObject>()
      .Select(point => (X: PluginRuntime.GetRequiredDouble(point, "x"), Y: PluginRuntime.GetRequiredDouble(point, "y"))).ToList();
    if (points is not { Count: > 0 and <= 5000 }) throw Invalid("points must hold 1 to 5000 {x, y}.");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var layout = PlanProductionCommands.FindLayoutByName(database, transaction, layoutName);
      var viewport = PlanProductionCommands.FindViewport(database, transaction, layout, handle);
      RequirePlan(viewport);
      var view = View(viewport);
      return new Dictionary<string, object?>
      {
        ["layoutName"] = layout.LayoutName,
        ["handle"] = viewport.Handle.ToString(),
        ["to"] = to,
        ["points"] = points.Select(point =>
        {
          var (x, y) = to == "paper" ? view.ToPaper(point.X, point.Y) : view.ToWorld(point.X, point.Y);
          return new Dictionary<string, object?>
          {
            ["x"] = Math.Round(x, 6),
            ["y"] = Math.Round(y, 6),
            ["inViewport"] = to == "paper" ? view.Holds(x, y) : view.Holds(point.X, point.Y),
          };
        }).ToList(),
        ["note"] = viewport.NonRectClipOn ? "This viewport is clipped to an outline; inViewport only looks at its rectangle." : null,
      };
    });
  }

  private static PlanView View(Viewport viewport) => new(
    viewport.CenterPoint.X, viewport.CenterPoint.Y, viewport.Width, viewport.Height, viewport.ViewCenter.X, viewport.ViewCenter.Y,
    viewport.ViewTarget.X, viewport.ViewTarget.Y, viewport.TwistAngle, viewport.CustomScale);

  private static Dictionary<string, object?> Describe(Transaction transaction, Viewport viewport)
  {
    var view = View(viewport);
    var middle = view.ToWorld(view.PaperX, view.PaperY);
    return new Dictionary<string, object?>
    {
      ["on"] = viewport.On,
      ["locked"] = viewport.Locked,
      ["center"] = new[] { Math.Round(view.PaperX, 4), Math.Round(view.PaperY, 4) },
      ["width"] = Math.Round(view.Width, 4),
      ["height"] = Math.Round(view.Height, 4),
      ["world"] = new[] { Math.Round(middle.X, 4), Math.Round(middle.Y, 4) },
      ["twistDegrees"] = Math.Round(view.Twist * 180 / Math.PI, 6),
      ["customScale"] = view.Scale,
      ["frozenLayers"] = viewport.GetFrozenLayers().Cast<ObjectId>().Where(id => !id.IsErased)
        .Select(id => ((LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead)).Name).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList(),
    };
  }

  private static void RequirePlan(Viewport viewport)
  {
    if (viewport.ViewDirection.GetNormal().Z < 0.9999) throw Invalid("This viewport isn't a plan view (looking straight down), so it can't be aimed or used to place points.");
  }

  private static string? OffSheet(Layout layout, Viewport viewport)
  {
    var sheet = layout.Limits;
    if (sheet.MaxPoint.X - sheet.MinPoint.X <= 0 || sheet.MaxPoint.Y - sheet.MinPoint.Y <= 0) return null;
    return PaperMath.RunsOff((viewport.CenterPoint.X, viewport.CenterPoint.Y, viewport.Width, viewport.Height), (sheet.MinPoint.X, sheet.MinPoint.Y, sheet.MaxPoint.X, sheet.MaxPoint.Y))
      ? "The viewport runs off the sheet; what is off it won't plot."
      : null;
  }

  private static List<Layout> Tabs(Database database, Transaction transaction) =>
    ((DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead)).Cast<System.Collections.DictionaryEntry>()
      .Select(entry => (Layout)transaction.GetObject((ObjectId)entry.Value!, OpenMode.ForRead)).Where(tab => !tab.ModelType).OrderBy(tab => tab.TabOrder).ToList();

  private static double? Number(JsonObject? parameters, string name, bool positive = false)
  {
    var value = PluginRuntime.GetOptionalDouble(parameters, name);
    if (value is { } number && (!double.IsFinite(number) || positive && number <= 0)) throw Invalid($"{name} must be a number{(positive ? " above 0" : string.Empty)}.");
    return value;
  }

  private static List<string> Names(JsonObject? parameters, string name) =>
    (PluginRuntime.GetParameter(parameters, name) as JsonArray)?.Select(node => node?.GetValue<string>()?.Trim())
      .Where(item => !string.IsNullOrEmpty(item)).Select(item => item!).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", $"{message} Nothing was changed.");
}