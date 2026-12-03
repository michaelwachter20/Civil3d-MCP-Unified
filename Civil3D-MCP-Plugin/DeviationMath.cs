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
  bool? AllWithinTolerance, IReadOnlyList<DeviationSample> Worst);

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
      paired.OrderByDescending(sample => Math.Abs(sample.Deviation!.Value)).Take(Math.Max(0, worstCount)).ToList());
  }
}
