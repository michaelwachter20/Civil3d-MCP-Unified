// Harness checks for the ideas from the reviews built at the end of 2026, with answers worked out by hand: what "Hide text
// and pictures" refuses and masks (HiddenText.cs), which commands only change the view (AcadCommandGuard.OnlyChangesView),
// an image's place from its world file (WorldFile.cs), picking a paper by its usual name (PaperMath.ChoosePaper), section
// views on sheets (SectionSheetMath.cs), the outline of a station strip (StationStrip.cs), areas against corridor links
// (EarthworkMath.LinkAreas) and pass counts for several tolerances (DeviationMath.Counts).
// Called once from Program.cs; throws InvalidOperationException on the first failure.
using System.Text.Json.Nodes;
using Civil3DMcpPlugin;

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class ApprovedIdeasChecks
{
  public static void Run()
  {
    Hidden();
    ViewOnly();
    World();
    Paper();
    Sheets();
    Strip();
    Links();
    Tolerances();
  }

  private static void Must(bool holds, string what)
  {
    if (!holds) throw new InvalidOperationException($"Approved ideas check failed: {what}.");
  }

  private static bool Near(double one, double other, double within = 1e-9) => Math.Abs(one - other) < within;

  private static void Hidden()
  {
    foreach (var method in new[] { "getViewImage", "findDrawingText", "executeCode", "queryCode", "scriptRun", "runAcadCommand", "getCommandLine" })
    {
      Must(HiddenText.Refusal(method) != null, $"{method} is refused while text is hidden");
    }

    Must(HiddenText.Refusal("listSurfaces") == null && !HiddenText.Masks("listSurfaces"), "a surface list isn't touched");
    var answer = JsonNode.Parse("""{"blocks":[{"name":"TITLE","attributes":[{"tag":"OWNER","value":"Someone"},{"tag":"EMPTY","value":""},{"tag":"NONE","value":null}]}]}""")!;
    HiddenText.Mask("listBlockAttributes", answer);
    var attributes = answer["blocks"]![0]!["attributes"]!;
    Must((string?)attributes[0]!["value"] == HiddenText.Mark && (string?)attributes[0]!["tag"] == "OWNER", "an attribute's value is hidden and its tag stays");
    Must((string?)attributes[1]!["value"] == "" && attributes[2]!["value"] == null, "empty and missing values stay as they are");
  }

  private static void ViewOnly()
  {
    Must(AcadCommandGuard.OnlyChangesView(["_ZOOM", "_E"]), "zoom extents only changes the view");
    Must(AcadCommandGuard.OnlyChangesView(["ZOOM", "W", "0,0", "100.5,-20"]), "zoom window with points");
    Must(AcadCommandGuard.OnlyChangesView(["_.REGEN"]), "a regen");
    Must(!AcadCommandGuard.OnlyChangesView(["ZOOM", "E", "ERASE", "ALL", ""]), "a command after the zoom is a change");
    Must(!AcadCommandGuard.OnlyChangesView(["ERASE", "L", ""]), "erase is a change");
    Must(!AcadCommandGuard.OnlyChangesView([]), "nothing isn't a zoom");
    foreach (var zoom in new object[][] { ["ZOOM", "0,0", "10,10"], ["Z", "C", "5,5", 100.0], ["ZOOM", "S", "2x"], ["ZOOM", "0.5"], ["'_ZOOM", "_P"], ["REDRAWALL"] })
    {
      Must(AcadCommandGuard.OnlyChangesView(zoom), $"{string.Join(" ", zoom)} only changes the view");
    }

    // What is left over when the zoom ends runs as a command: E is ERASE, C is CIRCLE.
    foreach (var edit in new object[][] { ["ZOOM", "E", "E", "ALL", ""], ["REGEN", "E", "ALL", ""], ["ZOOM", "E", "C", "0,0", "10"], ["ZOOM", "E", ""], ["ZOOM", "E\nE"], ["ZOOM", "W", "0,0", "1,1", "P"] })
    {
      Must(!AcadCommandGuard.OnlyChangesView(edit), $"{string.Join(" ", edit)} can change the drawing");
    }
  }

  private static void World()
  {
    // Half-unit pixels, top down, the first pixel's middle at 1000.25, 1999.75: its outer corner is 1000, 2000.
    var (world, problem) = WorldFile.Parse("0.5\r\n0\r\n0\r\n-0.5\r\n1000.25\r\n1999.75\r\n");
    Must(problem == null && world != null, "a plain world file reads");
    var place = world!.Value.Place(200, 100);
    Must(Near(place.X, 1000) && Near(place.Y, 1950) && Near(place.Width, 100) && Near(place.Height, 50) && Near(place.RotationDegrees, 0), $"200 x 100 half-unit pixels cover 1000-1100, 1950-2000 (got {place})");
    var feet = world.Value.Place(200, 100, 2);
    Must(Near(feet.X, 2000) && Near(feet.Y, 3900) && Near(feet.Width, 200), "a factor scales place and size");

    // Turned a quarter left: along a row goes north, down a column goes east.
    var (turned, _) = WorldFile.Parse("0 1 1 0 10.5 20.5");
    var up = turned!.Value.Place(4, 2);
    Must(Near(up.RotationDegrees, 90) && Near(up.Width, 4) && Near(up.Height, 2) && up.Box() == (10, 20, 12, 24), $"a quarter turn (got {up.Box()})");
    Must(WorldFile.Parse("1 0 0 -1 5").Problem != null, "five numbers are refused");
    Must(WorldFile.Parse("1 0 0 -1 5 5 5").Problem != null, "seven numbers are refused");
    Must(WorldFile.Parse("1 0 zero -1 5 5").Problem!.Contains("zero"), "a word is named");
    Must(WorldFile.Parse("0 0 0 0 5 5").Problem != null, "pixels without a size are refused");
    Must(WorldFile.NamesFor(@"C:\a\photo.tif").SequenceEqual([@"C:\a\photo.tfw", @"C:\a\photo.tifw", @"C:\a\photo.wld"]), "photo.tif looks for .tfw, .tifw and .wld");
  }

  private static void Paper()
  {
    string[] media = ["ISO_A1_(594.00_x_841.00_MM)", "ANSI_D_(34.00_x_22.00_Inches)", "ANSI_full_bleed_D_(34.00_x_22.00_Inches)", "ARCH_D_(24.00_x_36.00_Inches)", "Letter_(8.50_x_11.00_Inches)"];
    Must(PaperMath.ChoosePaper(media, "ANSI D", true) == ("ANSI_full_bleed_D_(34.00_x_22.00_Inches)", false), "ANSI D landscape, full bleed first");
    Must(PaperMath.ChoosePaper(media, "arch d", true) == ("ARCH_D_(24.00_x_36.00_Inches)", true), "ARCH D only upright, so turned");
    Must(PaperMath.ChoosePaper(media, "24x36", false) == ("ARCH_D_(24.00_x_36.00_Inches)", false), "a size in inches");
    Must(PaperMath.ChoosePaper(media, "841 x 594 mm", false) == ("ISO_A1_(594.00_x_841.00_MM)", false), "a size in millimetres");
    Must(PaperMath.ChoosePaper(media, "ISO A1", false) == ("ISO_A1_(594.00_x_841.00_MM)", false), "ISO A1 by name");
    Must(PaperMath.ChoosePaper(media, "ARCH E", true) == null, "a paper the plotter hasn't got");
  }

  private static void Sheets()
  {
    // Two columns of three 10 x 10 views, 2 apart, going up then over; the window takes one column (10 x 34) or both (22 x 34).
    var views = new List<FlatBox>();
    for (var column = 0; column < 2; column++)
      for (var row = 0; row < 3; row++)
        views.Add(new FlatBox(column * 12, row * 12, column * 12 + 10, row * 12 + 10));
    Must(SectionSheetMath.Pages(views, 22, 34) is [(0, 5, _)], "both columns fit one sheet");
    var narrow = SectionSheetMath.Pages(views, 15, 34);
    Must(narrow is [(0, 2, _), (3, 5, _)] && Near(narrow[1].Box.MinX, 12), "a narrow window takes a column a sheet");
    Must(SectionSheetMath.Pages(views, 5, 5).Count == 6, "views bigger than the window each get a sheet");
    Must(SectionSheetMath.Pages([], 5, 5).Count == 0, "no views, no sheets");
    // An 80 x 50 grid with 20 of labels all round at 40 scale: 10 of them on a 20-scale sheet, 25 on a 50-scale one.
    var (grid, drawn) = (new FlatBox(20, 0, 100, 50), new FlatBox(0, -20, 120, 70));
    Must(SectionSheetMath.Labelled(grid, drawn, 0.5) == new FlatBox(10, -10, 110, 60), "labels take half the room at twice the scale");
    Must(SectionSheetMath.Labelled(grid, drawn, 1.25) == new FlatBox(-5, -25, 125, 75), "and more at a smaller one");
    Must(SectionSheetMath.Labelled(grid, new FlatBox(30, 10, 90, 40), 1) == grid, "never less than the grid");
    // Two columns whose labels share room: still one sheet each, since the grids are apart.
    List<FlatBox> grids = [new(0, 60, 80, 110), new(0, 0, 80, 50), new(90, 60, 170, 110), new(90, 0, 170, 50)];
    var labelled = grids.Select(item => new FlatBox(item.MinX - 8, item.MinY - 8, item.MaxX + 8, item.MaxY + 8)).ToList();
    Must(SectionSheetMath.Pages(labelled, 100, 130, grids) is [(0, 1, _), (2, 3, _)], "labels of the next column don't split a page");
  }

  private static void Strip()
  {
    static StripStation At(double x, double y, double nx, double ny, double left, double right) => new(x, (x, y), (x + nx * left, y + ny * left), (x - nx * right, y - ny * right));
    // Straight east, 100 long, 10 left (north) and 5 right: a plain rectangle, however many stations.
    var straight = Enumerable.Range(0, 101).Select(x => At(x, 0, 0, 1, 10, 5)).ToList();
    var (outline, problem) = StationStrip.Outline(straight);
    Must(problem == null && outline!.Count == 4, $"a straight strip has four corners (got {outline?.Count}, {problem})");
    Must(Near(Math.Abs(Area(outline!)), 1500), "and an area of 1,500");

    // A half circle of radius 50 with 10 each side: area pi (60^2 - 40^2) / 2 = 3141.59.
    StripStation Round(double degrees, double left, double right)
    {
      var angle = degrees * Math.PI / 180;
      var (c, s) = (Math.Cos(angle), Math.Sin(angle));
      return new StripStation(degrees, (50 * c, 50 * s), ((50 - left) * c, (50 - left) * s), ((50 + right) * c, (50 + right) * s));
    }

    var (curve, _) = StationStrip.Outline(Enumerable.Range(0, 361).Select(step => Round(step / 2.0, 10, 10)).ToList());
    Must(curve != null && Near(Math.Abs(Area(curve)), 1000 * Math.PI, 1), $"a curved strip keeps its area (got {(curve == null ? 0 : Area(curve))})");
    Must(StationStrip.Outline(Enumerable.Range(0, 361).Select(step => Round(step / 2.0, 60, 10)).ToList()).Problem!.Contains("left"), "wider than the radius is refused, naming the side");
    Must(StationStrip.Outline(Enumerable.Range(0, 801).Select(step => Round(step / 2.0, 10, 10)).ToList()).Problem!.Contains("crosses"), "a strip around more than a full circle is refused");
    Must(StationStrip.Outline([straight[0]]).Problem != null, "one station is no strip");

    // Two legs of 100 with an angle point between them, turned left by some degrees, 10 left and 5 right. Inside the turn
    // the strip loses 10^2 tan(d/2), outside it gains 5^2 tan(d/2).
    static List<StripStation> Bend(double degrees, double left, double right, int second = 100)
    {
      var turn = degrees * Math.PI / 180;
      var (c, s) = (Math.Cos(turn), Math.Sin(turn));
      var stations = Enumerable.Range(0, 100).Select(x => At(x, 0, 0, 1, left, right)).Append(At(100 - StationStrip.BesideAnglePoint, 0, 0, 1, left, right)).ToList();
      stations.AddRange(Enumerable.Range(0, second + 1).Select(step => step == 0 ? StationStrip.BesideAnglePoint : step).Select(along => At(100 + along * c, along * s, -s, c, left, right)));
      return stations;
    }

    // The middle of a curve is a joint as well, and isn't an angle point.
    var beside = StationStrip.BesideAnglePoint / 50 * 180 / Math.PI;
    var (middle, wrong) = StationStrip.Outline(Enumerable.Range(0, 361).Select(step => step / 2.0).Where(item => item != 90)
      .Concat([90 - beside, 90 + beside]).Order().Select(item => Round(item, 10, 10)).ToList());
    Must(middle != null && Near(Math.Abs(Area(middle)), 1000 * Math.PI, 1), $"a curve with a joint in its middle is still a curve ({wrong})");

    foreach (var degrees in new[] { 0.001, 0.02, 0.1, 5.0, 45, 90, -30 })
    {
      var bend = Math.Tan(Math.Abs(degrees) * Math.PI / 360);
      var expected = 3000 + (degrees > 0 ? 25 - 100 : 100 - 25) * bend;
      var (corner, refused) = StationStrip.Outline(Bend(degrees, 10, 5));
      Must(corner != null && Near(Math.Abs(Area(corner)), expected, 0.01), $"a bend of {degrees} degrees covers {expected:0.###} (got {(corner == null ? refused : Area(corner).ToString())})");
    }

    Must(StationStrip.Outline(Bend(90, 10, 5, 4)).Problem!.Contains("angle point"), "a leg shorter than the strip is wide is refused, saying why");
  }

  private static double Area(IReadOnlyList<(double X, double Y)> corners) =>
    corners.Select((corner, index) => (corner, next: corners[(index + 1) % corners.Count])).Sum(pair => pair.corner.X * pair.next.Y - pair.next.X * pair.corner.Y) / 2;

  private static void Links()
  {
    // Flat ground at 10. A link at 8 from -10 to 0 (cut 20), one at 11 from 2 to 6 (fill 4); the gap from 0 to 2 counts for nothing.
    (double, double)[] ground = [(-50, 10), (50, 10)];
    SectionLink Link(double from, double low, double to, double high) => new((from, low), (to, high));
    var areas = EarthworkMath.LinkAreas(ground, [Link(-10, 8, 0, 8), Link(2, 11, 6, 11)]);
    Must(Near(areas.Cut, 20) && Near(areas.Fill, 4) && Near(areas.LinkWidth, 14) && Near(areas.CoveredWidth, 14) && Near(areas.Overlap, 0), $"links with a gap (got {areas})");
    // Two links crossing over 0 to 10, one falling 10 to 0 and one rising 0 to 10: the lower is a tent 0 to 5 to 0, area 25,
    // so against ground at 10 the cut is 100 - 25.
    var crossed = EarthworkMath.LinkAreas(ground, [Link(0, 10, 10, 0), Link(0, 0, 10, 10)]);
    Must(Near(crossed.Cut, 75) && Near(crossed.Overlap, 10) && Near(crossed.LinkWidth, 10), $"the lower of two crossing links (got {crossed})");
    var partly = EarthworkMath.LinkAreas([(-5, 10), (50, 10)], [Link(-10, 8, 0, 8)]);
    Must(Near(partly.Cut, 10) && Near(partly.CoveredWidth, 5) && Near(partly.LinkWidth, 10), "ground that stops short counts only where it is");
    Must(EarthworkMath.LinkAreas(ground, []) is { Cut: 0, Fill: 0, LinkWidth: 0 }, "no links, nothing");
  }

  private static void Tolerances()
  {
    var samples = new[] { 0.01, -0.02, 0.05, -0.10 }.Select((off, index) => new DeviationSample($"{index}", 0, 0, 100, 100 + off, null))
      .Append(new DeviationSample("off", 0, 0, null, 100, "outside")).ToList();
    var (_, passed, failed, percent) = DeviationMath.Counts(samples, 0.03);
    Must(passed == 2 && failed == 2 && percent == 50, "two of four within 0.03; the shot off the surface isn't counted");
    Must(DeviationMath.Counts(samples, 1).Passed == 4 && DeviationMath.Counts([], 1).PercentPassed == null, "all within 1, and no share of nothing");
  }
}
