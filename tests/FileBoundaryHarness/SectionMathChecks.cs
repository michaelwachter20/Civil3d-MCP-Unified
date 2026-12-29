// Harness checks for where an object is along a sample line (Civil3D-MCP-Plugin/Extras/SectionMath.cs), with answers worked
// out by hand. Called once from Program.cs; throws InvalidOperationException on the first failure.

using Civil3DMcpPlugin.Extras;

/// <summary>The checks, in one method so Program.cs needs a single line to run them.</summary>
internal static class SectionMathChecks
{
  public static void Run()
  {
    // A line across a road running along +X, 50 each way: left is +Y.
    var straight = new[] { new P2(100, 50), new P2(100, 0), new P2(100, -50) };
    Is(straight, 1, new P2(100, 20), 0, -20, "20 left, on the line");
    Is(straight, 1, new P2(103, -15), 3, 15, "15 right, 3 off the line");
    Is(straight, 1, new P2(100, 50), 0, -50, "the left end itself");
    if (SectionMath.Along(straight, 1, new P2(100, 51)) != null) throw new InvalidOperationException("Past the left end there is no offset.");
    if (SectionMath.Along(straight, 1, new P2(100, -51)) != null) throw new InvalidOperationException("Past the right end there is no offset.");

    // A line that bends 90 degrees at 30 left: offsets run along it, and beside the corner the corner is nearest.
    var bent = new[] { new P2(60, 30), new P2(100, 30), new P2(100, 0), new P2(100, -50) };
    Is(bent, 2, new P2(80, 32), 2, -50, "round the bend");
    Is(bent, 2, new P2(103, 34), 5, -30, "outside the corner");
  }

  private static void Is(P2[] path, int center, P2 point, double distance, double offset, string what)
  {
    var got = SectionMath.Along(path, center, point);
    if (got is not { } near || Math.Abs(near.Distance - distance) > 1e-9 || Math.Abs(near.Offset - offset) > 1e-9)
      throw new InvalidOperationException($"Sample line offset, {what}: expected {distance} off at {offset}, got {got}.");
  }
}