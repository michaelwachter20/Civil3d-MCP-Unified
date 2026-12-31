// PlanSheetCommands.cs - sheets along a road without Create View Frames / Create Sheets, for civil3d_plan_production
// plan_profile_sheet_create (JSON-RPC createPlanProfileSheet). Civil 3D has no API for those wizards, and the hidden
// commands Autodesk tests them with save the drawing and write files beside it (tried 2026-12-31), so the plugin makes
// the sheets from ordinary parts: a copy of a template's layout per sheet, its plan viewport aimed along the road, a
// profile view of the same stations in its profile viewport, and match lines as plain lines and text on the sheet.
// Nothing is saved and no file is written; everything is one undo step (CivilExecution.WriteAsync). There is no view
// frame group afterwards, so Civil 3D's own view frame tools don't know these sheets. The arithmetic is in
// PlanSheetMath.cs. The template is only read, through DrawingCommands.ResolveTemplatePath.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;

namespace Civil3DMcpPlugin;

/// <summary>Makes plan, profile, or plan and profile sheets along an alignment from a template's layout.</summary>
public static class PlanSheetCommands
{
  /// <summary>Extended data Civil 3D's plan production templates put on a viewport: 1 plan, 2 profile, then its place.</summary>
  private const string ViewportTypeApp = "AeccPlanProd50ViewportType";
  /// <summary>The part of a window's width left free at each end, for the road beyond the match line and axis labels.</summary>
  private const double EndMargin = 0.05;
  /// <summary>The part of a plan window's height the road itself may take up.</summary>
  private const double RoadHeight = 0.7;
  internal const int MostSheets = 40;

  private enum WindowKind { Plan, Profile }

  /// <summary>A viewport of the template's layout; sizes in sheet units.</summary>
  private sealed record Window(ObjectId Id, WindowKind Kind, int Place, double X, double Y, double Width, double Height, double Scale);

  /// <summary>The chosen layout of the template: its viewports by kind, top first, whether their kinds were guessed, and
  /// the sheet's size (Layout.Limits of the copy stays 12 x 9).</summary>
  private sealed record SheetTemplate(ObjectId LayoutId, string Name, List<Window> Plans, List<Window> Profiles, bool Guessed, PlotPaperUnit Paper, SheetBox Size);

  /// <summary>
  /// createPlanProfileSheet (changes the drawing, one undo step; nothing with <c>dryRun</c>): sheets for
  /// <c>alignmentName</c> from <c>startStation</c> to <c>endStation</c> (default all of it), each a copy of layout
  /// <c>templateLayout</c> of <c>templatePath</c> (a .dwt or .dwg; a bare name is looked for in Civil 3D's own Plan
  /// Production templates). The layout's viewports say what a sheet holds: one plan and one profile window, only plans or
  /// only profiles, also several. <c>scale</c> (as people say it) replaces the template's; <c>sheetLength</c> sets how much
  /// road a window shows, else as much as fits up to a round station. Sheets are named <c>sheetName</c> (default the
  /// alignment's name) - <c>firstNumber</c>, and so on. <c>profileX</c>/<c>profileY</c> is where the new profile views go in
  /// the model (default right of everything), with <c>profileViewStyle</c>, <c>bandSet</c>, <c>bandGroundProfile</c> and <c>bandDesignProfile</c>; <c>matchLines</c> (default true).
  /// Returns the sheets (layout, stations, twist, profile views) and warnings. CIVIL3D.INVALID_INPUT for a template or
  /// size that can't work, CIVIL3D.CONFLICT when a layout name is taken; nothing is made then.
  /// </summary>
  public static Task<object?> CreateAsync(JsonObject? parameters)
  {
    var alignmentName = PluginRuntime.GetRequiredString(parameters, "alignmentName");
    var templatePath = DrawingCommands.ResolveTemplatePath(PluginRuntime.GetRequiredString(parameters, "templatePath"));
    var templateLayout = PluginRuntime.GetOptionalString(parameters, "templateLayout");
    var startStation = PluginRuntime.GetOptionalDouble(parameters, "startStation");
    var endStation = PluginRuntime.GetOptionalDouble(parameters, "endStation");
    var scale = PluginRuntime.GetOptionalDouble(parameters, "scale");
    var sheetLength = PluginRuntime.GetOptionalDouble(parameters, "sheetLength");
    var sheetName = PluginRuntime.GetOptionalString(parameters, "sheetName");
    var firstNumber = PluginRuntime.GetOptionalInt(parameters, "firstNumber") ?? 1;
    var matchLines = PluginRuntime.GetOptionalBool(parameters, "matchLines") ?? true;
    var profileX = PluginRuntime.GetOptionalDouble(parameters, "profileX");
    var profileY = PluginRuntime.GetOptionalDouble(parameters, "profileY");
    var profileViewStyle = PluginRuntime.GetOptionalString(parameters, "profileViewStyle");
    var bandSet = PluginRuntime.GetOptionalString(parameters, "bandSet");
    var bandGround = PluginRuntime.GetOptionalString(parameters, "bandGroundProfile");
    var bandDesign = PluginRuntime.GetOptionalString(parameters, "bandDesignProfile");
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    if (scale is { } said && !(said > 0 && double.IsFinite(said))) throw Invalid("scale must be above 0, as people say it: 40 for 1\" = 40', 500 for 1:500.");
    if (sheetLength is { } length && !(length > 0 && double.IsFinite(length))) throw Invalid("sheetLength must be above 0.");
    if (profileX.HasValue != profileY.HasValue) throw Invalid("Give profileX and profileY together.");

    object? Run(Document document, CivilDocument civilDoc, Database database, Transaction transaction)
    {
      var warnings = new List<string>();
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, alignmentName);
      var from = startStation ?? alignment.StartingStation;
      var to = endStation ?? alignment.EndingStation;
      AlignmentCommands.RequireStation(alignment, from);
      AlignmentCommands.RequireStation(alignment, to);
      if (to - from < 1e-3) throw Invalid("endStation must be after startStation.");

      using var source = new Database(false, true);
      source.ReadDwgFile(templatePath, FileOpenMode.OpenForReadAndAllShare, true, null);
      source.CloseInput(true);
      using var reading = source.TransactionManager.StartTransaction();
      var template = ReadTemplate(source, reading, templateLayout);
      if (template.Guessed) warnings.Add("The template doesn't say which viewport is the plan and which the profile, so the upper one was taken as the plan (a single one too).");
      var windows = template.Plans.Concat(template.Profiles).ToList();
      if (template.Profiles.Count > 0 && alignment.GetProfileIds().Count == 0)
        throw Invalid($"Layout '{template.Name}' has a profile window, but alignment '{alignment.Name}' has no profile to show. Make its profile first, or use a plan-only layout.");

      // The scale: the template's own, unless it was drawn in other units or its windows differ.
      double customScale;
      string? means = null;
      if (scale.HasValue)
      {
        (customScale, means) = PlanProductionCommands.ViewportScale(CivilObjectUtils.UnitsName(database), template.Paper, scale.Value);
        if (windows.Any(window => Math.Abs(window.Scale - customScale) > customScale * 1e-6))
          warnings.Add("The scale isn't the template's own, so a scale bar or scale text on the sheet can be wrong: check it.");
      }
      else
      {
        customScale = windows[0].Scale;
        if (windows.Any(window => Math.Abs(window.Scale - customScale) > customScale * 1e-6))
          throw Invalid($"The windows of layout '{template.Name}' have different scales. Give the scale to use.");
        RequireSameUnits(source, database);
      }

      // How much road a window holds, by the smallest window, so plan and profile show the same stations.
      var perSheet = Math.Max(template.Plans.Count, template.Profiles.Count);
      var windowLength = windows.Min(window => window.Width) / customScale;
      var planHeight = template.Plans.Count > 0 ? template.Plans.Min(window => window.Height) / customScale : double.MaxValue;
      var longest = windowLength * (1 - 2 * EndMargin);
      bool Fits(double start, double end) => template.Plans.Count == 0 || (Aim(alignment, start, end) is var aim && aim.Width <= longest + 1e-6 && aim.Height <= planHeight * RoadHeight);
      List<SheetSpan> spans;
      if (sheetLength is { } asked)
      {
        if (asked > windowLength) throw Invalid($"A window of layout '{template.Name}' shows {windowLength:0.#} at this scale, less than the sheetLength of {asked:0.#}.");
        spans = PlanSheetMath.SplitEvery(from, to, asked);
        var tight = spans.Where(span => !Fits(span.Start, span.End)).ToList();
        if (tight.Count > 0) warnings.Add($"The road runs to the edge of its plan window, or past it, from {string.Join(", ", tight.Select(span => $"{span.Start:0.##} to {span.End:0.##}"))}: use a shorter sheetLength.");
      }
      else
      {
        var step = PlanSheetMath.RoundStep(longest);
        spans = PlanSheetMath.Split(from, to, longest, step, Fits) ?? PlanSheetMath.Split(from, to, longest, step / 10, Fits)
          ?? throw Invalid("The road bends too tightly for the plan window at this scale. Give a sheetLength, or a scale that shows more.");
      }

      var sheetCount = (spans.Count + perSheet - 1) / perSheet;
      if (sheetCount > MostSheets) throw Invalid($"That would be {sheetCount} sheets; at most {MostSheets} are made in one go. Do a part with startStation and endStation (firstNumber carries the numbers on).");
      var baseName = (sheetName ?? PlainName(alignment.Name)).Trim();
      var names = Enumerable.Range(0, sheetCount).Select(index => $"{baseName} - {firstNumber + index}").ToList();
      if (baseName.Length == 0 || PlainName(baseName) != baseName) throw Invalid("sheetName can't be empty or hold any of < > / \\ \" : ; ? * | , = `");
      var taken = names.Where(name => LayoutManager.Current.LayoutExists(name)).ToList();
      if (taken.Count > 0)
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"The drawing already has a layout named {string.Join(", ", taken.Select(name => $"'{name}'"))}. Nothing was made: give another sheetName or firstNumber.");

      var sheets = new List<Dictionary<string, object?>>();
      if (dryRun)
      {
        for (var index = 0; index < sheetCount; index++)
        {
          var own = spans.Skip(index * perSheet).Take(perSheet).ToList();
          sheets.Add(new Dictionary<string, object?> { ["layoutName"] = names[index], ["windows"] = own.Select(span => Said(alignment, span)).ToList() });
        }
      }
      else
      {
        var place = profileX.HasValue
          ? new Point3d(profileX.Value, profileY!.Value, 0)
          : CivilObjectUtils.ModelExtents(database, transaction) is { } model ? new Point3d(model.MaxPoint.X + windowLength * 0.25, model.MaxPoint.Y, 0) : Point3d.Origin;
        var maker = new Maker(document, civilDoc, database, transaction, source, reading, template, alignment, customScale, means, longest, place, warnings)
        {
          StyleId = template.Profiles.Count > 0 ? LookupUtils.GetProfileViewStyleId(civilDoc, transaction, profileViewStyle) : ObjectId.Null,
          BandSetId = template.Profiles.Count == 0 ? ObjectId.Null
            : string.IsNullOrWhiteSpace(bandSet) ? LookupUtils.GetDefaultProfileViewBandSetId(civilDoc, transaction) : LookupUtils.GetProfileViewBandSetId(civilDoc, transaction, bandSet),
          MatchLines = matchLines,
          BandGround = bandGround,
          BandDesign = bandDesign,
        };
        if (template.Profiles.Count > 0 && maker.BandSetId.IsNull) throw Invalid("The drawing has no profile view band set, so no profile view can be made. Import one (for example from the drawing's template) and give its name as bandSet.");
        for (var index = 0; index < sheetCount; index++) sheets.Add(maker.Make(index, names, spans, perSheet));
        if (template.Plans.Count > 0 && !maker.TurnedNorth) warnings.Add("No north arrow was found on the sheets (a block with 'north' in its name), so check that north is shown right: the plan is turned.");
      }

      return new Dictionary<string, object?>
      {
        ["alignmentName"] = alignment.Name,
        ["template"] = Path.GetFileName(templatePath),
        ["templateLayout"] = template.Name,
        ["dryRun"] = dryRun,
        ["created"] = !dryRun,
        ["scaleMeans"] = means ?? $"the template's own (1 sheet unit = {1 / customScale:0.###} drawing units)",
        ["windowLength"] = Math.Round(windowLength, 3),
        ["sheetCount"] = sheetCount,
        ["sheets"] = sheets,
        ["warnings"] = warnings.Count > 0 ? warnings : null,
        ["note"] = dryRun
          ? "Nothing was made. Run it without dryRun to make these sheets."
          : "The drawing isn't saved. The title blocks' own fields are as in the template: fill them in. These are ordinary layouts, not Civil 3D view frames: if the alignment moves, make them again.",
      };
    }

    return dryRun ? CivilExecution.ReadAsync(Run) : CivilExecution.WriteAsync(Run);
  }

  /// <summary>What making the sheets needs, and how many profile views and north arrows it has done so far.</summary>
  private sealed class Maker(
    Document document, CivilDocument civilDoc, Database database, Transaction transaction, Database source, Transaction reading,
    SheetTemplate template, Alignment alignment, double customScale, string? means, double longest, Point3d place, List<string> warnings)
  {
    private int _profileViews;
    private double _nextTop = place.Y;

    public ObjectId StyleId { get; init; }
    public ObjectId BandSetId { get; init; }
    public bool MatchLines { get; init; }
    public string? BandGround { get; init; }
    public string? BandDesign { get; init; }
    public bool TurnedNorth { get; private set; }

    /// <summary>Makes sheet number <paramref name="index"/>: the layout's copy, its profile views, then its windows with
    /// the sheet open (a viewport changed while its sheet isn't open gets its old view back later).</summary>
    public Dictionary<string, object?> Make(int index, List<string> names, List<SheetSpan> spans, int perSheet)
    {
      var (layout, copies) = CopyLayout(transaction, source, reading, template.LayoutId, names[index]);
      var own = spans.Skip(index * perSheet).Take(perSheet).ToList();
      var views = template.Profiles.Take(own.Count).Select((window, at) => ProfileViewFor(names[index], own[at], window)).ToList();
      var said = own.Select(span => Said(alignment, span)).ToList();
      PlanProductionCommands.WithLayoutCurrent(names[index], () =>
      {
        var paper = (BlockTableRecord)transaction.GetObject(layout.BlockTableRecordId, OpenMode.ForWrite);
        var planViews = new List<PlanView>();
        for (var at = 0; at < template.Plans.Count; at++)
        {
          var viewport = (Viewport)transaction.GetObject(copies[template.Plans[at].Id], OpenMode.ForWrite);
          if (at >= own.Count) { Drop(viewport, names[index]); continue; }
          var aim = Aim(alignment, own[at].Start, own[at].End);
          // Every sheet starts at its left margin, the short last one too.
          var spare = Math.Max(0, (longest - aim.Width) / 2);
          var (x, y) = (aim.CenterX + spare * Math.Cos(aim.Direction), aim.CenterY + spare * Math.Sin(aim.Direction));
          Look(database, viewport, x, y, aim.Twist, customScale, means);
          var plan = new PlanView(viewport.CenterPoint.X, viewport.CenterPoint.Y, viewport.Width, viewport.Height, 0, 0, x, y, aim.Twist, customScale);
          planViews.Add(plan);
          said[at]["planViewport"] = viewport.Handle.ToString();
          said[at]["twistDegrees"] = Math.Round(aim.Twist * 180 / Math.PI, 4);
          if (!MatchLines) continue;
          var number = index * perSheet + at;
          if (number > 0) MatchLine(paper, plan, own[at].Start, ahead: false, names[(number - 1) / perSheet]);
          if (number < spans.Count - 1) MatchLine(paper, plan, own[at].End, ahead: true, names[(number + 1) / perSheet]);
        }

        for (var at = 0; at < template.Profiles.Count; at++)
        {
          var viewport = (Viewport)transaction.GetObject(copies[template.Profiles[at].Id], OpenMode.ForWrite);
          if (at >= own.Count) { Drop(viewport, names[index]); continue; }
          Look(database, viewport, views[at].X, views[at].Y, 0, customScale, means);
          said[at]["profileViewport"] = viewport.Handle.ToString();
          said[at]["profileView"] = views[at].Name;
        }

        if (planViews.Count > 0) TurnNorth(copies.Values, planViews);
        LayoutTabs.ShowSheet(document, LayoutManager.Current, template.Size);
      });

      return new Dictionary<string, object?> { ["layoutName"] = names[index], ["windows"] = said };
    }


    private void Drop(Viewport viewport, string sheet)
    {
      viewport.Erase();
      warnings.Add($"Sheet '{sheet}' has a window less: the road ends before it. Delete that window's north arrow and scale bar if they are still there.");
    }

    /// <summary>A profile view of the span, placed under the ones before it; answers its name and the middle to aim at.</summary>
    private (string Name, double X, double Y) ProfileViewFor(string sheet, SheetSpan span, Window window)
    {
      var name = template.Profiles.Count > 1 ? $"{sheet} profile {_profileViews + 1}" : $"{sheet} profile";
      var room = window.Height / customScale;
      var id = ProfileView.Create(alignment.ObjectId, new Point3d(place.X, _nextTop - room, 0), name, BandSetId, StyleId);
      var view = CivilObjectUtils.GetRequiredObject<ProfileView>(transaction, id, OpenMode.ForWrite);
      CivilObjectUtils.RequireAskedName(view, name, "profile view");
      view.LayerId = LookupUtils.GetObjectLayerId(civilDoc, database, transaction, null, SettingsObjectLayerType.ProfileView);
      view.StationRangeMode = StationRangeType.UserSpecified;
      // The end first when the start would pass it (a view opens on the whole road).
      view.StationEnd = span.End;
      view.StationStart = span.Start;
      var (_, note) = ProfileViewBands.Fill(transaction, view, BandSetId, BandGround, BandDesign);
      if (note != null && _profileViews == 0) warnings.Add($"Profile view bands: {note}");
      _profileViews++;
      _nextTop -= room * 1.5;

      double x = 0, y = 0;
      view.FindXYAtStationAndElevation(span.Start, (view.ElevationMin + view.ElevationMax) / 2, ref x, ref y);
      x += Math.Max(longest, span.End - span.Start) / 2; // the start at the left margin, under the plan's
      if (view.Bounds is { } bounds)
      {
        y = (bounds.MinPoint.Y + bounds.MaxPoint.Y) / 2;
        var height = bounds.MaxPoint.Y - bounds.MinPoint.Y;
        if (height > room) warnings.Add($"Profile view '{name}' is {height:0.#} high with its bands and the window shows {room:0.#}: its top and bottom are cut off. Use a profile view style with less vertical exaggeration, fewer bands, or limit its elevations.");
      }

      return (name, x, y);
    }

    /// <summary>A match line across a plan window at <paramref name="station"/>, with its text on the far side of it.</summary>
    private void MatchLine(BlockTableRecord paper, PlanView plan, double station, bool ahead, string other)
    {
      var (x, y, direction) = At(alignment, station);
      var (px, py) = plan.ToPaper(x, y);
      var along = direction + plan.Twist;
      if (PlanSheetMath.Across(px, py, along + Math.PI / 2, plan.PaperX, plan.PaperY, plan.Width, plan.Height) is not { } line)
      {
        warnings.Add($"The match line at {station:0.##} falls outside its plan window, so it wasn't drawn.");
        return;
      }

      var height = template.Paper == PlotPaperUnit.Millimeters ? 2.5 : 0.1;
      var aside = (ahead ? 1 : -1) * height * 1.2;
      var drawn = new Line(new Point3d(line.X1, line.Y1, 0), new Point3d(line.X2, line.Y2, 0))
      {
        LayerId = LookupUtils.GetObjectLayerId(civilDoc, database, transaction, null, SettingsObjectLayerType.MatchLine),
      };
      // Between the road and the line's lower end (templates keep the north arrow at the top), or its upper end when a
      // slanting line leaves clearly more room there.
      var (topX, topY, lowX, lowY) = line.Y1 >= line.Y2 ? (line.X1, line.Y1, line.X2, line.Y2) : (line.X2, line.Y2, line.X1, line.Y1);
      double RoomTo(double endX, double endY) => Math.Sqrt((endX - px) * (endX - px) + (endY - py) * (endY - py));
      var (endX, endY) = RoomTo(topX, topY) > RoomTo(lowX, lowY) * 1.25 ? (topX, topY) : (lowX, lowY);
      var text = new DBText
      {
        TextString = $"MATCH LINE STA {alignment.GetStationStringWithEquations(station)} - SEE {(other.Contains("sheet", StringComparison.OrdinalIgnoreCase) ? other : "SHEET " + other)}",
        Height = height,
        TextStyleId = database.Textstyle,
        Rotation = PlanSheetMath.Readable(along + Math.PI / 2),
        HorizontalMode = TextHorizontalMode.TextCenter,
        VerticalMode = TextVerticalMode.TextVerticalMid,
        AlignmentPoint = new Point3d((px + endX) / 2 + Math.Cos(along) * aside, (py + endY) / 2 + Math.Sin(along) * aside, 0),
        LayerId = LookupUtils.GetObjectLayerId(civilDoc, database, transaction, null, SettingsObjectLayerType.MatchLineLabeling),
      };
      foreach (var entity in new Autodesk.AutoCAD.DatabaseServices.Entity[] { drawn, text })
      {
        paper.AppendEntity(entity);
        transaction.AddNewlyCreatedDBObject(entity, true);
      }

      text.AdjustAlignment(database);
    }

    /// <summary>Turns each north arrow on the sheet as the nearest plan window is turned.</summary>
    private void TurnNorth(IEnumerable<ObjectId> copies, List<PlanView> plans)
    {
      foreach (var id in copies)
      {
        if (id.IsErased || transaction.GetObject(id, OpenMode.ForRead) is not BlockReference block) continue;
        var record = (BlockTableRecord)transaction.GetObject(block.DynamicBlockTableRecord, OpenMode.ForRead);
        if (!record.Name.Contains("north", StringComparison.OrdinalIgnoreCase)) continue;
        var plan = plans.MinBy(one => Math.Pow(one.PaperX - block.Position.X, 2) + Math.Pow(one.PaperY - block.Position.Y, 2));
        block.UpgradeOpen();
        block.Rotation += plan.Twist;
        TurnedNorth = true;
      }
    }
  }

  /// <summary>A new layout like the template's, with copies of all that is on it; <c>Copies</c> gives each original's
  /// copy.</summary>
  internal static (Layout Layout, Dictionary<ObjectId, ObjectId> Copies) CopyLayout(Transaction transaction, Database source, Transaction reading, ObjectId layoutId, string name)
  {
    var layout = (Layout)transaction.GetObject(LayoutManager.Current.CreateLayout(name), OpenMode.ForWrite);
    var from = (Layout)reading.GetObject(layoutId, OpenMode.ForRead);
    layout.CopyFrom(from);
    var paper = (BlockTableRecord)reading.GetObject(from.BlockTableRecordId, OpenMode.ForRead);
    var ids = new ObjectIdCollection(paper.Cast<ObjectId>().Where(id => !id.IsErased).ToArray());
    var map = new IdMapping();
    source.WblockCloneObjects(ids, layout.BlockTableRecordId, map, DuplicateRecordCloning.Ignore, false);
    var copies = new Dictionary<ObjectId, ObjectId>();
    foreach (IdPair pair in map)
    {
      if (pair.IsCloned && pair.IsPrimary) copies[pair.Key] = pair.Value;
    }

    return (layout, copies);
  }

  /// <summary>Aims a viewport at a point of the model from above, turned and scaled, and locks it. Its layout must be the
  /// current one. <paramref name="means"/> names the annotation scale to set; null leaves the template's.</summary>
  internal static void Look(Database database, Viewport viewport, double x, double y, double twist, double customScale, string? means)
  {
    viewport.Locked = false;
    viewport.ViewTarget = new Point3d(x, y, 0);
    viewport.ViewDirection = Vector3d.ZAxis;
    viewport.ViewCenter = Point2d.Origin;
    viewport.TwistAngle = twist;
    viewport.CustomScale = customScale;
    if (means != null) PlanProductionCommands.SetAnnotationScale(database, viewport, customScale, means);
    viewport.Locked = true;
  }

  /// <summary>CIVIL3D.INVALID_INPUT when the template is metric and the drawing isn't, or the other way round, so its own
  /// scale can't be used.</summary>
  internal static void RequireSameUnits(Database source, Database database)
  {
    if (Metric(source.Insunits) is { } metricTemplate && Metric(database.Insunits) is { } metricDrawing && metricTemplate != metricDrawing)
      throw Invalid($"The template is in {source.Insunits} and the drawing in {database.Insunits}, so the template's scale doesn't fit. Give the scale, or use a template in the drawing's units.");
  }

  /// <summary>The Viewport Type numbers Civil 3D's templates put on a viewport: its kind (1 plan, 2 profile, 3 section),
  /// then its place; none on an ordinary one.</summary>
  internal static int[] WindowMarks(Viewport viewport) =>
    viewport.GetXDataForApplication(ViewportTypeApp)?.AsArray().Where(value => value.TypeCode == (int)DxfCode.ExtendedDataInteger16)
      .Select(value => Convert.ToInt32(value.Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray() ?? [];

  /// <summary>The layout to copy: the named one, or the template's only one.</summary>
  internal static Layout ChooseLayout(Database source, Transaction reading, string? wanted)
  {
    var layouts = new List<Layout>();
    foreach (DBDictionaryEntry entry in (DBDictionary)reading.GetObject(source.LayoutDictionaryId, OpenMode.ForRead))
    {
      if (reading.GetObject(entry.Value, OpenMode.ForRead) is Layout { ModelType: false } layout) layouts.Add(layout);
    }

    layouts.Sort((one, two) => one.TabOrder.CompareTo(two.TabOrder));
    var names = string.Join(", ", layouts.Select(layout => $"'{layout.LayoutName}'"));
    return string.IsNullOrWhiteSpace(wanted)
      ? layouts.Count == 1 ? layouts[0] : throw Invalid($"Which layout of the template should the sheets copy? Give templateLayout: {names}.")
      : layouts.FirstOrDefault(layout => string.Equals(layout.LayoutName, wanted.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw Invalid($"The template has no layout '{wanted}'. It has {names}.");
  }

  /// <summary>The chosen layout and its windows. Its first viewport is the sheet itself.</summary>
  private static SheetTemplate ReadTemplate(Database source, Transaction reading, string? wanted)
  {
    var chosen = ChooseLayout(source, reading, wanted);
    var viewports = chosen.GetViewports();
    var sheet = viewports is { Count: > 0 } ? viewports[0] : ObjectId.Null;
    var found = new List<(Window Window, bool Known)>();
    foreach (ObjectId id in (BlockTableRecord)reading.GetObject(chosen.BlockTableRecordId, OpenMode.ForRead))
    {
      if (id == sheet || reading.GetObject(id, OpenMode.ForRead) is not Viewport viewport || viewport.CustomScale <= 0) continue;
      var marks = WindowMarks(viewport);
      var known = marks.Length > 0 && marks[0] is 1 or 2;
      found.Add((new Window(id, marks.Length > 0 && marks[0] == 2 ? WindowKind.Profile : WindowKind.Plan, marks.Length > 1 ? marks[1] : 0,
        viewport.CenterPoint.X, viewport.CenterPoint.Y, viewport.Width, viewport.Height, viewport.CustomScale), known));
    }

    // Marked windows only, when any is marked: the others show a key map or a legend.
    var guessed = found.All(one => !one.Known);
    var windows = found.Where(one => guessed || one.Known).Select(one => one.Window).OrderBy(one => one.Place).ThenByDescending(one => one.Y).ToList();
    if (windows.Count == 0) throw Invalid($"Layout '{chosen.LayoutName}' has no viewport to show the road in.");
    if (guessed)
    {
      if (windows.Count > 2) throw Invalid($"Layout '{chosen.LayoutName}' has {windows.Count} viewports and none is marked as plan or profile. In the template, set each one's Viewport Type (Properties, Layout Creation) and save it.");
      if (windows.Count == 2) windows[1] = windows[1] with { Kind = WindowKind.Profile };
    }

    var plans = windows.Where(window => window.Kind == WindowKind.Plan).ToList();
    var profiles = windows.Where(window => window.Kind == WindowKind.Profile).ToList();
    if (plans.Count > 0 && profiles.Count > 0 && plans.Count != profiles.Count)
      throw Invalid($"Layout '{chosen.LayoutName}' has {plans.Count} plan and {profiles.Count} profile windows; there must be as many of one as of the other, or only one kind.");
    return new SheetTemplate(chosen.ObjectId, chosen.LayoutName, plans, profiles, guessed, chosen.PlotPaperUnits,
      new SheetBox(chosen.Limits.MinPoint.X, chosen.Limits.MinPoint.Y, chosen.Limits.MaxPoint.X, chosen.Limits.MaxPoint.Y));
  }

  /// <summary>The road between two stations as a window sees it, from 61 points along it.</summary>
  private static RoadAim Aim(Alignment alignment, double start, double end)
  {
    const int Parts = 60;
    return PlanSheetMath.AimAt(Enumerable.Range(0, Parts + 1).Select(part =>
    {
      double x = 0, y = 0;
      alignment.PointLocation(part == Parts ? end : start + (end - start) * part / Parts, 0, ref x, ref y);
      return (x, y);
    }).ToList());
  }

  /// <summary>The point at a station and the road's direction there, from half a unit either side.</summary>
  private static (double X, double Y, double Direction) At(Alignment alignment, double station)
  {
    double x = 0, y = 0, backX = 0, backY = 0, aheadX = 0, aheadY = 0;
    alignment.PointLocation(station, 0, ref x, ref y);
    alignment.PointLocation(Math.Max(alignment.StartingStation, station - 0.5), 0, ref backX, ref backY);
    alignment.PointLocation(Math.Min(alignment.EndingStation, station + 0.5), 0, ref aheadX, ref aheadY);
    return (x, y, Math.Atan2(aheadY - backY, aheadX - backX));
  }

  private static Dictionary<string, object?> Said(Alignment alignment, SheetSpan span) => new()
  {
    ["startStation"] = Math.Round(span.Start, 4),
    ["endStation"] = Math.Round(span.End, 4),
    ["stations"] = $"{alignment.GetStationStringWithEquations(span.Start)} to {alignment.GetStationStringWithEquations(span.End)}",
  };

  /// <summary>Whether a unit is metric, or null when the drawing doesn't say (unitless).</summary>
  private static bool? Metric(UnitsValue units) => units switch
  {
    UnitsValue.Millimeters or UnitsValue.Centimeters or UnitsValue.Decimeters or UnitsValue.Meters or UnitsValue.Kilometers => true,
    UnitsValue.Inches or UnitsValue.Feet or UnitsValue.USSurveyFeet or UnitsValue.Yards or UnitsValue.Miles => false,
    _ => null,
  };

  /// <summary>The name with the characters a layout name can't have turned into dashes.</summary>
  internal static string PlainName(string name) => string.Concat(name.Select(letter => "<>/\\\":;?*|,=`".Contains(letter) ? '-' : letter));

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
