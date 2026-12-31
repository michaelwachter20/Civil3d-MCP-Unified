// StationStrip.cs - the outline of a strip along an alignment (between two stations, so far left and so far right), for
// volumes clipped to a station range: civil3d_quantity_takeoff surface_volume and civil3d_corridor compute_volumes
// (QuantityCommands.StationRegion). No Autodesk types: tests/FileBoundaryHarness/ApprovedIdeasChecks.cs checks it
// without Civil 3D. The idea of clipping a volume to a station range is from the review of
// datatodecisions2026/civil3d-mcp (no license, so the idea only).
using System;
using System.Collections.Generic;
using System.Linq;

namespace Civil3DMcpPlugin;

/// <summary>One station of a strip: the place on the alignment and its left and right edge.</summary>
internal readonly record struct StripStation(double Station, (double X, double Y) Center, (double X, double Y) Left, (double X, double Y) Right);

internal static class StationStrip
{
  /// <summary>How far either side of an angle point the caller puts its two stations, in drawing units.</summary>
  internal const double BesideAnglePoint = 1e-5;
  private const double SamePlace = 1e-3;
  /// <summary>Turning tighter than this radius between two stations at one place is an angle point, not a curve.</summary>
  private const double SharpestCurve = 0.05;

  /// <summary>
  /// The closed outline (last corner not repeated) of the strip through <paramref name="stations"/>, in station order:
  /// up the left edge and back down the right one, without corners that lie within <paramref name="tolerance"/> of the
  /// line between their neighbours. At an angle point (two stations at one place looking different ways, which the caller
  /// puts either side of it) both edges run to the corner where the two sides' offsets meet. Null with a reason when an
  /// edge runs backwards (the strip is wider than a curve's radius), a corner has no such place, or the outline crosses
  /// itself: a volume inside such an outline would mean nothing.
  /// </summary>
  public static (List<(double X, double Y)>? Outline, string? Problem) Outline(IReadOnlyList<StripStation> stations, double tolerance = 0.001)
  {
    if (stations.Count < 2) return (null, "it needs at least two stations");
    for (var i = 1; i < stations.Count; i++)
    {
      if (Distance(stations[i - 1].Center, stations[i].Center) <= SamePlace) continue; // a joint: Edge makes one place of it
      var (before, here) = (stations[i - 1], stations[i]);
      var (dx, dy) = (here.Center.X - before.Center.X, here.Center.Y - before.Center.Y);
      foreach (var (from, to, side) in new[] { (before.Left, here.Left, "left"), (before.Right, here.Right, "right") })
      {
        if ((to.X - from.X) * dx + (to.Y - from.Y) * dy < -1e-9)
        {
          return (null, $"the {side} edge folds back on itself near station {here.Station:0.##}: the strip is wider there than the curve's radius");
        }
      }
    }

    var (leftEdge, leftProblem) = Edge(stations, item => item.Left, "left");
    var (rightEdge, rightProblem) = Edge(stations, item => item.Right, "right");
    if ((leftProblem ?? rightProblem) is { } problem) return (null, problem);
    var left = Thin(leftEdge, tolerance);
    var right = Thin(rightEdge, tolerance);
    right.Reverse();
    var corners = new List<(double X, double Y)>();
    foreach (var corner in left.Concat(right))
    {
      // With a width of 0 on one side the edges share nothing, but the ends of a strip can: a corner counts once.
      if (corners.Count == 0 || Distance(corners[^1], corner) > tolerance) corners.Add(corner);
    }

    if (corners.Count > 1 && Distance(corners[0], corners[^1]) <= tolerance) corners.RemoveAt(corners.Count - 1);
    if (corners.Count < 3) return (null, "it has no width");
    return CrossesItself(corners) ? (null, "the strip crosses itself: use a shorter station range or smaller widths") : (corners, null);
  }

  /// <summary>Whether the alignment turns at once between two stations: they are at one place, and their edges aren't.</summary>
  private static bool IsAnglePoint(StripStation before, StripStation here)
  {
    var apart = Distance(before.Center, here.Center);
    if (apart > SamePlace) return false;
    var (one, other) = (Across(before), Across(here));
    // The middle of a curve is a geometry point too: there the turn is only what the curve does over that little way.
    return Math.Abs(one.X * other.Y - one.Y * other.X) > Math.Max(apart / SharpestCurve, 1e-9) || one.X * other.X + one.Y * other.Y < 0;
  }

  /// <summary>The direction to the left at a station, one long.</summary>
  private static (double X, double Y) Across(StripStation station)
  {
    var length = Distance(station.Left, station.Right);
    return length <= 0 ? (0, 0) : ((station.Left.X - station.Right.X) / length, (station.Left.Y - station.Right.Y) / length);
  }

  /// <summary>One edge of the strip, with its corners at angle points: outside a turn the two offsets are carried on to
  /// where they meet, inside it they are cut back to where they cross.</summary>
  private static (List<(double X, double Y)> Line, string? Problem) Edge(IReadOnlyList<StripStation> stations, Func<StripStation, (double X, double Y)> side, string name)
  {
    var line = new List<(double X, double Y)> { side(stations[0]) };
    var floor = 0; // the last corner: nothing before it is cut back again
    for (var i = 1; i < stations.Count; i++)
    {
      var (before, here) = (stations[i - 1], stations[i]);
      var width = Distance(here.Center, side(here));
      if (width > 0 && !IsAnglePoint(before, here) && Distance(before.Center, here.Center) <= SamePlace)
      {
        // One place on a curve or tangent, or a turn too small to matter: one point, so the edge can't step back.
        line[^1] = side(here);
        continue;
      }

      if (width <= 0 || !IsAnglePoint(before, here))
      {
        line.Add(side(here));
        continue;
      }

      var (one, other) = (Across(before), Across(here));
      var turnsLeft = one.X * other.Y - one.Y * other.X > 0;
      if (turnsLeft != (name == "left"))
      {
        var together = 1 + one.X * other.X + one.Y * other.Y;
        // A turn sharper than 120 degrees would carry the corner far out: there the edge goes straight across.
        if (together > 0.5)
        {
          var sign = name == "left" ? width : -width;
          line.Add((here.Center.X + sign * (one.X + other.X) / together, here.Center.Y + sign * (one.Y + other.Y) / together));
        }

        line.Add(side(here));
        continue;
      }

      var crossed = false;
      for (var next = i + 1; next < stations.Count && !crossed && !IsAnglePoint(stations[next - 1], stations[next]); next++)
      {
        for (var back = line.Count - 2; back >= floor && !crossed; back--)
        {
          if (Crossing(line[back], line[back + 1], side(stations[next - 1]), side(stations[next])) is not { } corner) continue;
          line.RemoveRange(back + 1, line.Count - back - 1);
          line.Add(corner);
          floor = line.Count - 1;
          line.Add(side(stations[next]));
          i = next;
          crossed = true;
        }
      }

      if (!crossed) return (line, $"the {name} edge has no corner at the angle point near station {here.Station:0.##}: the strip is too wide for the length of road beside it");
    }

    return (line, null);
  }

  /// <summary>Where two segments cross or touch, or null.</summary>
  private static (double X, double Y)? Crossing((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d)
  {
    var (abX, abY, cdX, cdY) = (b.X - a.X, b.Y - a.Y, d.X - c.X, d.Y - c.Y);
    var cross = abX * cdY - abY * cdX;
    if (cross == 0) return null;
    var along = ((c.X - a.X) * cdY - (c.Y - a.Y) * cdX) / cross;
    var other = ((c.X - a.X) * abY - (c.Y - a.Y) * abX) / cross;
    return along is >= -1e-9 and <= 1 + 1e-9 && other is >= -1e-9 and <= 1 + 1e-9 ? (a.X + along * abX, a.Y + along * abY) : null;
  }

  /// <summary>The points of an open line without those within <paramref name="tolerance"/> of the line that stays (Douglas-Peucker, no recursion).</summary>
  internal static List<(double X, double Y)> Thin(IReadOnlyList<(double X, double Y)> line, double tolerance)
  {
    if (line.Count < 3) return line.ToList();
    var keep = new bool[line.Count];
    keep[0] = keep[^1] = true;
    var open = new Stack<(int From, int To)>();
    open.Push((0, line.Count - 1));
    while (open.Count > 0)
    {
      var (from, to) = open.Pop();
      var (worst, at) = (tolerance, -1);
      for (var i = from + 1; i < to; i++)
      {
        var away = Away(line[i], line[from], line[to]);
        if (away > worst) (worst, at) = (away, i);
      }

      if (at < 0) continue;
      keep[at] = true;
      open.Push((from, at));
      open.Push((at, to));
    }

    return line.Where((_, index) => keep[index]).ToList();
  }

  private static double Distance((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

  /// <summary>How far a point is from the segment between two others.</summary>
  private static double Away((double X, double Y) point, (double X, double Y) from, (double X, double Y) to)
  {
    var (dx, dy) = (to.X - from.X, to.Y - from.Y);
    var length = dx * dx + dy * dy;
    if (length <= 0) return Distance(point, from);
    var along = Math.Clamp(((point.X - from.X) * dx + (point.Y - from.Y) * dy) / length, 0, 1);
    return Distance(point, (from.X + along * dx, from.Y + along * dy));
  }

  /// <summary>Whether two sides of the closed outline that aren't neighbours cross.</summary>
  private static bool CrossesItself(List<(double X, double Y)> corners)
  {
    static double Turn((double X, double Y) a, (double X, double Y) b, (double X, double Y) c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    var count = corners.Count;
    for (var i = 0; i < count; i++)
    {
      var (a, b) = (corners[i], corners[(i + 1) % count]);
      for (var j = i + 2; j < count; j++)
      {
        if (i == 0 && j == count - 1) continue;
        var (c, d) = (corners[j], corners[(j + 1) % count]);
        if (Turn(a, b, c) * Turn(a, b, d) < 0 && Turn(c, d, a) * Turn(c, d, b) < 0) return true;
      }
    }

    return false;
  }
}
