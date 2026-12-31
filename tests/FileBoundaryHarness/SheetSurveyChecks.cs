// Harness checks, with answers worked out by hand, for points through a sheet viewport (ViewportMath.cs), sheets along a
// road (PlanSheetMath.cs), the lines a
// command printed (CommandLineText.cs), names Civil 3D numbered (NameHints.LooksRenamed), the survey network check
// (SurveyAdjustment.cs) and the points of a LandXML file (LandXmlPoints.cs). Called once from Program.cs; throws
// InvalidOperationException on the first failure.
using System.Text;
using Civil3DMcpPlugin;
using M = Civil3DMcpPlugin.SurveyAdjustment.Measurement;

internal static class SheetSurveyChecks
{
  public static void Run()
  {
    Viewports();
    SheetViews();
    SheetsAlongARoad();
    CommandLines();
    Names();
    Adjustment();
    LandXmlFiles();
  }

  private static void Viewports()
  {
    // 1" = 40', turned a quarter counterclockwise: 40 feet east of the target shows one inch up.
    var turned = new PlanView(5, 4, 6, 4, 0, 0, 1000, 2000, Math.PI / 2, 1.0 / 40);
    var (x, y) = turned.ToPaper(1040, 2000);
    Is(Near(x, 5) && Near(y, 5), "East shows as up in a view turned a quarter.");
    var offset = new PlanView(5, 4, 6, 4, 12, -7, 1000, 2000, 0.3, 0.05);
    var paper = offset.ToPaper(1033, 1980);
    var back = offset.ToWorld(paper.X, paper.Y);
    Is(Near(back.X, 1033) && Near(back.Y, 1980), "There and back is the same point.");
    Is(turned.Holds(8, 6) && !turned.Holds(8.1, 4), "The edge is inside, past it isn't.");
  }

  private static void SheetsAlongARoad()
  {
    // Match lines on round stations: a tenth of the window, rounded down to 1, 2.5 or 5 times a power of ten.
    Is(Near(PlanSheetMath.RoundStep(1005.87), 100) && Near(PlanSheetMath.RoundStep(502.9), 50) && Near(PlanSheetMath.RoundStep(250), 25) && Near(PlanSheetMath.RoundStep(95), 5), "Round steps.");

    // A 3-4-5 road: 500 long, its middle halfway, turned back to level.
    var straight = PlanSheetMath.AimAt([(0, 0), (150, 200), (300, 400)]);
    Is(Near(straight.CenterX, 150) && Near(straight.CenterY, 200) && Near(straight.Width, 500) && Near(straight.Height, 0), "A straight road's box.");
    Is(Near(straight.Twist, 2 * Math.PI - Math.Atan2(4, 3)), "Turned back by its direction.");
    var bend = PlanSheetMath.AimAt([(1000, 1000), (1100, 1050), (1200, 1000)]);
    Is(Near(bend.CenterX, 1100) && Near(bend.CenterY, 1025) && Near(bend.Width, 200) && Near(bend.Height, 50) && Near(bend.Twist, 0), "A bend sits in the middle of its box.");
    Is(Near(PlanSheetMath.AimAt([(0, 0), (0, 10), (10, 10), (0, 0)]).Direction, Math.PI / 2), "A loop goes by its first piece.");

    var spans = PlanSheetMath.Split(0, 1200, 1005.87, 100, (_, _) => true)!;
    Is(spans.SequenceEqual([new SheetSpan(0, 1000), new SheetSpan(1000, 1200)]), "Two sheets for 1200 feet.");
    spans = PlanSheetMath.Split(1050, 3000, 1005.87, 100, (_, _) => true)!;
    Is(spans.SequenceEqual([new SheetSpan(1050, 2000), new SheetSpan(2000, 3000)]), "The first match line is on a round station.");
    spans = PlanSheetMath.Split(0, 1000, 1005.87, 100, (from, to) => to - from <= 450)!;
    Is(spans.SequenceEqual([new SheetSpan(0, 400), new SheetSpan(400, 800), new SheetSpan(800, 1000)]), "Shorter sheets where the road bends too much.");
    Is(PlanSheetMath.Split(0, 1000, 1005.87, 100, (_, _) => false) == null, "Nothing fits.");
    Is(PlanSheetMath.SplitEvery(0, 1700, 900).SequenceEqual([new SheetSpan(0, 900), new SheetSpan(900, 1700)]), "A length asked for.");

    Is(PlanSheetMath.Across(5, 5, Math.PI / 2, 5, 4, 10, 6) is var (x1, y1, x2, y2) && Near(x1, 5) && Near(y1, 1) && Near(x2, 5) && Near(y2, 7), "Straight up through a window.");
    Is(PlanSheetMath.Across(0, 0, Math.PI / 4, 0, 0, 4, 2) is var (a1, b1, a2, b2) && Near(a1, -1) && Near(b1, -1) && Near(a2, 1) && Near(b2, 1), "Slanting: cut by top and bottom.");
    Is(PlanSheetMath.Across(20, 0, Math.PI / 2, 0, 0, 4, 2) == null, "Beside the window.");
    Is(Near(PlanSheetMath.Readable(Math.PI), 0) && Near(PlanSheetMath.Readable(-Math.PI / 2), Math.PI / 2) && Near(PlanSheetMath.Readable(Math.PI / 2), Math.PI / 2) && Near(PlanSheetMath.Readable(3 * Math.PI / 4), -Math.PI / 4), "Text is never upside down.");
  }

  private static void SheetViews()
  {
    var sheet = new SheetBox(0, 0, 12, 9);
    var empty = new SheetBox(1e20, 1e20, -1e20, -1e20);
    Is(SheetView.IsLost(35362.84, 25000, 126392, 65000, sheet, empty), "The model's view left on a new sheet (seen live).");
    Is(SheetView.IsLost(40000, 50000, 100, 50, sheet, empty), "A small view far off the sheet.");
    Is(!SheetView.IsLost(6, 4.5, 13, 9.5, sheet, empty) && !SheetView.IsLost(3, 2, 2, 1, sheet, empty), "The whole sheet, and zoomed in on it.");
    Is(!SheetView.IsLost(60, 4.5, 100, 50, sheet, empty), "Zoomed out a few times is the user's own view.");
    Is(!SheetView.IsLost(45, 4, 5, 5, sheet, new SheetBox(0, 0, 50, 9)), "Looking at notes kept beside the sheet.");
    Is(!SheetView.IsLost(40000, 50000, 100, 50, empty, empty), "No sheet size: left alone.");
    var (width, height) = SheetView.Fit(sheet, 2);
    Is(Near(height, 9.45) && Near(width, 18.9), "A wide view is as high as the sheet plus a margin.");
    Is(Near(SheetView.Fit(sheet, 1).Width, 12.6), "A square one is as wide.");
  }

  private static void CommandLines()
  {
    var before = new[] { "a", "b", "Command:" };
    Is(CommandLineText.New(before, new[] { "a", "b", "Command: LINE", "First point:", " " }).SequenceEqual(new[] { "Command: LINE", "First point:" }), "What came after the old lines.");
    Is(CommandLineText.New(before, new[] { "b", "Command: LINE" }).SequenceEqual(new[] { "Command: LINE" }), "Old lines that scrolled off the top.");
    Is(CommandLineText.New(before, new[] { "x", "y" }).Count == 2, "Nothing old left: all new.");
    Is(CommandLineText.New(Array.Empty<string>(), new[] { "x" }).Count == 1, "Nothing before: all new.");
  }

  private static void Names()
  {
    Is(NameHints.LooksRenamed("EG (1)") && NameHints.LooksRenamed("Road CL (12)"), "A number Civil 3D added.");
    Is(!NameHints.LooksRenamed("Pipe - (1)") && !NameHints.LooksRenamed("EG") && !NameHints.LooksRenamed("EG (new)"), "Its own numbering and plain names.");
  }

  private static void Adjustment()
  {
    // Point 2 due east of point 1, measured 10.00 and 10.02, each good to 0.01: 10.01, good to 0.01 / sqrt 2.
    var start = new Dictionary<int, (double E, double N)> { [1] = (0, 0), [2] = (10.3, 0.2) };
    var quarter = Math.PI / 2;
    var measured = new List<M> { new(M.Azimuth, 1, 2, 0, quarter, 1e-5), new(M.Distance, 1, 2, 0, 10.00, 0.01), new(M.Distance, 1, 2, 0, 10.02, 0.01) };
    var solved = SurveyAdjustment.Solve(start, new[] { 2 }, measured);
    var point = solved.Points.Single();
    Is(Near(point.Easting, 10.01, 1e-7) && Near(point.Northing, 0, 1e-7) && Near(point.ShiftEast, -0.29, 1e-7), "The mean of the two distances.");
    Is(Near(point.SigmaEast, 0.01 / Math.Sqrt(2), 1e-9) && Near(point.SigmaNorth, 10.01e-5, 1e-9), "Its expected error east and north.");
    Is(solved.Redundancy == 1 && Near(solved.ReferenceFactor, Math.Sqrt(2), 1e-6), "Two misses of one sigma over one to spare.");
    Is(solved.Residuals[0].Sigmas == null && Near(solved.Residuals[2].Sigmas ?? 0, Math.Sqrt(2), 1e-6), "Nothing checks the azimuth; the distances check each other.");

    // Exact angles and distances around a loop from two control points: the free points come back where they are.
    var truth = new Dictionary<int, (double E, double N)> { [1] = (5000, 5000), [2] = (5000, 5300), [3] = (5250, 5310), [4] = (5240, 4990) };
    double Angle(int at, int from, int to) => SurveyAdjustment.Azimuth(truth[at], truth[to]) - SurveyAdjustment.Azimuth(truth[at], truth[from]);
    var loop = new List<M>();
    foreach (var (back, at, to) in new[] { (1, 2, 3), (2, 3, 4), (3, 4, 1), (4, 1, 2) })
    {
      loop.Add(new M(M.Angle, at, to, back, Angle(at, back, to), 5e-5));
      loop.Add(new M(M.Distance, at, to, 0, SurveyAdjustment.Distance(truth[at], truth[to]), 0.01));
    }

    var guess = new Dictionary<int, (double E, double N)>(truth) { [3] = (5251.5, 5308), [4] = (5238, 4991) };
    var exact = SurveyAdjustment.Solve(guess, new[] { 3, 4 }, loop);
    Is(exact.Points.All(one => Near(one.Easting, truth[one.Point].E, 1e-5) && Near(one.Northing, truth[one.Point].N, 1e-5)), "Exact measurements give the true points.");
    Is(exact.Redundancy == 4 && exact.ReferenceFactor < 1e-3, "And miss nothing.");
    // One distance 0.5 wrong: the misses are far bigger than expected, and a distance is the worst of them.
    var wrong = loop.ToList();
    wrong[3] = wrong[3] with { Value = wrong[3].Value + 0.5 };
    var found = SurveyAdjustment.Solve(guess, new[] { 3, 4 }, wrong);
    Is(found.Residuals.MaxBy(one => Math.Abs(one.Sigmas ?? 0))!.Of == wrong[3] && found.ReferenceFactor > found.High, "The wrong distance is the worst.");

    Refuses(() => SurveyAdjustment.Solve(start, new[] { 2 }, measured.Take(1).ToList()), "point 2", "An azimuth alone doesn't fix a point.");
    Refuses(() => SurveyAdjustment.Solve(start, Array.Empty<int>(), measured), "free", "Nothing to adjust.");
  }

  private static void LandXmlFiles()
  {
    static (IReadOnlyList<LandXmlPoints.Point> Points, string Unit) Read(string xml) => LandXmlPoints.Read(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
    const string head = "<LandXML xmlns=\"http://www.landxml.org/schema/LandXML-1.2\"><Units><Imperial linearUnit=\"USSurveyFoot\"/></Units><CgPoints>";
    var (points, unit) = Read(head + "<CgPoint name=\"101\" desc=\"IP\">3937 7874 39.37</CgPoint><CgPoint name=\"CP-A\" code=\"MON\"> 3937\n 7874 </CgPoint><CgPoint pntRef=\"101\"/></CgPoints></LandXML>");
    Is(unit == "USSurveyFoot" && points.Count == 2, "Two points; a reference to one isn't another.");
    Is(points[0] is { Number: 101, Description: "IP" } && Near(points[0].Northing, 1200) && Near(points[0].Easting, 2400) && Near(points[0].Elevation ?? 0, 12), "Northing first, survey feet to metres.");
    Is(points[1] is { Number: null, Name: "CP-A", Description: "MON", Elevation: null }, "A named point without a height.");
    Refuses(() => Read("<LandXML><Units><Imperial linearUnit=\"cubit\"/></Units></LandXML>"), "cubit", "An unknown unit.");
    Refuses(() => Read("<LandXML/>"), "unit", "No unit at all.");
    Refuses(() => Read("<Other/>"), "LandXML", "Another kind of XML.");
    Refuses(() => Read("not xml"), "XML", "Not XML.");
    Refuses(() => Read(head + "<CgPoint name=\"5\">1 two</CgPoint></CgPoints></LandXML>"), "two", "A word where a number belongs.");
    Refuses(() => Read("<!DOCTYPE x [<!ENTITY a \"b\">]>" + head + "</CgPoints></LandXML>"), "XML", "A DTD isn't followed.");
  }

  private static void Refuses(Action act, string says, string what)
  {
    try { act(); }
    catch (Exception exception) when (exception is InvalidOperationException or FormatException)
    {
      Is(exception.Message.Contains(says), $"{what} Said: {exception.Message}");
      return;
    }

    throw new InvalidOperationException($"{what} Wasn't refused.");
  }

  private static bool Near(double a, double b, double within = 1e-9) => Math.Abs(a - b) <= within;

  private static void Is(bool holds, string what)
  {
    if (!holds) throw new InvalidOperationException(what);
  }
}
