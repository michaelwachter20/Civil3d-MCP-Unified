// The alignment and profile design checks behind civil3d_qc check_alignment and check_profile (QcCommands
// qcCheckAlignment, qcCheckProfile), as pure functions over plain pieces: QcCommands reads the drawing into
// HorizontalPiece / VerticalPiece lists and these turn them into findings. Limits come from DesignMath (AASHTO 2018
// tables) or the caller. Ideas for the broken-back, reverse-tangent, grade-break, minimum-grade and minimum-curve-length
// checks from the review of arihov/civil3d-mcp-bridge (MIT), written for this plugin.
// No Autodesk types and no drawing access: tests/FileBoundaryHarness compiles and tests this file without Civil 3D.
using System;
using System.Collections.Generic;
using System.Linq;

namespace Civil3DMcpPlugin;

/// <summary>
/// One piece of an alignment's horizontal geometry, read per sub-entity so a spiral-curve-spiral or a curve-line-curve
/// gives each of its arcs, lines and spirals: <paramref name="Kind"/> is "line", "arc" or "spiral";
/// <paramref name="EntityIndex"/> / <paramref name="SubEntityIndex"/> say where it is in the alignment's entity list.
/// </summary>
public sealed record HorizontalPiece(
  int EntityIndex, int SubEntityIndex, string EntityType, string Kind,
  double Start, double End, double Length, double Radius, bool Clockwise, double SpiralA);

/// <summary>What check_alignment looks for. Speeds are mph when <paramref name="Mph"/>, km/h otherwise; lengths are in
/// the drawing's units. <paramref name="LengthScale"/> is how many drawing units make a foot (mph) or a metre (km/h),
/// DesignMath.DrawingUnitsPerDesignUnit: the AASHTO lengths (minimum radius, broken-back tangent) are multiplied by it
/// (2026-12-03 review: in a millimetre drawing they were compared unscaled and never flagged anything).</summary>
public sealed record HorizontalCriteria(
  double? DesignSpeed, bool Mph, double MaxSuperelevationPercent, double? MinReverseTangent,
  double BrokenBackSeconds, bool CheckTangents, bool CheckCurves, bool CheckSpirals, double LengthScale = 1.0);

/// <summary>One profile entity: tangent or vertical curve, station range, length, and the grade in and out as
/// fractions (a tangent's one grade is both).</summary>
public sealed record VerticalPiece(bool Tangent, double Start, double End, double Length, double GradeIn, double GradeOut);

/// <summary>What check_profile looks for. Grades are in percent. <paramref name="GroundProfile"/> skips the checks that
/// only make sense on a designed profile (grade breaks, minimum grade). <paramref name="LengthScale"/> scales AASHTO's
/// minimum vertical curve length into drawing units, as in <see cref="HorizontalCriteria"/>; MinKValue is the caller's,
/// in drawing units per percent.</summary>
public sealed record VerticalCriteria(
  double? MaxGradePercent, double? MinGradePercent, double? MinKValue, double MaxGradeBreakPercent,
  double? DesignSpeed, bool Mph, bool GroundProfile, double LengthScale = 1.0);

/// <summary>Alignment and profile design checks over plain pieces; each finding has severity, type, station(s) and a
/// message.</summary>
public static class GeometricDesignChecks
{
  private const double StationTolerance = 1e-6;

  /// <summary>
  /// Checks an alignment's pieces (sorted here by start station):
  /// - zero-length lines, arcs and spirals, arcs with no radius, spirals with no A;
  /// - with a design speed, arcs under AASHTO's minimum radius at <c>MaxSuperelevationPercent</c> (DesignMath.MinimumRadius);
  /// - with a design speed, broken-back curves: a tangent between two arcs turning the same way (only spirals between)
  ///   shorter than <c>BrokenBackSeconds</c> of travel;
  /// - with <c>MinReverseTangent</c>, a tangent between arcs turning opposite ways shorter than it, and reverse arcs that
  ///   meet with no tangent and no spiral between them.
  /// </summary>
  public static List<Dictionary<string, object?>> CheckHorizontal(IReadOnlyList<HorizontalPiece> input, HorizontalCriteria criteria)
  {
    var pieces = input.OrderBy(piece => piece.Start).ToList();
    var findings = new List<Dictionary<string, object?>>();
    var speedUnit = criteria.Mph ? "mph" : "km/h";
    double? minimumRadius = criteria.DesignSpeed is { } speed
      ? DesignMath.MinimumRadius(speed, criteria.Mph ? "feet" : "meters", criteria.MaxSuperelevationPercent) * criteria.LengthScale
      : null;

    Dictionary<string, object?> Finding(string severity, string type, HorizontalPiece piece, string message)
    {
      return new Dictionary<string, object?>
      {
        ["severity"] = severity,
        ["type"] = type,
        ["entityIndex"] = piece.EntityIndex,
        ["subEntityIndex"] = piece.SubEntityIndex,
        ["entityType"] = piece.EntityType,
        ["startStation"] = piece.Start,
        ["endStation"] = piece.End,
        ["message"] = message,
      };
    }

    string Where(HorizontalPiece piece) => $"sta {piece.Start:F2}-{piece.End:F2}";

    foreach (var piece in pieces)
    {
      switch (piece.Kind)
      {
        case "line" when criteria.CheckTangents:
          if (piece.Length <= 0) findings.Add(Finding("error", "tangent_zero_length", piece, $"Tangent at {Where(piece)} has zero length."));
          break;
        case "arc" when criteria.CheckCurves:
          if (piece.Radius <= 0)
          {
            var finding = Finding("error", "curve_invalid_radius", piece, $"Curve at {Where(piece)} has invalid radius {piece.Radius:F2}.");
            finding["radius"] = piece.Radius;
            findings.Add(finding);
          }
          else if (minimumRadius is { } minimum && piece.Radius < minimum - 1e-9)
          {
            var finding = Finding("warning", "curve_radius_below_design_minimum", piece,
              $"Curve at {Where(piece)} has radius {piece.Radius:F2}, below AASHTO's minimum {minimum:F1} for {criteria.DesignSpeed} {speedUnit} at {criteria.MaxSuperelevationPercent} % maximum superelevation.");
            finding["radius"] = piece.Radius;
            finding["minimumRadius"] = Math.Round(minimum, 2);
            finding["designSpeed"] = criteria.DesignSpeed;
            finding["speedUnit"] = speedUnit;
            finding["maxSuperelevation"] = criteria.MaxSuperelevationPercent;
            findings.Add(finding);
          }

          if (piece.Length <= 0) findings.Add(Finding("error", "curve_zero_length", piece, $"Curve at {Where(piece)} has zero length."));
          break;
        case "spiral" when criteria.CheckSpirals:
          if (piece.SpiralA <= 0)
          {
            var finding = Finding("warning", "spiral_invalid_parameter", piece, $"Spiral at {Where(piece)} has invalid A-parameter {piece.SpiralA:F4}.");
            finding["spiralParameter"] = piece.SpiralA;
            findings.Add(finding);
          }

          if (piece.Length <= 0) findings.Add(Finding("error", "spiral_zero_length", piece, $"Spiral at {Where(piece)} has zero length."));
          break;
      }
    }

    if (!criteria.CheckCurves) return findings;

    // The arc next to piece i on one side, looking past spirals only (null at an end or past a line).
    HorizontalPiece? ArcBeside(int i, int step)
    {
      for (var j = i + step; j >= 0 && j < pieces.Count; j += step)
      {
        if (pieces[j].Kind == "arc") return pieces[j];
        if (pieces[j].Kind != "spiral") return null;
      }

      return null;
    }

    var brokenBackLength = criteria.DesignSpeed is { } designSpeed
      ? DesignMath.TravelDistance(designSpeed, criteria.Mph, criteria.BrokenBackSeconds) * criteria.LengthScale
      : (double?)null;
    for (var i = 0; i < pieces.Count; i++)
    {
      var piece = pieces[i];
      if (piece.Kind == "line")
      {
        if (ArcBeside(i, -1) is not { } before || ArcBeside(i, +1) is not { } after) continue;
        if (before.Clockwise == after.Clockwise && brokenBackLength is { } shortest && piece.Length < shortest)
        {
          var finding = Finding("warning", "broken_back_curve", piece,
            $"Tangent at {Where(piece)} ({piece.Length:F2} long) joins two curves turning the same way and is shorter than {criteria.BrokenBackSeconds:0.#} s of travel at {criteria.DesignSpeed} {speedUnit} ({shortest:F1}): a broken-back curve (an AASHTO guideline; consider one curve or a compound curve).");
          finding["tangentLength"] = piece.Length;
          finding["guidelineLength"] = Math.Round(shortest, 2);
          findings.Add(finding);
        }
        else if (before.Clockwise != after.Clockwise && criteria.MinReverseTangent is { } minTangent && piece.Length < minTangent)
        {
          var finding = Finding("warning", "reverse_curve_tangent_short", piece,
            $"Tangent at {Where(piece)} between reverse curves is {piece.Length:F2} long, shorter than the minimum {minTangent:F2}.");
          finding["tangentLength"] = piece.Length;
          finding["minReverseTangent"] = minTangent;
          findings.Add(finding);
        }
      }
      else if (piece.Kind == "arc" && i + 1 < pieces.Count && pieces[i + 1] is { Kind: "arc" } next
               && next.Clockwise != piece.Clockwise && criteria.MinReverseTangent is { } minimumTangent && minimumTangent > 0
               && Math.Abs(next.Start - piece.End) < 1e-3)
      {
        var finding = Finding("warning", "reverse_curve_tangent_short", next,
          $"Reverse curves meet at sta {next.Start:F2} with no tangent or spiral between them (minimum tangent {minimumTangent:F2}).");
        finding["tangentLength"] = 0.0;
        finding["minReverseTangent"] = minimumTangent;
        findings.Add(finding);
      }
    }

    return findings;
  }

  /// <summary>
  /// Checks a profile's pieces (sorted here by start station):
  /// - grades above <c>MaxGradePercent</c> (tangents, and curve ends with no tangent beside them);
  /// - tangents flatter than <c>MinGradePercent</c> (drainage; designed profiles only);
  /// - vertical curves with K below <c>MinKValue</c>, and, with a design speed, shorter than AASHTO's minimum length
  ///   (0.6 V m, 3 V ft);
  /// - two tangents meeting with a grade change above <c>MaxGradeBreakPercent</c> and no vertical curve (designed
  ///   profiles only).
  /// </summary>
  public static List<Dictionary<string, object?>> CheckVertical(IReadOnlyList<VerticalPiece> input, VerticalCriteria criteria)
  {
    var pieces = input.OrderBy(piece => piece.Start).ToList();
    var findings = new List<Dictionary<string, object?>>();
    var maxGrade = criteria.MaxGradePercent / 100.0;

    void CheckGrade(double grade, double station, string where)
    {
      if (maxGrade is not { } limit || Math.Abs(grade) <= limit + 1e-12) return;
      findings.Add(new Dictionary<string, object?>
      {
        ["severity"] = "warning",
        ["type"] = "profile_grade_exceeds_maximum",
        ["station"] = station,
        ["gradePercent"] = Math.Round(grade * 100, 4),
        ["maxGradePercent"] = criteria.MaxGradePercent,
        ["message"] = $"{where} at station {station:F2}: grade {grade * 100:F2} % exceeds the maximum {criteria.MaxGradePercent} %.",
      });
    }

    var minimumCurve = criteria.DesignSpeed is { } speed ? DesignMath.MinimumVerticalCurveLength(speed, criteria.Mph) * criteria.LengthScale : (double?)null;
    for (var i = 0; i < pieces.Count; i++)
    {
      var piece = pieces[i];
      if (piece.Tangent)
      {
        CheckGrade(piece.GradeIn, piece.Start, "Tangent");
        if (!criteria.GroundProfile && criteria.MinGradePercent is { } minGrade && Math.Abs(piece.GradeIn) * 100 < minGrade - 1e-9)
        {
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "warning",
            ["type"] = "profile_grade_below_minimum",
            ["station"] = piece.Start,
            ["endStation"] = piece.End,
            ["gradePercent"] = Math.Round(piece.GradeIn * 100, 4),
            ["minGradePercent"] = minGrade,
            ["message"] = $"Tangent at station {piece.Start:F2}-{piece.End:F2}: grade {piece.GradeIn * 100:F2} % is flatter than the minimum {minGrade} % (drainage).",
          });
        }

        if (!criteria.GroundProfile && i + 1 < pieces.Count && pieces[i + 1] is { Tangent: true } next
            && Math.Abs(next.Start - piece.End) < 1e-3
            && Math.Abs(next.GradeIn - piece.GradeIn) * 100 > criteria.MaxGradeBreakPercent + 1e-9)
        {
          var change = (next.GradeIn - piece.GradeIn) * 100;
          findings.Add(new Dictionary<string, object?>
          {
            ["severity"] = "warning",
            ["type"] = "grade_break_without_vertical_curve",
            ["station"] = next.Start,
            ["gradeChangePercent"] = Math.Round(change, 4),
            ["maxGradeBreakPercent"] = criteria.MaxGradeBreakPercent,
            ["message"] = $"Grade changes by {change:+0.00;-0.00} % at station {next.Start:F2} with no vertical curve (more than {criteria.MaxGradeBreakPercent} % without a curve).",
          });
        }

        continue;
      }

      // Curve to curve has no tangent to carry the grade between them.
      if (i == 0 || !pieces[i - 1].Tangent) CheckGrade(piece.GradeIn, piece.Start, "Curve start");
      if (i == pieces.Count - 1 || !pieces[i + 1].Tangent) CheckGrade(piece.GradeOut, piece.End, "Curve end");

      // K is the curve's length per percent of grade change.
      var gradeChangePercent = Math.Abs(piece.GradeOut - piece.GradeIn) * 100;
      if (criteria.MinKValue is { } minK && gradeChangePercent > 0 && !SightMath.MeetsK(piece.Length / gradeChangePercent, minK))
      {
        var kValue = piece.Length / gradeChangePercent;
        findings.Add(new Dictionary<string, object?>
        {
          ["severity"] = "warning",
          ["type"] = "profile_k_value_below_minimum",
          ["station"] = piece.Start,
          ["kValue"] = Math.Round(kValue, 3),
          ["minKValue"] = minK,
          ["message"] = $"Curve at station {piece.Start:F2}: K-value {kValue:F2} is below the minimum {minK:F2}.",
        });
      }

      if (minimumCurve is { } shortest && piece.Length < shortest - 1e-9)
      {
        findings.Add(new Dictionary<string, object?>
        {
          ["severity"] = "warning",
          ["type"] = "vertical_curve_too_short",
          ["station"] = piece.Start,
          ["length"] = piece.Length,
          ["minimumLength"] = Math.Round(shortest, 2),
          ["message"] = $"Curve at station {piece.Start:F2} is {piece.Length:F2} long, shorter than AASHTO's minimum {shortest:F1} for {criteria.DesignSpeed} {(criteria.Mph ? "mph (3 V ft)" : "km/h (0.6 V m)")}.",
        });
      }
    }

    return findings;
  }
}
