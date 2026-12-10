// Plots layouts of the active drawing to one multi-page PDF with AutoCAD's publish engine ("DWG To PDF.pc3").
// Callers: PlanProductionCommands.PublishSheetPdfAsync (publishSheetPdf) and ExportSheetSetAsync (exportSheetSet),
// civil3d_plan_production (src/tools/domains/planProductionDomain.ts); also reached through the publish_sheet_pdf
// background job (JobCommands) and a WorkflowCommands workflow.
// Serves no JSON-RPC method itself. Runs inside the caller's CivilExecution.WriteAsync (main thread, command context,
// document lock), because a layout must be made current to plot it. The output path is resolved by the caller through
// FileBoundary; the plot engine writes the file. Changes no drawing objects: the current layout and BACKGROUNDPLOT
// are restored afterwards, even after a failure.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.PlottingServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plots layouts of the active drawing to one PDF with AutoCAD's plot engine and "DWG To PDF.pc3".
/// <para>
/// BACKGROUNDPLOT is off for the plot: on, the engine returns at once and the file turns up later, so nothing here
/// could say whether it worked. The answer is given only once the file exists. Must run under a document lock, on
/// the main thread (a write): a layout can be plotted only while it is the current one, and the layout the user was on
/// and the system variable are put back afterwards, also after a failure.
/// </para>
/// </summary>
internal static class PdfPublisher
{
  private const string PdfDevice = "DWG To PDF.pc3";

  /// <summary>What a publish wrote: the PDF's size, the paper each page went on (layout, paper) and warnings, e.g. a
  /// layout whose own paper the PDF device doesn't have, so it went on another one.</summary>
  public sealed record Result(long SizeBytes, List<Dictionary<string, object?>> Pages, List<string> Warnings);

  /// <summary>
  /// Plots <paramref name="layoutNames"/> (in that order, one page each) to <paramref name="outputPath"/> and returns
  /// the PDF's size, the paper each page used and warnings. <paramref name="paperSize"/> is part of a media name ("ANSI_D"); <paramref
  /// name="plotStyleTable"/> a .ctb/.stb name. Throws CIVIL3D.HOST_BUSY when AutoCAD is already plotting,
  /// CIVIL3D.INVALID_INPUT for Model or a missing output folder, CIVIL3D.OBJECT_NOT_FOUND for an unknown layout, paper
  /// size or plot style (all checked before the plot starts), and
  /// CIVIL3D.API_ERROR when the engine finishes but no file (or an empty one) exists, or the file there wasn't written by
  /// this plot (an old one kept because the new one couldn't replace it).
  /// </summary>
  public static Result Publish(Document document, Transaction transaction, IReadOnlyList<string> layoutNames, string outputPath, string? paperSize, string? plotStyleTable)
  {
    if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
    {
      throw new JsonRpcDispatchException("CIVIL3D.HOST_BUSY", "Civil 3D is already plotting. Try again when that finishes.");
    }

    // Everything a page needs is checked before the plot starts: a misspelled layout further down the list, a plot style
    // Civil 3D doesn't have or a missing folder used to fail halfway through, or with a raw engine error (2026-12-04, from
    // LuiccianDev/autocad-mcp's review).
    FileBoundary.RequireExistingFolder(outputPath);
    foreach (var name in layoutNames) RequirePlottableLayout(LayoutManager.Current, name);
    plotStyleTable = MatchPlotStyle(plotStyleTable);

    // 2026-12-03 review: with overwrite, a PDF left from an earlier run passed the check below even when this plot
    // wrote nothing. The file must be written after this moment (a little slack for file-system time resolution).
    var started = DateTime.UtcNow.AddSeconds(-2);
    var pages = new List<Dictionary<string, object?>>();
    var warnings = new List<string>();
    var manager = LayoutManager.Current;
    var previousLayout = manager.CurrentLayout;
    var previousBackground = App.GetSystemVariable("BACKGROUNDPLOT");
    App.SetSystemVariable("BACKGROUNDPLOT", 0);
    try
    {
      using var engine = PlotFactory.CreatePublishEngine();
      engine.BeginPlot(null, null);
      for (var index = 0; index < layoutNames.Count; index++)
      {
        // Health shows which sheet a long plot is on (PluginRuntime.SetOperationStage).
        PluginRuntime.SetOperationStage($"plotting sheet {index + 1} of {layoutNames.Count}");
        var (info, paper, layoutPaper, fit) = PlotInfoFor(manager, transaction, layoutNames[index], paperSize, plotStyleTable);
        pages.Add(new Dictionary<string, object?> { ["layout"] = layoutNames[index], ["paper"] = paper });
        // Neither the layout's own paper nor one of its size is on the PDF device (a page setup for an office plotter
        // with a size the device lacks): it went on 11x17 or the device's first paper. Said, not refused (2026-12-10,
        // from puran-water/autocad-mcp's review).
        if (fit != null)
        {
          warnings.Add($"Layout '{layoutNames[index]}' is set up for {(string.IsNullOrEmpty(layoutPaper) ? "no paper" : $"paper '{layoutPaper}'")}, and {PdfDevice} has no paper of that size, so it went on '{paper}': {fit}. Check the PDF, or publish again with paperSize (e.g. ANSI_D).");
        }

        if (index == 0)
        {
          engine.BeginDocument(info, document.Name, null, 1, true, outputPath);
        }

        using var page = new PlotPageInfo();
        engine.BeginPage(page, info, index == layoutNames.Count - 1, null);
        engine.BeginGenerateGraphics(null);
        engine.EndGenerateGraphics(null);
        engine.EndPage(null);
      }

      PluginRuntime.SetOperationStage("finishing the PDF");
      engine.EndDocument(null);
      engine.EndPlot(null);
    }
    finally
    {
      App.SetSystemVariable("BACKGROUNDPLOT", previousBackground);
      manager.CurrentLayout = previousLayout;
    }

    var written = new FileInfo(outputPath);
    if (!written.Exists || written.Length == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D finished plotting but wrote no file at {outputPath}.");
    }

    if (written.LastWriteTimeUtc < started)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
        $"Civil 3D finished plotting, but the file at {outputPath} is the old one (last written {written.LastWriteTime:yyyy-MM-dd HH:mm:ss}): this plot didn't write it. Check that the PDF isn't open in a viewer, then try again.");
    }

    return new Result(written.Length, pages, warnings);
  }

  /// <summary>Makes the layout current and builds its validated plot info: the layout's own settings with the PDF
  /// device, the chosen paper, plot type Layout and the optional plot style table. The layout itself is not changed
  /// (the settings are an override). Throws CIVIL3D.INVALID_INPUT for Model, CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// layout. Also returns the paper chosen, the layout's own paper, and, when neither it nor one of its size was on the
  /// device, how the page fits the paper it went on (null otherwise).</summary>
  private static (PlotInfo Info, string Paper, string LayoutPaper, string? Fit) PlotInfoFor(LayoutManager manager, Transaction transaction, string layoutName, string? paperSize, string? plotStyleTable)
  {
    var layoutId = RequirePlottableLayout(manager, layoutName);

    manager.CurrentLayout = layoutName;
    var layout = CivilObjectUtils.GetRequiredObject<Layout>(transaction, layoutId, OpenMode.ForRead);
    var settings = new PlotSettings(layout.ModelType);
    settings.CopyFrom(layout);

    var validator = PlotSettingsValidator.Current;
    validator.SetPlotConfigurationName(settings, PdfDevice, null);
    validator.RefreshLists(settings);
    var layoutSize = (layout.PlotPaperSize.X, layout.PlotPaperSize.Y);
    var (paper, fallback) = ChooseMedia(validator, settings, layout.CanonicalMediaName, layoutSize, paperSize);
    validator.SetPlotConfigurationName(settings, PdfDevice, paper);
    validator.SetPlotType(settings, Autodesk.AutoCAD.DatabaseServices.PlotType.Layout);
    if (!string.IsNullOrWhiteSpace(plotStyleTable))
    {
      validator.SetCurrentStyleSheet(settings, plotStyleTable);
    }

    var info = new PlotInfo { Layout = layoutId, OverrideSettings = settings };
    new PlotInfoValidator { MediaMatchingPolicy = MatchingPolicy.MatchEnabled }.Validate(info);
    return (info, paper, layout.CanonicalMediaName ?? string.Empty, fallback ? DescribeFit(layoutSize, MediaSizeMm(paper)) : null);
  }

  /// <summary>The layout's id; CIVIL3D.INVALID_INPUT for Model, CIVIL3D.OBJECT_NOT_FOUND (listing the layouts) for a
  /// name that isn't a layout tab.</summary>
  private static ObjectId RequirePlottableLayout(LayoutManager manager, string layoutName)
  {
    if (string.Equals(layoutName, "Model", StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Publish plots layout tabs, not Model. Name a layout, with a viewport on it. Nothing was plotted.");
    }

    var layoutId = manager.GetLayoutId(layoutName);
    if (layoutId.IsNull)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Layout '{layoutName}' was not found. Nothing was plotted.");
    }

    return layoutId;
  }

  /// <summary>The plot style table's name as Civil 3D lists it (case aside); null when none was asked for; otherwise
  /// CIVIL3D.OBJECT_NOT_FOUND listing the tables Civil 3D has.</summary>
  private static string? MatchPlotStyle(string? plotStyleTable)
  {
    if (string.IsNullOrWhiteSpace(plotStyleTable)) return null;
    var tables = PlotSettingsValidator.Current.GetPlotStyleSheetList().Cast<string>().ToList();
    return tables.FirstOrDefault(name => string.Equals(name, plotStyleTable.Trim(), StringComparison.OrdinalIgnoreCase))
      ?? throw LookupUtils.NotFound("Plot style table", plotStyleTable, tables);
  }

  /// <summary>Whether a canonical media name ("ANSI_D_(34.00_x_22.00_Inches)") is landscape (wider than tall); null
  /// when its size can't be read from the name.</summary>
  internal static bool? IsLandscape(string mediaName)
  {
    var size = System.Text.RegularExpressions.Regex.Match(mediaName, @"(\d+(?:\.\d+)?)_x_(\d+(?:\.\d+)?)");
    if (!size.Success) return null;
    var invariant = System.Globalization.CultureInfo.InvariantCulture;
    return double.Parse(size.Groups[1].Value, invariant) >= double.Parse(size.Groups[2].Value, invariant);
  }

  /// <summary>The paper asked for (its full name, or part of it: "ANSI_D"), else the layout's own if the PDF device has
  /// it, else one of the same size (a plotter's "psk:NorthAmericaLetter" or "Letter" is the device's ANSI_A; seen
  /// live 2026-12-10, both went on 11x17), else the smallest paper the whole sheet fits on (a 32x24 sheet goes on 36x24
  /// full bleed), else 11x17 landscape, else the device's first; Fallback is true for the last three. Part of a name matches several papers ("ANSI_D" is landscape
  /// and portrait): the one with the layout's own orientation is taken, landscape when that isn't known; it used to be
  /// the first in the list (2026-12-04, from LuiccianDev/autocad-mcp's review). An unmatched
  /// <paramref name="paperSize"/> throws CIVIL3D.OBJECT_NOT_FOUND listing the device's media (LookupUtils.NotFound).</summary>
  private static (string Media, bool Fallback) ChooseMedia(PlotSettingsValidator validator, PlotSettings settings, string layoutMedia, (double Width, double Height) layoutSizeMm, string? paperSize)
  {
    var media = validator.GetCanonicalMediaNameList(settings).Cast<string>().ToList();
    if (!string.IsNullOrWhiteSpace(paperSize))
    {
      var exact = media.FirstOrDefault(name => string.Equals(name, paperSize.Trim(), StringComparison.OrdinalIgnoreCase));
      if (exact != null) return (exact, false);
      var matches = media.Where(name => name.Contains(paperSize.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
      if (matches.Count == 0) throw LookupUtils.NotFound("Paper size", paperSize, media);
      var landscape = IsLandscape(layoutMedia ?? string.Empty) ?? true;
      return (matches.FirstOrDefault(name => IsLandscape(name) == landscape) ?? matches[0], false);
    }

    if (media.FirstOrDefault(name => name == layoutMedia) is { } own) return (own, false);
    if (SameSizeMedia(media, layoutSizeMm) is { } sameSize) return (sameSize, false);
    if (SmallestHolding(media, layoutSizeMm) is { } holding) return (holding, true);
    return (media.FirstOrDefault(name => name.Contains("ANSI_B", StringComparison.Ordinal) && name.Contains("17.00_x_11.00", StringComparison.Ordinal))
      ?? media.First(), true);
  }

  /// <summary>The device paper whose size is the layout's (within 1 mm), the same way round first, then turned;
  /// null when none is or the layout's size isn't known.</summary>
  internal static string? SameSizeMedia(IReadOnlyList<string> media, (double Width, double Height) sizeMm)
  {
    if (sizeMm.Width <= 0 || sizeMm.Height <= 0) return null;
    bool Near(double a, double b) => Math.Abs(a - b) <= 1.0;
    var sized = media.Select(name => (name, size: MediaSizeMm(name))).Where(item => item.size != null).ToList();
    return sized.FirstOrDefault(item => Near(item.size!.Value.Width, sizeMm.Width) && Near(item.size.Value.Height, sizeMm.Height)).name
      ?? sized.FirstOrDefault(item => Near(item.size!.Value.Width, sizeMm.Height) && Near(item.size.Value.Height, sizeMm.Width)).name;
  }

  /// <summary>The smallest device paper the whole sheet fits on, the same way round first, then turned; of equal size,
  /// a full-bleed one (no margins, so a sheet as tall as the paper isn't trimmed). Null when none is big enough or
  /// the layout's size isn't known.</summary>
  internal static string? SmallestHolding(IReadOnlyList<string> media, (double Width, double Height) sizeMm)
  {
    if (sizeMm.Width <= 0 || sizeMm.Height <= 0) return null;
    var sized = media.Select(name => (name, size: MediaSizeMm(name))).Where(item => item.size != null)
      .Select(item => (item.name, width: item.size!.Value.Width, height: item.size.Value.Height)).ToList();
    string? Smallest(Func<(string name, double width, double height), bool> fits) => sized.Where(fits)
      .OrderBy(item => item.width * item.height)
      .ThenBy(item => item.name.Contains("full_bleed", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
      .Select(item => item.name).FirstOrDefault();
    return Smallest(item => item.width >= sizeMm.Width - 1 && item.height >= sizeMm.Height - 1)
      ?? Smallest(item => item.width >= sizeMm.Height - 1 && item.height >= sizeMm.Width - 1);
  }

  /// <summary>A canonical media name's size in mm ("ANSI_B_(17.00_x_11.00_Inches)", "ISO_A3_(420.00_x_297.00_MM)");
  /// null when the name doesn't carry one.</summary>
  internal static (double Width, double Height)? MediaSizeMm(string mediaName)
  {
    var size = System.Text.RegularExpressions.Regex.Match(mediaName, @"(\d+(?:\.\d+)?)_x_(\d+(?:\.\d+)?)_(Inches|MM)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    if (!size.Success) return null;
    var invariant = System.Globalization.CultureInfo.InvariantCulture;
    var factor = size.Groups[3].Value.Equals("Inches", StringComparison.OrdinalIgnoreCase) ? 25.4 : 1.0;
    return (double.Parse(size.Groups[1].Value, invariant) * factor, double.Parse(size.Groups[2].Value, invariant) * factor);
  }

  /// <summary>How a layout's paper fits the paper it went on: cut off when it is larger either way round, whole with
  /// blank paper around it when it fits; a plain "it may not fit" when a size isn't known.</summary>
  internal static string DescribeFit((double Width, double Height) layoutMm, (double Width, double Height)? paperMm)
  {
    if (layoutMm.Width <= 0 || layoutMm.Height <= 0 || paperMm is not { } paper) return "it may not fit the page";
    var (longSheet, shortSheet) = (Math.Max(layoutMm.Width, layoutMm.Height), Math.Min(layoutMm.Width, layoutMm.Height));
    var (longPaper, shortPaper) = (Math.Max(paper.Width, paper.Height), Math.Min(paper.Width, paper.Height));
    return longSheet > longPaper + 1 || shortSheet > shortPaper + 1
      ? "the sheet is bigger than that paper, so part of it may be cut off"
      : "the whole sheet is on it, with blank paper around it";
  }
}
