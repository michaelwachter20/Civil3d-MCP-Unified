// SectionSheetCommands.cs - sheets of cross sections, for civil3d_plan_production section_sheets_create (JSON-RPC
// createSectionSheets). Civil 3D has no API for Create Section Sheets, so, as PlanSheetCommands.cs does for plan and
// profile, each sheet is a copy of a template's layout with its window aimed at the section views already in the drawing,
// in station order. The views aren't moved. Nothing is saved; one undo step. The paging is SectionSheetMath.cs.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Makes section sheets from a template's layout.</summary>
public static class SectionSheetCommands
{
  /// <summary>The Viewport Type number Civil 3D's templates give a section window.</summary>
  private const int SectionWindow = 3;
  /// <summary>The part of the window left free around the sections, all told.</summary>
  private const double Margin = 0.04;

  /// <summary>
  /// createSectionSheets (changes the drawing, one undo step; nothing with <c>dryRun</c>): sheets for the section views of
  /// <c>sampleLineGroupName</c> on <c>alignmentName</c> (only section view group <c>sectionViewGroupName</c> when given),
  /// each a copy of layout <c>templateLayout</c> of <c>templatePath</c>. Its section window (the one marked so, else the
  /// biggest) is aimed at the next views in station order that fit, and made only as big as they need, so neighbours don't
  /// show. <c>scale</c> as people say it, else the template's. Sheets are named <c>sheetName</c> (default the alignment's
  /// name and "sections") - <c>firstNumber</c>, and so on. Returns each sheet's stations and warnings. CIVIL3D.INVALID_INPUT
  /// when there are no views or no window, CIVIL3D.CONFLICT when a layout name is taken; nothing is made then.
  /// </summary>
  public static Task<object?> CreateAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var lineGroupName = PluginRuntime.GetRequiredString(parameters, "sampleLineGroupName");
    var viewGroupName = PluginRuntime.GetOptionalString(parameters, "sectionViewGroupName");
    var templatePath = DrawingCommands.ResolveTemplatePath(PluginRuntime.GetRequiredString(parameters, "templatePath"));
    var templateLayout = PluginRuntime.GetOptionalString(parameters, "templateLayout");
    var scale = PluginRuntime.GetOptionalDouble(parameters, "scale");
    var sheetName = PluginRuntime.GetOptionalString(parameters, "sheetName");
    var firstNumber = PluginRuntime.GetOptionalInt(parameters, "firstNumber") ?? 1;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    if (scale is { } said && !(said > 0 && double.IsFinite(said))) throw Invalid("scale must be above 0, as people say it: 10 for 1\" = 10', 100 for 1:100.");

    object? Run(Document document, CivilDocument civilDoc, Database database, Transaction transaction)
    {
      var warnings = new List<string>();
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var lineGroup = SectionCommands.FindSampleLineGroup(alignment, transaction, lineGroupName);
      var (views, noSize) = (new List<View>(), 0);
      // Exploding gives a view's titles and labels only while the model is in front.
      PlanProductionCommands.WithLayoutCurrent("Model", () => (views, noSize) = ViewsOf(transaction, lineGroup, viewGroupName));
      if (views.Count == 0) throw Invalid($"Sample line group '{lineGroup.Name}' has no section views to show{(noSize > 0 ? $" ({noSize} have no size yet: regenerate the drawing)" : string.Empty)}. Make them first: civil3d_section view_group_create.");
      if (noSize > 0) warnings.Add($"{noSize} section view(s) have no size yet and were left out: regenerate the drawing and make the sheets again.");

      using var source = new Database(false, true);
      source.ReadDwgFile(templatePath, FileOpenMode.OpenForReadAndAllShare, true, null);
      source.CloseInput(true);
      using var reading = source.TransactionManager.StartTransaction();
      var chosen = PlanSheetCommands.ChooseLayout(source, reading, templateLayout);
      var window = FindWindow(reading, chosen, warnings);

      double customScale;
      string? means = null;
      if (scale.HasValue)
      {
        (customScale, means) = PlanProductionCommands.ViewportScale(CivilObjectUtils.UnitsName(database), chosen.PlotPaperUnits, scale.Value);
        if (Math.Abs(window.CustomScale - customScale) > customScale * 1e-6) warnings.Add("The scale isn't the template's own, so a scale bar or scale text on the sheet can be wrong: check it.");
      }
      else
      {
        customScale = window.CustomScale;
        PlanSheetCommands.RequireSameUnits(source, database);
      }

      var (roomWide, roomHigh) = (window.Width / customScale * (1 - Margin), window.Height / customScale * (1 - Margin));
      // Civil 3D sizes a view's text for the scale it is shown at: the drawing's own in the model, the window's on a sheet.
      var textRatio = database.Cannoscale is { Scale: > 0 } drawingScale ? drawingScale.Scale / customScale : 1;
      if (views.Any(view => view.Drawn == null)) warnings.Add("The size of the titles and labels around some section views couldn't be read, so they can be cut off at the window's edge: check the sheets.");
      var pages = SectionSheetMath.Pages(views.Select(view => SectionSheetMath.Labelled(view.Grid, view.Drawn ?? view.Grid, textRatio)).ToList(),
        roomWide, roomHigh, views.Select(view => view.Grid).ToList());
      if (pages.Count > PlanSheetCommands.MostSheets) throw Invalid($"That would be {pages.Count} sheets; at most {PlanSheetCommands.MostSheets} are made in one go. Use a scale that shows more, or lay the section views out in columns first (a group plot style).");
      var baseName = (sheetName ?? PlanSheetCommands.PlainName($"{alignment.Name} sections")).Trim();
      if (baseName.Length == 0 || PlanSheetCommands.PlainName(baseName) != baseName) throw Invalid("sheetName can't be empty or hold any of < > / \\ \" : ; ? * | , = `");
      var names = pages.Select((_, index) => $"{baseName} - {firstNumber + index}").ToList();
      var taken = names.Where(name => LayoutManager.Current.LayoutExists(name)).ToList();
      if (taken.Count > 0)
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"The drawing already has a layout named {string.Join(", ", taken.Select(name => $"'{name}'"))}. Nothing was made: give another sheetName or firstNumber.");
      var tooBig = pages.Where(page => page.Box.Width > roomWide || page.Box.Height > roomHigh).Select(page => $"{views[page.First].Station:0.##}").ToList();
      if (tooBig.Count > 0) warnings.Add($"The section view at {string.Join(", ", tooBig)} is bigger than the window at this scale, so its edges are cut off: use a scale that shows more.");
      if (views.Count > 3 && pages.Count == views.Count) warnings.Add("Only one section fits on each sheet as the views are laid out now. A group plot style with columns, or a scale that shows more, puts several on one.");

      var sheets = new List<Dictionary<string, object?>>();
      for (var index = 0; index < pages.Count; index++)
      {
        var page = pages[index];
        var sheet = new Dictionary<string, object?>
        {
          ["layoutName"] = names[index],
          ["sections"] = page.Last - page.First + 1,
          ["firstStation"] = Math.Round(views[page.First].Station, 4),
          ["lastStation"] = Math.Round(views[page.Last].Station, 4),
          ["stations"] = $"{alignment.GetStationStringWithEquations(views[page.First].Station)} to {alignment.GetStationStringWithEquations(views[page.Last].Station)}",
        };
        sheets.Add(sheet);
        if (dryRun) continue;

        var (_, copies) = PlanSheetCommands.CopyLayout(transaction, source, reading, chosen.ObjectId, names[index]);
        PlanProductionCommands.WithLayoutCurrent(names[index], () =>
        {
          var viewport = (Viewport)transaction.GetObject(copies[window.Id], OpenMode.ForWrite);
          viewport.Locked = false;
          if (!viewport.NonRectClipOn)
          {
            viewport.Width = Math.Min(window.Width, page.Box.Width * customScale / (1 - Margin));
            viewport.Height = Math.Min(window.Height, page.Box.Height * customScale / (1 - Margin));
          }

          PlanSheetCommands.Look(database, viewport, (page.Box.MinX + page.Box.MaxX) / 2, (page.Box.MinY + page.Box.MaxY) / 2, 0, customScale, means);
          sheet["viewport"] = viewport.Handle.ToString();
          LayoutTabs.ShowSheet(document, LayoutManager.Current, new SheetBox(chosen.Limits.MinPoint.X, chosen.Limits.MinPoint.Y, chosen.Limits.MaxPoint.X, chosen.Limits.MaxPoint.Y));
        });
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["sampleLineGroupName"] = lineGroup.Name,
        ["template"] = Path.GetFileName(templatePath),
        ["templateLayout"] = chosen.LayoutName,
        ["dryRun"] = dryRun,
        ["created"] = !dryRun,
        ["scaleMeans"] = means ?? $"the template's own (1 sheet unit = {1 / customScale:0.###} drawing units)",
        ["sectionViews"] = views.Count,
        ["sheetCount"] = pages.Count,
        ["sheets"] = sheets,
        ["warnings"] = warnings.Count > 0 ? warnings : null,
        ["note"] = dryRun
          ? "Nothing was made. Run it without dryRun to make these sheets."
          : "The drawing isn't saved. The section views stay where they are in the model: moving them or laying them out again changes what the sheets show. The title blocks' own fields are as in the template: fill them in.",
      };
    }

    // Not ReadAsync for a dry run: Civil 3D explodes a section view to nothing outside command context.
    return dryRun ? CivilExecution.MeasureAsync(Run) : CivilExecution.WriteAsync(Run);
  }

  /// <summary>A section view: the box of its grid, and with its title and labels (null when that can't be read).</summary>
  private sealed record View(double Station, FlatBox Grid, FlatBox? Drawn);

  private static FlatBox Flat(Extents3d box) => new(box.MinPoint.X, box.MinPoint.Y, box.MaxPoint.X, box.MaxPoint.Y);

  /// <summary>The box around everything <paramref name="entity"/> is drawn with, down three levels of blocks: a section
  /// view's own bounds are only its grid, without the title and the elevations beside it (seen live 2026-12-31).</summary>
  private static FlatBox? DrawnBox(Autodesk.AutoCAD.DatabaseServices.Entity entity, int depth = 0)
  {
    var parts = new DBObjectCollection();
    try { entity.Explode(parts); }
    catch (Autodesk.AutoCAD.Runtime.Exception) { return depth > 0 && entity.Bounds is { } whole ? Flat(whole) : null; }

    FlatBox? all = null;
    foreach (Autodesk.AutoCAD.DatabaseServices.DBObject part in parts)
    {
      if (part is Autodesk.AutoCAD.DatabaseServices.Entity { Visible: true } drawn)
      {
        var box = drawn is BlockReference && depth < 3 ? DrawnBox(drawn, depth + 1) : drawn.Bounds is { } bounds ? Flat(bounds) : (FlatBox?)null;
        if (box is { } one) all = all?.With(one) ?? one;
      }

      part.Dispose();
    }

    return all;
  }

  /// <summary>The group's section views in station order with what they take up, and how many have no size yet.</summary>
  private static (List<View> Views, int NoSize) ViewsOf(Transaction transaction, SampleLineGroup lineGroup, string? viewGroupName)
  {
    var groups = lineGroup.SectionViewGroups.Cast<SectionViewGroup>().ToList();
    if (!string.IsNullOrWhiteSpace(viewGroupName))
    {
      groups = [groups.FirstOrDefault(group => string.Equals(group.Name, viewGroupName, StringComparison.OrdinalIgnoreCase))
        ?? throw LookupUtils.NotFound("Section view group", viewGroupName, groups.Select(group => group.Name), $"in sample line group '{lineGroup.Name}'")];
    }
    else if (groups.Count > 1)
    {
      throw Invalid($"Sample line group '{lineGroup.Name}' has {groups.Count} section view groups. Give sectionViewGroupName: {string.Join(", ", groups.Select(group => $"'{group.Name}'"))}.");
    }

    var views = new List<View>();
    var noSize = 0;
    foreach (var view in groups.SelectMany(group => SectionCommands.OpenSectionViews(group, transaction, OpenMode.ForRead)))
    {
      var line = CivilObjectUtils.GetRequiredObject<SampleLine>(transaction, view.SampleLineId, OpenMode.ForRead);
      if (view.Bounds is { } box && box.MaxPoint.X > box.MinPoint.X && box.MaxPoint.Y > box.MinPoint.Y)
        views.Add(new View(line.Station, Flat(box), DrawnBox(view)));
      else
        noSize++;
    }

    return (views.OrderBy(view => view.Station).ToList(), noSize);
  }

  /// <summary>The layout's section window: the viewport marked as one, else the biggest.</summary>
  private static (ObjectId Id, double Width, double Height, double CustomScale) FindWindow(Transaction reading, Layout chosen, List<string> warnings)
  {
    var viewports = chosen.GetViewports();
    var sheet = viewports is { Count: > 0 } ? viewports[0] : ObjectId.Null;
    var found = ((BlockTableRecord)reading.GetObject(chosen.BlockTableRecordId, OpenMode.ForRead)).Cast<ObjectId>()
      .Where(id => id != sheet).Select(id => reading.GetObject(id, OpenMode.ForRead)).OfType<Viewport>()
      .Where(viewport => viewport.CustomScale > 0 && viewport.Width > 0 && viewport.Height > 0)
      .OrderByDescending(viewport => viewport.Width * viewport.Height).ToList();
    if (found.Count == 0) throw Invalid($"Layout '{chosen.LayoutName}' has no viewport to show sections in.");
    var marked = found.Where(viewport => PlanSheetCommands.WindowMarks(viewport) is [SectionWindow, ..]).ToList();
    if (marked.Count == 0) warnings.Add("The template doesn't say which viewport is for sections, so the biggest one was used.");
    if (marked.Count > 1) warnings.Add("The template has several section windows; only the biggest was used, the others show what the template shows.");
    var window = marked.FirstOrDefault() ?? found[0];
    return (window.ObjectId, window.Width, window.Height, window.CustomScale);
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
