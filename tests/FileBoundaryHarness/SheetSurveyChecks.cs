// Harness checks, with answers worked out by hand, for points through a sheet viewport (ViewportMath.cs), the lines a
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
