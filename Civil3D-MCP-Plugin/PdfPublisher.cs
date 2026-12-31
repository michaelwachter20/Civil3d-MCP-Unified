// Publishes layouts of the active drawing, or of the drawings a sheet set names, to one multi-sheet PDF with AutoCAD's
// own batch plot: the plugin writes a sheet list (.dsd, Type=6 multi-sheet PDF, ViewFile=FALSE so no viewer opens) and runs -PUBLISH with background
// publishing on, then waits for the finished file and reads it back.
// Callers: PlanProductionCommands.PublishSheetPdfAsync (publishSheetPdf) and ExportSheetSetAsync (exportSheetSet),
// civil3d_plan_production (src/tools/domains/planProductionDomain.ts); also reached through the publish_sheet_pdf
// background job (JobCommands) and a WorkflowCommands workflow.
// Why AutoCAD's PUBLISH and not the plugin's own plot engine (until 3.4.0): the engine had to make each layout current,
// and it did so inside the plugin's write transaction and command group. That crashed Civil 3D four times on
// 2026-12-14, in AutoCAD Map at the commit (12:26) and in Civil 3D's AeccLand a few seconds after an 8-sheet publish
// had finished (12:55; WinDbg on the CER minidumps); stepping out of the layout viewport first (3.4.0) didn't stop it.
// AutoCAD's -PLOT from the same state worked, and PUBLISH plots each sheet without switching tabs. Background
// publishing plots the drawing as saved on disk, so unsaved changes aren't in the PDF: the answer says so.
// The sheet list goes through FileBoundary's temp folder; AutoCAD writes the PDF where the caller's FileBoundary check
// allowed. Changes no drawing objects; BACKGROUNDPLOT and FILEDIA are put back right after the command.
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.PlottingServices;
using static Civil3DMcpPlugin.PaperMath;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// Publishes layouts of the active drawing, or of other saved drawings, to one PDF with AutoCAD's PUBLISH (batch plot), in the background, each
/// sheet with its own Page Setup, and reads the finished PDF back (pages, sizes, empty pages).
/// </summary>
internal static class PdfPublisher
{
  /// <summary>Sheet list type for one multi-sheet PDF (Autodesk.AutoCAD.PlottingServices.SheetType.MultiPdf, read
  /// from Civil 3D 2027's accoremgd.dll).</summary>
  private const int MultiSheetPdf = 6;

  /// <summary>BACKGROUNDPLOT value with publishing (not plotting) in the background (bit 2).</summary>
  private const short PublishInBackground = 2;

  /// <summary>How long a call waits for the background job to finish the PDF before answering that it is still
  /// running: under the MCP server's 120 s command timeout, so the answer always arrives.</summary>
  private static readonly TimeSpan FinishWait = TimeSpan.FromSeconds(100);

  /// <summary>What a publish wrote: the PDF's size, each page (layout, paper, plot scale, size in the PDF), warnings,
  /// whether the background job finished within <see cref="FinishWait"/>, a note when it hadn't, and how many pages the
  /// finished PDF really has (null when they can't be counted, or while it is still being written).</summary>
  public sealed record Result(long SizeBytes, List<Dictionary<string, object?>> Pages, List<string> Warnings, bool Finished, string? Note, int? PdfPageCount = null);

  /// <summary>One sheet to publish, read from its layout: the drawing file, the name as the drawing spells it, its paper
  /// and size (mm), its plot scale and its plot style file (empty for none).</summary>
  private sealed record Sheet(string Drawing, string Layout, string Paper, (double Width, double Height) SizeMm, PlotScale Scale, string PlotStyle);

  /// <summary>Publishes layouts of the active drawing (see the overload below).</summary>
  public static Task<Result> PublishAsync(IReadOnlyList<string> layoutNames, string outputPath, string? paperSize, string? plotStyleTable) =>
    PublishAsync(layoutNames.Select(name => ((string?)null, name)).ToList(), outputPath, paperSize, plotStyleTable);

  /// <summary>
  /// Publishes <paramref name="wanted"/>, layouts of the active drawing (no drawing given) or of the drawing file named (in that order, one page each) to <paramref name="outputPath"/> (already
  /// resolved by FileBoundary.ResolveExportPath, overwrite allowed or the file absent) and waits for the PDF. Throws
  /// CIVIL3D.INVALID_INPUT for paperSize / plotStyleTable (each sheet uses its own Page Setup), Model, a missing output
  /// folder or a drawing never saved; CIVIL3D.OBJECT_NOT_FOUND for an unknown layout (all checked before anything
  /// runs); CIVIL3D.HOST_BUSY when AutoCAD is already plotting; CIVIL3D.API_ERROR when an old PDF can't be replaced
  /// (open in a viewer); CIVIL3D.COMMAND_FAILED when -PUBLISH stops at a prompt. A job still running after
  /// <see cref="FinishWait"/> is not an error: Finished is false and Note says where the PDF will be.
  /// </summary>
  public static async Task<Result> PublishAsync(IReadOnlyList<(string? Drawing, string Layout)> wanted, string outputPath, string? paperSize, string? plotStyleTable)
  {
    if (!string.IsNullOrWhiteSpace(paperSize) || !string.IsNullOrWhiteSpace(plotStyleTable))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Sheets are published with AutoCAD's PUBLISH (batch plot), each with its own Page Setup (paper, plot style, scale), so paperSize and plotStyleTable can't override them. Leave them out, or change the layouts' Page Setup (with the user's OK). Nothing was published.");
    }

    FileBoundary.RequireExistingFolder(outputPath);
    var (sheets, warnings) = await CivilExecution.ReadAsync((document, _, database, transaction) =>
    {
      // Before the old PDF is deleted below; RunPublishCommandAsync checks again right before it starts.
      if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
      {
        throw new JsonRpcDispatchException("CIVIL3D.HOST_BUSY", "Civil 3D is already plotting or publishing. Try again when that finishes. Nothing was published.");
      }

      var activePath = document.Name;
      bool IsActive(string? drawing) => drawing == null || SheetSetCom.SameFile(drawing, activePath);

      // Background publishing reads the drawing from disk: a drawing never saved has nothing there to publish.
      if (wanted.Any(sheet => IsActive(sheet.Drawing)) && (string.IsNullOrWhiteSpace(activePath) || !File.Exists(activePath)))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "This drawing has never been saved, and publishing plots the saved file. Ask the user to save it first. Nothing was published.");
      }

      var others = wanted.Where(sheet => !IsActive(sheet.Drawing)).GroupBy(sheet => Path.GetFullPath(sheet.Drawing!), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(sheets => sheets.Key, sheets => SavedLayouts(sheets.Key, sheets.Select(sheet => sheet.Layout)), StringComparer.OrdinalIgnoreCase);
      var list = new List<Sheet>();
      foreach (var (drawing, name) in wanted)
      {
        list.Add(IsActive(drawing)
          ? Describe(activePath, (Layout)transaction.GetObject(RequirePlottableLayout(LayoutManager.Current, name), OpenMode.ForRead))
          : others[Path.GetFullPath(drawing!)][name]);
      }

      var unsaved = new List<string>();
      if (wanted.Any(sheet => IsActive(sheet.Drawing)) && (Convert.ToInt32(App.GetSystemVariable("DBMOD")) & 1) != 0) unsaved.Add(activePath);
      foreach (Document open in App.DocumentManager)
      {
        if (open == document || !others.ContainsKey(open.Name)) continue;
        dynamic com = DocumentExtension.GetAcadDocument(open);
        if (!(bool)com.Saved) unsaved.Add(open.Name);
      }

      var said = MissingPlotStyles(list);
      said.AddRange(unsaved.Select(path => $"{Path.GetFileName(path)} has changes that aren't saved. Background publishing plots the file as last saved ({File.GetLastWriteTime(path):yyyy-MM-dd HH:mm}), so they aren't in this PDF. To include them, save first (only with the user's OK), then publish again."));
      return (list, said);
    });

    // A PDF left from an earlier run would pass for this one: it goes first (the caller allowed overwriting it).
    if (File.Exists(outputPath))
    {
      bool deleted;
      try
      {
        deleted = FileBoundary.DeleteFileWithinDirectory(Path.GetDirectoryName(outputPath)!, Path.GetFileName(outputPath));
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
      {
        deleted = false;
      }

      if (!deleted)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"The old PDF at {outputPath} couldn't be replaced: close it if it is open in a viewer, then try again. Nothing was published.");
      }
    }

    var sheetList = FileBoundary.WriteTemporaryFile(Encoding.UTF8.GetBytes(SheetList(sheets.Select(sheet => (sheet.Drawing, sheet.Layout)).ToList(), outputPath)), ".dsd");
    var started = DateTime.UtcNow.AddSeconds(-2);
    try
    {
      await RunPublishCommandAsync(sheetList);
      return await WaitForPdfAsync(outputPath, sheets, started, warnings);
    }
    finally
    {
      FileBoundary.DeleteTemporaryFile(sheetList);
    }
  }

  /// <summary>
  /// A warning for each plot style file (.ctb, .stb) a sheet asks for that this PC doesn't have: AutoCAD plots such a sheet
  /// without it and says nothing, so colours and line weights come out wrong.
  /// </summary>
  private static List<string> MissingPlotStyles(IEnumerable<Sheet> sheets)
  {
    var known = PlotSettingsValidator.Current.GetPlotStyleSheetList().Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    return sheets.Where(sheet => sheet.PlotStyle.Length > 0 && !known.Contains(Path.GetFileName(sheet.PlotStyle)))
      .GroupBy(sheet => sheet.PlotStyle, StringComparer.OrdinalIgnoreCase)
      .Select(missing => $"The plot style {missing.Key} isn't on this PC, so {string.Join(", ", missing.Select(sheet => $"'{sheet.Layout}'"))} plotted without it: colours and line weights won't be as meant. Put the file in AutoCAD's Plot Styles folder and publish again.").ToList();
  }

  /// <summary>A layout as a sheet of the drawing at <paramref name="drawing"/>.</summary>
  private static Sheet Describe(string drawing, Layout layout) =>
    new(drawing, layout.LayoutName, layout.CanonicalMediaName ?? string.Empty, (layout.PlotPaperSize.X, layout.PlotPaperSize.Y), ScaleOf(layout), layout.CurrentStyleSheet ?? string.Empty);

  /// <summary>
  /// The named layouts of a drawing that isn't the active one, by the names asked for, read from its saved file (what is
  /// published) without opening it in the editor or changing it. The path goes through FileBoundary; throws
  /// CIVIL3D.OBJECT_NOT_FOUND for a missing drawing or layout and CIVIL3D.INVALID_INPUT for Model.
  /// </summary>
  private static Dictionary<string, Sheet> SavedLayouts(string drawing, IEnumerable<string> names)
  {
    var path = FileBoundary.ResolveReferencePath(drawing, ".dwg");
    using var database = new Database(false, true);
    database.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);
    database.CloseInput(true);
    using var transaction = database.TransactionManager.StartOpenCloseTransaction();
    var layouts = (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead);
    var found = new Dictionary<string, Sheet>();
    foreach (var name in names.Distinct())
    {
      RefuseModel(name);
      if (!layouts.Contains(name))
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Layout '{name}' was not found in {Path.GetFileName(path)}. Nothing was published.");
      }

      found[name] = Describe(path, (Layout)transaction.GetObject(layouts.GetAt(name), OpenMode.ForRead));
    }

    return found;
  }

  /// <summary>
  /// The sheet list AutoCAD's PUBLISH reads: one [DWF6Sheet] per sheet, in order, with its drawing and its own Page Setup
  /// (Setup empty), and a multi-sheet PDF target at <paramref name="outputPath"/>. Sheet names must differ, so drawings of
  /// one name in two folders get a number. PromptForDwfName=FALSE so it asks for no file name, ViewFile=FALSE so no PDF
  /// viewer opens afterwards.
  /// </summary>
  internal static string SheetList(IReadOnlyList<(string Drawing, string Layout)> sheets, string outputPath)
  {
    var text = new StringBuilder();
    void Line(string line) => text.Append(line).Append("\r\n");
    Line("[DWF6Version]");
    Line("Ver=1");
    Line("[DWF6MinorVersion]");
    Line("MinorVer=1");
    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var (drawing, layout) in sheets)
    {
      var name = $"{Path.GetFileNameWithoutExtension(drawing)}-{layout}";
      for (var number = 2; !used.Add(name); number++) name = $"{Path.GetFileNameWithoutExtension(drawing)}-{layout} ({number})";
      Line($"[DWF6Sheet:{name}]");
      Line($"DWG={drawing}");
      Line($"Layout={layout}");
      Line("Setup=");
      Line($"OriginalSheetPath={drawing}");
      Line("Has Plot Port=0");
      Line("Has3DDWF=0");
    }

    Line("[Target]");
    Line($"Type={MultiSheetPdf}");
    Line($"DWF={outputPath}");
    Line($"OUT={Path.GetDirectoryName(outputPath)}{Path.DirectorySeparatorChar}");
    Line("PWD=");
    Line("[PdfOptions]");
    Line("IncludeHyperlinks=TRUE");
    Line("CreateBookmarks=TRUE");
    Line("CaptureFontsInDrawing=TRUE");
    Line("ConvertTextToGeometry=FALSE");
    Line("VectorResolution=1200");
    Line("RasterResolution=400");
    foreach (var section in new[] { "[AutoCAD Block Data]", "[SheetSet Properties]" })
    {
      Line(section);
      if (section == "[SheetSet Properties]")
      {
        Line("IsSheetSet=FALSE");
        Line("IsHomogeneous=FALSE");
        Line("SheetSet Name=");
      }

      Line("NoOfCopies=1");
      Line("PlotStampOn=FALSE");
      Line("ViewFile=FALSE");
      Line("JobID=0");
      Line("SelectionSetName=");
      Line("AcadProfile=");
      Line("CategoryName=");
      Line("LogFilePath=");
      Line("IncludeLayer=FALSE");
      Line("LineMerge=FALSE");
      Line("CurrentPrecision=");
      Line("PromptForDwfName=FALSE");
      Line("PwdProtectPublishedDWF=FALSE");
      Line("PromptForPwd=FALSE");
      Line("RepublishingMarkups=FALSE");
      Line("PublishSheetSetMetadata=FALSE");
      Line("PublishSheetMetadata=FALSE");
      Line("3DDWFOptions=0 0");
    }

    return text.ToString();
  }

  /// <summary>
  /// Runs -PUBLISH on <paramref name="sheetList"/> in command context through the host gate, keeping nothing (no
  /// transaction: plotting needs none), with BACKGROUNDPLOT at publish-in-background and FILEDIA 0 so the sheet list is
  /// taken from the command line; both go back as soon as the command returns (the job is queued by then). Throws
  /// CIVIL3D.HOST_BUSY when a plot is already running and CIVIL3D.COMMAND_FAILED when the command is left waiting at
  /// a prompt (the user presses Esc).
  /// </summary>
  private static Task RunPublishCommandAsync(string sheetList) =>
    CivilExecution.ExecuteKeepingNothingAsync<object?>(async () =>
    {
      var (document, _) = CivilExecution.GetVerifiedActiveDocuments();
      if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
      {
        throw new JsonRpcDispatchException("CIVIL3D.HOST_BUSY", "Civil 3D is already plotting or publishing. Try again when that finishes. Nothing was published.");
      }

      PluginRuntime.SetOperationStage("starting the batch plot (PUBLISH)");
      // A plot marks the drawing modified though nothing changed (seen live 2026-12-14 with -PLOT); put it back.
      var markGuard = ModifiedMarkGuard.Remember(document.Database);
      var previousBackground = App.GetSystemVariable("BACKGROUNDPLOT");
      var previousFileDialogs = App.GetSystemVariable("FILEDIA");
      try
      {
        App.SetSystemVariable("BACKGROUNDPLOT", PublishInBackground);
        App.SetSystemVariable("FILEDIA", (short)0);
        await document.Editor.CommandAsync("_.-PUBLISH", sheetList);
      }
      catch (System.Exception exception)
      {
        throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"AutoCAD's -PUBLISH failed: {exception.Message}. Nothing was published.");
      }
      finally
      {
        App.SetSystemVariable("BACKGROUNDPLOT", previousBackground);
        App.SetSystemVariable("FILEDIA", previousFileDialogs);
        markGuard.RestoreIfNothingKept();
      }

      if (ScriptCommands.StillRunningCommands() is { Count: > 0 } running)
      {
        throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED",
          $"AutoCAD's -PUBLISH stopped at a prompt ({string.Join(" | ", CommandLineMonitor.LastLines(3))}) and is still waiting ({string.Join(", ", running)}). Ask the user to press Esc in Civil 3D. Nothing may have been published.");
      }

      return null;
    });

  /// <summary>
  /// Waits (off AutoCAD's main thread, outside the host gate, so Civil 3D and other requests carry on) until the
  /// background job has written the PDF: a file newer than <paramref name="started"/> that nothing holds open and
  /// whose page count is the sheets', or whose size stopped changing (for 2 s when its pages can't be counted, for 10 s
  /// when there are fewer: a sheet that failed used to read as "still publishing" forever). Then checks it
  /// (<see cref="Check"/>). After <see cref="FinishWait"/> it answers with Finished false instead of failing.
  /// </summary>
  private static async Task<Result> WaitForPdfAsync(string outputPath, IReadOnlyList<Sheet> sheets, DateTime started, List<string> warnings)
  {
    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    var deadline = DateTime.UtcNow + FinishWait;
    long lastSize = -1;
    var stableChecks = 0;
    while (DateTime.UtcNow < deadline)
    {
      PluginRuntime.SetOperationStage("waiting for the background batch plot to finish the PDF");
      await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation);
      var file = new FileInfo(outputPath);
      if (!file.Exists || file.LastWriteTimeUtc < started || file.Length == 0 || IsHeldOpen(outputPath)) continue;
      var pageCount = ReadPdfPageSizes(outputPath)?.Count;
      stableChecks = file.Length == lastSize ? stableChecks + 1 : 0;
      lastSize = file.Length;
      if (pageCount == sheets.Count || stableChecks >= (pageCount == null ? 4 : 20))
      {
        return Check(outputPath, sheets, warnings);
      }
    }

    var pending = sheets.Select(sheet => new Dictionary<string, object?> { ["layout"] = sheet.Layout, ["paper"] = sheet.Paper, ["plotScale"] = sheet.Scale.Text }).ToList();
    return new Result(0, pending, warnings, false,
      $"AutoCAD is still publishing in the background; the PDF will be at {outputPath} when it finishes (Civil 3D shows a 'Plot and Publish Job Complete' notice). Check the file later; don't publish the same sheets again meanwhile.");
  }

  /// <summary>Whether another program still holds <paramref name="path"/> open (the background job writing it).</summary>
  private static bool IsHeldOpen(string path)
  {
    try
    {
      using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
      return false;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      return true;
    }
  }

  /// <summary>
  /// Reads the finished PDF back: each page's size against its sheet's paper, the page count, empty pages, and the
  /// plot scale of sheets that aren't full size (from their Page Setup). Problems are warnings, not errors: the PDF
  /// exists and the user decides.
  /// </summary>
  private static Result Check(string outputPath, IReadOnlyList<Sheet> sheets, List<string> warnings)
  {
    var pages = new List<Dictionary<string, object?>>();
    foreach (var sheet in sheets)
    {
      pages.Add(new Dictionary<string, object?> { ["layout"] = sheet.Layout, ["paper"] = sheet.Paper, ["plotScale"] = sheet.Scale.Text, ["plotStyle"] = sheet.PlotStyle.Length > 0 ? sheet.PlotStyle : null });
      // The layout's own plot scale is used: a sheet set to Fit to paper, or one not at 1:1, isn't full size, so its
      // scale bars are off (2026-12-10).
      if (sheet.Scale.FitToPaper)
      {
        warnings.Add($"Layout '{sheet.Layout}' is set to Fit to paper in its Page Setup, so scale bars and drawing scales on it may not measure true. Set its plot scale to 1:1 for a full-size sheet.");
      }
      else if (sheet.Scale.Ratio is { } ratio && Math.Abs(ratio - 1) > 1e-6)
      {
        warnings.Add($"Layout '{sheet.Layout}' plots at {sheet.Scale.Text} (its Page Setup), not full size: scale bars and drawing scales on it don't measure true unless that is meant (a half-size set).");
      }
    }

    // Read back: each page's real size in the file, against the sheet's paper (2026-12-10). A PDF whose pages can't be
    // read (compressed object streams) isn't checked, and the answer says so.
    var pdfPages = ReadPdfPageSizes(outputPath);
    if (pdfPages == null)
    {
      warnings.Add("The page sizes couldn't be read back from the PDF, so they weren't checked: open it and check the sheets.");
    }
    else if (pdfPages.Count != sheets.Count)
    {
      // AutoCAD leaves out a layout with no printer and paper in its Page Setup and says nothing (seen live 2026-12-29).
      var noPaper = sheets.Where(sheet => string.IsNullOrWhiteSpace(sheet.Paper)).Select(sheet => $"'{sheet.Layout}' of {Path.GetFileName(sheet.Drawing)}").ToList();
      warnings.Add($"The PDF has {pdfPages.Count} page(s), not the {sheets.Count} sheet(s) asked for. "
        + (noPaper.Count > 0
          ? $"No printer or paper is set in the Page Setup of layout {string.Join(", ", noPaper)}, and AutoCAD leaves such a layout out: set it there, save, and publish again."
          : "Open it and check which are missing (a layout made since the last save isn't in the saved file that was plotted)."));
    }
    else
    {
      for (var index = 0; index < pdfPages.Count; index++)
      {
        var (width, height) = pdfPages[index];
        pages[index]["pdfPageInches"] = $"{width / 72:0.00} x {height / 72:0.00}";
        var expected = sheets[index].SizeMm;
        if (expected.Width > 0 && expected.Height > 0 && !SameSize((width * 25.4 / 72, height * 25.4 / 72), expected))
        {
          warnings.Add($"Page {index + 1} ({sheets[index].Layout}) is {width / 72:0.00} x {height / 72:0.00} in in the PDF, not the size of its paper '{sheets[index].Paper}': open it and check.");
        }
      }
    }

    // An empty page (a viewport that shows nothing, every layer frozen or off, the wrong view) looks published but
    // isn't a sheet: say which (idea from solomonkalema/civil3d-vehicle-tracking-mcp, ideas only; 2026-12-10).
    if (ReadPdfPageContentBytes(outputPath) is { } contentBytes && contentBytes.Count == sheets.Count)
    {
      for (var index = 0; index < contentBytes.Count; index++)
      {
        if (contentBytes[index] is { } bytes && bytes < EmptyPageBytes)
        {
          pages[index]["empty"] = true;
          warnings.Add($"Page {index + 1} ({sheets[index].Layout}) came out empty ({bytes} bytes of drawing): check its viewport (view, scale, frozen or off layers) and that the layout has something on it.");
        }
      }
    }

    return new Result(new FileInfo(outputPath).Length, pages, warnings, true, null, pdfPages?.Count);
  }

  /// <summary>A layout's plot scale from its Page Setup: Fit to paper, or paper units per drawing unit (1 is 1:1).</summary>
  internal sealed record PlotScale(bool FitToPaper, double? Ratio, string Text);

  /// <summary>The layout's plot scale: "fit to paper", or "1:1" / "1:2" / "2:1" with the paper units (inches or mm).</summary>
  internal static PlotScale ScaleOf(PlotSettings settings)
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
  /// The page sizes (points, width x height) of a PDF, in the order its page objects appear; a page without its own
  /// MediaBox takes its page tree's. Null when no page object can be read, e.g. a PDF with compressed object streams.
  /// Reads only; a plain text scan, not a PDF library.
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
      // Shared read: AutoCAD can still hold the file it just wrote (a plain read failed, seen live 2026-12-10).
      using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      using var buffer = new MemoryStream();
      stream.CopyTo(buffer);
      return Encoding.Latin1.GetString(buffer.ToArray());
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static void RefuseModel(string layoutName)
  {
    if (string.Equals(layoutName, "Model", StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Publish plots layout tabs, not Model. Name a layout, with a viewport on it. Nothing was published.");
    }
  }

  /// <summary>The layout's id; CIVIL3D.INVALID_INPUT for Model, CIVIL3D.OBJECT_NOT_FOUND for a name that isn't a
  /// layout tab.</summary>
  private static ObjectId RequirePlottableLayout(LayoutManager manager, string layoutName)
  {
    RefuseModel(layoutName);
    var layoutId = manager.GetLayoutId(layoutName);
    if (layoutId.IsNull)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Layout '{layoutName}' was not found. Nothing was published.");
    }

    return layoutId;
  }
}
