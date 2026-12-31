// EdgeSwapMath.cs - which triangle edge a spot is on, whether that edge can be swapped, and what the triangles are after
// a swap, so that several swaps can be planned from one reading of a TIN surface (reading the triangles again after each
// one is slow on a big surface). Plain numbers, no Autodesk types, so tests/FileBoundaryHarness runs it.
// Caller: SurfaceEditCommands.SurfaceSwapEdgesAsync, which has Civil 3D make the swaps and checks them afterwards.
namespace Civil3DMcpPlugin;

/// <summary>The edges of a TIN surface in plan, each with the corners across from it.</summary>
internal sealed class EdgeSwapMath
{
  internal readonly record struct Spot(double X, double Y)
  {
    public double To(Spot other) => Math.Sqrt((X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y));
  }

  /// <summary>An edge, the same whichever way round its ends are given.</summary>
  internal readonly record struct Edge
  {
    public Spot A { get; }
    public Spot B { get; }

    public Edge(Spot a, Spot b) => (A, B) = a.X < b.X || (a.X == b.X && a.Y <= b.Y) ? (a, b) : (b, a);

    public double Length => A.To(B);
    public Spot Middle => new((A.X + B.X) / 2, (A.Y + B.Y) / 2);
  }

  /// <summary>How far from an edge a spot may be, as a share of the edge's length, to mean that edge.</summary>
  public const double Near = 0.1;

  private readonly Dictionary<Edge, List<Spot>> _across = new();

  public EdgeSwapMath(IEnumerable<(Spot, Spot, Spot)> triangles)
  {
    foreach (var (a, b, c) in triangles)
    {
      Add(new Edge(a, b), c);
      Add(new Edge(b, c), a);
      Add(new Edge(c, a), b);
    }
  }

  public int Count => _across.Count;

  public IEnumerable<Edge> Edges => _across.Keys;

  public bool Has(Edge edge) => _across.ContainsKey(edge);

  /// <summary>The edge a spot is on or beside, and how far from it; null without any edge.</summary>
  public (Edge Edge, double Distance)? Nearest(Spot spot)
  {
    (Edge Edge, double Distance)? best = null;
    foreach (var edge in _across.Keys)
    {
      var distance = Distance(edge, spot);
      if (best == null || distance < best.Value.Distance) best = (edge, distance);
    }

    return best;
  }

  /// <summary>The edge that takes this one's place when it is swapped, or why it can't be.</summary>
  public (Edge? New, string? Problem) Swapped(Edge edge)
  {
    if (!_across.TryGetValue(edge, out var across)) return (null, "it isn't an edge any more");
    if (across.Count != 2) return (null, "it is on the surface's border, so there is no triangle on its other side");
    var (c, d) = (across[0], across[1]);
    // The two must cross each other between their ends, or the new edge would run outside the two triangles.
    var slack = edge.Length * edge.Length * 1e-9;
    var (atA, atB) = (Cross(c, d, edge.A), Cross(c, d, edge.B));
    return Cross(edge.A, edge.B, c) * Cross(edge.A, edge.B, d) < 0 && atA * atB < 0 && Math.Abs(atA) > slack && Math.Abs(atB) > slack
      ? (new Edge(c, d), null)
      : (null, "its two triangles make a shape that bends inward, so the other diagonal would run outside them");
  }

  /// <summary>Changes the two triangles beside an edge that <see cref="Swapped"/> allows.</summary>
  public void Swap(Edge edge)
  {
    if (Swapped(edge).New is not { } swapped) throw new InvalidOperationException("This edge can't be swapped.");
    foreach (var (corner, other) in new[] { (edge.A, edge.B), (edge.B, edge.A) })
    {
      foreach (var (end, far) in new[] { (swapped.A, swapped.B), (swapped.B, swapped.A) })
      {
        // This side was in the triangle with the old edge's other end; now it is in the one with the new edge's other end.
        var side = _across[new Edge(corner, end)];
        side[side.IndexOf(other)] = far;
      }
    }

    _across.Remove(edge);
    _across[swapped] = new List<Spot> { edge.A, edge.B };
  }

  private void Add(Edge edge, Spot across)
  {
    if (_across.TryGetValue(edge, out var list)) list.Add(across);
    else _across[edge] = new List<Spot>(2) { across };
  }

  /// <summary>How far a spot is from an edge.</summary>
  public static double Distance(Edge edge, Spot spot)
  {
    var (dx, dy) = (edge.B.X - edge.A.X, edge.B.Y - edge.A.Y);
    var square = dx * dx + dy * dy;
    var share = square > 0 ? Math.Clamp(((spot.X - edge.A.X) * dx + (spot.Y - edge.A.Y) * dy) / square, 0, 1) : 0;
    return spot.To(new Spot(edge.A.X + dx * share, edge.A.Y + dy * share));
  }

  /// <summary>Twice the area of the triangle, positive when <paramref name="spot"/> is left of the line.</summary>
  private static double Cross(Spot from, Spot to, Spot spot) => (to.X - from.X) * (spot.Y - from.Y) - (to.Y - from.Y) * (spot.X - from.X);
}
