// EdgeSwapReview.cs - which of a surface's stored edge swaps still do something. Civil 3D keeps a swap by the middle of the
// edge only, so when the surface's points change it can miss, or flip another edge, without saying so. This compares the
// edges with every swap off and with them on. Plain numbers, no Autodesk types, so tests/FileBoundaryHarness runs it.
// Caller: SurfaceEditCommands.SurfaceCheckEdgeSwapsAsync, which gets both readings from Civil 3D in a trial it rolls back.
namespace Civil3DMcpPlugin;

/// <summary>Judges stored edge swaps by what they change in the triangles.</summary>
internal static class EdgeSwapReview
{
  internal enum Verdict
  {
    /// <summary>The edge whose middle is at the swap's place is swapped.</summary>
    Works,

    /// <summary>An edge at the swap's place is swapped, but its middle is somewhere else: not the edge it was made for.</summary>
    OtherEdge,

    /// <summary>No edge there differs with the swaps on or off. A swap can also be a step between two others, so the
    /// caller turns this one off by itself to be sure.</summary>
    NothingSeen,
  }

  internal readonly record struct Finding(Verdict Verdict, EdgeSwapMath.Edge? Edge);

  /// <summary>How far from the swap's place an edge's middle may be, as a share of its length, to be the edge meant.</summary>
  private const double SameMiddle = 1e-3;

  /// <summary>One finding for each place, from the edges <paramref name="without"/> the swaps and <paramref name="with"/> them.</summary>
  public static List<Finding> Judge(EdgeSwapMath without, EdgeSwapMath with, IEnumerable<EdgeSwapMath.Spot> places)
  {
    // The old edge and the one that took its place both count: they cross, and which one's middle was kept isn't said.
    var changed = without.Edges.Where(edge => !with.Has(edge)).Concat(with.Edges.Where(edge => !without.Has(edge))).ToList();
    return places.Select(place =>
    {
      var near = changed.Where(edge => EdgeSwapMath.Distance(edge, place) <= edge.Length * EdgeSwapMath.Near)
        .OrderBy(edge => edge.Middle.To(place) / edge.Length).ToList();
      if (near.Count == 0) return new Finding(Verdict.NothingSeen, null);
      return new Finding(near[0].Middle.To(place) <= near[0].Length * SameMiddle ? Verdict.Works : Verdict.OtherEdge, near[0]);
    }).ToList();
  }

  /// <summary>Whether two readings have the same edges.</summary>
  public static bool Same(EdgeSwapMath one, EdgeSwapMath other) => one.Count == other.Count && one.Edges.All(other.Has);

  /// <summary>Whether a spot is inside a closed ring of corners (even-odd rule; the ring's own line can go either way).</summary>
  public static bool Inside(IReadOnlyList<EdgeSwapMath.Spot> ring, EdgeSwapMath.Spot spot)
  {
    var inside = false;
    for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
    {
      if (ring[i].Y > spot.Y != ring[j].Y > spot.Y
          && spot.X < (ring[j].X - ring[i].X) * (spot.Y - ring[i].Y) / (ring[j].Y - ring[i].Y) + ring[i].X)
      {
        inside = !inside;
      }
    }

    return inside;
  }
}