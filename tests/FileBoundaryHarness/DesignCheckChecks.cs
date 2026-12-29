// Harness checks for the geometric design limits and checks and the average-end-area earthwork, with answers worked by
// hand or published by AASHTO 2018: DesignMath's minimum radius, runoff, minimum vertical curve and travel distance;
// GeometricDesignChecks on made-up alignments and profiles; EarthworkMath on simple sections; SightMath's grade limit;
// DesignMath.AzimuthDms rounding. Program.cs calls DesignCheckChecks.Run(); the first failed check throws.

using Civil3DMcpPlugin;

/// <summary>Offline checks of the design limits, the alignment/profile checks and the earthwork math.</summary>
public static class DesignCheckChecks
{
  /// <summary>Runs every check; throws InvalidOperationException on the first that fails.</summary>
  public static void Run()
  {
    CheckLimits();
    CheckHorizontal();
    CheckVertical();
    CheckEarthwork();
    CheckSmallFixes();
    CheckDetentionBasin();
    CheckUnitsAndContours();
  }

  private static void CheckUnitsAndContours()
  {
    // 2026-12-03 review: design limits scaled into the drawing's units; feet, metres and unitless stay as they were.
    Near(DesignMath.DrawingUnitsPerDesignUnit("Millimeters"), 1000, 1e-9, "mm per metre");
    Near(DesignMath.DrawingUnitsPerDesignUnit("Centimeters"), 100, 1e-9, "cm per metre");
    Near(DesignMath.DrawingUnitsPerDesignUnit("Meters"), 1, 1e-12, "Metres unscaled");
    Near(DesignMath.DrawingUnitsPerDesignUnit("Feet"), 1, 1e-12, "Feet unscaled");
    Near(DesignMath.DrawingUnitsPerDesignUnit("USSurveyFeet"), 1, 1e-12, "Survey feet unscaled");
    Near(DesignMath.DrawingUnitsPerDesignUnit("Undefined"), 1, 1e-12, "Unitless unscaled");
    Near(DesignMath.DrawingUnitsPerDesignUnit("Inches"), 39.3700787, 1e-6, "Inches per metre");

    // 80 km/h: R min 229.1 m = 229,100 mm. A 200,000 mm curve in a mm drawing is flagged; it wasn't before.
    HorizontalPiece Arc(int i, double s, double e, double r) => new(i, 0, "Arc", "arc", s, e, e - s, r, true, 0);
    var mm = GeometricDesignChecks.CheckHorizontal(new[] { Arc(0, 0, 100_000, 200_000), Arc(1, 100_000, 200_000, 300_000) },
      new HorizontalCriteria(80, false, 8, null, 6, true, true, true, LengthScale: 1000));
    Assert(mm.Count(f => (string?)f["type"] == "curve_radius_below_design_minimum") == 1, "In mm only the 200 m curve is under 229 m.");
    var mmCurve = GeometricDesignChecks.CheckVertical(new[] { new VerticalPiece(false, 0, 40_000, 40_000, 0.02, -0.02) },
      new VerticalCriteria(null, null, null, 0.5, 80, false, false, LengthScale: 1000));
    Assert(mmCurve.Any(f => (string?)f["type"] == "vertical_curve_too_short"), "40,000 mm is under 48 m.");

    // Contours every 1 from 10.5 to 20.2: 11 to 20, ten elevations; every 0.5 from 10 to 12: 10, 10.5, ..., 12.
    Near(DesignMath.ContourLevelCount(10.5, 20.2, 1), 10, 1e-12, "Contours 11..20");
    Near(DesignMath.ContourLevelCount(10, 12, 0.5), 5, 1e-12, "Contours on the ends count");
    Near(DesignMath.ContourLevelCount(10.1, 10.2, 1), 0, 1e-12, "No contour inside a thin range");
    Assert(DesignMath.ContourLevelCount(0, 100, 0.001) > 2000, "A tiny interval gives a huge count.");
  }

  private static void CheckDetentionBasin()
  {
    // 2026-12-03 review. Bottom 10 x 20, 3:1 sides: V(d) = 200 d + 90 d² + 12 d³ (by hand), so V(1) = 302.
    Near(DesignMath.TrapezoidalBasinVolume(1, 10, 20, 3), 302, 1e-9, "Basin volume at 1 ft");
    Near(DesignMath.TrapezoidalBasinVolume(9, 10, 20, 3), 17838, 1e-9, "Basin volume at 9 ft");
    // 18,000 ft³ needs d = 9.0341 (12 d³ + 90 d² + 200 d = 18000); the old iteration stopped at 1.0.
    var depth = DesignMath.TrapezoidalBasinDepth(18000, 10, 3);
    Near(depth, 9.0341, 0.0005, "Basin depth for 18,000 ft³");
    Near(DesignMath.TrapezoidalBasinVolume(depth, 10, 20, 3), 18000, 1e-3, "The depth holds the volume");
    // Vertical sides (z 0): 10 x 20 x d = 1000 gives d = 5; a small volume gets a small depth, not a floor of 1.
    Near(DesignMath.TrapezoidalBasinDepth(1000, 10, 0), 5, 1e-6, "Vertical-sided basin");
    Near(DesignMath.TrapezoidalBasinDepth(100, 10, 3), 0.4173, 0.0005, "Shallow basin");
    ExpectInvalidInput(() => DesignMath.TrapezoidalBasinDepth(-5, 10, 3), "A negative storage is refused.");
    ExpectInvalidInput(() => DesignMath.TrapezoidalBasinDepth(100, 0, 3), "A zero bottom width is refused.");
  }

  private static void CheckLimits()
  {
    // AASHTO 2018 Table 3-8 (metric, e_max 8 %): 50 km/h 73 m (72.9), 80 km/h 229 m, 100 km/h 394 m, 120 km/h 667 m.
    Near(DesignMath.MinimumRadius(50, "meters", 8), 72.9, 0.1, "R min 50 km/h at 8 %");
    Near(DesignMath.MinimumRadius(80, "meters", 8), 229.1, 0.1, "R min 80 km/h at 8 %");
    Near(DesignMath.MinimumRadius(100, "meters", 8), 393.7, 0.1, "R min 100 km/h at 8 %");
    Near(DesignMath.MinimumRadius(120, "meters", 8), 667.0, 0.1, "R min 120 km/h at 8 %");
    // US customary (Table 3-8): 50 mph 758 ft, 30 mph 214 ft at 8 %; 60 mph at 6 % 1200 ft.
    Near(DesignMath.MinimumRadius(50, "feet", 8), 757.6, 0.1, "R min 50 mph at 8 %");
    Near(DesignMath.MinimumRadius(30, "feet", 8), 214.3, 0.1, "R min 30 mph at 8 %");
    Near(DesignMath.MinimumRadius(60, "feet", 6), 1333.3, 0.1, "R min 60 mph at 6 %");
    // Between rows the friction is interpolated: 85 km/h is halfway between 0.14 and 0.13.
    Near(DesignMath.MaxSideFriction(85, mph: false), 0.135, 1e-9, "f_max at 85 km/h");
    ExpectInvalidInput(() => DesignMath.MinimumRadius(200, "meters", 8), "A speed beyond the table is refused, not extrapolated.");
    ExpectInvalidInput(() => DesignMath.MinimumRadius(80, "meters", 0), "e_max 0 % is allowed (a flat curve).", expectThrow: false);
    ExpectInvalidInput(() => DesignMath.MinimumRadius(80, "meters", 20), "e_max of 20 % is refused.");

    // Runoff, Eq. 3-23: 100 km/h, one 3.6 m lane at 8 %: 3.6 x 8 / 0.44 = 65.45 m. Two lanes: x 2 x 0.75.
    Near(DesignMath.RunoffLength(3.6, 1, 8, 100, mph: false), 65.45, 0.01, "Runoff 100 km/h, 1 lane, 8 %");
    Near(DesignMath.RunoffLength(3.6, 2, 8, 100, mph: false), 98.18, 0.01, "Runoff 100 km/h, 2 lanes, 8 %");
    // US: 50 mph, 12 ft lane, 6 %: 12 x 6 / 0.50 = 144 ft.
    Near(DesignMath.RunoffLength(12, 1, 6, 50, mph: true), 144, 1e-9, "Runoff 50 mph, 1 lane, 6 %");
    Near(DesignMath.LanesRotatedFactor(3), 2.0 / 3.0, 1e-12, "b_w for 3 lanes");
    // Tangent runout, Eq. 3-24: 2 % normal crown, 8 % design: a quarter of the runoff.
    Near(DesignMath.TangentRunoutLength(2, 8, 65.45), 16.3625, 1e-9, "Tangent runout");

    Near(DesignMath.MinimumVerticalCurveLength(80, mph: false), 48, 1e-9, "Minimum VC 0.6 V m");
    Near(DesignMath.MinimumVerticalCurveLength(50, mph: true), 150, 1e-9, "Minimum VC 3 V ft");
    Near(DesignMath.TravelDistance(72, mph: false, 6), 120, 1e-9, "6 s at 72 km/h is 120 m");
    Near(DesignMath.TravelDistance(60, mph: true, 6), 528, 1e-9, "6 s at 60 mph is 528 ft");
  }

  private static void CheckHorizontal()
  {
    HorizontalPiece Line(int i, double s, double e) => new(i, 0, "Line", "line", s, e, e - s, 0, false, 0);
    HorizontalPiece Arc(int i, double s, double e, double r, bool cw) => new(i, 0, "Arc", "arc", s, e, e - s, r, cw, 0);
    HorizontalPiece Spiral(int i, double s, double e, double a) => new(i, 0, "Spiral", "spiral", s, e, e - s, 0, false, a);
    HorizontalCriteria Criteria(double? speed = 80, double? minReverse = null) => new(speed, false, 8, minReverse, 6, true, true, true);

    // 80 km/h: R min 229 m. A 200 m curve is flagged, 300 m isn't; the old V²/15 would have flagged 300 m too.
    var tight = GeometricDesignChecks.CheckHorizontal(new[] { Line(0, 0, 100), Arc(1, 100, 200, 200, true), Arc(2, 200, 300, 300, true) }, Criteria());
    Assert(tight.Count(f => (string?)f["type"] == "curve_radius_below_design_minimum") == 1, "Only the 200 m curve is under 229 m.");

    // Broken-back: two right-hand curves with a 100 m tangent between them at 80 km/h (6 s is 133.3 m): flagged.
    var brokenBack = GeometricDesignChecks.CheckHorizontal(new[] { Arc(0, 0, 100, 400, true), Line(1, 100, 200), Arc(2, 200, 300, 400, true) }, Criteria());
    Assert(brokenBack.Any(f => (string?)f["type"] == "broken_back_curve"), "A short tangent between same-direction curves is a broken-back curve.");
    // The same with spirals beside the curves still counts (spirals aren't tangent); a 150 m tangent doesn't.
    var withSpirals = GeometricDesignChecks.CheckHorizontal(new[] { Arc(0, 0, 100, 400, true), Spiral(1, 100, 140, 150), Line(2, 140, 240), Spiral(3, 240, 280, 150), Arc(4, 280, 380, 400, true) }, Criteria());
    Assert(withSpirals.Any(f => (string?)f["type"] == "broken_back_curve"), "Spirals between don't hide a broken-back curve.");
    var longTangent = GeometricDesignChecks.CheckHorizontal(new[] { Arc(0, 0, 100, 400, true), Line(1, 100, 250), Arc(2, 250, 350, 400, true) }, Criteria());
    Assert(!longTangent.Any(f => (string?)f["type"] == "broken_back_curve"), "150 m is longer than 6 s at 80 km/h.");

    // Reverse curves: opposite directions, 30 m tangent, minimum 50 m: flagged; with no minimum given: not checked.
    var reverse = new[] { Arc(0, 0, 100, 400, true), Line(1, 100, 130), Arc(2, 130, 230, 400, false) };
    Assert(GeometricDesignChecks.CheckHorizontal(reverse, Criteria(minReverse: 50)).Any(f => (string?)f["type"] == "reverse_curve_tangent_short"), "A 30 m tangent between reverse curves is short of 50 m.");
    Assert(!GeometricDesignChecks.CheckHorizontal(reverse, Criteria()).Any(f => (string?)f["type"] is "reverse_curve_tangent_short" or "broken_back_curve"), "Reverse curves aren't broken-back, and no minimum means no reverse check.");
    var touching = new[] { Arc(0, 0, 100, 400, true), Arc(1, 100, 200, 400, false) };
    Assert(GeometricDesignChecks.CheckHorizontal(touching, Criteria(minReverse: 20)).Any(f => (string?)f["type"] == "reverse_curve_tangent_short"), "Reverse curves that touch have no tangent.");

    // A grouped entity read per sub-entity: the arc of a spiral-curve-spiral has its own radius, so no false error.
    var scs = new[] { new HorizontalPiece(0, 0, "SpiralCurveSpiral", "spiral", 0, 50, 50, 0, false, 140), new HorizontalPiece(0, 1, "SpiralCurveSpiral", "arc", 50, 150, 100, 400, true, 0), new HorizontalPiece(0, 2, "SpiralCurveSpiral", "spiral", 150, 200, 50, 0, false, 140) };
    Assert(GeometricDesignChecks.CheckHorizontal(scs, Criteria()).Count == 0, "A good spiral-curve-spiral has no findings.");
    Assert(GeometricDesignChecks.CheckHorizontal(new[] { Arc(0, 0, 10, 0, true) }, Criteria(null)).Any(f => (string?)f["type"] == "curve_invalid_radius"), "A zero radius is still an error.");
  }

  private static void CheckVertical()
  {
    VerticalPiece Tangent(double s, double e, double g) => new(true, s, e, e - s, g, g);
    VerticalPiece Curve(double s, double e, double gIn, double gOut) => new(false, s, e, e - s, gIn, gOut);
    VerticalCriteria Criteria(double? max = null, double? min = null, double? k = null, double? speed = null, bool ground = false) => new(max, min, k, 0.5, speed, false, ground);

    // Grades are percent now: 6 means 6 %. A 7 % tangent is over, a 5 % one isn't.
    var steep = GeometricDesignChecks.CheckVertical(new[] { Tangent(0, 100, 0.07), Tangent(100, 200, 0.05) }, Criteria(max: 6));
    Assert(steep.Count(f => (string?)f["type"] == "profile_grade_exceeds_maximum") == 1, "Only the 7 % tangent exceeds 6 %.");

    // Two tangents meeting at 100 with a 2 % change and no curve: a grade break; a 0.4 % change isn't.
    var broken = GeometricDesignChecks.CheckVertical(new[] { Tangent(0, 100, 0.01), Tangent(100, 200, -0.01) }, Criteria());
    Assert(broken.Any(f => (string?)f["type"] == "grade_break_without_vertical_curve"), "A 2 % break without a curve is found.");
    var small = GeometricDesignChecks.CheckVertical(new[] { Tangent(0, 100, 0.010), Tangent(100, 200, 0.014) }, Criteria());
    Assert(!small.Any(f => (string?)f["type"] == "grade_break_without_vertical_curve"), "A 0.4 % break is within 0.5 %.");
    var ground = GeometricDesignChecks.CheckVertical(new[] { Tangent(0, 100, 0.01), Tangent(100, 200, -0.01) }, Criteria(min: 0.5, ground: true));
    Assert(ground.Count == 0, "A ground profile skips grade breaks and the minimum grade.");

    // Drainage: a 0.2 % tangent is flatter than 0.5 %.
    Assert(GeometricDesignChecks.CheckVertical(new[] { Tangent(0, 100, 0.002) }, Criteria(min: 0.5)).Any(f => (string?)f["type"] == "profile_grade_below_minimum"), "A 0.2 % tangent is too flat.");

    // K and length: a 40 m curve from +2 % to -2 % has K 10; at 80 km/h the minimum length is 48 m.
    var curve = GeometricDesignChecks.CheckVertical(new[] { Tangent(0, 100, 0.02), Curve(100, 140, 0.02, -0.02), Tangent(140, 240, -0.02) }, Criteria(k: 26, speed: 80));
    Assert(curve.Any(f => (string?)f["type"] == "profile_k_value_below_minimum"), "K 10 is under 26.");
    Assert(curve.Any(f => (string?)f["type"] == "vertical_curve_too_short"), "40 m is under 0.6 x 80 = 48 m.");
    Assert(!curve.Any(f => (string?)f["type"] == "grade_break_without_vertical_curve"), "A curve between the tangents isn't a grade break.");
  }

  private static void CheckEarthwork()
  {
    // Flat ground at 10, design at 11 across 20 m: 20 m² of fill, no cut.
    var fill = EarthworkMath.Areas(new[] { (-10.0, 10.0), (10.0, 10.0) }, new[] { (-10.0, 11.0), (10.0, 11.0) });
    Near(fill.Fill, 20, 1e-9, "Uniform fill"); Near(fill.Cut, 0, 1e-9, "No cut");
    // Design from 9 to 11 over flat ground at 10: crossing at 0, a triangle of 5 cut each side... 10 x 1 / 2 = 5 each.
    var crossing = EarthworkMath.Areas(new[] { (-10.0, 10.0), (10.0, 10.0) }, new[] { (-10.0, 9.0), (10.0, 11.0) });
    Near(crossing.Cut, 5, 1e-9, "Cut triangle"); Near(crossing.Fill, 5, 1e-9, "Fill triangle");
    // Only where both lines are: ground covers -10..10, design only 0..10.
    var partial = EarthworkMath.Areas(new[] { (-10.0, 10.0), (10.0, 10.0) }, new[] { (0.0, 12.0), (10.0, 12.0) });
    Near(partial.Fill, 20, 1e-9, "Only the overlap counts"); Near(partial.CoveredWidth, 10, 1e-9, "Covered width");
    // A ground line with a break point between: ground 10, 12, 10 at -10, 0, 10; design flat 10: cut 20.
    Near(EarthworkMath.Areas(new[] { (-10.0, 10.0), (0.0, 12.0), (10.0, 10.0) }, new[] { (-10.0, 10.0), (10.0, 10.0) }).Cut, 20, 1e-9, "Break points are used");

    // Average end area: 10 and 30 m² of cut 20 m apart is 400 m³; mass ordinate with factors.
    var rows = EarthworkMath.AverageEndArea(new[] { new StationAreas(0, 10, 0), new StationAreas(20, 30, 4), new StationAreas(40, 0, 6) }, cutFactor: 0.9, fillFactor: 1.0);
    Near(rows[1].CutVolume, 400, 1e-9, "AEA cut"); Near(rows[1].FillVolume, 40, 1e-9, "AEA fill");
    Near(rows[2].CumulativeCut, 700, 1e-9, "Cumulative cut"); Near(rows[2].CumulativeFill, 140, 1e-9, "Cumulative fill");
    Near(rows[2].MassOrdinate, 700 * 0.9 - 140, 1e-9, "Mass ordinate with factors");

    var stations = EarthworkMath.Stations(100, 145, 20);
    Assert(stations.SequenceEqual(new[] { 100.0, 120, 140, 145 }), $"Stations every 20 with the end: {string.Join(",", stations)}");
    Assert(EarthworkMath.Stations(0, 40, 20).SequenceEqual(new[] { 0.0, 20, 40 }), "No duplicate end station.");
  }

  private static void CheckSmallFixes()
  {
    // DMS: seconds carry, 360 wraps to 000.
    Assert(DesignMath.AzimuthDms(45.99999) == "046°00'00.0\"", $"Seconds carry: {DesignMath.AzimuthDms(45.99999)}");
    Assert(DesignMath.AzimuthDms(359.99999) == "000°00'00.0\"", $"360 wraps: {DesignMath.AzimuthDms(359.99999)}");
    Assert(DesignMath.AzimuthDms(12.5) == "012°30'00.0\"", $"Plain: {DesignMath.AzimuthDms(12.5)}");
    Assert(DesignMath.AzimuthDms(-90) == "270°00'00.0\"", $"Negative wraps: {DesignMath.AzimuthDms(-90)}");

    // K exactly at the minimum passes, whatever the rounding (audit 2026-12-22); clearly below it doesn't.
    var exact = GeometricDesignChecks.CheckVertical(new[] { new VerticalPiece(false, 0, 6.3, 6.3, 0.07, 0.0) }, new VerticalCriteria(10, null, 0.9, 10, null, false, false));
    Assert(!exact.Any(f => (string?)f["type"] == "profile_k_value_below_minimum"), "K at exactly the minimum must pass.");
    Assert(SightMath.MeetsK(79.99999999999999, 80) && !SightMath.MeetsK(79.99, 80) && SightMath.MeetsK(double.PositiveInfinity, 80), "MeetsK allows only rounding.");

    // Stopping distance on a grade past what the formula is for is refused, not negative.
    // A speed off the end of a table takes its last row, and has to say so.
    Assert(SightMath.OffTableNote(80, 15, 80, "mph", "minimum K") == null && SightMath.OffTableNote(80.4, 15, 80, "mph", "minimum K") == null
           && SightMath.OffTableNote(85, 15, 80, "mph", "minimum K")!.Contains("too little") && SightMath.OffTableNote(10, 15, 80, "mph", "minimum K")!.Contains("more than"),
      "Off the table is said, on it isn't.");
    Assert(SightMath.PassingOffTableNote(80) == null && SightMath.PassingOffTableNote(90)!.Contains("80 mph"), "Passing distance past 80 mph is said.");
    ExpectInvalidInput(() => SightMath.StoppingFeet(40, -40), "A -40 % grade is refused.");
    ExpectInvalidInput(() => SightMath.StoppingMetres(80, 25), "A 25 % grade is refused.");
    Assert(SightMath.StoppingMetres(80, -9) > SightMath.StoppingMetres(80, 0), "A 9 % downgrade still works and is longer.");
  }

  private static void Near(double actual, double expected, double tolerance, string what)
  {
    if (Math.Abs(actual - expected) > tolerance) throw new InvalidOperationException($"{what}: expected {expected}, got {actual}.");
  }

  private static void ExpectInvalidInput(Action action, string message, bool expectThrow = true)
  {
    try
    {
      action();
    }
    catch (JsonRpcDispatchException exception) when (exception.Code == "CIVIL3D.INVALID_INPUT")
    {
      if (expectThrow) return;
      throw new InvalidOperationException($"Refused but shouldn't be: {message}");
    }

    if (expectThrow) throw new InvalidOperationException($"Not refused: {message}");
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
