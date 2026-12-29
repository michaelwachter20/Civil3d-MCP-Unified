// LabelMath.cs - the plane geometry behind the label overlap check: outlines around turned text, how deep two outlines
// overlap, how much of a leader runs through a text, and where to try a label next. Everything is in one flat coordinate
// system (the viewport's own, see SheetView), and every tolerance is a share of the text height, so inches, feet and
// metres need no special cases. No Civil 3D types, so the .NET harness tests it (tests/FileBoundaryHarness).
namespace Civil3DMcpPlugin.Extras;

/// <summary>A point in the plane.</summary>
internal readonly record struct P2(double X, double Y)
{
  public static P2 operator +(P2 a, P2 b) => new(a.X + b.X, a.Y + b.Y);
  public static P2 operator -(P2 a, P2 b) => new(a.X - b.X, a.Y - b.Y);
  public static P2 operator *(P2 a, double k) => new(a.X * k, a.Y * k);
  public double Dot(P2 b) => X * b.X + Y * b.Y;
  public double Cross(P2 b) => X * b.Y - Y * b.X;
  public double Length => Math.Sqrt(X * X + Y * Y);
}

/// <summary>A straight piece of a leader, a border or linework.</summary>
internal readonly record struct Seg(P2 A, P2 B);

/// <summary>A level box, for skipping pairs that are nowhere near each other.</summary>
internal readonly record struct Box2(double MinX, double MinY, double MaxX, double MaxY)
{
  public static readonly Box2 Empty = new(double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
  public bool IsEmpty => MinX > MaxX;
  public P2 Center => new((MinX + MaxX) / 2, (MinY + MaxY) / 2);
  public Box2 With(P2 p) => new(Math.Min(MinX, p.X), Math.Min(MinY, p.Y), Math.Max(MaxX, p.X), Math.Max(MaxY, p.Y));
  public Box2 Grown(double by) => IsEmpty ? this : new(MinX - by, MinY - by, MaxX + by, MaxY + by);
  public bool Touches(Box2 o) => MinX <= o.MaxX && o.MinX <= MaxX && MinY <= o.MaxY && o.MinY <= MaxY;
  public bool Contains(P2 p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinY && p.Y <= MaxY;
  public static Box2 Of(IEnumerable<P2> points) => points.Aggregate(Empty, (box, p) => box.With(p));
}

/// <summary>Outlines, overlaps and candidate spots for labels.</summary>
internal static class LabelMath
{
  /// <summary>The convex outline around the points, counter-clockwise, without repeats. Points in any order: AutoCAD
  /// gives a text's corners top-left, top-right, bottom-left, bottom-right, which isn't an outline.</summary>
  public static P2[] Hull(IEnumerable<P2> points)
  {
    var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
    if (sorted.Count < 3) return sorted.ToArray();
    var hull = new List<P2>();
    foreach (var pass in new[] { sorted, Enumerable.Reverse(sorted).ToList() })
    {
      var start = hull.Count;
      foreach (var p in pass)
      {
        while (hull.Count - start >= 2 && (hull[^1] - hull[^2]).Cross(p - hull[^1]) <= 0) hull.RemoveAt(hull.Count - 1);
        hull.Add(p);
      }

      hull.RemoveAt(hull.Count - 1);
    }

    return hull.ToArray();
  }

  /// <summary>The corners of the smallest rectangle, at any angle, that holds all the points (empty for no points).</summary>
  public static P2[] SmallestRectangle(IEnumerable<P2> points)
  {
    var hull = Hull(points);
    if (hull.Length == 0) return hull;
    P2[]? best = null;
    var bestArea = double.MaxValue;
    for (var i = 0; i < hull.Length; i++)
    {
      var edge = hull[(i + 1) % hull.Length] - hull[i];
      var u = edge.Length > 1e-12 ? edge * (1 / edge.Length) : new P2(1, 0);
      var v = new P2(-u.Y, u.X);
      double u0 = hull.Min(p => p.Dot(u)), u1 = hull.Max(p => p.Dot(u)), v0 = hull.Min(p => p.Dot(v)), v1 = hull.Max(p => p.Dot(v));
      var area = (u1 - u0) * (v1 - v0);
      if (area >= bestArea) continue;
      bestArea = area;
      best = new[] { u * u0 + v * v0, u * u1 + v * v0, u * u1 + v * v1, u * u0 + v * v1 };
    }

    return best!;
  }

  /// <summary>
  /// How deep two convex outlines overlap (separating-axis test): the least distance one must move to clear the other.
  /// Negative when they are apart; then it is at most the gap between them.
  /// </summary>
  public static double Overlap(P2[] a, P2[] b)
  {
    if (a.Length < 2 || b.Length < 2) return double.NegativeInfinity;
    var least = double.MaxValue;
    foreach (var outline in new[] { a, b })
    {
      for (var i = 0; i < outline.Length; i++)
      {
        var edge = outline[(i + 1) % outline.Length] - outline[i];
        if (edge.Length < 1e-12) continue;
        var axis = new P2(edge.Y, -edge.X) * (1 / edge.Length);
        double a0 = double.MaxValue, a1 = double.MinValue, b0 = double.MaxValue, b1 = double.MinValue;
        foreach (var p in a) { var d = p.Dot(axis); a0 = Math.Min(a0, d); a1 = Math.Max(a1, d); }
        foreach (var p in b) { var d = p.Dot(axis); b0 = Math.Min(b0, d); b1 = Math.Max(b1, d); }
        // The way out is to either side, so a small outline inside a big one still has to clear the nearer edge.
        least = Math.Min(least, Math.Min(a1 - b0, b1 - a0));
      }
    }

    return least;
  }

  /// <summary>The length of <paramref name="seg"/> that lies inside a counter-clockwise convex outline (0 outside).</summary>
  public static double LengthInside(Seg seg, P2[] outline)
  {
    if (outline.Length < 3) return 0;
    var d = seg.B - seg.A;
    double t0 = 0, t1 = 1;
    for (var i = 0; i < outline.Length; i++)
    {
      var edge = outline[(i + 1) % outline.Length] - outline[i];
      var side = edge.Cross(seg.A - outline[i]);
      var along = edge.Cross(d);
      if (Math.Abs(along) < 1e-15)
      {
        if (side < 0) return 0;
        continue;
      }

      var t = -side / along;
      if (along > 0) t0 = Math.Max(t0, t); else t1 = Math.Min(t1, t);
      if (t0 >= t1) return 0;
    }

    return (t1 - t0) * d.Length;
  }

  /// <summary>
  /// Whether a label's own leader runs through its text. Civil 3D can put the text on the far side of the leader's end,
  /// back over the leader. A leader along the text's edge (an underline) is fine, so the text counts a little smaller.
  /// </summary>
  public static bool Strikes(Seg leader, P2[] block, double textHeight) => LengthInside(leader, Shrunk(block, 0.2 * textHeight)) > 0;

  /// <summary>A rectangle made smaller by the same amount on every side (at most to a line).</summary>
  private static P2[] Shrunk(P2[] rectangle, double by)
  {
    if (rectangle.Length != 4) return rectangle;
    P2 In(P2 from, P2 to)
    {
      var d = to - from;
      return d.Length < 1e-12 ? d : d * (Math.Min(by, d.Length / 2) / d.Length);
    }

    return Enumerable.Range(0, 4).Select(i => rectangle[i] + In(rectangle[i], rectangle[(i + 1) % 4]) + In(rectangle[i], rectangle[(i + 3) % 4])).ToArray();
  }

  /// <summary>Which way a step goes: left, straight or right, and down, level or up. Civil 3D lays a dragged label out by
  /// this, so within one side the text only slides along.</summary>
  public static (int X, int Y) Side(P2 step)
  {
    int Way(double part) => Math.Abs(part) < 1e-6 * step.Length ? 0 : Math.Sign(part);
    return (Way(step.X), Way(step.Y));
  }

  /// <summary>Where a leader's or border's corner goes when the label's end slides from one step to another: along with the
  /// label, unless it is at the point's end of the leader, which stays.</summary>
  public static P2 Slide(P2 p, P2 anchor, P2 from, P2 to) => (p - anchor).Length < (p - (anchor + from)).Length ? p : p + (to - from);

  /// <summary>Whether two pieces cross each other (touching ends don't count).</summary>
  public static bool Cross(Seg s, Seg t)
  {
    double Side(P2 a, P2 b, P2 p) => (b - a).Cross(p - a);
    return Side(s.A, s.B, t.A) * Side(s.A, s.B, t.B) < 0 && Side(t.A, t.B, s.A) * Side(t.A, t.B, s.B) < 0;
  }

  /// <summary>Whether a point is inside an outline of any shape (a clipped viewport's edge).</summary>
  public static bool Inside(P2 p, IReadOnlyList<P2> outline)
  {
    var inside = false;
    for (int i = 0, j = outline.Count - 1; i < outline.Count; j = i++)
    {
      var (a, b) = (outline[i], outline[j]);
      if (a.Y > p.Y != b.Y > p.Y && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
    }

    return inside;
  }

  /// <summary>How far a point is from the nearest edge of an outline.</summary>
  public static double DistanceToEdge(P2 p, IReadOnlyList<P2> outline)
  {
    var least = double.MaxValue;
    for (var i = 0; i < outline.Count; i++)
    {
      var a = outline[i];
      var d = outline[(i + 1) % outline.Count] - a;
      var length = d.Dot(d);
      var t = length < 1e-24 ? 0 : Math.Clamp((p - a).Dot(d) / length, 0, 1);
      least = Math.Min(least, (p - (a + d * t)).Length);
    }

    return least;
  }

  /// <summary>How far outside the edge the worst corner is: 0 when the whole text is inside.</summary>
  public static double OutsideBy(P2[] text, IReadOnlyList<P2> edge) =>
    text.Select(p => Inside(p, edge) ? 0 : DistanceToEdge(p, edge)).DefaultIfEmpty(0).Max();

  /// <summary>How far a label may go from its point, in text heights (about half an inch on the sheet for 0.08" text).</summary>
  public const double FurthestMove = 6.5;

  private const double NearestMove = 1.2;

  private const int Rings = 16;

  /// <summary>
  /// The spots to try for a label, as steps from its point: the nearest first, and at each distance the direction the
  /// label already has first, so a label stays on its own side when it can.
  /// </summary>
  public static IEnumerable<P2> Spots(P2 direction, double textHeight)
  {
    var start = direction.Length < 1e-12 ? Math.PI / 4 : Math.Atan2(direction.Y, direction.X);
    for (var ring = 0; ring <= Rings; ring++)
    {
      var distance = NearestMove + (FurthestMove - NearestMove) * ring / Rings;
      for (var step = 0; step < 24; step++)
      {
        var turn = (step + 1) / 2 * (step % 2 == 0 ? -1 : 1) * Math.PI / 12;
        yield return new P2(Math.Cos(start + turn), Math.Sin(start + turn)) * (distance * textHeight);
      }
    }
  }
}
