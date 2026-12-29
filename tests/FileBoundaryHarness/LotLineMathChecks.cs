// Checks of the plugin's LotLineMath (sliding a lot line to an area) against answers worked by hand. Called by Program.cs.
using Civil3DMcpPlugin;
using static Civil3DMcpPlugin.LotLineMath;

internal static class LotLineMathChecks
{
  public static void Run()
  {
    // Two lots of 100 deep side by side, 100 and 100 wide, sharing the line at x = 100.
    var left = Lot((0, 0), (100, 0), (100, 100), (0, 100));
    var right = Lot((100, 0), (200, 0), (200, 100), (100, 100));
    var (a, b) = (new Spot(100, 0), new Spot(100, 100));
    var wider = Slide(left, right, a, b, 1500, 1e-4)!;
    Check(wider.Reached && Near(wider.Distance, 15) && Near(wider.Start.X, 115) && Near(wider.Start.Y, 0) && Near(wider.End.X, 115), "A lot didn't grow by 1500.");
    var narrower = Slide(left, right, a, b, -2500, 1e-4)!;
    Check(narrower.Reached && Near(narrower.Start.X, 75) && Near(narrower.End.X, 75), "A lot didn't shrink by 2500.");
    // Whichever way round the lots' boundaries run, and whichever end comes first.
    Check(Near(Slide(Turned(left), right, b, a, 1500, 1e-4)!.Start.X, 115), "The way round the boundary changed the answer.");
    Check(Near(Slide(right, left, a, b, 1500, 1e-4)!.Start.X, 85), "The neighbor didn't grow the other way.");

    // The lot can't take more than its neighbor has.
    var most = Slide(left, right, a, b, 12000, 1e-4)!;
    Check(!most.Reached && most.Gained is > 9000 and < 10001, "The line slid past the end of the neighbor.");

    // Slanted sides: at x the lots are 100 + x/2 deep, so growing by 5000 from x = 100 ends where x²/4 + 100x = 17500.
    var low = Lot((0, 0), (100, 0), (100, 150), (0, 100));
    var high = Lot((100, 0), (200, 0), (200, 200), (100, 150));
    var slanted = Slide(low, high, new Spot(100, 0), new Spot(100, 150), 5000, 1e-4)!;
    var x = -200 + Math.Sqrt(40000 + 4 * 17500);
    Check(slanted.Reached && Near(slanted.Start.X, x) && Near(slanted.End.Y, 100 + x / 2), "The ends didn't follow the slanted side.");

    // Round a corner: the neighbor's side bends at x = 120, from flat to rising 1:1. 100 x 20 = 2000, then 100 + u deep.
    var bent = Lot((100, 0), (200, 0), (200, 180), (120, 100), (100, 100));
    var corner = Slide(left, bent, a, b, 2000 + 1050, 1e-4)!;
    Check(corner.Reached && Math.Abs(corner.Start.X - 130) < 0.01 && Math.Abs(corner.End.Y - 110) < 0.01, "The line didn't follow the corner.");

    // Along a curve: the front is a quarter-ish arc of radius 500; both ends must lie exactly on the boundary.
    Spot OnArc(double at) => new(at, 500 - Math.Sqrt(500 * 500 - at * at));
    var curvedLeft = new List<Piece> { new(OnArc(0), OnArc(50), OnArc(100)), Line(OnArc(100), new(100, 200)), Line(new(100, 200), new(0, 200)), Line(new(0, 200), OnArc(0)) };
    var curvedRight = new List<Piece> { new(OnArc(100), OnArc(150), OnArc(200)), Line(OnArc(200), new(200, 200)), Line(new(200, 200), new(100, 200)), Line(new(100, 200), OnArc(100)) };
    var curved = Slide(curvedLeft, curvedRight, OnArc(100), new Spot(100, 200), 1000, 1e-4)!;
    Check(curved.Reached && Near(curved.Start.Y, OnArc(curved.Start.X).Y) && Near(curved.End.Y, 200), "An end left the curve.");

    // At survey-size coordinates the answer is the same.
    var far = Slide(Moved(left), Moved(right), new Spot(2_500_100, 700_000), new Spot(2_500_100, 700_100), 1500, 1e-4)!;
    Check(far.Reached && Math.Abs(far.Start.X - 2_500_115) < 1e-5, "Large coordinates changed the answer.");

    // A line that isn't the whole boundary between the two lots is refused.
    var backs = Lot((100, 0), (200, 0), (200, 50), (100, 50));
    Check(Slide(left, backs, a, b, 100, 1e-4) == null, "A line bordering two lots on one side was taken.");

    // Swinging around its foot: the top end runs along y = 100, sweeping a triangle 100 high, so 1500 is 30 along.
    var swung = Swing(left, right, a, b, 1500, 1e-4)!;
    Check(swung.Reached && swung.Start == a && Near(swung.End.X, 130) && Near(swung.End.Y, 100) && Near(swung.Distance, Math.Atan(0.3)), "A lot didn't grow by 1500 around its foot.");
    Check(Near(Swing(left, right, a, b, -2500, 1e-4)!.End.X, 50), "A lot didn't shrink by 2500 around its foot.");
    Check(Swing(left, right, b, a, 1500, 1e-4)! is var top && Near(top.End.X, 130) && Near(top.End.Y, 0), "A lot didn't grow around its top.");
    Check(Near(Swing(Turned(left), right, a, b, 1500, 1e-4)!.End.X, 130), "The way round the boundary changed the swing.");
    Check(Near(Swing(right, left, a, b, 1500, 1e-4)!.End.X, 70), "The neighbor didn't grow the other way.");
    // Past the neighbor's far corner: 5000 to the corner, then down its side, 100 x 50 / 2 more.
    Check(Swing(left, right, a, b, 7500, 1e-4)! is { Reached: true } round && Near(round.End.X, 200) && Math.Abs(round.End.Y - 50) < 0.01, "The swing didn't go round the corner.");
    Check(Swing(left, right, a, b, 12000, 1e-4)! is { Reached: false, Gained: > 9000 and < 10001 }, "The line swung past the end of the neighbor.");
    Check(Swing(curvedLeft, curvedRight, new Spot(100, 200), OnArc(100), 1000, 1e-4)! is { Reached: true } onCurve && Near(onCurve.End.Y, OnArc(onCurve.End.X).Y), "The swinging end left the curve.");
    Check(Swing(left, backs, a, b, 100, 1e-4) == null, "A line bordering two lots on one side was swung.");
    Console.WriteLine("Lot line slide and swing checks passed.");
  }

  private static Piece Line(Spot from, Spot to) => new(from, new((from.X + to.X) / 2, (from.Y + to.Y) / 2), to);

  private static List<Piece> Lot(params (double X, double Y)[] corners) =>
    corners.Select((corner, index) => Line(new(corner.X, corner.Y), new(corners[(index + 1) % corners.Length].X, corners[(index + 1) % corners.Length].Y))).ToList();

  private static List<Piece> Turned(List<Piece> lot) => lot.AsEnumerable().Reverse().Select(piece => new Piece(piece.End, piece.Middle, piece.Start)).ToList();

  private static List<Piece> Moved(List<Piece> lot)
  {
    static Spot Far(Spot spot) => new(spot.X + 2_500_000, spot.Y + 700_000);
    return lot.Select(piece => new Piece(Far(piece.Start), Far(piece.Middle), Far(piece.End))).ToList();
  }

  private static bool Near(double actual, double expected) => Math.Abs(actual - expected) < 1e-4;

  private static void Check(bool holds, string message)
  {
    if (!holds) throw new InvalidOperationException(message);
  }
}
