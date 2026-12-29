// Harness checks for swapping the edges of a TIN surface (Civil3D-MCP-Plugin/EdgeSwapMath.cs), with answers worked out by
// hand. Called once from Program.cs; throws InvalidOperationException on the first failure.

using Civil3DMcpPlugin;
using Edge = Civil3DMcpPlugin.EdgeSwapMath.Edge;
using Spot = Civil3DMcpPlugin.EdgeSwapMath.Spot;

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class EdgeSwapMathChecks
{
  public static void Run()
  {
    // Two squares side by side, a-b-c below and d-e-f above, each cut from lower left to upper right.
    var (a, b, c, d, e, f) = (new Spot(0, 0), new Spot(10, 0), new Spot(20, 0), new Spot(0, 10), new Spot(10, 10), new Spot(20, 10));
    EdgeSwapMath Squares() => new(new[] { (a, b, e), (a, e, d), (b, c, f), (b, f, e) });
    var edges = Squares();
    Is(edges.Count == 9, "Four triangles over two squares have nine edges.");
    Is(new Edge(a, e) == new Edge(e, a), "An edge is the same whichever way round.");
    var near = edges.Nearest(new Spot(5, 5.1)) ?? throw new InvalidOperationException("There is a nearest edge.");
    Is(near.Edge == new Edge(a, e) && Math.Abs(near.Distance - 0.1 / Math.Sqrt(2)) < 1e-9, "The spot is on the first square's diagonal.");

    // The diagonal swaps to the other one, and swapping that brings the first back.
    Is(edges.Swapped(new Edge(a, e)).New == new Edge(b, d), "A square's diagonal swaps to its other one.");
    edges.Swap(new Edge(a, e));
    Is(edges.Has(new Edge(b, d)) && !edges.Has(new Edge(a, e)) && edges.Count == 9, "The swap replaces one edge.");
    Is(edges.Swapped(new Edge(b, d)).New == new Edge(a, e), "Swapping back gives the first diagonal.");

    // The edge between the squares now has d and f across from it, and d-f runs through its end e.
    Is(edges.Swapped(new Edge(b, e)).Problem != null, "The other diagonal would lie on the outer edge.");
    Is(edges.Swapped(new Edge(a, b)).Problem?.Contains("border") == true, "A border edge has one triangle only.");
    Is(edges.Swapped(new Edge(a, f)).Problem != null, "What isn't an edge can't be swapped.");

    // With the first diagonal as it was, a and f are across from it, a slanted four-sided shape that does swap.
    edges = Squares();
    Is(edges.Swapped(new Edge(b, e)).New == new Edge(a, f), "The middle edge swaps to a-f.");
    edges.Swap(new Edge(b, e));
    Is(edges.Swapped(new Edge(a, e)).Problem != null, "a-e now has d and f across from it, in line with e.");

    // Two triangles that make an arrowhead: the other diagonal would run outside.
    var arrow = new EdgeSwapMath(new[] { (new Spot(0, 0), new Spot(0, 10), new Spot(-10, -10)), (new Spot(0, 0), new Spot(0, 10), new Spot(10, -10)) });
    Is(arrow.Swapped(new Edge(new Spot(0, 0), new Spot(0, 10))).Problem?.Contains("bends inward") == true, "An arrowhead can't be swapped.");
    Is(new EdgeSwapMath(Array.Empty<(Spot, Spot, Spot)>()).Nearest(a) == null, "No triangles, no edge.");
  }

  private static void Is(bool holds, string what)
  {
    if (!holds) throw new InvalidOperationException(what);
  }
}
