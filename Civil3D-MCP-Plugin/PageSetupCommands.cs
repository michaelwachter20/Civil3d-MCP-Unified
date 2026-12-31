// PageSetupCommands.cs - new layout tabs and Page Setups for civil3d_plan_production layout_create and page_setup_edit
// (JSON-RPC createLayout, editPageSetup): paper by the name people use ("ARCH D", "24x36", "A1"), plotter, plot style and
// plot scale. Choosing the plotter's own paper name is PaperMath.ChoosePaper. One undo step; nothing is saved or plotted.
// Idea from the review of other AutoCAD servers (OTHER-MCP-SERVERS.md), written fresh.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Makes layouts and changes their Page Setup.</summary>
internal static class PageSetupCommands
{
  private const string DefaultPlotter = "DWG To PDF.pc3";

  /// <summary>
  /// createLayout (changes the drawing, one undo step): layout tab <c>layoutName</c> (required, not in use) at the end of
  /// the tabs, with no viewport. Its Page Setup is copied from layout <c>copyFrom</c> or the drawing's named Page Setup
  /// <c>pageSetup</c> when given; <c>paperSize</c>, <c>orientation</c>, <c>plotter</c>, <c>plotStyle</c> as in
  /// <see cref="EditAsync"/>. With no copy, paperSize is required and the plotter is DWG To PDF. CIVIL3D.CONFLICT for a name in use.
  /// </summary>
  public static Task<object?> CreateAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "layoutName").Trim();
    if (name.Length == 0 || name.Length > 255 || name.Any("<>/\\\":;?*|,=`".Contains)) throw Invalid("layoutName can't be empty, longer than 255 or hold any of < > / \\ \" : ; ? * | , = `");
    var copyFrom = PluginRuntime.GetOptionalString(parameters, "copyFrom");
    var asked = Asked.Read(parameters);
    if (copyFrom != null && asked.PageSetup != null) throw Invalid("Give copyFrom or pageSetup, not both.");
    if (copyFrom == null && asked.PageSetup == null && asked.Paper == null) throw Invalid("Give paperSize (\"ARCH D\", \"24x36\", \"A1\"), or copyFrom (a layout) or pageSetup (a named Page Setup) to copy.");

    return CivilExecution.WriteAsync<object?>((_, _, database, transaction) =>
    {
      var manager = LayoutManager.Current;
      if (manager.LayoutExists(name)) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"The drawing already has a layout named '{name}'. Nothing was made.");
      var source = copyFrom == null ? null : PlanProductionCommands.FindLayoutByName(database, transaction, copyFrom);
      if (source is { ModelType: true }) throw Invalid("copyFrom must be a layout tab, not Model.");
      var layout = (Layout)transaction.GetObject(manager.CreateLayout(name), OpenMode.ForWrite);
      if (source != null) layout.CopyFrom(source);
      Apply(database, transaction, layout, asked, source == null && asked.PageSetup == null ? DefaultPlotter : null);
      PlanProductionCommands.EnsureLayoutInitialized(layout, (BlockTableRecord)transaction.GetObject(layout.BlockTableRecordId, OpenMode.ForRead));
      var answer = Describe(layout);
      answer["created"] = true;
      answer["note"] = "The tab is empty: sheet_view_create adds a viewport, and a border or title block goes on it as a block. The drawing isn't saved.";
      return answer;
    });
  }

  /// <summary>
  /// editPageSetup (changes the drawing, one undo step): the Page Setup of layout <c>layoutName</c> (required). Only what is
  /// given changes: <c>pageSetup</c> (copy a named Page Setup of the drawing first), <c>plotter</c> (a device of this PC),
  /// <c>paperSize</c> ("ARCH D", "24x36", "A1", "841x594 mm" or the plotter's own name) with <c>orientation</c> landscape
  /// (default) or portrait, <c>plotStyle</c> (a .ctb or .stb file of this PC; "none" for none). A new paper or plotter sets the
  /// sheet to plot full size (1:1, area Layout). Returns the Page Setup before and after. CIVIL3D.INVALID_INPUT with what
  /// there is for an unknown plotter, paper, plot style or Page Setup.
  /// </summary>
  public static Task<object?> EditAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "layoutName");
    var asked = Asked.Read(parameters);
    if (asked is { Paper: null, Plotter: null, PlotStyle: null, PageSetup: null }) throw Invalid("Give at least one of paperSize, plotter, plotStyle or pageSetup.");
    return CivilExecution.WriteAsync<object?>((_, _, database, transaction) =>
    {
      var layout = PlanProductionCommands.FindLayoutByName(database, transaction, name);
      if (layout.ModelType) throw Invalid("This changes layout tabs, not Model.");
      var before = Describe(layout);
      layout.UpgradeOpen();
      Apply(database, transaction, layout, asked, null);
      var answer = Describe(layout);
      answer["before"] = before;
      answer["updated"] = true;
      answer["note"] = "What is on the sheet didn't move: on another paper size the border and viewports may need moving or scaling. The drawing isn't saved, and publishing plots the saved file.";
      return answer;
    });
  }

  /// <summary>What a call asks of a Page Setup; null is "leave it".</summary>
  private sealed record Asked(string? Paper, bool Landscape, string? Plotter, string? PlotStyle, string? PageSetup)
  {
    public static Asked Read(JsonObject? parameters)
    {
      static string? Text(JsonObject? from, string name) => PluginRuntime.GetOptionalString(from, name)?.Trim() is { Length: > 0 } text ? text : null;
      var orientation = Text(parameters, "orientation") ?? "landscape";
      if (orientation is not ("landscape" or "portrait")) throw Invalid("orientation must be landscape or portrait.");
      var paper = Text(parameters, "paperSize");
      if (paper == null && Text(parameters, "orientation") != null) throw Invalid("orientation goes with paperSize.");
      return new Asked(paper, orientation == "landscape", Text(parameters, "plotter"), Text(parameters, "plotStyle"), Text(parameters, "pageSetup"));
    }
  }

  private static void Apply(Database database, Transaction transaction, Layout layout, Asked asked, string? plotterIfNone)
  {
    var validator = PlotSettingsValidator.Current;
    if (asked.PageSetup is { } wanted)
    {
      // A foreach, not Cast: a DBDictionary's entries come out of its plain enumerator as another type (seen live 2026-12-31).
      var setups = new List<PlotSettings>();
      foreach (DBDictionaryEntry entry in (DBDictionary)transaction.GetObject(database.PlotSettingsDictionaryId, OpenMode.ForRead))
      {
        if (transaction.GetObject(entry.Value, OpenMode.ForRead) is PlotSettings { ModelType: false } setup) setups.Add(setup);
      }

      layout.CopyFrom(setups.FirstOrDefault(setup => string.Equals(setup.PlotSettingsName, wanted, StringComparison.OrdinalIgnoreCase))
        ?? throw LookupUtils.NotFound("Page Setup", wanted, setups.Select(setup => setup.PlotSettingsName)));
    }

    validator.RefreshLists(layout);
    var plotter = asked.Plotter ?? plotterIfNone;
    if (plotter != null)
    {
      var devices = validator.GetPlotDeviceList().Cast<string>().ToList();
      plotter = devices.FirstOrDefault(device => string.Equals(device, plotter, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileNameWithoutExtension(device), plotter, StringComparison.OrdinalIgnoreCase))
        ?? throw Invalid($"This PC has no plotter '{plotter}'. {NameHints.Describe(plotter, devices)}");
    }

    if (plotter != null || asked.Paper != null)
    {
      plotter ??= layout.PlotConfigurationName;
      if (string.IsNullOrWhiteSpace(plotter) || string.Equals(plotter, "None", StringComparison.OrdinalIgnoreCase)) plotter = DefaultPlotter;
      var oldMedia = layout.CanonicalMediaName;
      var oldSize = (layout.PlotPaperSize.X, layout.PlotPaperSize.Y);
      var turned = layout.PlotRotation;
      validator.SetPlotConfigurationName(layout, plotter, null);
      validator.RefreshLists(layout);
      var media = validator.GetCanonicalMediaNameList(layout).Cast<string>().ToList();
      string paper;
      if (asked.Paper is { } size)
      {
        var chosen = PaperMath.ChoosePaper(media, size, asked.Landscape)
          ?? throw Invalid($"{plotter} has no paper '{size}'. It has: {string.Join(", ", media.Select(item => validator.GetLocaleMediaName(layout, item)).Take(60))}.");
        paper = chosen.Media;
        turned = chosen.Turned ? PlotRotation.Degrees090 : PlotRotation.Degrees000;
      }
      else
      {
        // Another plotter names its papers its own way: keep the size.
        paper = media.FirstOrDefault(item => item == oldMedia) ?? PaperMath.SameSizeMedia(media, oldSize)
          ?? throw Invalid($"{plotter} has no paper of this layout's size. Give paperSize too.");
        // When it lists that size only the other way round, turn the sheet with it, or a landscape border lands upright.
        if (PaperMath.MediaSizeMm(paper) is { } now && now.Width > now.Height != oldSize.X > oldSize.Y)
        {
          turned = turned switch
          {
            PlotRotation.Degrees000 => PlotRotation.Degrees090,
            PlotRotation.Degrees090 => PlotRotation.Degrees000,
            PlotRotation.Degrees180 => PlotRotation.Degrees270,
            _ => PlotRotation.Degrees180,
          };
        }
      }

      validator.SetPlotConfigurationName(layout, plotter, paper);
      if (PaperMath.MediaSizeMm(paper) != null)
      {
        validator.SetPlotPaperUnits(layout, paper.Contains("_MM)", StringComparison.OrdinalIgnoreCase) ? PlotPaperUnit.Millimeters : PlotPaperUnit.Inches);
      }

      validator.SetPlotType(layout, Autodesk.AutoCAD.DatabaseServices.PlotType.Layout);
      validator.SetUseStandardScale(layout, true);
      validator.SetStdScaleType(layout, StdScaleType.StdScale1To1);
      validator.SetPlotRotation(layout, turned);
    }

    if (asked.PlotStyle is { } style)
    {
      var none = string.Equals(style, "none", StringComparison.OrdinalIgnoreCase);
      var styles = validator.GetPlotStyleSheetList().Cast<string>().ToList();
      var file = none ? string.Empty : styles.FirstOrDefault(item => string.Equals(item, style, StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileNameWithoutExtension(item), style, StringComparison.OrdinalIgnoreCase))
        ?? throw Invalid($"This PC has no plot style '{style}'. {NameHints.Describe(style, styles)}");
      try
      {
        validator.SetCurrentStyleSheet(layout, file);
      }
      catch (Autodesk.AutoCAD.Runtime.Exception)
      {
        throw Invalid($"The drawing can't use '{file}': it uses {(database.PlotStyleMode ? "color-dependent plot styles (.ctb)" : "named plot styles (.stb)")}.");
      }
    }
  }

  private static Dictionary<string, object?> Describe(Layout layout)
  {
    var scale = PdfPublisher.ScaleOf(layout);
    var inches = layout.PlotPaperUnits == PlotPaperUnit.Inches;
    var per = inches ? 25.4 : 1;
    var turned = layout.PlotRotation is PlotRotation.Degrees090 or PlotRotation.Degrees270;
    var (wide, high) = (Math.Round(layout.PlotPaperSize.X / per, 2), Math.Round(layout.PlotPaperSize.Y / per, 2));
    return new Dictionary<string, object?>
    {
      ["layoutName"] = layout.LayoutName,
      ["plotter"] = layout.PlotConfigurationName,
      ["paper"] = layout.CanonicalMediaName,
      ["sheetSize"] = turned ? $"{high} x {wide}" : $"{wide} x {high}",
      ["paperUnits"] = inches ? "inches" : layout.PlotPaperUnits == PlotPaperUnit.Millimeters ? "mm" : "pixels",
      ["plotStyle"] = string.IsNullOrEmpty(layout.CurrentStyleSheet) ? null : layout.CurrentStyleSheet,
      ["plotScale"] = scale.Text,
    };
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", $"{message} Nothing was changed.");
}
