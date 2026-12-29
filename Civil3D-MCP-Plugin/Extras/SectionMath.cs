// SectionMath.cs - where an object is along a sample line: how far from the line, and at which offset. No Civil 3D types,
// so the .NET harness tests it (tests/FileBoundaryHarness/SectionMathChecks.cs).
namespace Civil3DMcpPlugin.Extras;

/// <summary>Plane geometry for objects in section and profile views (SectionObjects, ProfileMarks).</summary>
internal static class SectionMath
{
  /// <summary>
  /// The spot on a sample line nearest to a point: the distance to it, and its offset, measured along the line from the
  /// vertex on the alignment (left is negative). <paramref name="path"/> runs from left to right. Null when the point is
  /// past either end of the line, beside no part of it.
  /// </summary>
  public static (double Distance, double Offset)? Along(IReadOnlyList<P2> path, int center, P2 point)
  {
    (double Distance, double Offset)? best = null;
    var nearest = double.MaxValue;
    var toCenter = 0.0;
    for (var i = 0; i < center; i++) toCenter += (path[i + 1] - path[i]).Length;
    var run = 0.0;
    for (var i = 0; i + 1 < path.Count; i++)
    {
      var side = path[i + 1] - path[i];
      var length = side.Length;
      if (length <= 0) continue;
      var along = (point - path[i]).Dot(side) / length;
      var held = Math.Clamp(along, 0, length);
      var distance = (point - (path[i] + side * (held / length))).Length;
      if (distance < nearest)
      {
        nearest = distance;
        const double Rounding = 1e-6;
        // Past the end of a middle side the point belongs to the corner; past an end of the whole line it isn't beside it,
        // and stays so unless another side is nearer.
        var past = i == 0 && along < -Rounding || i + 2 == path.Count && along > length + Rounding;
        best = past ? null : (distance, run + held - toCenter);
      }

      run += length;
    }
    return best;
  }

  /// <summary>
  /// Whether something drawn at a spot can belong to a view with this grid. Civil 3D draws a mark a little outside the grid
  /// too, and with views stacked closely that is near or in the next one: then it is the nearest view's. Taking it for both
  /// removed an object from the view above as well (seen live). Grids beside the spot, not above or below it, don't count.
  /// </summary>
  public static bool IsNearest(P2 spot, Box2 grid, IEnumerable<Box2> all)
  {
    static double Away(P2 spot, Box2 grid)
    {
      var x = Math.Max(0, Math.Max(grid.MinX - spot.X, spot.X - grid.MaxX));
      var y = Math.Max(0, Math.Max(grid.MinY - spot.Y, spot.Y - grid.MaxY));
      return Math.Sqrt(x * x + y * y);
    }

    var mine = Away(spot, grid);
    return !all.Any(other => spot.X >= other.MinX && spot.X <= other.MaxX && Away(spot, other) < mine);
  }

  /// <summary>Spots over a box from edge to edge, level, upright and across both ways, to find something drawn in it.</summary>
  public static IEnumerable<P2> Sweep(Box2 box)
  {
    const int Steps = 20;
    for (var i = 0; i <= Steps; i++)
    {
      var t = i / (double)Steps;
      foreach (var (x, y) in new[] { (t, 0.5), (0.5, t), (t, t), (t, 1 - t) }) yield return new P2(box.MinX + (box.MaxX - box.MinX) * x, box.MinY + (box.MaxY - box.MinY) * y);
    }
  }
}