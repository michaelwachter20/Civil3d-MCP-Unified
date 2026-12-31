// DeviationMath.cs - the statistics of an as-built check (SurfaceDeviationCommands.cs): built minus design at each
// sample, tolerance pass/fail, mean, mean absolute error, RMSE and the worst samples. Plain C# with no Autodesk types,
// so the .NET harness (tests/FileBoundaryHarness) checks it without Civil 3D. Idea from HorizunGroup/horizun-civil3d-mcp
// (Apache-2.0, SurfaceComparison.cs), written for this plugin: samples that can't be paired are counted with a reason,
// never as zero, and the sums are scaled so huge elevations can't overflow.

namespace Civil3DMcpPlugin;

/// <summary>One sample: where, its label (point number or index), and the two elevations (null with a reason when one
/// can't be read, e.g. outside a surface).</summary>
internal sealed record DeviationSample(
  string Label, double X, double Y, double? Design, double? Built, string? MissingReason)
{
  /// <summary>Built minus design (positive = above design), or null when either is missing or not finite.</summary>
  public double? Deviation => Design is { } design && Built is { } built && double.IsFinite(built - design) ? built - design : null;
}

/// <summary>The statistics of a set of samples against a vertical tolerance (inclusive), in drawing units.</summary>
internal sealed record DeviationSummary(
  int Requested, int Paired, int Missing, int Passed, int Failed,
  double? Minimum, double? Maximum, double? Mean, double? MeanAbsolute, double? Rmse, double? StandardDeviation,
  bool? AllWithinTolerance, IReadOnlyList<DeviationSample> Worst, double? Accuracy95, double? Percentile95Absolute);

internal static class DeviationMath
{
  /// <summary>
  /// The summary of <paramref name="samples"/> against <paramref name="tolerance"/> (|deviation| &lt;= tolerance
  /// passes). <c>AllWithinTolerance</c> is null when any sample couldn't be paired (unknown, not true). The
  /// <paramref name="worstCount"/> samples with the largest |deviation| come first in <c>Worst</c>.
  /// </summary>
  public static DeviationSummary Summarize(IReadOnlyList<DeviationSample> samples, double tolerance, int worstCount = 20)
  {
    if (!double.IsFinite(tolerance) || tolerance < 0)
    {
      throw new ArgumentOutOfRangeException(nameof(tolerance), "The tolerance must be a finite distance of 0 or more.");
    }

    var paired = samples.Where(sample => sample.Deviation.HasValue).ToList();
    var deviations = paired.Select(sample => sample.Deviation!.Value).ToList();
    var passed = deviations.Count(deviation => Math.Abs(deviation) <= tolerance);
    double? mean = null, meanAbsolute = null, rmse = null, standardDeviation = null;
    if (deviations.Count > 0)
    {
      // Scaled by the largest |deviation| so squaring huge values can't overflow.
      var scale = deviations.Max(Math.Abs);
      if (scale == 0)
      {
        mean = meanAbsolute = rmse = standardDeviation = 0;
      }
      else
      {
        var count = deviations.Count;
        var scaledMean = deviations.Sum(deviation => deviation / scale) / count;
        mean = scaledMean * scale;
        meanAbsolute = deviations.Sum(deviation => Math.Abs(deviation / scale)) / count * scale;
        var meanSquare = deviations.Sum(deviation => (deviation / scale) * (deviation / scale)) / count;
        rmse = Math.Sqrt(meanSquare) * scale;
        standardDeviation = Math.Sqrt(Math.Max(0, meanSquare - scaledMean * scaledMean)) * scale;
      }
    }

    return new DeviationSummary(
      samples.Count, paired.Count, samples.Count - paired.Count, passed, paired.Count - passed,
      deviations.Count > 0 ? deviations.Min() : null, deviations.Count > 0 ? deviations.Max() : null,
      mean, meanAbsolute, rmse, standardDeviation,
      samples.Count == paired.Count ? passed == paired.Count : null,
      paired.OrderByDescending(sample => Math.Abs(sample.Deviation!.Value)).Take(Math.Max(0, worstCount)).ToList(),
      rmse is { } r ? 1.96 * r : null, Percentile95(deviations));
  }

  /// <summary>How many paired samples pass one tolerance (|deviation| &lt;= it), how many fail, and the share that
  /// passes in percent (null with no paired sample).</summary>
  public static (double Tolerance, int Passed, int Failed, double? PercentPassed) Counts(IReadOnlyList<DeviationSample> samples, double tolerance)
  {
    var paired = samples.Where(sample => sample.Deviation.HasValue).ToList();
    var passed = paired.Count(sample => Math.Abs(sample.Deviation!.Value) <= tolerance);
    return (tolerance, passed, paired.Count - passed, paired.Count == 0 ? null : Math.Round(100.0 * passed / paired.Count, 1));
  }

  /// <summary>
  /// The 95th percentile of |deviation|, nearest rank (the ceil(0.95 n)-th smallest): 95 % of the paired samples are
  /// within it, without assuming the errors are normal. Null with no samples. Its partner in the summary,
  /// <c>Accuracy95</c> = 1.96 x RMSE, is the NSSDA / ASPRS vertical accuracy at the 95 % confidence level, which does
  /// assume them normal; the two far apart means a few large errors (blunders) or a lean one way. Idea from the
  /// 2026-12-10 reviews.
  /// </summary>
  public static double? Percentile95(IReadOnlyList<double> deviations)
  {
    if (deviations.Count == 0) return null;
    var sorted = deviations.Select(Math.Abs).OrderBy(value => value).ToList();
    var rank = (int)Math.Ceiling(0.95 * sorted.Count);
    return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
  }

  /// <summary>
  /// Grid points to compare two surfaces at: cell centres every <paramref name="spacing"/> over the rectangle where
  /// both surfaces' extents overlap, pulled in by <paramref name="inset"/> on every side (their ragged edges), and inside
  /// <paramref name="boundary"/> when given (at least three points). Null with a reason when the extents don't overlap
  /// or the grid would have more than <paramref name="maxPoints"/> points. Idea from xuantinhnbs-rgb/civil3d-mcp (MIT),
  /// written for this plugin (2026-12-10).
  /// </summary>
  public static (List<(double X, double Y)>? Points, string? Reason) Grid(
    (double MinX, double MinY, double MaxX, double MaxY) first,
    (double MinX, double MinY, double MaxX, double MaxY) second,
    double spacing, double inset, IReadOnlyList<(double X, double Y)>? boundary, int maxPoints)
  {
    var minX = Math.Max(first.MinX, second.MinX) + inset;
    var minY = Math.Max(first.MinY, second.MinY) + inset;
    var maxX = Math.Min(first.MaxX, second.MaxX) - inset;
    var maxY = Math.Min(first.MaxY, second.MaxY) - inset;
    if (boundary is { Count: >= 3 })
    {
      minX = Math.Max(minX, boundary.Min(point => point.X));
      minY = Math.Max(minY, boundary.Min(point => point.Y));
      maxX = Math.Min(maxX, boundary.Max(point => point.X));
      maxY = Math.Min(maxY, boundary.Max(point => point.Y));
    }

    if (maxX <= minX || maxY <= minY)
    {
      return (null, "the two surfaces' extents don't overlap there (after the inset and boundary)");
    }

    // Counted in doubles: a tiny spacing made columns * rows overflow a long and slip past the limit (plugin audit).
    var columnCount = Math.Ceiling((maxX - minX) / spacing);
    var rowCount = Math.Ceiling((maxY - minY) / spacing);
    if (columnCount * rowCount > maxPoints)
    {
      return (null, $"a grid every {spacing} over {maxX - minX:0.##} x {maxY - minY:0.##} has {columnCount * rowCount:0} points, over the {maxPoints} one check takes: give a larger gridSpacing");
    }

    var columns = (long)columnCount;
    var rows = (long)rowCount;

    var points = new List<(double X, double Y)>((int)(columns * rows));
    for (var row = 0; row < rows; row++)
    {
      for (var column = 0; column < columns; column++)
      {
        var x = minX + (column + 0.5) * spacing;
        var y = minY + (row + 0.5) * spacing;
        if (x > maxX || y > maxY) continue;
        if (boundary is { Count: >= 3 } && !Inside(boundary, x, y)) continue;
        points.Add((x, y));
      }
    }

    return (points, null);
  }

  /// <summary>Whether (x, y) is inside the polygon (even-odd rule; a point on an edge may fall either way).</summary>
  public static bool Inside(IReadOnlyList<(double X, double Y)> polygon, double x, double y)
  {
    var inside = false;
    for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
    {
      var (xi, yi) = polygon[i];
      var (xj, yj) = polygon[j];
      if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
    }

    return inside;
  }
}