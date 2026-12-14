// Plots layouts of the active drawing to one multi-page PDF with AutoCAD's publish engine ("DWG To PDF.pc3").
// Callers: PlanProductionCommands.PublishSheetPdfAsync (publishSheetPdf) and ExportSheetSetAsync (exportSheetSet),
// civil3d_plan_production (src/tools/domains/planProductionDomain.ts); also reached through the publish_sheet_pdf
// background job (JobCommands) and a WorkflowCommands workflow.
// Serves no JSON-RPC method itself. Runs inside the caller's CivilExecution.WriteAsync (main thread, command context,
// document lock), because a layout must be made current to plot it. The output path is resolved by the caller through
// FileBoundary; the plot engine writes the file. Changes no drawing objects: the current layout and BACKGROUNDPLOT
// are restored afterwards, even after a failure. Layouts are only switched from paper space: switching while a layout
// viewport was active (model space inside a sheet) hung and crashed Civil 3D (EnsurePaperSpace).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.PlottingServices;
using static Civil3DMcpPlugin.PaperMath;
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
    var papers = new List<string>();
    var manager = LayoutManager.Current;
    var previousLayout = manager.CurrentLayout;
    // Out of a layout viewport before the first layout switch; put back at the end.
    var previousViewport = EnsurePaperSpace(document);
    var previousBackground = App.GetSystemVariable("BACKGROUNDPLOT");
    App.SetSystemVariable("BACKGROUNDPLOT", 0);
    try
    {
      // Every sheet's paper is chosen and its settings checked before anything plots. The plot engine takes one paper
      // and one plot rotation per PDF: a page on another paper, or the same paper turned another way (a layout plotted
      // at 90 degrees next to one at 0), failed at BeginPage with eInvalidPlotInfo, naming no sheet, and left the
      // unfinished PDF open in Civil 3D (seen live 2026-12-10). Scale and Fit to paper may differ.
      var planned = new List<(string Layout, string Paper)>();
      foreach (var name in layoutNames)
      {
        PluginRuntime.SetOperationStage($"checking sheet {planned.Count + 1} of {layoutNames.Count}");
        try
        {
          var setup = PlotInfoFor(document, manager, transaction, name, paperSize, plotStyleTable);
          planned.Add((name, setup.Rotation == PlotRotation.Degrees000 ? setup.Paper : $"{setup.Paper} rotated {RotationDegrees(setup.Rotation)} degrees"));
        }
        catch (Autodesk.AutoCAD.Runtime.Exception exception)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Layout '{name}' can't be plotted to PDF: {exception.Message}. Check its Page Setup. Nothing was plotted.");
        }
      }

      var byPaper = planned.GroupBy(sheet => sheet.Paper).ToList();
      if (byPaper.Count > 1)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "These sheets go on different papers or are rotated differently in their Page Setups, and one PDF from Civil 3D holds one paper and one rotation: "
          + string.Join("; ", byPaper.Select(group => $"{group.Key}: {string.Join(", ", group.Select(sheet => sheet.Layout))}"))
          + $". Publish each group to its own PDF; for different papers you can also give paperSize as one full paper name (e.g. {byPaper[0].Key.Split(' ')[0]}), but a different rotation needs its own PDF (or the same rotation in Page Setup). Nothing was plotted.");
      }

      using var engine = PlotFactory.CreatePublishEngine();
      engine.BeginPlot(null, null);
      for (var index = 0; index < layoutNames.Count; index++)
      {
        // Health shows which sheet a long plot is on (PluginRuntime.SetOperationStage).
        PluginRuntime.SetOperationStage($"plotting sheet {index + 1} of {layoutNames.Count}");
        var (info, paper, layoutPaper, fit, scale, fallback, _) = PlotInfoFor(document, manager, transaction, layoutNames[index], paperSize, plotStyleTable);
        pages.Add(new Dictionary<string, object?> { ["layout"] = layoutNames[index], ["paper"] = paper, ["plotScale"] = scale.Text });
        papers.Add(paper);
        // The layout's own plot scale is used. A sheet set to Fit to paper is scaled whenever its paper isn't the
        // layout's own size, and one not at 1:1 isn't full size: either way the scale bars are off (2026-12-10).
        if (scale.FitToPaper && fit != null)
        {
          // Scaled to the other paper: only this warning, not also the fit one below (which would call it whole).
          warnings.Add($"Layout '{layoutNames[index]}' is set to Fit to paper, so on '{paper}' it is scaled, not full size: scale bars and drawing scales on it don't measure true. Set its plot scale to 1:1 in Page Setup, or publish with paperSize of its own size.");
        }
        else if (!scale.FitToPaper && scale.Ratio is { } ratio && Math.Abs(ratio - 1) > 1e-6)
        {
          warnings.Add($"Layout '{layoutNames[index]}' plots at {scale.Text} (its Page Setup), not full size: scale bars and drawing scales on it don't measure true unless that is meant (a half-size set).");
        }

        // The paper asked for (paperSize) is smaller than the sheet: part of it is cut off.
        if (fit != null && !fallback && !scale.FitToPaper && fit.Contains("cut off", StringComparison.Ordinal))
        {
          warnings.Add($"Layout '{layoutNames[index]}' is on '{paper}', the paper asked for: {fit}. Publish it with a paper of its own size.");
        }

        // Neither the layout's own paper nor one of its size is on the PDF device (a page setup for an office plotter
        // with a size the device lacks): it went on the smallest that holds it, else 11x17. Said, not refused
        // (2026-12-10, from puran-water/autocad-mcp's review).
        if (fit != null && fallback && !scale.FitToPaper)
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
      RestoreViewport(document, previousViewport);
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

    // Read back: each page's real size in the file, against the paper it was meant to go on (2026-12-10). A PDF whose
    // pages can't be read (compressed object streams) isn't checked, and the answer says so.
    var pdfPages = ReadPdfPageSizes(outputPath);
    if (pdfPages == null)
    {
      warnings.Add("The page sizes couldn't be read back from the PDF, so they weren't checked: open it and check the sheets.");
    }
    else if (pdfPages.Count != layoutNames.Count)
    {
      warnings.Add($"The PDF has {pdfPages.Count} page(s), not the {layoutNames.Count} sheet(s) plotted: open it and check.");
    }
    else
    {
      for (var index = 0; index < pdfPages.Count; index++)
      {
        var (width, height) = pdfPages[index];
        pages[index]["pdfPageInches"] = $"{width / 72:0.00} x {height / 72:0.00}";
        if (MediaSizeMm(papers[index]) is { } expected && !SameSize((width * 25.4 / 72, height * 25.4 / 72), expected))
        {
          warnings.Add($"Page {index + 1} ({layoutNames[index]}) is {width / 72:0.00} x {height / 72:0.00} in in the PDF, not the size of '{papers[index]}': open it and check.");
        }
      }
    }

    // An empty page (a viewport that shows nothing, every layer frozen or off, the wrong view) looks published but
    // isn't a sheet: say which (idea from solomonkalema/civil3d-vehicle-tracking-mcp, ideas only; 2026-12-10).
    if (ReadPdfPageContentBytes(outputPath) is { } contentBytes && contentBytes.Count == layoutNames.Count)
    {
      for (var index = 0; index < contentBytes.Count; index++)
      {
        if (contentBytes[index] is { } bytes && bytes < EmptyPageBytes)
        {
          pages[index]["empty"] = true;
          warnings.Add($"Page {index + 1} ({layoutNames[index]}) came out empty ({bytes} bytes of drawing): check its viewport (view, scale, frozen or off layers) and that the layout has something on it.");
        }
      }
    }

    return new Result(written.Length, pages, warnings);
  }

  /// <summary>Makes the layout current and builds its validated plot info: the layout's own settings with the PDF
  /// device, the chosen paper, plot type Layout and the optional plot style table. The layout itself is not changed
  /// (the settings are an override). Throws CIVIL3D.INVALID_INPUT for Model, CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// layout. Also returns the paper chosen, the layout's own paper, and, when neither it nor one of its size was on the
  /// device, how the page fits the paper it went on when that isn't the sheet's own size (null when it is), the
  /// layout's plot scale, and whether the paper was a fallback (no paper of the sheet's size, none asked for).</summary>
  private static (PlotInfo Info, string Paper, string LayoutPaper, string? Fit, PlotScale Scale, bool Fallback, PlotRotation Rotation) PlotInfoFor(Document document, LayoutManager manager, Transaction transaction, string layoutName, string? paperSize, string? plotStyleTable)
  {
    var layoutId = RequirePlottableLayout(manager, layoutName);

    EnsurePaperSpace(document);
    manager.CurrentLayout = layoutName;
    // A layout reopens the way it was left: one saved with its viewport active comes back in model space, and the next
    // switch away from it is the one that hangs.
    EnsurePaperSpace(document);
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
    // Fit is set whenever the paper isn't the sheet's size, asked for or not: a Fit to paper sheet on any other size is
    // scaled, and a sheet bigger than an asked-for paper is cut off (2026-12-10).
    var ownSize = MediaSizeMm(paper) is { } paperMm && SameSize(layoutSize, paperMm);
    return (info, paper, layout.CanonicalMediaName ?? string.Empty, ownSize ? null : DescribeFit(layoutSize, MediaSizeMm(paper)), ScaleOf(layout), fallback, layout.PlotRotation);
  }

  /// <summary>
  /// Leaves a layout viewport for the sheet's paper space when one is active (TILEMODE 0 and CVPORT above 1) and returns
  /// the viewport number that was active, else null. Model tab (TILEMODE 1) is left alone: switching to paper space
  /// there would change tabs. Switching layouts while a layout viewport was active hung Civil 3D and took it down
  /// (2026-12-14, seen live three times: an 8-sheet publish froze at the sheet after the layout whose plan viewport was
  /// active, and a single-sheet plot crashed at once from such a layout; the same single-sheet plot from paper space
  /// worked, and with the viewport active again it crashed again).
  /// </summary>
  internal static short? EnsurePaperSpace(Document document)
  {
    if (Convert.ToInt16(App.GetSystemVariable("TILEMODE")) != 0) return null;
    var viewport = Convert.ToInt16(App.GetSystemVariable("CVPORT"));
    if (viewport <= 1) return null;
    document.Editor.SwitchToPaperSpace();
    return viewport;
  }

  /// <summary>Puts the user back in the layout viewport they were in before the publish (EnsurePaperSpace's answer), once
  /// the plot is done and the layout restored. Best effort: the viewport may be off or off screen, and failing to go
  /// back in must not hide the plot's own result or error.</summary>
  private static void RestoreViewport(Document document, short? viewport)
  {
    if (viewport is not { } number) return;
    try
    {
      document.Editor.SwitchToModelSpace();
      App.SetSystemVariable("CVPORT", number);
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      // Left in paper space: harmless.
    }
  }

  /// <summary>A plot rotation in degrees (0, 90, 180, 270).</summary>
  private static int RotationDegrees(PlotRotation rotation) => rotation switch
  {
    PlotRotation.Degrees090 => 90,
    PlotRotation.Degrees180 => 180,
    PlotRotation.Degrees270 => 270,
    _ => 0,
  };

  /// <summary>A layout's plot scale from its Page Setup: Fit to paper, or paper units per drawing unit (1 is 1:1).</summary>
  internal sealed record PlotScale(bool FitToPaper, double? Ratio, string Text);

  /// <summary>The layout's plot scale: "fit to paper", or "1:1" / "1:2" / "2:1" with the paper units (inches or mm).</summary>
  private static PlotScale ScaleOf(PlotSettings settings)
  {
    if (settings.UseStandardScale && settings.StdScaleType == StdScaleType.ScaleToFit)
    {
      return new PlotScale(true, null, "fit to paper");
    }

    double? ratio = settings.UseStandardScale
      ? settings.StdScale
      : settings.CustomPrintScale.Denominator != 0 ? settings.CustomPrintScale.Numerator / settings.CustomPrintScale.Denominator : null;
    var units = settings.PlotPaperUnits == PlotPaperUnit.Millimeters ? "mm" : settings.PlotPaperUnits == PlotPaperUnit.Inches ? "inches" : "pixels";
    return new PlotScale(false, ratio, $"{ScaleText(ratio)} ({units})");
  }

  /// <summary>
  /// The page sizes (points, width x height) of a PDF, in the order its page objects appear (DWG To PDF writes them in
  /// plot order); a page without its own MediaBox takes its page tree's. Null when no page object can be read, e.g. a
  /// PDF with compressed object streams. Reads only; a plain text scan, not a PDF library.
  /// </summary>
  internal static List<(double Width, double Height)>? ReadPdfPageSizes(string path) =>
    ReadPdfText(path) is { } text ? PaperMath.ReadPdfPageSizesFromText(text) : null;

  /// <summary>How many bytes of drawing content each page holds (PaperMath.ReadPdfPageContentBytesFromText); null when
  /// the file can't be read or scanned.</summary>
  internal static List<long?>? ReadPdfPageContentBytes(string path) =>
    ReadPdfText(path) is { } text ? PaperMath.ReadPdfPageContentBytesFromText(text) : null;

  /// <summary>A PDF's bytes as Latin-1 text, for the scans above; null when it can't be read.</summary>
  private static string? ReadPdfText(string path)
  {
    try
    {
      // Shared read: Civil 3D can still hold the file it just wrote (a plain read failed, seen live 2026-12-10).
      using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      using var buffer = new MemoryStream();
      stream.CopyTo(buffer);
      return System.Text.Encoding.Latin1.GetString(buffer.ToArray());
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      return null;
    }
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
      // The layout's own way round: from its paper's name, else its size (a plotter's "ns0000:NorthAmericaArchitectureD
      // Sheet" carries none and an upright sheet was taken as landscape, seen live 2026-12-10), else landscape.
      var landscape = IsLandscape(layoutMedia ?? string.Empty)
        ?? (layoutSizeMm.Width > 0 && layoutSizeMm.Height > 0 ? layoutSizeMm.Width >= layoutSizeMm.Height : true);
      return (matches.FirstOrDefault(name => IsLandscape(name) == landscape) ?? matches[0], false);
    }

    if (media.FirstOrDefault(name => name == layoutMedia) is { } own) return (own, false);
    if (SameSizeMedia(media, layoutSizeMm) is { } sameSize) return (sameSize, false);
    if (SmallestHolding(media, layoutSizeMm, settings.PlotPaperUnits != PlotPaperUnit.Millimeters) is { } holding) return (holding, true);
    return (media.FirstOrDefault(name => name.Contains("ANSI_B", StringComparison.Ordinal) && name.Contains("17.00_x_11.00", StringComparison.Ordinal))
      ?? media.First(), true);
  }
}
