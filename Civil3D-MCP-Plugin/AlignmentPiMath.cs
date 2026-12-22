// AlignmentPiMath.cs - the PI table of an alignment (AlignmentCommands.GetAlignmentPiTableAsync): where the tangents
// meet, worked out from the alignment's pieces in station order, because Civil 3D 2027 keeps a PI only on a simple
// arc (AlignmentSubEntityArc.PIPoint) and none for a spiral group or an angle point between two lines. Each run of
// curves (arcs and spirals) between two lines is one PI: the back tangent's line through the curve's start and the
// ahead tangent's line through its end, intersected. Two lines meeting at an angle are a PI with no curve. Plain C#
// with no Autodesk types, so the .NET harness (tests/FileBoundaryHarness) checks it. Idea from the review of
// Andy-rba30/civil3d-mcp (no license: ideas only, written fresh), 2026-12-10.

namespace Civil3DMcpPlugin;

/// <summary>One piece of an alignment, in station order: "line", "arc" or "spiral", its stations and end points, and
/// for an arc its radius.</summary>
internal sealed record AlignmentPiece(string Kind, double StartStation, double EndStation,
  double StartX, double StartY, double EndX, double EndY, double? Radius);

/// <summary>A row of the PI table. <c>Kind</c> is "start", "PI" or "end"; <c>Deflection</c> is in degrees, positive
/// to the left; <c>Tangent</c> is the back tangent from the curve's start (PC or TS) to the PI.</summary>
internal sealed record AlignmentPi(string Kind, double Station, double X, double Y, double? Deflection, string? Side,
  IReadOnlyList<double> Radii, double? Tangent, double? CurveLength, double? CurveStart, double? CurveEnd, string? Note);

internal static class AlignmentPiMath
{
  /// <summary>
  /// The PI table of <paramref name="pieces"/> (in station order): the start, a PI for each run of curves between two
  /// lines and for each angle point between two lines, and the end. A run of curves at either end of the alignment
  /// (no line before or after it) has no tangent to meet, so it is listed with its stations and a note, not a PI.
  /// <paramref name="tolerance"/> is the angle (radians) below which two lines count as one straight line.
  /// </summary>
  public static List<AlignmentPi> Table(IReadOnlyList<AlignmentPiece> pieces, double tolerance = 1e-7)
  {
    var rows = new List<AlignmentPi>();
    if (pieces.Count == 0) return rows;
    var first = pieces[0];
    rows.Add(new AlignmentPi("start", first.StartStation, first.StartX, first.StartY, null, null, Array.Empty<double>(), null, null, null, null, null));

    var index = 0;
    while (index < pieces.Count)
    {
      var piece = pieces[index];
      if (IsLine(piece))
      {
        // An angle point: this line runs straight into another line at an angle.
        if (index + 1 < pieces.Count && IsLine(pieces[index + 1]))
        {
          var next = pieces[index + 1];
          var deflection = Deflection(Direction(piece), Direction(next));
          if (Math.Abs(deflection) > tolerance)
          {
            rows.Add(new AlignmentPi("PI", piece.EndStation, piece.EndX, piece.EndY, Degrees(deflection), Side(deflection),
              Array.Empty<double>(), 0, 0, piece.EndStation, piece.EndStation, "angle point, no curve"));
          }
        }

        index++;
        continue;
      }

      // A run of curves: from here to the next line.
      var end = index;
      while (end + 1 < pieces.Count && !IsLine(pieces[end + 1])) end++;
      var run = pieces.Skip(index).Take(end - index + 1).ToList();
      var before = index > 0 ? pieces[index - 1] : null;
      var after = end + 1 < pieces.Count ? pieces[end + 1] : null;
      var radii = run.Where(item => item.Radius is > 0).Select(item => item.Radius!.Value).ToList();
      var curveStart = run[0].StartStation;
      var curveEnd = run[^1].EndStation;
      if (before == null || after == null)
      {
        rows.Add(new AlignmentPi("PI", curveStart, run[0].StartX, run[0].StartY, null, null, radii, null, curveEnd - curveStart, curveStart, curveEnd,
          "a curve at the " + (before == null ? "start" : "end") + " of the alignment has no tangent on that side, so no PI"));
      }
      else
      {
        var back = Direction(before);
        var ahead = Direction(after);
        var deflection = Deflection(back, ahead);
        var pi = Intersect((run[0].StartX, run[0].StartY), back, (run[^1].EndX, run[^1].EndY), ahead);
        if (TurnedAngle(run) is { } turned && turned > Math.PI + 1e-9)
        {
          // Two directions can't tell a 270-degree left turn from a 90-degree right one, so a loop ramp read as a
          // right-hand curve with a PI ahead of it (audit 2026-12-22). The curve's own length says which.
          var real = deflection > 0 ? deflection - 2 * Math.PI : deflection + 2 * Math.PI;
          rows.Add(new AlignmentPi("PI", curveStart, run[0].StartX, run[0].StartY, Degrees(real), Side(real), radii, null,
            curveEnd - curveStart, curveStart, curveEnd, "the curve turns more than 180 degrees, so its tangents meet behind it, not ahead: no PI"));
        }
        else if (pi is { } point)
        {
          var tangent = Math.Sqrt(Math.Pow(point.X - run[0].StartX, 2) + Math.Pow(point.Y - run[0].StartY, 2));
          rows.Add(new AlignmentPi("PI", curveStart + tangent, point.X, point.Y, Degrees(deflection), Side(deflection), radii, tangent,
            curveEnd - curveStart, curveStart, curveEnd, run.Count > 1 ? string.Join("-", run.Select(item => item.Kind)) : null));
        }
        else
        {
          rows.Add(new AlignmentPi("PI", curveStart, run[0].StartX, run[0].StartY, Degrees(deflection), Side(deflection), radii, null,
            curveEnd - curveStart, curveStart, curveEnd, "the tangents are parallel, so they don't meet (a reverse or 180-degree curve)"));
        }
      }

      index = end + 1;
    }

    var last = pieces[^1];
    rows.Add(new AlignmentPi("end", last.EndStation, last.EndX, last.EndY, null, null, Array.Empty<double>(), null, null, null, null, null));
    return rows;
  }

  private static bool IsLine(AlignmentPiece piece) => string.Equals(piece.Kind, "line", StringComparison.OrdinalIgnoreCase);

  private static (double X, double Y) Direction(AlignmentPiece line)
  {
    var dx = line.EndX - line.StartX;
    var dy = line.EndY - line.StartY;
    var length = Math.Sqrt(dx * dx + dy * dy);
    return length > 0 ? (dx / length, dy / length) : (1, 0);
  }

  /// <summary>The signed angle from <paramref name="back"/> to <paramref name="ahead"/>, radians, positive to the left.</summary>
  private static double Deflection((double X, double Y) back, (double X, double Y) ahead) =>
    Math.Atan2(back.X * ahead.Y - back.Y * ahead.X, back.X * ahead.X + back.Y * ahead.Y);

  /// <summary>How far a run with one arc (and its spirals) turns, radians: L / R for the arc, L / 2R for a spiral. Null
  /// for a run with more arcs, which may turn both ways.</summary>
  private static double? TurnedAngle(List<AlignmentPiece> run)
  {
    var arcs = run.Where(item => string.Equals(item.Kind, "arc", StringComparison.OrdinalIgnoreCase)).ToList();
    if (arcs.Count != 1 || arcs[0].Radius is not > 0) return null;
    var radius = arcs[0].Radius!.Value;
    return run.Sum(item => (item.EndStation - item.StartStation) / (ReferenceEquals(item, arcs[0]) ? radius : 2 * radius));
  }

  private static double Degrees(double radians) => Math.Round(radians * 180 / Math.PI, 6);

  private static string Side(double deflection) => deflection > 0 ? "left" : "right";

  /// <summary>Where the line through <paramref name="a"/> along <paramref name="u"/> meets the line through
  /// <paramref name="b"/> along <paramref name="v"/>; null when they are parallel.</summary>
  private static (double X, double Y)? Intersect((double X, double Y) a, (double X, double Y) u, (double X, double Y) b, (double X, double Y) v)
  {
    var cross = u.X * v.Y - u.Y * v.X;
    if (Math.Abs(cross) < 1e-12) return null;
    var t = ((b.X - a.X) * v.Y - (b.Y - a.Y) * v.X) / cross;
    return (a.X + t * u.X, a.Y + t * u.Y);
  }
}
