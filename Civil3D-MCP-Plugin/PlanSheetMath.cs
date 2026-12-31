// PlanSheetMath.cs - the arithmetic of sheets along a road (PlanSheetCommands.cs): where one sheet ends and the next
// starts, how a plan window is centred and turned so its piece of road runs left to right, and where a match line crosses
// the window. No Autodesk types, so tests/FileBoundaryHarness checks it with worked-out numbers.
namespace Civil3DMcpPlugin;

/// <summary>The stations one plan window (and the profile under it) shows.</summary>
internal readonly record struct SheetSpan(double Start, double End);

/// <summary>A piece of road seen level: the middle of what it takes up, its direction (radians from east) and its size.</summary>
internal readonly record struct RoadAim(double CenterX, double CenterY, double Direction, double Width, double Height)
{
  /// <summary>The viewport twist that shows the road left to right, from 0 up to a full turn.</summary>
  public double Twist => ((-Direction % (2 * Math.PI)) + 2 * Math.PI) % (2 * Math.PI);
}

/// <summary>Splits a road over sheets and aims their windows.</summary>
internal static class PlanSheetMath
{
  private const double Tolerance = 1e-6;

  /// <summary>
  /// A piece of road given by points in order. Its direction is from the first to the last point (the first two when it
  /// ends where it starts); the box around it is measured along that direction, so a bend sits in the middle of its window.
  /// </summary>
  public static RoadAim AimAt(IReadOnlyList<(double X, double Y)> road)
  {
    if (road.Count < 2) throw new ArgumentException("A piece of road needs two points.", nameof(road));
    var (fromX, fromY) = road[0];
    var (toX, toY) = road[^1];
    if (Math.Sqrt((toX - fromX) * (toX - fromX) + (toY - fromY) * (toY - fromY)) < Tolerance) (toX, toY) = road[1];
    var direction = Math.Atan2(toY - fromY, toX - fromX);
    var (cos, sin) = (Math.Cos(direction), Math.Sin(direction));
    double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
    foreach (var (x, y) in road)
    {
      var u = (x - fromX) * cos + (y - fromY) * sin;
      var v = (y - fromY) * cos - (x - fromX) * sin;
      (minU, maxU) = (Math.Min(minU, u), Math.Max(maxU, u));
      (minV, maxV) = (Math.Min(minV, v), Math.Max(maxV, v));
    }

    var (midU, midV) = ((minU + maxU) / 2, (minV + maxV) / 2);
    return new RoadAim(fromX + midU * cos - midV * sin, fromY + midU * sin + midV * cos, direction, maxU - minU, maxV - minV);
  }

  /// <summary>The round length match lines are put on: the largest of 1, 2.5, 5, 10, 25, 50, 100, ... that is at most a
  /// tenth of what a window holds (100 for a window of 1005 feet, 50 for one of 502).</summary>
  public static double RoundStep(double longest)
  {
    var power = Math.Pow(10, Math.Floor(Math.Log10(longest / 10)));
    var step = power;
    foreach (var times in new[] { 2.5, 5.0 })
    {
      if (times * power <= longest / 10 + Tolerance) step = times * power;
    }

    return step;
  }

  /// <summary>
  /// Splits <paramref name="start"/> to <paramref name="end"/> into spans of at most <paramref name="longest"/>, each
  /// ending on a round station (a multiple of <paramref name="step"/>) and shortened until <paramref name="fits"/> says
  /// its road fits the window (a road that bends needs shorter sheets). Null when even one step doesn't fit.
  /// </summary>
  public static List<SheetSpan>? Split(double start, double end, double longest, double step, Func<double, double, bool> fits, int most = 1000)
  {
    var spans = new List<SheetSpan>();
    var from = start;
    while (end - from > Tolerance)
    {
      if (spans.Count >= most) return spans;
      if (end - from <= longest + Tolerance && fits(from, end))
      {
        spans.Add(new SheetSpan(from, end));
        break;
      }

      var to = Math.Floor((Math.Min(from + longest, end) + Tolerance) / step) * step;
      while (to - from > Tolerance && !fits(from, to)) to -= step;
      if (to - from <= Tolerance) return null;
      spans.Add(new SheetSpan(from, to));
      from = to;
    }

    return spans;
  }

  /// <summary>Spans of exactly <paramref name="length"/> (the last one what is left), whatever fits.</summary>
  public static List<SheetSpan> SplitEvery(double start, double end, double length, int most = 1000)
  {
    var spans = new List<SheetSpan>();
    for (var from = start; end - from > Tolerance && spans.Count < most; from += length)
    {
      spans.Add(new SheetSpan(from, end - from <= length + Tolerance ? end : from + length));
    }

    return spans;
  }

  /// <summary>The part of the endless line through a point, in direction <paramref name="angle"/>, that lies in a box given
  /// by its middle and size. Null when the line misses it.</summary>
  public static (double X1, double Y1, double X2, double Y2)? Across(
    double x, double y, double angle, double middleX, double middleY, double width, double height)
  {
    var (dx, dy) = (Math.Cos(angle), Math.Sin(angle));
    double from = double.MinValue, to = double.MaxValue;
    foreach (var (position, along, middle, half) in new[] { (x, dx, middleX, width / 2), (y, dy, middleY, height / 2) })
    {
      if (Math.Abs(along) < 1e-12)
      {
        if (Math.Abs(position - middle) > half) return null;
        continue;
      }

      var (one, two) = ((middle - half - position) / along, (middle + half - position) / along);
      from = Math.Max(from, Math.Min(one, two));
      to = Math.Min(to, Math.Max(one, two));
    }

    return to - from <= Tolerance ? null : (x + from * dx, y + from * dy, x + to * dx, y + to * dy);
  }

  /// <summary>The angle for text along a line so it isn't upside down: from just above -90 to 90 degrees.</summary>
  public static double Readable(double angle)
  {
    var turned = angle % Math.PI;
    if (turned > Math.PI / 2 + 1e-9) turned -= Math.PI;
    if (turned <= -Math.PI / 2 + 1e-9) turned += Math.PI;
    return turned;
  }
}
