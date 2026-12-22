// Harness checks for AlignmentPiMath, the PI table of an alignment (AlignmentCommands.GetAlignmentPiTableAsync):
// known answers from the test drawing's CL-RADII-TEST (two 90-degree curves, R 60 and R 90, whose PIs Civil 3D gives as
// (1100, 700) at 2+00 and (1100, 900) at 3+74.25, read live 2026-12-10), an angle point between two lines, and a curve
// at the alignment's end. Program.cs calls AlignmentPiChecks.Run(); the first failed check throws.

using Civil3DMcpPlugin;

/// <summary>Offline checks of AlignmentPiMath (run by Program.cs).</summary>
public static class AlignmentPiChecks
{
  private static void Assert(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }

  private static bool Near(double? value, double expected, double tolerance = 1e-3) =>
    value is { } actual && Math.Abs(actual - expected) <= tolerance;

  /// <summary>Runs every check; throws InvalidOperationException on the first that fails.</summary>
  public static void Run()
  {
    // CL-RADII-TEST: east, a left 90 (R 60) to north, a right 90 (R 90) to east.
    var quarter60 = Math.PI * 60 / 2;
    var quarter90 = Math.PI * 90 / 2;
    var pieces = new List<AlignmentPiece>
    {
      new("line", 0, 140, 900, 700, 1040, 700, null),
      new("arc", 140, 140 + quarter60, 1040, 700, 1100, 760, 60),
      new("line", 140 + quarter60, 190 + quarter60, 1100, 760, 1100, 810, null),
      new("arc", 190 + quarter60, 190 + quarter60 + quarter90, 1100, 810, 1190, 900, 90),
      new("line", 190 + quarter60 + quarter90, 300 + quarter60 + quarter90, 1190, 900, 1300, 900, null),
    };
    var table = AlignmentPiMath.Table(pieces);
    Assert(table.Count == 4 && table[0].Kind == "start" && table[^1].Kind == "end", "The table must be start, two PIs, end.");
    var first = table[1];
    Assert(Near(first.X, 1100) && Near(first.Y, 700) && Near(first.Station, 200), "The first PI must be (1100, 700) at 2+00.");
    Assert(Near(first.Deflection, 90) && first.Side == "left" && Near(first.Tangent, 60) && first.Radii.SequenceEqual(new[] { 60.0 }),
      "The first curve is a 90-degree left turn, T 60, R 60.");
    var second = table[2];
    Assert(Near(second.X, 1100) && Near(second.Y, 900) && Near(second.Station, 374.248), "The second PI must be (1100, 900) at 3+74.25.");
    Assert(Near(second.Deflection, -90) && second.Side == "right" && Near(second.Tangent, 90), "The second curve is a 90-degree right turn, T 90.");

    // Two lines meeting at an angle, no curve: a PI at the joint.
    var angle = AlignmentPiMath.Table(new List<AlignmentPiece>
    {
      new("line", 0, 100, 0, 0, 100, 0, null),
      new("line", 100, 100 + Math.Sqrt(2) * 50, 100, 0, 150, -50, null),
    });
    Assert(angle.Count == 3 && Near(angle[1].Station, 100) && Near(angle[1].Deflection, -45) && angle[1].Note == "angle point, no curve",
      "Two lines at 45 degrees make an angle point at the joint.");

    // Two lines in a straight run make no PI.
    Assert(AlignmentPiMath.Table(new List<AlignmentPiece>
    {
      new("line", 0, 50, 0, 0, 50, 0, null),
      new("line", 50, 100, 50, 0, 100, 0, null),
    }).Count == 2, "Two collinear lines make no PI.");

    // A loop: east, 270 degrees to the left (R 60), then south across its own start. Not a 90-degree right turn.
    var loop = AlignmentPiMath.Table(new List<AlignmentPiece>
    {
      new("line", 0, 100, 0, 0, 100, 0, null),
      new("arc", 100, 100 + 3 * quarter60, 100, 0, 40, 60, 60),
      new("line", 100 + 3 * quarter60, 200 + 3 * quarter60, 40, 60, 40, -40, null),
    });
    Assert(loop.Count == 3 && Near(loop[1].Deflection, 270) && loop[1].Side == "left" && loop[1].Tangent == null && loop[1].Note!.Contains("more than 180"),
      "A 270-degree left loop turns 270 degrees left and has no PI ahead.");

    // A curve at the end has no ahead tangent: listed with a note, not a made-up PI.
    var end = AlignmentPiMath.Table(new List<AlignmentPiece>
    {
      new("line", 0, 100, 0, 0, 100, 0, null),
      new("arc", 100, 100 + quarter60, 100, 0, 160, 60, 60),
    });
    Assert(end.Count == 3 && end[1].Tangent == null && end[1].Note!.Contains("no tangent"), "A curve at the end gets a note, not a PI.");

    LandXmlRoundTrip();
  }

  /// <summary>LandXml writes an alignment (line, arc, spiral) and its profiles, and reads the same counts and lengths
  /// back; coordinates go out as "northing easting"; a spiral's tangent end is INF; units are LandXML's names.</summary>
  private static void LandXmlRoundTrip()
  {
    var alignment = new LxAlignment("CL-1", 0, 300, new List<LxPiece>
    {
      new("line", 0, 100, new LxPoint(1000, 2000), new LxPoint(1100, 2000)),
      new("spiral", 100, 50, new LxPoint(1100, 2000), new LxPoint(1150, 2005), RadiusStart: double.PositiveInfinity, RadiusEnd: 200, SpiralType: "clothoid"),
      new("arc", 150, 150, new LxPoint(1150, 2005), new LxPoint(1280, 2070), Center: new LxPoint(1130, 2200), Radius: 200, Clockwise: false),
    }, new List<LxProfile>
    {
      new("FG", false, new List<LxPvi> { new(0, 100), new(150, 104, "parabola", Length: 80), new(300, 101) }),
      new("EG", true, new List<LxPvi> { new(0, 99), new(100, 100.5), new(300, 102) }),
    });
    var xml = LandXml.Write(new[] { alignment }, "foot", false, "test", new DateTime(2026, 12, 10, 12, 0, 0));
    Assert(xml.Contains("<Start>2000 1000</Start>"), "LandXML coordinates are northing then easting.");
    Assert(xml.Contains("radiusStart=\"INF\"") && xml.Contains("linearUnit=\"foot\"") && xml.Contains("<ParaCurve length=\"80\">150 104</ParaCurve>"),
      "Spiral INF, the unit name and the vertical curve must be written as LandXML has them.");
    var back = LandXml.Read(xml);
    Assert(back.Count == 1 && back[0].Name == "CL-1" && back[0].Pieces == 3 && Math.Abs(back[0].PieceLength - 300) < 1e-9,
      "Reading back gives the alignment with its three pieces adding up to its length.");
    Assert(back[0].Profiles.Count == 2 && back[0].Profiles[0].Points == 3 && back[0].Profiles[1].Surface && back[0].Profiles[1].Points == 3,
      "Reading back gives both profiles with their points.");
    Assert(LandXml.Unit("USSurveyFeet") == ("USSurveyFoot", false) && LandXml.Unit("Meters") == ("meter", true) && LandXml.Unit("Undefined") == null,
      "Unit names must map to LandXML's.");
  }
}
