// LotLineMath.cs - where a straight lot line between two lots ends up when it slides, staying parallel, or swings around
// one of its ends, until one of the lots has gained or lost a given area, as Civil 3D's Slide Line and Swing Line do. Its ends follow the two lots' other boundary
// lines, round corners and along curves. Plain numbers, no Autodesk types, so tests/FileBoundaryHarness runs it.
// Caller: ParcelEditingCommands.AdjustParcelLotLineAsync, which moves the line and checks the area with Civil 3D.
namespace Civil3DMcpPlugin;

/// <summary>Slides or swings a lot line between the boundary lines its ends run along.</summary>
internal static class LotLineMath
{
  /// <summary>How finely the way is walked: this many steps for the area at the line's present length.</summary>
  private const int StepsPerArea = 200;

  /// <summary>Most steps walked, for a lot that narrows on the way.</summary>
  private const int MostSteps = 20000;

  /// <summary>An end moving more than this many times as far as the line has left its boundary line or jumped to
  /// another one (that boundary line is within about half a degree of parallel).</summary>
  private const double MostEndTravel = 100;

  /// <summary>Most one step turns a swinging line (radians), so a big area on a short line is still walked finely.</summary>
  private const double MostTurn = 0.01;

  internal readonly record struct Spot(double X, double Y)
  {
    public double To(Spot other) => Math.Sqrt((X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y));
  }

  /// <summary>One piece of a lot's boundary, in walking order: a line, or the arc through its middle.</summary>
  internal readonly record struct Piece(Spot Start, Spot Middle, Spot End)
  {
    public double Chord => Start.To(End);

    public bool IsStraight => Math.Abs(Cross(Start, End, Middle)) <= Chord * Math.Max(1e-6, Chord * 1e-9);
  }

  /// <summary>Where the line ends up, and how far it slid or, in radians, swung. <paramref name="Gained"/> is the area swept, short of what was asked when
  /// <paramref name="Reached"/> is false: the line can't slide further.</summary>
  internal sealed record Slid(Spot Start, Spot End, double Distance, double Gained, bool Reached);

  /// <summary>Whether this piece is the whole line from <paramref name="a"/> to <paramref name="b"/>, either way round.</summary>
  public static bool IsLine(Piece piece, Spot a, Spot b, double tolerance) => piece.IsStraight
    && ((piece.Start.To(a) <= tolerance && piece.End.To(b) <= tolerance) || (piece.Start.To(b) <= tolerance && piece.End.To(a) <= tolerance));

  /// <summary>
  /// Slides the line <paramref name="a"/>-<paramref name="b"/> until <paramref name="lot"/>, on one side of it, has
  /// gained <paramref name="area"/> (negative: lost). <paramref name="neighbor"/> is the lot on the other side. Null when
  /// the line isn't a piece of both.
  /// </summary>
  public static Slid? Slide(IReadOnlyList<Piece> lot, IReadOnlyList<Piece> neighbor, Spot a, Spot b, double area, double tolerance)
  {
    var own = lot.Where(piece => IsLine(piece, a, b, tolerance)).ToList();
    if (own.Count != 1 || neighbor.Count(piece => IsLine(piece, a, b, tolerance)) != 1) return null;
    // The lot lies to the left of its boundary when that runs counterclockwise, so it grows to the right.
    var outward = (SignedArea(lot) > 0 ? 1 : -1) * (area < 0 ? -1 : 1);
    var length = own[0].Chord;
    var (alongX, alongY) = ((own[0].End.X - own[0].Start.X) / length, (own[0].End.Y - own[0].Start.Y) / length);
    var (awayX, awayY) = (alongY * outward, -alongX * outward);
    var walls = lot.Concat(neighbor).Where(piece => !IsLine(piece, a, b, tolerance)).ToList();
    return Walk(walls, a, b, (awayX, awayY), Math.Abs(area));
  }

  /// <summary>
  /// Swings the line around its end <paramref name="pivot"/>, the other end <paramref name="free"/> following the lots'
  /// boundary, until <paramref name="lot"/> has gained <paramref name="area"/> (negative: lost). Null when the line isn't a
  /// piece of both lots. The answer starts at the pivot.
  /// </summary>
  public static Slid? Swing(IReadOnlyList<Piece> lot, IReadOnlyList<Piece> neighbor, Spot pivot, Spot free, double area, double tolerance)
  {
    var own = lot.Where(piece => IsLine(piece, pivot, free, tolerance)).ToList();
    if (own.Count != 1 || neighbor.Count(piece => IsLine(piece, pivot, free, tolerance)) != 1) return null;
    // As in Slide the lot grows to the right of a counterclockwise boundary: clockwise around its start, not around its end.
    var fromStart = own[0].Start.To(pivot) <= tolerance;
    var turn = (SignedArea(lot) > 0 ? -1 : 1) * (area < 0 ? -1 : 1) * (fromStart ? 1 : -1);
    var walls = lot.Concat(neighbor).Where(piece => !IsLine(piece, pivot, free, tolerance)).ToList();
    var wanted = Math.Abs(area);
    var (end, angle, swept) = (free, 0.0, 0.0);
    for (var count = 0; count < MostSteps && swept < wanted; count++)
    {
      var reach = pivot.To(end);
      var step = Math.Min(2 * wanted / (reach * reach * StepsPerArea), MostTurn);
      if (Turned(walls, pivot, end, turn * step) is not { } next) break;
      var strip = Math.Abs(Cross(pivot, end, next)) / 2;
      if (swept + strip >= wanted)
      {
        var last = (wanted - swept) / strip * step;
        if (Turned(walls, pivot, end, turn * last) is not { } there) break;
        return new Slid(pivot, there, angle + last, wanted, true);
      }

      (end, angle, swept) = (next, angle + step, swept + strip);
    }

    return new Slid(pivot, end, angle, swept, false);
  }

  /// <summary>Where the free end is after a small turn around the pivot. Null when it has no boundary left to follow, or
  /// something else now crosses the line.</summary>
  private static Spot? Turned(IReadOnlyList<Piece> walls, Spot pivot, Spot free, double angle)
  {
    var length = pivot.To(free);
    var (x, y) = ((free.X - pivot.X) / length, (free.Y - pivot.Y) / length);
    var along = (X: x * Math.Cos(angle) - y * Math.Sin(angle), Y: x * Math.Sin(angle) + y * Math.Cos(angle));
    var close = Math.Max(1e-6, length * 1e-6);
    // The boundary lines that meet at the pivot itself don't count.
    var met = walls.SelectMany(wall => Meets(wall, pivot, along)).Where(at => at > close).ToList();
    if (met.Count == 0) return null;
    Spot At(double at) => new(pivot.X + along.X * at, pivot.Y + along.Y * at);
    var there = met.MinBy(at => At(at).To(free));
    if (At(there).To(free) > length * Math.Abs(angle) * MostEndTravel + 1e-7) return null;
    return met.Any(at => at < there - close) ? null : At(there);
  }

  /// <summary>Steps the line away from where it is, adding up the strips it sweeps, until they make the area.</summary>
  private static Slid Walk(IReadOnlyList<Piece> walls, Spot a, Spot b, (double X, double Y) away, double area)
  {
    var step = area / (a.To(b) * StepsPerArea);
    var (start, end, distance, swept) = (a, b, 0.0, 0.0);
    for (var count = 0; count < MostSteps && swept < area; count++)
    {
      if (Next(walls, start, end, away, step) is not { } next) return new Slid(start, end, distance, swept, false);
      var strip = (start.To(end) + next.Start.To(next.End)) / 2 * step;
      if (swept + strip >= area)
      {
        var last = (area - swept) / strip * step;
        if (Next(walls, start, end, away, last) is not { } there) return new Slid(start, end, distance, swept, false);
        return new Slid(there.Start, there.End, distance + last, area, true);
      }

      (start, end, distance, swept) = (next.Start, next.End, distance + step, swept + strip);
    }

    return new Slid(start, end, distance, swept, swept >= area);
  }

  /// <summary>The line one step on: where it meets the boundary nearest each present end. Null when an end has no boundary
  /// left to follow, or something else now crosses the line between its ends.</summary>
  private static (Spot Start, Spot End)? Next(IReadOnlyList<Piece> walls, Spot start, Spot end, (double X, double Y) away, double step)
  {
    var length = start.To(end);
    var on = new Spot(start.X + away.X * step, start.Y + away.Y * step);
    var along = (X: (end.X - start.X) / length, Y: (end.Y - start.Y) / length);
    var met = walls.SelectMany(wall => Meets(wall, on, along)).ToList();
    if (met.Count < 2) return null;
    Spot At(double at) => new(on.X + along.X * at, on.Y + along.Y * at);
    var first = met.MinBy(at => At(at).To(start));
    var second = met.MinBy(at => At(at).To(end));
    var most = step * MostEndTravel + 1e-7;
    if (At(first).To(start) > most || At(second).To(end) > most || second - first <= length * 1e-6) return null;
    var close = Math.Max(1e-6, length * 1e-9);
    return met.Any(at => at > first + close && at < second - close) ? null : (At(first), At(second));
  }

  /// <summary>How far along the endless line through <paramref name="on"/> each crossing with this piece is.</summary>
  private static IEnumerable<double> Meets(Piece wall, Spot on, (double X, double Y) along)
  {
    if (wall.IsStraight)
    {
      var (dx, dy) = (wall.End.X - wall.Start.X, wall.End.Y - wall.Start.Y);
      var turn = along.X * dy - along.Y * dx;
      if (Math.Abs(turn) <= wall.Chord * 1e-9) yield break;
      var (ox, oy) = (wall.Start.X - on.X, wall.Start.Y - on.Y);
      var share = (ox * along.Y - oy * along.X) / turn;
      var slack = 1e-7 / Math.Max(wall.Chord, 1e-7);
      if (share >= -slack && share <= 1 + slack) yield return (ox * dy - oy * dx) / turn;
      yield break;
    }

    if (Center(wall) is not { } center) yield break;
    var radius = center.To(wall.Start);
    var middle = (center.X - on.X) * along.X + (center.Y - on.Y) * along.Y;
    var off = (center.X - on.X) * along.Y - (center.Y - on.Y) * along.X;
    if (Math.Abs(off) > radius) yield break;
    var half = Math.Sqrt(radius * radius - off * off);
    foreach (var at in new[] { middle - half, middle + half })
    {
      // On the arc when it is on the same side of the chord as the arc's middle.
      var spot = new Spot(on.X + along.X * at, on.Y + along.Y * at);
      if (Cross(wall.Start, wall.End, spot) * Math.Sign(Cross(wall.Start, wall.End, wall.Middle)) >= -1e-7 * wall.Chord) yield return at;
    }
  }

  private static Spot? Center(Piece arc)
  {
    var (bx, by, cx, cy) = (arc.Middle.X - arc.Start.X, arc.Middle.Y - arc.Start.Y, arc.End.X - arc.Start.X, arc.End.Y - arc.Start.Y);
    var twice = 2 * (bx * cy - by * cx);
    if (Math.Abs(twice) < 1e-12) return null;
    var (b, c) = (bx * bx + by * by, cx * cx + cy * cy);
    return new Spot(arc.Start.X + (cy * b - by * c) / twice, arc.Start.Y + (bx * c - cx * b) / twice);
  }

  /// <summary>Twice the area of the triangle, positive when <paramref name="spot"/> is left of the line.</summary>
  private static double Cross(Spot from, Spot to, Spot spot) => (to.X - from.X) * (spot.Y - from.Y) - (to.Y - from.Y) * (spot.X - from.X);

  /// <summary>The boundary's area, arcs taken as two chords (enough for which way round it runs).</summary>
  private static double SignedArea(IReadOnlyList<Piece> lot)
  {
    var origin = lot[0].Start;
    return lot.Sum(piece => Cross(origin, piece.Start, piece.Middle) + Cross(origin, piece.Middle, piece.End)) / 2;
  }
}
