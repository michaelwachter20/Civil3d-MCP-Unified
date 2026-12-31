// Average-end-area earthwork arithmetic behind civil3d_quantity_takeoff earthwork_by_sections
// (QuantityCommands.QtyEarthworkBySectionsAsync): the cut and fill area between a ground and a design section line,
// split exactly where the two cross, and the volumes, cumulative totals and mass ordinates between stations. The
// idea of sampling two surfaces across an alignment, with no sample lines, comes from the review of
// arihov/civil3d-mcp-bridge (MIT); written for this plugin. No Autodesk types and no drawing access:
// tests/FileBoundaryHarness compiles and tests this file without Civil 3D.
using System;
using System.Collections.Generic;
using System.Linq;

namespace Civil3DMcpPlugin;

/// <summary>The cut and fill area of one cross section, and the offsets both surfaces cover there.</summary>
public sealed record SectionAreas(double Cut, double Fill, double CoveredFrom, double CoveredTo)
{
  /// <summary>The width both lines cover (0 when they don't overlap).</summary>
  public double CoveredWidth => double.IsNaN(CoveredFrom) ? 0 : CoveredTo - CoveredFrom;
}

/// <summary>A station's section areas, the input to <see cref="EarthworkMath.AverageEndArea"/>.</summary>
public sealed record StationAreas(double Station, double CutArea, double FillArea);

/// <summary>One row of an average-end-area table: the section at <paramref name="Station"/> and the volumes from the
/// previous station to it (0 on the first row), with running totals and the mass ordinate.</summary>
public sealed record EarthworkRow(
  double Station, double CutArea, double FillArea, double CutVolume, double FillVolume,
  double CumulativeCut, double CumulativeFill, double MassOrdinate);

/// <summary>A piece of a corridor link in its section, from left to right (offset, elevation).</summary>
public sealed record SectionLink((double Offset, double Elevation) From, (double Offset, double Elevation) To);

/// <summary>The areas between the ground and a section's links: the width the links span, the part of it the ground
/// covers too, and the width where links lie over each other.</summary>
public sealed record LinkSectionAreas(double Cut, double Fill, double LinkWidth, double CoveredWidth, double Overlap);

/// <summary>One loop of the mass diagram: its stations, the largest ordinate in it and where, whether it closes at a
/// balance point, the volume moved from cut to fill inside it, and what is left over (positive) or missing (negative)
/// at its end, 0 when it closes.</summary>
public sealed record HaulLoop(double From, double To, double Peak, double PeakStation, bool Balanced, double Moved, double LeftOver);

/// <summary>Section areas and average-end-area volumes, in the drawing's units (areas in square units, volumes cubed).</summary>
public static class EarthworkMath
{
  /// <summary>
  /// The cut and fill area between <paramref name="ground"/> and <paramref name="design"/>, each a list of (offset,
  /// elevation) along the same section line. Only where both lines exist is counted; between their points both are
  /// straight. Cut is ground above design, fill design above ground; a segment where they cross is split at the
  /// crossing, so neither is netted against the other. Both areas are positive.
  /// </summary>
  public static SectionAreas Areas(IReadOnlyList<(double Offset, double Elevation)> ground, IReadOnlyList<(double Offset, double Elevation)> design)
  {
    var g = Clean(ground);
    var d = Clean(design);
    if (g.Count < 2 || d.Count < 2) return new SectionAreas(0, 0, double.NaN, double.NaN);
    var from = Math.Max(g[0].Offset, d[0].Offset);
    var to = Math.Min(g[^1].Offset, d[^1].Offset);
    if (to - from <= 1e-9) return new SectionAreas(0, 0, double.NaN, double.NaN);

    var offsets = g.Select(p => p.Offset).Concat(d.Select(p => p.Offset))
      .Where(offset => offset > from && offset < to)
      .Append(from).Append(to)
      .OrderBy(offset => offset)
      .ToList();

    double cut = 0, fill = 0;
    for (var i = 1; i < offsets.Count; i++)
    {
      var left = offsets[i - 1];
      var right = offsets[i];
      var width = right - left;
      if (width <= 1e-12) continue;
      var a = At(d, left) - At(g, left);   // design above ground: + is fill
      var b = At(d, right) - At(g, right);
      if (a >= 0 && b >= 0) fill += (a + b) / 2 * width;
      else if (a <= 0 && b <= 0) cut += -(a + b) / 2 * width;
      else
      {
        // The lines cross inside this segment: two triangles either side of the crossing.
        var crossing = width * a / (a - b);
        var first = a * crossing / 2;
        var second = b * (width - crossing) / 2;
        if (a > 0) { fill += first; cut += -second; }
        else { cut += -first; fill += second; }
      }
    }

    return new SectionAreas(cut, fill, from, to);
  }

  /// <summary>
  /// The cut and fill area between <paramref name="ground"/> and the <paramref name="links"/> of a section, which need
  /// not join up: a gap between them counts for nothing. Where links lie over each other the lower one is the design,
  /// and that width is given back as <c>Overlap</c>.
  /// </summary>
  public static LinkSectionAreas LinkAreas(IReadOnlyList<(double Offset, double Elevation)> ground, IReadOnlyList<SectionLink> links)
  {
    static double On(SectionLink link, double offset) =>
      link.From.Elevation + (link.To.Elevation - link.From.Elevation) * (offset - link.From.Offset) / (link.To.Offset - link.From.Offset);
    var wide = links.Where(link => link.To.Offset - link.From.Offset > 1e-9).ToList();
    var offsets = wide.SelectMany(link => new[] { link.From.Offset, link.To.Offset }).ToList();
    // Where two links cross the lower one changes, so that is a break too.
    for (var i = 0; i < wide.Count; i++)
    {
      for (var j = i + 1; j < wide.Count; j++)
      {
        var from = Math.Max(wide[i].From.Offset, wide[j].From.Offset);
        var to = Math.Min(wide[i].To.Offset, wide[j].To.Offset);
        if (to - from <= 1e-9) continue;
        var (a, b) = (On(wide[i], from) - On(wide[j], from), On(wide[i], to) - On(wide[j], to));
        if (a * b < 0) offsets.Add(from + (to - from) * a / (a - b));
      }
    }

    offsets.Sort();
    double cut = 0, fill = 0, linkWidth = 0, covered = 0, overlap = 0;
    for (var i = 1; i < offsets.Count; i++)
    {
      var (left, right) = (offsets[i - 1], offsets[i]);
      if (right - left <= 1e-9) continue;
      var middle = (left + right) / 2;
      var here = wide.Where(link => link.From.Offset < middle && link.To.Offset > middle).OrderBy(link => On(link, middle)).ToList();
      if (here.Count == 0) continue;
      linkWidth += right - left;
      if (here.Count > 1 && On(here[^1], middle) - On(here[0], middle) > 1e-6) overlap += right - left;
      var areas = Areas(ground, new[] { (left, On(here[0], left)), (right, On(here[0], right)) });
      cut += areas.Cut;
      fill += areas.Fill;
      covered += areas.CoveredWidth;
    }

    return new LinkSectionAreas(cut, fill, linkWidth, covered, overlap);
  }

  /// <summary>
  /// Average-end-area volumes between consecutive stations (sorted here): (A1 + A2) / 2 times the distance, cut and
  /// fill apart. The mass ordinate is cumulative cut times <paramref name="cutFactor"/> minus cumulative fill times
  /// <paramref name="fillFactor"/> (shrink or swell factors, 1 for none): rising where cut is left over, falling where
  /// fill must be brought in. No curvature correction.
  /// </summary>
  public static List<EarthworkRow> AverageEndArea(IReadOnlyList<StationAreas> sections, double cutFactor = 1.0, double fillFactor = 1.0)
  {
    var sorted = sections.OrderBy(section => section.Station).ToList();
    var rows = new List<EarthworkRow>(sorted.Count);
    double cumulativeCut = 0, cumulativeFill = 0;
    for (var i = 0; i < sorted.Count; i++)
    {
      double cutVolume = 0, fillVolume = 0;
      if (i > 0)
      {
        var length = sorted[i].Station - sorted[i - 1].Station;
        cutVolume = (sorted[i - 1].CutArea + sorted[i].CutArea) / 2 * length;
        fillVolume = (sorted[i - 1].FillArea + sorted[i].FillArea) / 2 * length;
      }

      cumulativeCut += cutVolume;
      cumulativeFill += fillVolume;
      rows.Add(new EarthworkRow(sorted[i].Station, sorted[i].CutArea, sorted[i].FillArea, cutVolume, fillVolume,
        cumulativeCut, cumulativeFill, cumulativeCut * cutFactor - cumulativeFill * fillFactor));
    }

    return rows;
  }

  /// <summary>
  /// The mass-haul reading of <paramref name="rows"/>: where the mass ordinate comes back to zero (balance points: cut
  /// and fill, with their factors, are equal from the start to there), and the loops between them. In a loop above zero
  /// the material moves up-station (cut before fill), below it down-station. The volume moved is every
  /// stretch of the ordinate away from zero added up (the peak alone is only right for one hump), less what the loop ends
  /// with. A crossing
  /// between two sections is placed on the straight line between their ordinates. The last loop is open when the
  /// ordinate doesn't end at zero: that much is left over (positive) or missing.
  /// Idea from the 2026-12-29 reviews (medmonie, ideas only; new-acad); written fresh.
  /// </summary>
  public static (List<double> BalancePoints, List<HaulLoop> Loops) Balance(IReadOnlyList<EarthworkRow> rows)
  {
    var points = new List<double>();
    var loops = new List<HaulLoop>();
    if (rows.Count < 2) return (points, loops);
    // Rounding noise of large volumes isn't a balance point.
    var zero = Math.Max(1e-9, rows.Max(row => Math.Abs(row.MassOrdinate)) * 1e-9);
    var from = rows[0].Station;
    double peak = 0, peakStation = from, away = 0, before = 0;
    void Close(double station, bool balanced)
    {
      if (Math.Abs(peak) > zero) loops.Add(new HaulLoop(from, station, peak, peakStation, balanced, balanced ? away : Math.Max(0, away - Math.Abs(before)), balanced ? 0 : before));
      if (balanced) points.Add(station);
      from = station;
      peak = away = before = 0;
      peakStation = station;
    }

    for (var index = 1; index < rows.Count; index++)
    {
      double last = rows[index - 1].MassOrdinate, now = rows[index].MassOrdinate;
      if (Math.Abs(now) <= zero)
      {
        if (Math.Abs(last) > zero) Close(rows[index].Station, true);
        else if (Math.Abs(peak) <= zero) from = rows[index].Station;
        continue;
      }

      if (Math.Abs(last) > zero && last * now < 0)
      {
        Close(rows[index - 1].Station + (rows[index].Station - rows[index - 1].Station) * last / (last - now), true);
      }

      away += Math.Max(0, Math.Abs(now) - Math.Abs(before));
      before = now;
      if (Math.Abs(now) > Math.Abs(peak))
      {
        peak = now;
        peakStation = rows[index].Station;
      }
    }

    if (Math.Abs(peak) > zero) Close(rows[^1].Station, false);
    return (points, loops);
  }

  /// <summary>How many sections <see cref="Stations"/> would give, worked out without building the list, so a tiny
  /// interval is refused before it can fill memory (or loop forever where the step is below a double's resolution).</summary>
  public static double SectionCount(double start, double end, double interval) =>
    interval > 0 && end > start ? Math.Ceiling((end - start) / interval - 1e-9) + 1 : 1;

  /// <summary>
  /// The stations to section: <paramref name="start"/>, every <paramref name="interval"/> after it, and
  /// <paramref name="end"/> (no near-duplicate at the end). Refuses (ArgumentOutOfRangeException) more than
  /// <paramref name="maximum"/> sections or a step too small to move the station.
  /// </summary>
  public static List<double> Stations(double start, double end, double interval, int maximum = 100_000)
  {
    if (!(interval > 0) || SectionCount(start, end, interval) > maximum || start + interval == start)
    {
      throw new ArgumentOutOfRangeException(nameof(interval), $"Interval {interval} gives more than {maximum} sections.");
    }

    var stations = new List<double>();
    for (var k = 0; ; k++)
    {
      var station = start + k * interval;
      if (station > end - 1e-6) break;
      stations.Add(station);
    }

    stations.Add(end);
    return stations;
  }

  /// <summary>Points sorted by offset, with exact duplicates of an offset dropped.</summary>
  private static List<(double Offset, double Elevation)> Clean(IReadOnlyList<(double Offset, double Elevation)> points) =>
    points.Where(p => !double.IsNaN(p.Elevation) && !double.IsInfinity(p.Elevation))
      .OrderBy(p => p.Offset)
      .Aggregate(new List<(double Offset, double Elevation)>(), (list, p) =>
      {
        if (list.Count == 0 || p.Offset - list[^1].Offset > 1e-9) list.Add(p);
        return list;
      });

  /// <summary>The line's elevation at <paramref name="offset"/>, straight between its points (inside its range).</summary>
  private static double At(List<(double Offset, double Elevation)> line, double offset)
  {
    if (offset <= line[0].Offset) return line[0].Elevation;
    if (offset >= line[^1].Offset) return line[^1].Elevation;
    var upper = line.FindIndex(p => p.Offset >= offset);
    var (o1, e1) = line[upper - 1];
    var (o2, e2) = line[upper];
    return e1 + (e2 - e1) * (offset - o1) / (o2 - o1);
  }
}
