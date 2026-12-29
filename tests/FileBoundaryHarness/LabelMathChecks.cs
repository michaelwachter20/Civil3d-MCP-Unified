// Harness checks for the geometry of the Extras tab's label check (Civil3D-MCP-Plugin/Extras/LabelMath.cs), with answers
// worked out by hand. Called once from Program.cs; throws InvalidOperationException on the first failure.

using Civil3DMcpPlugin.Extras;

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class LabelMathChecks
{
  public static void Run()
  {
    // A text's corners as AutoCAD gives them (top-left, top-right, bottom-left, bottom-right) become an outline.
    var text = LabelMath.Hull(new[] { new P2(0, 1), new P2(4, 1), new P2(0, 0), new P2(4, 0) });
    Assert(text.Length == 4, "The outline has four corners.");
    Assert(LabelMath.Hull(new[] { new P2(1, 1), new P2(1, 1), new P2(1, 1) }).Length == 1, "An empty text has no outline.");

    // Overlap depth: side by side, deep, inside one another, apart.
    Near(LabelMath.Overlap(text, Rect(3.9, 0, 4, 1)), 0.1, "0.1 deep from the side.");
    Near(LabelMath.Overlap(text, Rect(0, 0.75, 4, 1)), 0.25, "0.25 deep from above.");
    Near(LabelMath.Overlap(text, Rect(1, 0.4, 1, 0.2)), 0.6, "A text inside another has to clear the nearer edge.");
    Near(LabelMath.Overlap(text, Rect(5, 0, 4, 1)), -1, "A gap of 1.");

    // Two labels turned 45 degrees, close but clear of each other: their level boxes overlap, they don't.
    var a = Turned(0, 0, 4, 1, 45);
    var b = Turned(2, 0, 4, 1, 45);
    Assert(Box2.Of(a).Touches(Box2.Of(b)), "The level boxes overlap.");
    Near(LabelMath.Overlap(a, b), 1 - Math.Sqrt(2), "The turned labels are 0.41 apart.");
    Assert(LabelMath.Overlap(a, Turned(1, 0, 4, 1, 45)) > 0.29, "Closer together they do overlap.");

    // The smallest rectangle follows the text's angle.
    var smallest = LabelMath.SmallestRectangle(Turned(7, 3, 4, 1, 30));
    var sides = new[] { (smallest[1] - smallest[0]).Length, (smallest[2] - smallest[1]).Length }.OrderBy(side => side).ToArray();
    Near(sides[0], 1, "Short side.");
    Near(sides[1], 4, "Long side.");
    Assert(LabelMath.SmallestRectangle(Array.Empty<P2>()).Length == 0, "Nothing drawn, no rectangle.");

    // A leader through a text, past it, ending in it, along its edge's outside.
    Near(LabelMath.LengthInside(new Seg(new P2(-1, 0.5), new P2(6, 0.5)), text), 4, "Right through.");
    Near(LabelMath.LengthInside(new Seg(new P2(-1, 0.5), new P2(1.5, 0.5)), text), 1.5, "Ending inside.");
    Near(LabelMath.LengthInside(new Seg(new P2(1, 0.2), new P2(1, 0.8)), text), 0.6, "All of it inside.");
    Near(LabelMath.LengthInside(new Seg(new P2(-1, 2), new P2(6, 2)), text), 0, "Past it.");
    Near(LabelMath.LengthInside(new Seg(new P2(-3, 0.5), new P2(-1, 0.5)), text), 0, "Pointing at it but short.");

    // A label's own leader: back through its text, along the text's edge (an underline), ending beside it.
    var block = LabelMath.SmallestRectangle(text);
    Assert(LabelMath.Strikes(new Seg(new P2(6, 0.5), new P2(-0.5, 0.5)), block, 1), "The text lies over its own leader.");
    Assert(!LabelMath.Strikes(new Seg(new P2(-1, 0), new P2(4, 0)), block, 1), "An underline is fine.");
    Assert(!LabelMath.Strikes(new Seg(new P2(-3, 0.5), new P2(0, 0.5)), block, 1), "A leader up to the text is fine.");
    Assert(LabelMath.Side(new P2(-2, 1)) == (-1, 1) && LabelMath.Side(new P2(1e-9, -3)) == (0, -1), "The way a step goes.");
    Assert(LabelMath.Slide(new P2(0.1, 0.1), default, new P2(4, 4), new P2(6, 5)) == new P2(0.1, 0.1), "The arrow stays at the point.");
    Assert(LabelMath.Slide(new P2(3.5, 4), default, new P2(4, 4), new P2(6, 5)) == new P2(5.5, 5), "The elbow goes with the text.");

    Assert(LabelMath.Cross(new Seg(new P2(0, 0), new P2(2, 2)), new Seg(new P2(0, 2), new P2(2, 0))), "Leaders that cross.");
    Assert(!LabelMath.Cross(new Seg(new P2(0, 0), new P2(2, 2)), new Seg(new P2(2, 2), new P2(4, 0))), "Leaders that only meet.");

    // The viewport's edge, also when its shape isn't a rectangle (an L).
    var viewport = Rect(0, 0, 10, 10);
    Near(LabelMath.OutsideBy(Rect(8, 5, 4, 1), viewport), 2, "Cut off by 2.");
    Near(LabelMath.OutsideBy(Rect(4, 5, 4, 1), viewport), 0, "All in view.");
    var ell = new[] { new P2(0, 0), new P2(10, 0), new P2(10, 5), new P2(5, 5), new P2(5, 10), new P2(0, 10) };
    Assert(LabelMath.Inside(new P2(2, 8), ell) && !LabelMath.Inside(new P2(8, 8), ell), "The corner cut out of an L isn't in view.");

    // Spots: the nearest first, starting on the side the label is on, none further than the limit.
    var spots = LabelMath.Spots(new P2(-1, 0), 2).ToList();
    Near(spots[0].X, -2.4, "The first spot is on the label's own side.");
    Near(spots[0].Y, 0, "And straight out.");
    Assert(spots.Zip(spots.Skip(1)).All(pair => pair.Second.Length >= pair.First.Length - 1e-9), "Nearest first.");
    Near(spots.Max(spot => spot.Length), LabelMath.FurthestMove * 2, "Never further than the limit.");
    Assert(spots.Select(spot => (Math.Round(spot.X, 6), Math.Round(spot.Y, 6))).Distinct().Count() == spots.Count, "No spot twice.");
  }

  private static P2[] Rect(double x, double y, double width, double height) =>
    new[] { new P2(x, y), new P2(x + width, y), new P2(x + width, y + height), new P2(x, y + height) };

  /// <summary>A rectangle turned about its first corner.</summary>
  private static P2[] Turned(double x, double y, double width, double height, double degrees)
  {
    var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
    return Rect(0, 0, width, height).Select(p => new P2(x + p.X * cos - p.Y * sin, y + p.X * sin + p.Y * cos)).ToArray();
  }

  private static void Near(double actual, double expected, string what)
  {
    if (Math.Abs(actual - expected) > 1e-9) throw new InvalidOperationException($"Label geometry: {what} Expected {expected}, got {actual}.");
  }

  private static void Assert(bool condition, string what)
  {
    if (!condition) throw new InvalidOperationException($"Label geometry: {what}");
  }
}
