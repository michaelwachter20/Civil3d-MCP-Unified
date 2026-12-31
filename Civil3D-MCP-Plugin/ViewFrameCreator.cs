// ViewFrameCreator.cs - makes Civil 3D view frames along an alignment, for civil3d_plan_production view_frames_create
// (JSON-RPC createViewFrames). The API reads view frames but can't make them, and a view frame's alignment can't be
// changed, so this runs Civil 3D's own Create View Frames with its window filled in out of sight (WizardDriver);
// replaceGroup takes the old frames away first, which is how frames move to another alignment. The sheet type,
// orientation and match lines come from the drawing's command settings (SettingsCmdCreateViewFrames), set for this one
// run and put back; the alignment, the station range, the template's layout and the group's name are typed into the
// window. One undo step, taken back when it fails (WizardCommand). The frames made are read back and checked against
// what was asked. The template is only read, through DrawingCommands.ResolveTemplatePath; nothing is written to disk.
using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;

namespace Civil3DMcpPlugin;

/// <summary>Runs Create View Frames for the AI and checks what came of it.</summary>
internal static class ViewFrameCreator
{
  private const string Title = "Create View Frames";

  /// <summary>
  /// createViewFrames (changes the drawing, one undo step): view frames along <c>alignmentName</c>, all of it or
  /// <c>startStation</c> to <c>endStation</c>, sized for layout <c>templateLayout</c> of template <c>templatePath</c>.
  /// Optional: <c>sheetType</c> plan_and_profile (default), plan or profile; <c>rotateToNorth</c>; <c>matchLines</c>
  /// (default true); <c>groupName</c>; <c>replaceGroup</c>, a view frame group to take away first. Returns the group with
  /// its frames and stations. CIVIL3D.INVALID_INPUT for a bad range or layout, CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// alignment or group, CIVIL3D.CONFLICT for a name in use, CIVIL3D.COMMAND_FAILED when Civil 3D made none.
  /// </summary>
  public static async Task<object?> CreateAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var templatePath = DrawingCommands.ResolveTemplatePath(PluginRuntime.GetRequiredString(parameters, "templatePath"));
    var templateLayout = PluginRuntime.GetRequiredString(parameters, "templateLayout").Trim();
    var (from, to) = (PluginRuntime.GetOptionalDouble(parameters, "startStation"), PluginRuntime.GetOptionalDouble(parameters, "endStation"));
    var sheetType = (PluginRuntime.GetOptionalString(parameters, "sheetType") ?? "plan_and_profile") switch
    {
      "plan_and_profile" => SheetSetType.PlanAndProfile,
      "plan" => SheetSetType.PlanOnly,
      "profile" => SheetSetType.ProfileOnly,
      _ => throw Invalid("sheetType must be plan_and_profile, plan or profile."),
    };
    var north = PluginRuntime.GetOptionalBool(parameters, "rotateToNorth") ?? false;
    var matchLines = PluginRuntime.GetOptionalBool(parameters, "matchLines") ?? true;
    var groupName = PluginRuntime.GetOptionalString(parameters, "groupName")?.Trim();
    var replaceGroup = PluginRuntime.GetOptionalString(parameters, "replaceGroup")?.Trim();

    return await WizardCommand.RunAsync(async (document, civilDoc, changed) =>
    {
      var database = document.Database;
      double start, end;
      ObjectId alignmentId;
      var oldId = ObjectId.Null;
      HashSet<ObjectId> before;
      string alignment;
      using (var reading = database.TransactionManager.StartOpenCloseTransaction())
      {
        var road = CivilObjectUtils.FindAlignmentByName(civilDoc, reading, alignmentName);
        (alignment, alignmentId) = (road.Name, road.ObjectId);
        (start, end) = (from ?? road.StartingStation, to ?? road.EndingStation);
        AlignmentCommands.RequireStation(road, start);
        AlignmentCommands.RequireStation(road, end);
        if (end - start < 1e-3) throw Invalid("endStation must be after startStation.");
        if ((from.HasValue || to.HasValue) && road.StationEquations.Count > 0) throw Invalid($"'{road.Name}' has station equations, and Civil 3D's window would read a typed station another way. Leave the stations out to frame all of it.");
        before = civilDoc.GetViewFrameGroupIds().Cast<ObjectId>().ToHashSet();
        var groups = before.Select(id => CivilObjectUtils.GetRequiredObject<ViewFrameGroup>(reading, id, OpenMode.ForRead)).ToList();
        if (!string.IsNullOrEmpty(replaceGroup))
          oldId = (groups.Find(group => string.Equals(group.Name, replaceGroup, StringComparison.OrdinalIgnoreCase)) ?? throw LookupUtils.NotFound("View frame group", replaceGroup, groups.Select(group => group.Name))).ObjectId;
        if (groups.Exists(group => group.ObjectId != oldId && string.Equals(group.Name, groupName, StringComparison.OrdinalIgnoreCase)))
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"There is already a view frame group named '{groupName}'.");
      }

      var layout = Layout(templatePath, templateLayout);
      var settings = civilDoc.Settings.GetSettings<SettingsCmdCreateViewFrames>().ViewFrameCreation;
      var (type, angle, lines, byUser) = (settings.SheetType.Value, settings.ViewFrameOrientation.Value, settings.InsertMatchLines.Value, settings.AlignmentStationRangeSpecifiedByUser.Value);
      WizardCommand.Change(database, transaction =>
      {
        settings.SheetType.Value = sheetType;
        settings.ViewFrameOrientation.Value = north ? ViewFrameAngleType.RotateToNorth : ViewFrameAngleType.AlongAlignment;
        settings.InsertMatchLines.Value = matchLines;
        settings.AlignmentStationRangeSpecifiedByUser.Value = false;
        if (oldId.IsNull) return;
        ((Autodesk.AutoCAD.DatabaseServices.Entity)transaction.GetObject(oldId, OpenMode.ForWrite)).Erase();
        changed();
      });
      try
      {
        await WizardCommand.DriveAsync(document, Title, window =>
        {
          window.Choose(1237, 0, alignment);
          if (from.HasValue || to.HasValue)
          {
            window.Click(1235);
            window.Type(1883, 0, start.ToString("0.####", CultureInfo.InvariantCulture));
            window.Type(1883, 1, end.ToString("0.####", CultureInfo.InvariantCulture));
          }

          window.Next("Sheets");
          window.Type(1071, 0, $"{templatePath}|{layout}");
          if (string.IsNullOrEmpty(groupName)) return;
          window.Next("View Frame Group");
          window.Type(1074, 0, groupName);
        }, "Civil 3D made no view frames", "AeccCreateViewFrames");
      }
      finally
      {
        try { WizardCommand.Change(database, _ => (settings.SheetType.Value, settings.ViewFrameOrientation.Value, settings.InsertMatchLines.Value, settings.AlignmentStationRangeSpecifiedByUser.Value) = (type, angle, lines, byUser)); }
        catch (System.Exception exception) { PluginLog.Warn("ViewFrames", $"The command settings couldn't be put back: {exception.Message}"); }
      }

      using var transaction = database.TransactionManager.StartOpenCloseTransaction();
      var made = civilDoc.GetViewFrameGroupIds().Cast<ObjectId>().Where(id => !before.Contains(id)).Select(id => CivilObjectUtils.GetRequiredObject<ViewFrameGroup>(transaction, id, OpenMode.ForRead)).FirstOrDefault()
        ?? throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", "Civil 3D closed its window but made no view frames.");
      var frames = made.GetViewFrameIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetRequiredObject<ViewFrame>(transaction, id, OpenMode.ForRead)).OrderBy(frame => frame.StartStation).ToList();
      if (frames.Count == 0 || frames.Exists(frame => frame.AlignmentId != alignmentId)) throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"The view frames didn't come out on '{alignment}'.");
      if (Math.Abs(frames[0].StartStation - start) > 0.1 || Math.Abs(frames[^1].EndStation - end) > 0.1)
        throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"The view frames came out from {frames[0].StartStation:0.##} to {frames[^1].EndStation:0.##} instead of {start:0.##} to {end:0.##}.");
      return new Dictionary<string, object?>
      {
        ["created"] = true,
        ["groupName"] = made.Name,
        ["replaced"] = oldId.IsNull ? null : replaceGroup,
        ["alignmentName"] = alignment,
        ["templateLayout"] = layout,
        ["frames"] = frames.Select(frame => new Dictionary<string, object?> { ["name"] = frame.Name, ["startStation"] = Math.Round(frame.StartStation, 4), ["endStation"] = Math.Round(frame.EndStation, 4) }).ToList(),
        ["matchLines"] = made.GetMatchLineIds().Count,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = "No sheets were made. The user makes them from these frames with Create Sheets (Output tab), which saves the drawing."
          + (oldId.IsNull ? string.Empty : " Sheets made from the old frames stay as they are and no longer belong to any frame."),
      };
    });
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);

  /// <summary>The template layout's name as the template has it; it needs a viewport for the frames to be sized by.</summary>
  private static string Layout(string path, string wanted)
  {
    using var file = new Database(false, true);
    file.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);
    file.CloseInput(true);
    using var reading = file.TransactionManager.StartOpenCloseTransaction();
    var names = CivilObjectUtils.GetRequiredObject<DBDictionary>(reading, file.LayoutDictionaryId, OpenMode.ForRead).Cast<DBDictionaryEntry>().Select(entry => entry.Key).Where(name => name != "Model").ToList();
    return names.Find(name => string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase)) ?? throw LookupUtils.NotFound("Layout", wanted, names, $"in {Path.GetFileName(path)}");
  }
}