// Harness checks for the network, hydrology and quantity arithmetic the plugin keeps free of Civil 3D: the hydraulic
// grade line walked over a network's topology (PipeMath.WalkHgl), and DesignMath's units, detention sizing and CSV
// quoting. Program.cs calls NetworkMathChecks.Run(); the first failed check throws, which fails the harness run.

using System.Globalization;
using Civil3DMcpPlugin;

/// <summary>Offline checks of PipeMath.WalkHgl and DesignMath (run by Program.cs).</summary>
public static class NetworkMathChecks
{
  /// <summary>Runs every check; throws InvalidOperationException on the first that fails.</summary>
  public static void Run()
  {
    CheckHglWalk();
    CheckUnits();
    CheckCsv();
    CheckDiameterMatch();
  }

  private static void CheckDiameterMatch()
  {
    // 2026-12-03 review: an 8 in pipe (0.666667 ft) asked for as 0.6667 ft is the same size; 0.75 ft (9 in) isn't.
    Assert(PipeMath.SameDiameter(8.0 / 12.0, 0.6667), "8 in matches 0.6667 ft.");
    Assert(!PipeMath.SameDiameter(8.0 / 12.0, 0.75), "8 in isn't 9 in.");
    Assert(PipeMath.SameDiameter(0.2, 0.2), "Equal sizes match.");
    Assert(!PipeMath.SameDiameter(200, 201), "200 mm isn't 201 mm.");
  }

  private static void CheckHglWalk()
  {
    // A main line O <- A with two branches into A (B and C). Each branch carries only its own loss on top of A's HGL;
    // walked as one chain, C's loss used to be added to B's as well.
    PipeMath.HglPipe P(string name, string up, string down, double loss, double invert = 90) => new(name, up, down, loss, invert);
    var branched = PipeMath.WalkHgl(new[]
    {
      P("B1", "B", "A", 2),
      P("P1", "A", "O", 1),
      P("C1", "C", "A", 5),
    }, tailwater: 100);
    var byName = branched.ToDictionary(node => node.Name);
    Assert(byName["P1"].HglDownstream == 100 && byName["P1"].HglUpstream == 101, "The outfall pipe starts at the tailwater.");
    Assert(byName["B1"].HglDownstream == 101 && byName["B1"].HglUpstream == 103, $"Branch B carries only its own loss: {byName["B1"].HglUpstream}.");
    Assert(byName["C1"].HglDownstream == 101 && byName["C1"].HglUpstream == 106, $"Branch C carries only its own loss: {byName["C1"].HglUpstream}.");
    Assert(branched[0].Name == "P1" && branched.All(node => node.Outfall == "O"), "The outfall pipe comes first, and every pipe drains to O.");

    // Two outfalls without a tailwater: each starts at the lowest invert reaching it.
    var twoOutfalls = PipeMath.WalkHgl(new[]
    {
      P("P1", "A", "O1", 1, invert: 90),
      P("D1", "D", "O2", 3, invert: 50),
    }, tailwater: null).ToDictionary(node => node.Name);
    Assert(twoOutfalls["P1"].HglDownstream == 90 && twoOutfalls["D1"].HglDownstream == 50 && twoOutfalls["D1"].HglUpstream == 53,
      "Each outfall starts at its own invert.");
    Assert(twoOutfalls["D1"].Outfall == "O2" && twoOutfalls["P1"].Outfall == "O1", "Each pipe names its own outfall.");

    // A node that drains two ways takes the higher HGL (the controlling path).
    var split = PipeMath.WalkHgl(new[]
    {
      P("SX", "S", "X", 1, invert: 10),
      P("SY", "S", "Y", 4, invert: 10),
      P("TS", "T", "S", 2),
    }, tailwater: null).ToDictionary(node => node.Name);
    Assert(split["TS"].HglDownstream == 14 && split["TS"].HglUpstream == 16, $"The higher of two paths controls: {split["TS"].HglDownstream}.");

    // A 1 ft pipe falling 1 ft, free outfall at its invert (90). Over capacity (loss 1.5) it runs full: 91 at the outlet
    // crown, 92.5 above, over its upper crown (92). It started at 90 and read 91.5: free surface (audit 2026-12-22).
    var over = PipeMath.WalkHgl(new[] { new PipeMath.HglPipe("OV", "U", "O", 1.5, 90, 91, 1) }, tailwater: null)[0];
    Assert(over.HglDownstream == 91 && over.HglUpstream == 92.5, $"A pipe over capacity starts at its crown: {over.HglUpstream}.");
    // Half full (loss 0.3) the HGL is the water surface at both ends; a high tailwater still controls.
    var half = PipeMath.WalkHgl(new[] { new PipeMath.HglPipe("HF", "U", "O", 0.3, 90, 91, 0.5) }, tailwater: null)[0];
    Assert(half.HglDownstream == 90.5 && half.HglUpstream == 91.5, $"A part-full pipe reads its water surface: {half.HglUpstream}.");
    Assert(PipeMath.WalkHgl(new[] { new PipeMath.HglPipe("TW", "U", "O", 0.3, 90, 91, 0.5) }, tailwater: 95)[0].HglUpstream == 95.3, "The tailwater controls when it is higher.");

    // A loop with no outfall still ends, with every pipe in the answer.
    var loop = PipeMath.WalkHgl(new[] { P("EF", "E", "F", 1, 5), P("FE", "F", "E", 1, 7) }, tailwater: null);
    Assert(loop.Count == 2 && loop.All(node => !double.IsNaN(node.HglUpstream)), "A loop is walked and ends.");
    Assert(PipeMath.WalkHgl(Array.Empty<PipeMath.HglPipe>(), 1).Count == 0, "No pipes, no nodes.");
  }

  private static void CheckUnits()
  {
    // The minimum radius follows the drawing's units: 80 km/h in metres, 50 mph in feet (AASHTO's own values are
    // checked in DesignCheckChecks). It used to be a "rough" V²/15, about twice AASHTO's.
    Assert(Math.Abs(DesignMath.MinimumRadius(80, "meters", 8) - 229.06) < 0.01, $"80 km/h: {DesignMath.MinimumRadius(80, "meters", 8)} m.");
    Assert(Math.Abs(DesignMath.MinimumRadius(50, "feet", 8) - 757.58) < 0.01, $"50 mph: {DesignMath.MinimumRadius(50, "feet", 8)} ft.");
    Assert(DesignMath.SpeedUnit("feet") == "mph" && DesignMath.SpeedUnit("meters") == "km/h", "Design speed unit follows the drawing.");

    // Detention: (Qin - Qout) t 60, half for the triangular hydrograph; the orifice from Q = Cd A sqrt(2 g h).
    Assert(DesignMath.DetentionStorage(10, 4, 60, triangular: false) == 21600 && DesignMath.DetentionStorage(10, 4, 60, triangular: true) == 10800,
      "Modified Rational storage and its triangular half.");
    var (area, diameter) = DesignMath.OrificeSize(1.0, 2.0, 0.6, 9.80665);
    Assert(Math.Abs(area - 0.26611) < 1e-4 && Math.Abs(diameter - 0.58209) < 1e-4, $"Metric orifice: area {area}, diameter {diameter}.");
    // An opening at the bottom has its head to its centre: 0.5 ft wide under 4 ft of water has 3.75 ft of head, area
    // 0.19635 sq ft, so 0.6 x 0.19635 x sqrt(2 x 32.2 x 3.75) = 1.8308 cfs; and sizing for that flow gives it back.
    Assert(Math.Abs(DesignMath.OrificeFlow(0.5, 4, 0.6, 32.2) - 1.8308) < 1e-4, $"Orifice flow: {DesignMath.OrificeFlow(0.5, 4, 0.6, 32.2)}.");
    var sized = DesignMath.OrificeAtBottom(1.8308, 4, 0.6, 32.2)!.Value;
    Assert(Math.Abs(sized.Diameter - 0.5) < 1e-4 && Math.Abs(sized.Area - 0.19635) < 1e-4 && Math.Abs(sized.Head - 3.75) < 1e-4, $"Orifice at the bottom: {sized}.");
    Assert(DesignMath.OrificeFlow(1, 0.5, 0.6, 32.2) == 0 && DesignMath.OrificeFlow(1, 0.2, 0.6, 32.2) == 0, "No flow with the water at or below the centre.");
    // The most a covered opening passes under 2 ft: 2 ft wide, 1 ft of head, 0.6 x 3.14159 x sqrt(64.4) = 15.127 cfs.
    Assert(DesignMath.OrificeAtBottom(15.1, 2, 0.6, 32.2) is { } largest && largest.Diameter < 2 && DesignMath.OrificeAtBottom(15.2, 2, 0.6, 32.2) == null,
      "A flow no covered opening passes has no size.");
    Assert(DesignMath.OrificeAtBottom(0, 4, 0.6, 32.2) is { Diameter: 0, Head: 4 }, "No outflow, no opening.");

    Assert(Math.Abs(DesignMath.CubicMetersToCubicFeet(DesignMath.CubicFeetToCubicMeters(1234.5)) - 1234.5) < 1e-9
           && Math.Abs(DesignMath.CubicFeetToCubicMeters(35.3146667) - 1) < 1e-6, "Cubic feet and cubic meters convert both ways.");

    // Areas: converted from the drawing's own square unit, never assumed to be square feet.
    Assert(Math.Abs(DesignMath.ConvertArea(43560, "feet", "acres") - 1) < 1e-12, "43,560 sq ft is an acre.");
    Assert(Math.Abs(DesignMath.ConvertArea(43560, "feet", "sqm") - 4046.8564224) < 1e-6, "An acre in square meters.");
    Assert(DesignMath.ConvertArea(5000, "feet", "sqft") == 5000, "Square feet stay square feet.");
    Assert(Math.Abs(DesignMath.ConvertArea(10000, "meters", "ha") - 1) < 1e-12, "10,000 m² is a hectare.");
    Assert(Math.Abs(DesignMath.ConvertArea(10000, "meters", "acres") - 2.4710538) < 1e-6, "A hectare in acres, from a metric drawing.");
    Assert(Math.Abs(DesignMath.ConvertArea(1, "meters", "sqft") - 10.7639104) < 1e-6, "A square meter in square feet.");
    ExpectInvalidInput(() => DesignMath.ConvertArea(1, "other", "acres"), "A drawing in neither feet nor meters can't be converted.");
    ExpectInvalidInput(() => DesignMath.ConvertArea(1, "feet", "furlongs"), "An unknown area unit is refused.");
    Assert(DesignMath.NativeAreaUnit("feet") == "sqft" && DesignMath.NativeAreaUnit("meters") == "sqm", "Areas are labelled with the drawing's square unit.");
    Assert(DesignMath.LengthPayUnit("feet") == "LF" && DesignMath.LengthPayUnit("meters") == "M", "Pipe lengths are LF only in feet.");
  }

  private static void CheckCsv()
  {
    Assert(DesignMath.CsvField("plain") == "plain", "Plain text stays bare.");
    Assert(DesignMath.CsvField("Main St, north") == "\"Main St, north\"", "A comma is quoted.");
    Assert(DesignMath.CsvField("12\" RCP") == "\"12\"\" RCP\"", "A quote is doubled inside quotes.");
    Assert(DesignMath.CsvField("two\nlines") == "\"two\nlines\"" && DesignMath.CsvField("cr\rhere") == "\"cr\rhere\"", "Line breaks are quoted.");
    Assert(DesignMath.CsvField(" padded ") == "\" padded \"", "Leading and trailing spaces are kept by quoting.");
    Assert(DesignMath.CsvField(null) == string.Empty, "Null is an empty field.");

    var before = CultureInfo.CurrentCulture;
    try
    {
      CultureInfo.CurrentCulture = new CultureInfo("de-DE");
      Assert(DesignMath.CsvField(1234.5) == "1234.5", $"Numbers use a dot on any PC: {DesignMath.CsvField(1234.5)}");
      Assert(DesignMath.CsvLine(new object?[] { "MH-3, inlet", 2.5, null, 7 }) == "\"MH-3, inlet\",2.5,,7", "A record joins quoted fields.");
      Assert(DesignMath.VertexList(new[] { (1000.5, 2000.25), (1010.0, 2000.25) }) == "1000.5 2000.25;1010 2000.25", "Vertices are x y pairs with dots.");
    }
    finally
    {
      CultureInfo.CurrentCulture = before;
    }
  }

  private static void ExpectInvalidInput(Action action, string message)
  {
    try
    {
      action();
    }
    catch (JsonRpcDispatchException exception) when (exception.Code == "CIVIL3D.INVALID_INPUT")
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
