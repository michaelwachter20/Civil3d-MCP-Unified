// Plan production handlers for civil3d_plan_production (src/tools/domains/planProductionDomain.ts): sheet set files,
// layout viewports and PDF publishing.
// JSON-RPC methods: listSheetSets, getSheetSetInfo, getSheetProperties, createSheetSet, addSheet (sheet set .dst files
// through SheetSetCom, run with CivilExecution.OnActiveDocumentAsync: main thread, host gate, no transaction, no
// drawing change; the two that write the .dst ask AiPermissions themselves, since only WriteAsync does it for them);
// createSheetView, setSheetViewScale (CivilExecution.WriteAsync: command context, document lock, one
// transaction, one undo step; a scale of 0 or less, or an unclear viewport, is refused); publishSheetPdf, exportSheetSet (WriteAsync around PdfPublisher; also reached through
// the publish_sheet_pdf job and WorkflowCommands); setSheetTitleBlock, createPlanProfileSheet,
// updatePlanProfileSheetAlignment (always refused with CIVIL3D.API_ERROR: no API for them; nothing changes);
// listViewFrames (CivilExecution.ReadAsync: view frame groups, frames, match lines and their coverage).
// Paths: .dst and .pdf outputs, and an existing .dst that addSheet changes, through FileBoundary.ResolveExportPath;
// existing .dst files that are only read through ResolveImportPath.
using System.Collections;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for Plan Production / Sheets MCP tools.
///
/// A sheet set is a .dst file, not an object in the drawing, so everything about one goes through SheetSetCom. Sheets
/// made by Create View Frames are ordinary layouts; their view frames are in the drawing and keep the alignment they
/// were made from.
///
/// PDF publishing uses Autodesk.AutoCAD.PlottingServices (PlotInfo, PlotEngine,
/// PlotSettings) which is available in all AutoCAD-platform products.
/// </summary>
public static class PlanProductionCommands
{
  // -------------------------------------------------------------------------
  // listSheetSets
  // -------------------------------------------------------------------------

  /// <summary>
  /// The .dst files beside the active drawing and one folder up, where a sheet set usually sits. A sheet set isn't
  /// tied to a drawing, so there is no asking Civil 3D which ones belong to this job.
  /// listSheetSets (no parameters, reads only): returns searched (the folders; none for an unsaved drawing) and
  /// sheetSets (name, path, description, sheetCount, or path and error for a file SheetSetCom can't open).
  /// </summary>
  public static Task<object?> ListSheetSetsAsync()
  {
    return CivilExecution.OnActiveDocumentAsync<object?>(doc =>
    {
      var folders = new List<string>();
      if (Path.IsPathRooted(doc.Name))
      {
        var folder = Path.GetDirectoryName(doc.Name)!;
        folders.Add(folder);
        if (Path.GetDirectoryName(folder) is { } parent) folders.Add(parent);
      }

      var sheetSets = new List<object?>();
      foreach (var file in folders.SelectMany(folder => Directory.GetFiles(folder, "*.dst")))
      {
        try
        {
          var info = SheetSetCom.Read(file);
          sheetSets.Add(new Dictionary<string, object?>
          {
            ["name"] = info["name"],
            ["path"] = file,
            ["description"] = info["description"],
            ["sheetCount"] = ((System.Collections.ICollection)info["sheets"]!).Count,
          });
        }
        catch (System.Runtime.InteropServices.COMException exception)
        {
          sheetSets.Add(new Dictionary<string, object?> { ["path"] = file, ["error"] = exception.Message });
        }
      }

      return new Dictionary<string, object?> { ["searched"] = folders, ["sheetSets"] = sheetSets };
    });
  }

  // -------------------------------------------------------------------------
  // getSheetSetInfo
  // -------------------------------------------------------------------------

  /// <summary>getSheetSetInfo (reads only): the sheet set in the .dst file <c>name</c> (required: a path, inside the
  /// import roots) as SheetSetCom.Read returns it (name, description, sheets). Throws CIVIL3D.INVALID_INPUT when the
  /// name isn't a .dst path, and FileBoundary's errors.</summary>
  public static Task<object?> GetSheetSetInfoAsync(JsonObject? parameters)
  {
    var path = SheetSetFile(PluginRuntime.GetRequiredString(parameters, "name"));
    return CivilExecution.OnActiveDocumentAsync<object?>(_ => SheetSetCom.Read(path));
  }

  // -------------------------------------------------------------------------
  // createSheetSet
  // -------------------------------------------------------------------------

  /// <summary>
  /// A new sheet set file (.dst) at <c>outputPath</c>, with a sheet for each of <c>layoutNames</c> of the active drawing,
  /// which must be saved, since a sheet is a reference to a layout in a file.
  /// createSheetSet: <c>name</c> and <c>outputPath</c> (.dst, export roots) required; <c>description</c>,
  /// <c>layoutNames</c> and <c>overwrite</c> (default false) optional. Writes the file; the drawing is not changed.
  /// Throws CIVIL3D.INVALID_INPUT for an unsaved drawing or one with unsaved changes (when layouts are named; checked
  /// before the file is written), CIVIL3D.OBJECT_NOT_FOUND for a missing layout, CIVIL3D.CONFLICT for a set open in
  /// Sheet Set Manager, CIVIL3D.PERMISSION_DENIED at Read only, and FileBoundary's errors (an existing file without
  /// overwrite included).
  /// </summary>
  public static Task<object?> CreateSheetSetAsync(JsonObject? parameters)
  {
    AiPermissions.RequireDrawingWrite(); // a sheet set is a project file: Read only covers it too
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var outputPath = FileBoundary.ResolveExportPath(PluginRuntime.GetRequiredString(parameters, "outputPath"), overwrite, ".dst");
    FileBoundary.RequireExistingFolder(outputPath);
    var layoutNames = (PluginRuntime.GetParameter(parameters, "layoutNames") as JsonArray)?
      .Select(node => node?.GetValue<string>())
      .Where(layout => !string.IsNullOrWhiteSpace(layout))
      .Select(layout => layout!)
      .ToList() ?? [];

    return CivilExecution.OnActiveDocumentAsync<object?>(doc =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      RequireSheetLayouts(doc, layoutNames);
      // 2026-12-03 review: sheets are read from the saved file, so a layout made since the last save failed only after
      // CreateDatabase had already written (or overwritten) the .dst. Refused before anything is written.
      if (layoutNames.Count > 0 && WriteSafety.HasUnsavedContent())
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "The drawing has unsaved changes, and a sheet points at a layout in the saved file. Save the drawing first (ask the user), then create the sheet set. Nothing was written.");
      }

      return SheetSetCom.Create(outputPath, name, description, doc.Name, layoutNames, overwrite);
    });
  }

  // -------------------------------------------------------------------------
  // addSheet
  // -------------------------------------------------------------------------

  /// <summary>
  /// Adds layout <c>layoutName</c> of the active drawing (default: the one named <c>sheetName</c>) to the sheet set file
  /// <c>sheetSetName</c>, numbered <c>sheetNumber</c> or after the last sheet.
  /// addSheet: <c>sheetSetName</c> (.dst path) and <c>sheetName</c> required. Changes the .dst file, so it is resolved
  /// for writing (<see cref="SheetSetFileToChange"/>: export roots, must already exist), not the drawing. Same errors as
  /// createSheetSet, plus CIVIL3D.OBJECT_NOT_FOUND for a sheet set file that doesn't exist.
  /// </summary>
  public static Task<object?> AddSheetAsync(JsonObject? parameters)
  {
    AiPermissions.RequireDrawingWrite(); // a sheet set is a project file: Read only covers it too
    var sheetSetPath = SheetSetFileToChange(PluginRuntime.GetRequiredString(parameters, "sheetSetName"));
    var sheetName = PluginRuntime.GetRequiredString(parameters, "sheetName");
    var sheetNumber = PluginRuntime.GetOptionalString(parameters, "sheetNumber");
    var layoutName = PluginRuntime.GetOptionalString(parameters, "layoutName") ?? sheetName;

    return CivilExecution.OnActiveDocumentAsync<object?>(doc =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      RequireSheetLayouts(doc, [layoutName]);
      return SheetSetCom.AddSheet(sheetSetPath, sheetName, sheetNumber, doc.Name, layoutName);
    });
  }

  /// <summary>A .dst path, checked. A sheet set is a file: the name of one means nothing without where it is.
  /// CIVIL3D.INVALID_INPUT when it doesn't end in .dst; otherwise FileBoundary.ResolveImportPath (file must exist inside
  /// the import roots).</summary>
  private static string SheetSetFile(string sheetSetName)
  {
    RequireDstName(sheetSetName);
    return FileBoundary.ResolveImportPath(sheetSetName, ".dst");
  }

  /// <summary>An existing .dst path that is about to be changed: resolved like an output (FileBoundary.ResolveExportPath,
  /// so inside the export roots and never in the shared knowledge folder; overwriting is the point) and required to
  /// exist. CIVIL3D.INVALID_INPUT when it doesn't end in .dst, CIVIL3D.OBJECT_NOT_FOUND when there is no such file.</summary>
  private static string SheetSetFileToChange(string sheetSetName)
  {
    RequireDstName(sheetSetName);
    var path = FileBoundary.ResolveExportPath(sheetSetName, overwrite: true, ".dst");
    if (!File.Exists(path))
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
        $"Sheet set file was not found: {path}. Make it with sheet_set_create first.");
    }

    return path;
  }

  /// <summary>CIVIL3D.INVALID_INPUT unless the name is a .dst path: a sheet set is a file, and its name means nothing
  /// without where it is.</summary>
  private static void RequireDstName(string sheetSetName)
  {
    if (!sheetSetName.EndsWith(".dst", StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"'{sheetSetName}' isn't a sheet set file: give the path of the .dst, as sheet_set_create returned it.");
    }
  }

  /// <summary>
  /// Checks before the library is asked, since its own answer is a bare 0x80040211, with an empty sheet set left behind.
  /// A sheet is a paper layout in a saved file, so model space and an unsaved drawing can't be one.
  /// </summary>
  private static void RequireSheetLayouts(Document doc, IReadOnlyCollection<string> layoutNames)
  {
    if (layoutNames.Count == 0)
    {
      return;
    }

    if (!Path.IsPathRooted(doc.Name))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Save the drawing first: a sheet refers to a layout in a saved file.");
    }

    using var transaction = doc.Database.TransactionManager.StartOpenCloseTransaction();
    var layouts = (DBDictionary)transaction.GetObject(doc.Database.LayoutDictionaryId, OpenMode.ForRead);
    var usable = layouts.Cast<System.Collections.DictionaryEntry>().Select(entry => (string)entry.Key)
      .Where(name => !string.Equals(name, "Model", StringComparison.OrdinalIgnoreCase))
      .ToList();
    var missing = layoutNames.Where(layout => !usable.Contains(layout, StringComparer.OrdinalIgnoreCase)).ToList();
    if (missing.Count > 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
        $"No layout named {string.Join(", ", missing.Select(layout => $"'{layout}'"))}. This drawing has: {string.Join(", ", usable)}.");
    }
  }

  // -------------------------------------------------------------------------
  // getSheetProperties
  // -------------------------------------------------------------------------

  /// <summary>getSheetProperties (reads only): one sheet of the .dst file <c>sheetSetName</c>, found by
  /// <c>sheetName</c> matching its name or number (both required). Returns name, number, title, layout, drawing and
  /// doNotPlot. Throws CIVIL3D.OBJECT_NOT_FOUND listing the sheets when none matches.</summary>
  public static Task<object?> GetSheetPropertiesAsync(JsonObject? parameters)
  {
    var path = SheetSetFile(PluginRuntime.GetRequiredString(parameters, "sheetSetName"));
    var sheetName = PluginRuntime.GetRequiredString(parameters, "sheetName");

    return CivilExecution.OnActiveDocumentAsync<object?>(_ =>
    {
      var sheets = SheetSetCom.Sheets(path);
      var sheet = sheets.FirstOrDefault(item => string.Equals(item.Name, sheetName, StringComparison.OrdinalIgnoreCase)
          || string.Equals(item.Number, sheetName, StringComparison.OrdinalIgnoreCase))
        ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
          $"No sheet '{sheetName}' in this set. It has: {string.Join(", ", sheets.Select(item => item.Name))}.");

      return new Dictionary<string, object?>
      {
        ["name"] = sheet.Name,
        ["number"] = sheet.Number,
        ["title"] = sheet.Title,
        ["layout"] = sheet.Layout,
        ["drawing"] = sheet.Drawing,
        ["doNotPlot"] = sheet.DoNotPlot,
      };
    });
  }

  // -------------------------------------------------------------------------
  // setSheetTitleBlock
  // -------------------------------------------------------------------------

  /// <summary>setSheetTitleBlock: reads <c>sheetName</c> (required) and always throws CIVIL3D.API_ERROR: a title
  /// block is a block on the layout, not a sheet setting. Nothing changes.</summary>
  public static Task<object?> SetSheetTitleBlockAsync(JsonObject? parameters)
  {
    _ = PluginRuntime.GetRequiredString(parameters, "sheetName");
    throw new JsonRpcDispatchException(
      "CIVIL3D.API_ERROR",
      "A sheet has no title block setting: the title block is a block on the sheet's layout. Insert or swap it on the layout. Nothing was changed.");
  }

  // -------------------------------------------------------------------------
  // createPlanProfileSheet
  // -------------------------------------------------------------------------

  /// <summary>createPlanProfileSheet: reads <c>sheetSetName</c> and <c>alignmentName</c> (required) and always throws
  /// CIVIL3D.API_ERROR: there is no documented API to make plan/profile sheets. Nothing is created.</summary>
  public static Task<object?> CreatePlanProfileSheetAsync(JsonObject? parameters)
  {
    _ = PluginRuntime.GetRequiredString(parameters, "sheetSetName");
    _ = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    throw new JsonRpcDispatchException(
      "CIVIL3D.API_ERROR",
      "Civil 3D does not document a managed plan/profile sheet factory. No sheet, view frame, or placeholder layout was created.");
  }

  // -------------------------------------------------------------------------
  // updatePlanProfileSheetAlignment
  // -------------------------------------------------------------------------

  /// <summary>updatePlanProfileSheetAlignment: reads <c>alignmentName</c> (required) and always throws
  /// CIVIL3D.API_ERROR: a view frame's alignment is read-only. Nothing changes.</summary>
  public static Task<object?> UpdatePlanProfileSheetAlignmentAsync(JsonObject? parameters)
  {
    _ = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    throw new JsonRpcDispatchException(
      "CIVIL3D.API_ERROR",
      "A view frame's alignment can't be changed once it's made (ViewFrame.AlignmentId is read-only). Make new view frames with Create View Frames. Nothing was changed.");
  }

  // -------------------------------------------------------------------------
  // listViewFrames
  // -------------------------------------------------------------------------

  /// <summary>
  /// The drawing's view frames (idea from the 2026-12-10 reviews): each view frame group with its alignment, its frames
  /// in station order (name, start and end station, sheet and sheet set it was made for) and its match lines (number,
  /// station), plus a coverage check: gaps between frames, and the alignment's ends left outside every frame. Civil 3D
  /// has no API to create view frames (only the Create View Frames wizard), so this only reads. <c>alignmentName</c>
  /// keeps the groups of that alignment. Read only.
  /// </summary>
  public static Task<object?> ListViewFramesAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetOptionalString(parameters, "alignmentName");
    const double tolerance = 0.01;
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groups = new List<Dictionary<string, object?>>();
      foreach (ObjectId groupId in civilDoc.GetViewFrameGroupIds())
      {
        var group = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.ViewFrameGroup>(transaction, groupId, OpenMode.ForRead);
        var frames = group.GetViewFrameIds().Cast<ObjectId>()
          .Select(id => CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.ViewFrame>(transaction, id, OpenMode.ForRead))
          .OrderBy(frame => frame.StartStation).ToList();
        var alignment = frames.Select(frame => frame.AlignmentId).FirstOrDefault(id => !id.IsNull) is { IsNull: false } alignmentId
          ? CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Alignment>(transaction, alignmentId, OpenMode.ForRead)
          : null;
        if (!string.IsNullOrWhiteSpace(alignmentName) && !string.Equals(alignment?.Name, alignmentName, StringComparison.OrdinalIgnoreCase)) continue;

        var problems = new List<string>();
        for (var index = 1; index < frames.Count; index++)
        {
          if (frames[index].StartStation > frames[index - 1].EndStation + tolerance)
          {
            problems.Add($"gap from {frames[index - 1].EndStation:0.##} to {frames[index].StartStation:0.##} between '{frames[index - 1].Name}' and '{frames[index].Name}'");
          }
        }

        if (alignment != null && frames.Count > 0)
        {
          if (frames[0].StartStation > alignment.StartingStation + tolerance)
            problems.Add($"the alignment's start ({alignment.StartingStation:0.##} to {frames[0].StartStation:0.##}) is in no frame");
          if (frames[^1].EndStation < alignment.EndingStation - tolerance)
            problems.Add($"the alignment's end ({frames[^1].EndStation:0.##} to {alignment.EndingStation:0.##}) is in no frame");
        }

        var matchLines = group.GetMatchLineIds().Cast<ObjectId>()
          .Select(id => CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.MatchLine>(transaction, id, OpenMode.ForRead))
          .OrderBy(line => line.Station)
          .Select(line => new Dictionary<string, object?> { ["number"] = line.Number, ["station"] = Math.Round(line.Station, 4), ["name"] = line.Name })
          .ToList();

        groups.Add(new Dictionary<string, object?>
        {
          ["name"] = group.Name,
          ["alignment"] = alignment?.Name,
          ["frames"] = frames.Select(frame => new Dictionary<string, object?>
          {
            ["name"] = frame.Name,
            ["startStation"] = Math.Round(frame.StartStation, 4),
            ["endStation"] = Math.Round(frame.EndStation, 4),
            ["sheet"] = string.IsNullOrEmpty(frame.Sheet) ? null : frame.Sheet,
            ["sheetSet"] = string.IsNullOrEmpty(frame.SheetSet) ? null : frame.SheetSet,
          }).ToList(),
          ["matchLines"] = matchLines,
          ["coverage"] = problems.Count == 0 ? "continuous" : "has gaps",
          ["problems"] = problems.Count > 0 ? problems : null,
        });
      }

      return new Dictionary<string, object?>
      {
        ["viewFrameGroups"] = groups,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = groups.Count == 0
          ? "No view frames" + (string.IsNullOrWhiteSpace(alignmentName) ? "" : $" for alignment '{alignmentName}'") + ". Civil 3D makes them only with its Create View Frames wizard (no API)."
          : "Civil 3D makes and changes view frames only with its Create View Frames wizard (no API); this only reads them.",
      };
    });
  }

  // -------------------------------------------------------------------------
  // createSheetView
  // -------------------------------------------------------------------------
  /// <summary>
  /// createSheetView (changes the drawing, one undo step): adds a viewport to layout <c>layoutName</c> (required) at
  /// <c>centerX</c>/<c>centerY</c> (paper units, default the middle of the sheet: 0,0 is the corner of the printable area,
  /// where three quarters of the viewport didn't plot, review of lianzheduohuanxi/acad-mcp-loop 2026-12-10), <c>width</c>
  /// x <c>height</c> (default 8 x 6 on an inch
  /// sheet, 200 x 150 on a millimetre one), aimed at the middle of the model extents. <c>scale</c> (optional) is the
  /// scale as people say it (<see cref="ViewportScale"/>: 40 for 1"=40' on an inch sheet of a feet drawing, 500 for
  /// 1:500 otherwise); without it the whole model fits. <c>viewName</c> (optional) recentres it on a named view
  /// and is ignored when there is no such view. With <c>alignmentName</c> it is centred instead on <c>station</c>
  /// (default the middle) of that alignment and, unless <c>rotateToAlignment</c> is false, twisted so the alignment
  /// runs left to right there; without a scale the alignment's length fits across. The viewport is turned on even
  /// when its layout isn't the current tab (TurnViewportOn), and locked, so a zoom inside it can't change its scale.
  /// Returns handle, layoutName, center, scale, created, on, locked, alongAlignment (station, point, twistDegrees) and a
  /// warning when it runs off the sheet. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown layout or
  /// alignment and CIVIL3D.INVALID_INPUT for Model, a scale of 0 or less or a station off the alignment.
  /// </summary>
  public static Task<object?> CreateSheetViewAsync(JsonObject? parameters)
  {
    var layoutName = PluginRuntime.GetRequiredString(parameters, "layoutName");
    var viewName = PluginRuntime.GetOptionalString(parameters, "viewName");
    var centerX = PluginRuntime.GetOptionalDouble(parameters, "centerX");
    var centerY = PluginRuntime.GetOptionalDouble(parameters, "centerY");
    var widthGiven = PluginRuntime.GetOptionalDouble(parameters, "width");
    var heightGiven = PluginRuntime.GetOptionalDouble(parameters, "height");
    var scale = PluginRuntime.GetOptionalDouble(parameters, "scale");
    var alignmentName = PluginRuntime.GetOptionalString(parameters, "alignmentName");
    var station = PluginRuntime.GetOptionalDouble(parameters, "station");
    var rotateToAlignment = PluginRuntime.GetOptionalBool(parameters, "rotateToAlignment") ?? true;
    if (scale.HasValue)
    {
      RequireScale(scale.Value);
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var layout = FindLayoutByName(database, transaction, layoutName);
      if (layout.ModelType)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "A viewport goes on a layout tab, not on Model.");
      }

      // The default size is in the sheet's own units: 8 x 6 was 8 x 6 millimetres on a metric sheet.
      var millimetreSheet = layout.PlotPaperUnits == PlotPaperUnit.Millimeters;
      var viewport = new Viewport
      {
        CenterPoint = new Point3d(centerX ?? 0.0, centerY ?? 0.0, 0),
        Width = widthGiven ?? (millimetreSheet ? 200.0 : 8.0),
        Height = heightGiven ?? (millimetreSheet ? 150.0 : 6.0),
      };

      (double CustomScale, string Means)? scaleSet = null;
      string? annotationScale = null;
      if (scale.HasValue)
      {
        scaleSet = ViewportScale(CivilObjectUtils.UnitsName(database), layout.PlotPaperUnits, scale.Value);
        viewport.CustomScale = scaleSet.Value.CustomScale;
      }

      var layoutBlock = (BlockTableRecord)transaction.GetObject(layout.BlockTableRecordId, OpenMode.ForWrite);
      EnsureLayoutInitialized(layout, layoutBlock);

      // The sheet in paper units (the layout's limits: paper size, offset by the printer margins). Without a given
      // centre the viewport goes in its middle; one that runs off it is said.
      var sheet = layout.Limits;
      var sheetKnown = sheet.MaxPoint.X - sheet.MinPoint.X > 0 && sheet.MaxPoint.Y - sheet.MinPoint.Y > 0;
      if (sheetKnown)
      {
        viewport.CenterPoint = new Point3d(
          centerX ?? (sheet.MinPoint.X + sheet.MaxPoint.X) / 2,
          centerY ?? (sheet.MinPoint.Y + sheet.MaxPoint.Y) / 2,
          0);
      }

      var offSheet = sheetKnown && PaperMath.RunsOff(
        (viewport.CenterPoint.X, viewport.CenterPoint.Y, viewport.Width, viewport.Height),
        (sheet.MinPoint.X, sheet.MinPoint.Y, sheet.MaxPoint.X, sheet.MaxPoint.Y));

      layoutBlock.AppendEntity(viewport);
      transaction.AddNewlyCreatedDBObject(viewport, true);
      // Once it is in the drawing: set on a viewport not yet added, the annotation scale was refused (eInvalidInput,
      // seen live 2026-12-10), so a new sheet view kept 1" = 1'.
      if (scaleSet.HasValue)
      {
        annotationScale = SetAnnotationScale(database, viewport, scaleSet.Value.CustomScale, scaleSet.Value.Means);
      }

      Dictionary<string, object?>? along = null;
      if (!string.IsNullOrWhiteSpace(alignmentName))
      {
        // Centred on a station of the alignment and twisted so the alignment runs left to right there. The view is
        // aimed by its target (WCS) with the centre at the target, because a twisted view's ViewCenter is in DCS.
        var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName!);
        var at = station ?? (alignment.StartingStation + alignment.EndingStation) / 2;
        AlignmentCommands.RequireStation(alignment, at);
        double px = 0, py = 0, bx = 0, by = 0, ax = 0, ay = 0;
        alignment.PointLocation(at, 0, ref px, ref py);
        var back = Math.Max(alignment.StartingStation, at - 0.5);
        var ahead = Math.Min(alignment.EndingStation, at + 0.5);
        alignment.PointLocation(back, 0, ref bx, ref by);
        alignment.PointLocation(ahead, 0, ref ax, ref ay);
        var direction = Math.Atan2(ay - by, ax - bx);
        var twist = rotateToAlignment ? (2 * Math.PI - direction) % (2 * Math.PI) : 0.0;

        viewport.ViewTarget = new Point3d(px, py, 0);
        viewport.ViewCenter = new Point2d(0, 0);
        viewport.TwistAngle = twist;
        if (!scale.HasValue)
        {
          viewport.ViewHeight = Math.Max(alignment.Length * 1.05 * viewport.Height / viewport.Width, 1e-6);
        }

        along = new Dictionary<string, object?>
        {
          ["alignmentName"] = alignment.Name,
          ["station"] = at,
          ["x"] = px,
          ["y"] = py,
          ["twistDegrees"] = twist * 180 / Math.PI,
        };
      }
      // A new viewport looks at the origin, which shows nothing on a job in state plane coordinates: aim it at the
      // drawing. With no scale asked for, the whole of it fits.
      else if (CivilObjectUtils.ModelExtents(database, transaction) is Extents3d model)
      {
        var modelWidth = model.MaxPoint.X - model.MinPoint.X;
        var modelHeight = model.MaxPoint.Y - model.MinPoint.Y;
        viewport.ViewCenter = new Point2d(model.MinPoint.X + modelWidth / 2, model.MinPoint.Y + modelHeight / 2);
        if (!scale.HasValue)
        {
          viewport.ViewHeight = Math.Max(modelHeight, modelWidth * viewport.Height / viewport.Width) * 1.05;
        }
      }

      // If a named view is requested, set it on the viewport
      var viewApplied = false;
      if (!string.IsNullOrWhiteSpace(viewName) && along == null)
      {
        viewApplied = TryApplyNamedViewToViewport(database, transaction, viewport, viewName!);
        // The named view sets the view height, which changes the scale: the scale asked for wins again, centred on
        // the view (the answer reported a scale the viewport no longer had; plugin audit 2026-12-10).
        if (scaleSet.HasValue) viewport.CustomScale = scaleSet.Value.CustomScale;
      }

      // Turned on last, once its scale and view are all set: turning it on can open its layout for a moment. Then
      // locked: a mouse-wheel zoom inside an unlocked viewport changes its scale (review of Lisson87/Civil3D-mcp).
      var turnedOn = TurnViewportOn(viewport, layout.LayoutName);
      viewport.Locked = true;

      var warnings = new List<string>();
      if (!turnedOn) warnings.Add($"The viewport was made but Civil 3D wouldn't turn it on; open layout '{layoutName}' and turn it on (Properties > On).");
      if (!string.IsNullOrWhiteSpace(viewName) && !viewApplied)
      {
        warnings.Add(along != null
          ? $"The named view '{viewName}' wasn't used: alignmentName decides what the viewport shows."
          : $"There is no named view '{viewName}' in this drawing, so the viewport shows the whole model instead.");
      }
      if (offSheet)
      {
        warnings.Add($"The viewport ({viewport.Width:0.##} x {viewport.Height:0.##}) at {viewport.CenterPoint.X:0.##}, {viewport.CenterPoint.Y:0.##} runs off the sheet ({sheet.MinPoint.X:0.##}, {sheet.MinPoint.Y:0.##} to {sheet.MaxPoint.X:0.##}, {sheet.MaxPoint.Y:0.##}): what is off it won't plot. Move or resize it.");
      }

      return new Dictionary<string, object?>
      {
        ["handle"] = viewport.Handle.ToString(),
        ["layoutName"] = layoutName,
        ["scale"] = scale,
        ["scaleMeans"] = scaleSet?.Means,
        ["annotationScale"] = annotationScale,
        ["center"] = new[] { viewport.CenterPoint.X, viewport.CenterPoint.Y },
        ["created"] = true,
        ["on"] = turnedOn,
        ["locked"] = viewport.Locked,
        ["alongAlignment"] = along,
        ["warning"] = warnings.Count == 0 ? null : string.Join(" ", warnings),
      };
    });
  }

  // -------------------------------------------------------------------------
  // setSheetViewScale
  // -------------------------------------------------------------------------

  /// <summary>setSheetViewScale (changes the drawing, one undo step): sets the viewport's scale from <c>scale</c>
  /// (required, above 0; as people say it, see <see cref="ViewportScale"/>) on the model viewport <c>viewportHandle</c> of layout
  /// <c>layoutName</c> (required). Without a handle the layout's only model viewport is used; with several, none, a
  /// handle that matches none of them, or the layout's own paper-space viewport, it refuses (see
  /// <see cref="FindViewport"/>). The viewport is locked afterwards (unlocked for the change if it was). Returns
  /// handle, scale, annotationScale, locked and updated. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// layout and CIVIL3D.INVALID_INPUT for a bad scale or viewport choice (the message lists the model viewports).</summary>
  public static Task<object?> SetSheetViewScaleAsync(JsonObject? parameters)
  {
    var layoutName = PluginRuntime.GetRequiredString(parameters, "layoutName");
    var viewportHandle = PluginRuntime.GetOptionalString(parameters, "viewportHandle");
    var scale = PluginRuntime.GetRequiredDouble(parameters, "scale");
    RequireScale(scale);

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var layout = FindLayoutByName(database, transaction, layoutName);
      var viewport = FindViewport(database, transaction, layout, viewportHandle);

      var (customScale, means) = ViewportScale(CivilObjectUtils.UnitsName(database), layout.PlotPaperUnits, scale);
      // Changed with its layout open: a viewport changed while its layout isn't the current tab got its old scale back
      // the next time the layout was opened (seen live 2026-12-04: 1"=20' set, 1:334 when opened).
      string? annotationScale = null;
      WithLayoutCurrent(layout.LayoutName, () =>
      {
        viewport.UpgradeOpen();
        viewport.Locked = false;
        // Setting this makes the scale custom by itself; setting StandardScale to CustomScale as well is refused.
        viewport.CustomScale = customScale;
        annotationScale = SetAnnotationScale(database, viewport, customScale, means);
        viewport.Locked = true;
      });

      return new Dictionary<string, object?>
      {
        ["handle"] = viewport.Handle.ToString(),
        ["scale"] = scale,
        ["scaleMeans"] = means,
        ["annotationScale"] = annotationScale,
        ["locked"] = viewport.Locked,
        ["updated"] = true,
      };
    });
  }

  // -------------------------------------------------------------------------
  // publishSheetPdf
  // -------------------------------------------------------------------------

  /// <summary>
  /// publishSheetPdf: publishes the active drawing's <c>layoutNames</c> (required, non-empty) to one PDF at
  /// <c>outputPath</c> (required, .pdf, export roots; <c>overwrite</c> default false) with AutoCAD's PUBLISH in the
  /// background, each sheet with its own Page Setup (PdfPublisher; <c>paperSize</c> / <c>plotStyleTable</c> are
  /// refused). Leaves no drawing change. Returns outputPath, sheetsPublished, layouts, pages, sizeBytes, published
  /// (false while the background job is still running: see note) and warnings. Throws CIVIL3D.INVALID_INPUT for an
  /// empty list or Model, plus PdfPublisher's and FileBoundary's errors.
  /// </summary>
  public static async Task<object?> PublishSheetPdfAsync(JsonObject? parameters)
  {
    var layoutNamesNode = parameters?["layoutNames"] as JsonArray;
    if (layoutNamesNode == null || layoutNamesNode.Count == 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Parameter 'layoutNames' must be a non-empty array.");

    var layoutNames = layoutNamesNode.Select(node => node?.GetValue<string>() ?? string.Empty).ToList();
    var outputPath = FileBoundary.ResolveExportPath(
      PluginRuntime.GetRequiredString(parameters, "outputPath"),
      PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false,
      ".pdf");
    var paperSize = PluginRuntime.GetOptionalString(parameters, "paperSize");
    var plotStyleTable = PluginRuntime.GetOptionalString(parameters, "plotStyleTable");

    // No write transaction: AutoCAD's PUBLISH plots without switching layouts (PdfPublisher says why that matters).
    var pdf = await PdfPublisher.PublishAsync(layoutNames, outputPath, paperSize, plotStyleTable);
    return new Dictionary<string, object?>
    {
      ["outputPath"] = outputPath,
      // The pages really in the PDF: it said 2 for a PDF with 1 page, next to a warning that one was missing (seen live 2026-12-22).
      ["sheetsPublished"] = pdf.PdfPageCount ?? layoutNames.Count,
      ["layouts"] = layoutNames,
      ["pages"] = pdf.Pages,
      ["sizeBytes"] = pdf.SizeBytes,
      ["published"] = pdf.Finished,
      ["note"] = pdf.Note,
      ["warnings"] = pdf.Warnings.Count > 0 ? pdf.Warnings : null,
    };
  }

  // -------------------------------------------------------------------------
  // exportSheetSet
  // -------------------------------------------------------------------------

  /// <summary>
  /// Publishes the sheets of the sheet set file <c>sheetSetName</c> to one PDF, in the set's order, leaving out those
  /// marked do-not-plot. Sheets can be in several drawings: each is plotted from its saved file, and none has to be open.
  /// exportSheetSet: <c>sheetSetName</c> (.dst path) and <c>outputPath</c> (.pdf) required; <c>overwrite</c>,
  /// <c>paperSize</c>, <c>plotStyleTable</c> optional. Returns sheetSetName, outputPath, sheetsExported,
  /// sheetsSkipped, layouts, sizeBytes and exported. Throws CIVIL3D.INVALID_INPUT for a set with nothing to plot or
  /// a sheet that names no drawing or layout, plus PdfPublisher's and FileBoundary's errors.
  /// </summary>
  public static async Task<object?> ExportSheetSetAsync(JsonObject? parameters)
  {
    var sheetSetPath = SheetSetFile(PluginRuntime.GetRequiredString(parameters, "sheetSetName"));
    var outputPath = FileBoundary.ResolveExportPath(
      PluginRuntime.GetRequiredString(parameters, "outputPath"),
      PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false,
      ".pdf");
    var paperSize = PluginRuntime.GetOptionalString(parameters, "paperSize");
    var plotStyleTable = PluginRuntime.GetOptionalString(parameters, "plotStyleTable");

    var (sheetCount, wanted) = await CivilExecution.ReadAsync((doc, civilDoc, database, transaction) =>
    {
      var sheets = SheetSetCom.Sheets(sheetSetPath);
      var plotted = sheets.Where(sheet => !sheet.DoNotPlot).ToList();
      if (plotted.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "This sheet set has no sheets to plot.");
      }

      // A PDF missing some of them would look like the whole set.
      var broken = plotted.Where(sheet => string.IsNullOrWhiteSpace(sheet.Drawing) || string.IsNullOrWhiteSpace(sheet.Layout)).ToList();
      if (broken.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Nothing was published: these sheets name no drawing or layout: {string.Join(", ", broken.Select(sheet => sheet.Name))}. Fix them in Sheet Set Manager.");
      }

      return (sheets.Count, plotted.Select(sheet => (sheet.Drawing, sheet.Layout!)).ToList());
    });
    // Published as publishSheetPdf does (AutoCAD's PUBLISH in the background, no write transaction).
    var pdf = await PdfPublisher.PublishAsync(wanted, outputPath, paperSize, plotStyleTable);
    var exported = pdf.PdfPageCount ?? wanted.Count;
    return new Dictionary<string, object?>
    {
      ["sheetSetName"] = sheetSetPath,
      ["outputPath"] = outputPath,
      ["sheetsExported"] = exported,
      // Do-not-plot sheets and any AutoCAD left out: "3 exported, 0 skipped" of a set of 4 was wrong (seen live 2026-12-29).
      ["sheetsSkipped"] = Math.Max(0, sheetCount - exported),
      ["layouts"] = wanted.Select(sheet => sheet.Item2).ToList(),
      ["drawings"] = wanted.Select(sheet => Path.GetFileName(sheet.Drawing)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
      ["pages"] = pdf.Pages,
      ["sizeBytes"] = pdf.SizeBytes,
      ["exported"] = pdf.Finished,
      ["note"] = pdf.Note,
      ["warnings"] = pdf.Warnings.Count > 0 ? pdf.Warnings : null,
    };
  }

  // =========================================================================
  // Private helpers
  // =========================================================================

  /// <summary>The layout named <paramref name="layoutName"/> (ignoring case; Model included), open for read;
  /// CIVIL3D.OBJECT_NOT_FOUND otherwise.</summary>
  internal static Layout FindLayoutByName(Autodesk.AutoCAD.DatabaseServices.Database database, Transaction transaction, string layoutName)
  {
    var layoutDict = (DBDictionary)transaction.GetObject(database.LayoutDictionaryId, OpenMode.ForRead);
    foreach (DictionaryEntry entry in layoutDict)
    {
      var name = entry.Key as string;
      if (string.Equals(name, layoutName, StringComparison.OrdinalIgnoreCase))
      {
        if (entry.Value is ObjectId oid)
          return (Layout)transaction.GetObject(oid, OpenMode.ForRead);
      }
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Layout '{layoutName}' was not found.");
  }

  /// <summary>
  /// Gives <paramref name="viewport"/> the annotation scale that matches its scale, so Civil 3D labels and annotative
  /// text on the sheet come out at their plotted size: the drawing's own scale with the same ratio (paper units per
  /// drawing unit = <paramref name="customScale"/>), else a new one named <paramref name="means"/> ("1" = 40'", "1:500").
  /// Only the drawing scale used to be set, so labels kept whatever annotation scale the viewport had (2026-12-04, from
  /// the review of ed-fos/autocad-mcp). Returns the scale's name, or null when Civil 3D refused it (the scale stays set).
  /// </summary>
  internal static string? SetAnnotationScale(Database database, Viewport viewport, double customScale, string means)
  {
    try
    {
      var scales = database.ObjectContextManager.GetContextCollection("ACDB_ANNOTATIONSCALES");
      AnnotationScale? match = null;
      var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (ObjectContext context in scales)
      {
        if (context is not AnnotationScale candidate) continue;
        names.Add(candidate.Name);
        var ratio = candidate.DrawingUnits > 0 ? candidate.PaperUnits / candidate.DrawingUnits : 0;
        if (match == null && ratio > 0 && Math.Abs(ratio - customScale) <= customScale * 1e-6) match = candidate;
      }

      if (match == null)
      {
        var name = means;
        for (var suffix = 2; names.Contains(name); suffix++) name = $"{means} ({suffix})";
        match = new AnnotationScale { Name = name, PaperUnits = 1.0, DrawingUnits = 1.0 / customScale };
        scales.AddContext(match);
      }

      viewport.AnnotationScale = match;
      return match.Name;
    }
    catch (Autodesk.AutoCAD.Runtime.Exception exception)
    {
      PluginLog.Warn("PlanProduction", $"Viewport annotation scale not set: {exception.Message}");
      return null;
    }
  }

  /// <summary>
  /// Sets up a layout that has never been opened, which has no viewports yet, so the viewport added next is a sheet
  /// viewport. Seen live 2026-12-04 (from medmonie/civil3d-mcp's notes): on such a layout the first viewport added
  /// became the layout's own paper-space viewport (1:1, the paper's size) when the layout was first opened to turn it
  /// on, and Civil 3D added a default viewport of its own; the answer still said the scale asked for, and undo couldn't
  /// take it back. Layout.Initialize makes the paper-space viewport without opening the layout or adding a default one.
  /// </summary>
  private static void EnsureLayoutInitialized(Layout layout, BlockTableRecord layoutBlock)
  {
    foreach (ObjectId id in layoutBlock)
    {
      if (id.ObjectClass.DxfName == "VIEWPORT") return;
    }

    if (!layout.IsWriteEnabled) layout.UpgradeOpen();
    layout.Initialize();
  }

  /// <summary>Runs <paramref name="change"/> with layout <paramref name="layoutName"/> as the current tab, then puts the
  /// user's own tab back. Viewport changes made while their layout isn't current are replaced by the layout's cached
  /// view the next time it is opened.</summary>
  internal static void WithLayoutCurrent(string layoutName, Action change)
  {
    var manager = LayoutManager.Current;
    var previous = manager.CurrentLayout;
    var switched = !string.Equals(previous, layoutName, StringComparison.OrdinalIgnoreCase);
    var document = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
    if (switched) LayoutTabs.SwitchTo(document, layoutName);
    try
    {
      change();
    }
    finally
    {
      if (switched)
      {
        try { LayoutTabs.SwitchTo(document, previous); }
        catch (Autodesk.AutoCAD.Runtime.Exception) { /* the change is kept; the user's tab just stays on this layout */ }
      }
    }
  }

  /// <summary>
  /// Turns a new viewport on. Civil 3D refuses (eNotInPaperspace) unless its layout is the current one, so on a
  /// refusal the layout is made current for the moment and the user's own tab is put back afterwards. False when it
  /// still can't be turned on; the viewport is kept and the caller says so.
  /// </summary>
  private static bool TurnViewportOn(Viewport viewport, string layoutName)
  {
    try
    {
      viewport.On = true;
      return true;
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
    }

    var manager = LayoutManager.Current;
    var previous = manager.CurrentLayout;
    var document = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
    try
    {
      LayoutTabs.SwitchTo(document, layoutName);
      viewport.On = true;
      return true;
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      return false;
    }
    finally
    {
      if (!string.Equals(manager.CurrentLayout, previous, StringComparison.OrdinalIgnoreCase))
      {
        try
        {
          LayoutTabs.SwitchTo(document, previous);
        }
        catch (Autodesk.AutoCAD.Runtime.Exception)
        {
          // The user's tab couldn't be restored; the viewport itself is fine.
        }
      }
    }
  }

  /// <summary>
  /// The model viewport to change on the layout (open for read). A layout's first viewport (Layout.GetViewports) is
  /// its own paper-space viewport (the sheet itself), which has no drawing scale: it is never picked and naming it is
  /// refused. With
  /// <paramref name="viewportHandle"/> the model viewport with that handle; without one, the layout's only model
  /// viewport. CIVIL3D.INVALID_INPUT, listing the layout's model viewports (handle, centre, size, scale), when the
  /// layout has none, the handle matches none of them, or there are several and no handle was given.
  /// </summary>
  internal static Viewport FindViewport(
    Autodesk.AutoCAD.DatabaseServices.Database database,
    Transaction transaction,
    Layout layout,
    string? viewportHandle)
  {
    var layoutBlock = (BlockTableRecord)transaction.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);

    // Layout.GetViewports lists the paper-space viewport first; a layout never opened has none yet, and then every
    // viewport in it is a model viewport (one made by sheet_view_create, say).
    var layoutViewports = layout.GetViewports();
    var paperSpaceId = layoutViewports != null && layoutViewports.Count > 0 ? layoutViewports[0] : ObjectId.Null;
    Viewport? paperSpace = null;
    var modelViewports = new List<Viewport>();
    foreach (ObjectId id in layoutBlock)
    {
      if (transaction.GetObject(id, OpenMode.ForRead) is not Viewport vp) continue;
      if (id == paperSpaceId) paperSpace = vp;
      else modelViewports.Add(vp);
    }

    if (!string.IsNullOrWhiteSpace(viewportHandle))
    {
      var match = modelViewports.FirstOrDefault(vp => string.Equals(vp.Handle.ToString(), viewportHandle, StringComparison.OrdinalIgnoreCase));
      if (match != null) return match;
      var reason = paperSpace != null && string.Equals(paperSpace.Handle.ToString(), viewportHandle, StringComparison.OrdinalIgnoreCase)
        ? $"'{viewportHandle}' is layout '{layout.LayoutName}''s own paper-space viewport, which has no drawing scale."
        : $"Layout '{layout.LayoutName}' has no model viewport with handle '{viewportHandle}'.";
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{reason} Nothing was changed. {DescribeViewports(layout, modelViewports)}");
    }

    if (modelViewports.Count == 1) return modelViewports[0];
    throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
      (modelViewports.Count == 0
        ? $"Layout '{layout.LayoutName}' has no model viewport to scale (make one with sheet_view_create)."
        : $"Layout '{layout.LayoutName}' has {modelViewports.Count} model viewports: send viewportHandle to say which.")
      + $" Nothing was changed. {DescribeViewports(layout, modelViewports)}");
  }

  /// <summary>The layout's model viewports for an error message: handle, centre and size in paper units, and the
  /// viewport's own scale (CustomScale: sheet units per drawing unit, whatever the units).</summary>
  private static string DescribeViewports(Layout layout, IReadOnlyCollection<Viewport> viewports)
  {
    if (viewports.Count == 0)
    {
      return string.Empty;
    }

    var invariant = System.Globalization.CultureInfo.InvariantCulture;
    return $"Model viewports on '{layout.LayoutName}': " + string.Join("; ", viewports.Select(vp => string.Format(invariant,
      "handle {0} at ({1:0.##}, {2:0.##}), {3:0.##} x {4:0.##}, {5} sheet units per drawing unit",
      vp.Handle, vp.CenterPoint.X, vp.CenterPoint.Y, vp.Width, vp.Height,
      vp.CustomScale > 0 ? vp.CustomScale.ToString("0.######", invariant) : "unknown"))) + ".";
  }

  /// <summary>
  /// The viewport's CustomScale (paper units per drawing unit) for a scale as people say it, and what it means.
  /// A feet drawing on an inch sheet uses engineering scales: 40 is 1" = 40' (1/40). Everything else is a ratio: 500 is
  /// 1:500, so a metres drawing on a millimetre sheet gets 1000/500 = 2, a millimetre drawing 1/500. 2026-12-04 (from
  /// medmonie/civil3d-mcp's notes): it was always 1/scale, so 1:500 on a metric sheet came out 0.002, 1000 times too small.
  /// Units it can't size (pixels, unusual drawing units) keep 1/scale.
  /// </summary>
  internal static (double CustomScale, string Means) ViewportScale(string drawingUnits, PlotPaperUnit paperUnits, double scale)
  {
    var invariant = System.Globalization.CultureInfo.InvariantCulture;
    double? drawingUnitMm = drawingUnits switch
    {
      "Feet" => 304.8, "USSurveyFeet" => 1200.0 / 3937.0 * 1000.0, "Inches" => 25.4, "Meters" => 1000.0,
      "Millimeters" => 1.0, "Centimeters" => 10.0, "Decimeters" => 100.0, _ => null,
    };
    double? paperUnitMm = paperUnits switch { PlotPaperUnit.Inches => 25.4, PlotPaperUnit.Millimeters => 1.0, _ => null };
    if (drawingUnits is "Feet" or "USSurveyFeet" && paperUnits == PlotPaperUnit.Inches)
    {
      return (1.0 / scale, string.Format(invariant, "1\" = {0:0.###}'", scale));
    }

    if (drawingUnitMm is { } drawing && paperUnitMm is { } paper)
    {
      return (drawing / paper / scale, string.Format(invariant, "1:{0:0.###}", scale));
    }

    return (1.0 / scale, string.Format(invariant, "1 sheet unit = {0:0.###} drawing units (units not recognised)", scale));
  }

  /// <summary>CIVIL3D.INVALID_INPUT unless <paramref name="scale"/> (the scale as people say it, see
  /// <see cref="ViewportScale"/>) is a finite number above 0.</summary>
  private static void RequireScale(double scale)
  {
    if (!(scale > 0) || double.IsInfinity(scale))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"scale must be a number above 0: 40 for 1\"=40' on an inch sheet of a feet drawing, 500 for 1:500 otherwise; not {scale}. Nothing was changed.");
    }
  }

  /// <summary>Centres the viewport on the named view and takes its height; false, changing nothing, when the view
  /// doesn't exist.</summary>
  private static bool TryApplyNamedViewToViewport(
    Autodesk.AutoCAD.DatabaseServices.Database database,
    Transaction transaction,
    Viewport viewport,
    string viewName)
  {
    var viewTable = (ViewTable)transaction.GetObject(database.ViewTableId, OpenMode.ForRead);
    if (!viewTable.Has(viewName)) return false;

    var viewRecord = (ViewTableRecord)transaction.GetObject(viewTable[viewName], OpenMode.ForRead);
    viewport.ViewCenter = new Point2d(viewRecord.CenterPoint.X, viewRecord.CenterPoint.Y);
    viewport.ViewHeight = viewRecord.Height;
    return true;
  }
}
