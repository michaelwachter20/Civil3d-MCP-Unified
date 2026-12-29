// Pure design arithmetic and text shared by the QC, superelevation, detention, parcel, quantity and cost commands, in
// the drawing's own units: AASHTO 2018 geometric limits (minimum radius from the side friction table, superelevation
// runoff, minimum vertical curve length, broken-back tangent length; tables from arihov/civil3d-mcp-bridge's review,
// checked against AASHTO), detention storage, basin volume and depth, and orifice size, area conversions, pay-item unit names, and RFC 4180
// CSV fields with dot decimals, the drawing-units scale for those limits and the contour count for an interval.
// Used by QcCommands (qcCheckAlignment, qcCheckProfile), SuperelevationCommands (checkSuperelevationDesign), DetentionCommands (calculateDetentionBasinSize), ParcelEditingCommands
// (reportParcels), QuantityCommands (qtyParcelAreas, qtyExportToCsv) and CostEstimationCommands (exportPayItems,
// calculateMaterialCostEstimate) and SurfaceCommands (extractSurfaceContours). Serves no JSON-RPC method itself.
// No Autodesk types, no drawing or file access: tests/FileBoundaryHarness compiles and tests it without Civil 3D.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Civil3DMcpPlugin;

/// <summary>
/// Unit-aware design arithmetic and CSV text for the plugin's commands. Units are the words
/// <c>CivilObjectUtils.LinearUnits</c> gives: "feet" (survey feet included), "meters", or "other"; anything not in
/// feet is worked in metric, as PipeMath does.
/// </summary>
public static class DesignMath
{
  /// <summary>
  /// TR-55 sheet flow travel time in HOURS (TR-55 eq. 3-3): Tt = 0.007 (nL)^0.8 / (P2^0.5 s^0.4), with L in feet,
  /// P2 the 2-year 24-hour rainfall in inches and s in ft/ft. TimeOfConcentrationCommands used to report this as
  /// minutes, 60 times too small. TR-55 Example 3-1 (n 0.24, L 100, P2 3.6, s 0.01) gives 0.30 h.
  /// </summary>
  public static double Tr55SheetFlowHours(double manningsN, double lengthFeet, double rainfall2Yr24HrInches, double slope) =>
    0.007 * Math.Pow(manningsN * lengthFeet, 0.8) / (Math.Sqrt(rainfall2Yr24HrInches) * Math.Pow(slope, 0.4));

  /// <summary>
  /// The NRCS watershed lag in HOURS: L = l^0.8 (S+1)^0.7 / (1900 Y^0.5), with l the hydraulic length in feet,
  /// S = 1000/CN - 10 and Y the average watershed slope in percent; Tc = lag / 0.6. Also reported as minutes 60 times
  /// too small before. l 4000 ft, CN 75, Y 4% gives a lag of about 0.559 h.
  /// </summary>
  public static double NrcsLagHours(double lengthFeet, double curveNumber, double slopePercent) =>
    Math.Pow(lengthFeet, 0.8) * Math.Pow(1000.0 / curveNumber - 10.0 + 1.0, 0.7) / (1900.0 * Math.Sqrt(slopePercent));

  /// <summary>Square meters in one square foot (exact, from 0.3048 m per foot).</summary>
  public const double SquareMetersPerSquareFoot = 0.09290304;

  /// <summary>Square meters in one acre (exact, 43,560 square feet).</summary>
  public const double SquareMetersPerAcre = 4046.8564224;

  /// <summary>Cubic meters in one cubic foot (exact).</summary>
  public const double CubicMetersPerCubicFoot = 0.028316846592;

  /// <summary>The design speed unit of a drawing: mph in feet, km/h otherwise.</summary>
  public static string SpeedUnit(string linearUnits) => linearUnits == "feet" ? "mph" : "km/h";

  /// <summary>Where the design limits below come from, for answers to name (project criteria govern).</summary>
  public const string AashtoBasis = "AASHTO A Policy on Geometric Design of Highways and Streets (2018); the project's own criteria govern where they differ.";

  // AASHTO 2018 Table 3-7: side friction factor f_max by design speed, km/h and mph.
  private static readonly double[] FrictionSpeedsKmh = [15, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130];
  private static readonly double[] FrictionKmh = [0.40, 0.35, 0.28, 0.23, 0.19, 0.17, 0.15, 0.14, 0.13, 0.12, 0.11, 0.09, 0.08];
  private static readonly double[] FrictionSpeedsMph = [10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60, 65, 70, 75, 80];
  private static readonly double[] FrictionMph = [0.38, 0.32, 0.27, 0.23, 0.20, 0.18, 0.16, 0.15, 0.14, 0.13, 0.12, 0.11, 0.10, 0.09, 0.08];

  // AASHTO 2018 Table 3-15: maximum relative gradient (percent) for superelevation runoff, km/h and mph.
  private static readonly double[] GradientSpeedsKmh = [20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130];
  private static readonly double[] GradientKmh = [0.80, 0.75, 0.70, 0.65, 0.60, 0.55, 0.50, 0.47, 0.44, 0.41, 0.38, 0.35];
  private static readonly double[] GradientSpeedsMph = [15, 20, 25, 30, 35, 40, 45, 50, 55, 60, 65, 70, 75, 80];
  private static readonly double[] GradientMph = [0.78, 0.74, 0.70, 0.66, 0.62, 0.58, 0.54, 0.50, 0.47, 0.45, 0.43, 0.40, 0.38, 0.35];

  /// <summary>Whether a drawing's design speeds are in mph (a feet drawing) rather than km/h (anything else).</summary>
  public static bool SpeedInMph(string linearUnits) => linearUnits == "feet";

  /// <summary>
  /// A value from an AASHTO table by design speed, straight between rows. A speed outside the table is refused
  /// (CIVIL3D.INVALID_INPUT naming the range and the unit) rather than extrapolated.
  /// </summary>
  private static double ByDesignSpeed(double speed, double[] speeds, double[] values, string unit, string what)
  {
    if (double.IsNaN(speed) || speed < speeds[0] - 1e-9 || speed > speeds[^1] + 1e-9)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Design speed {speed} {unit} is outside AASHTO's {what} table ({speeds[0]}-{speeds[^1]} {unit}). Speeds are in mph in a drawing in feet, km/h otherwise.");
    }

    var upper = Array.FindIndex(speeds, row => row >= speed - 1e-9);
    if (upper <= 0 || Math.Abs(speeds[upper] - speed) < 1e-9) return values[Math.Max(upper, 0)];
    var ratio = (speed - speeds[upper - 1]) / (speeds[upper] - speeds[upper - 1]);
    return values[upper - 1] + ratio * (values[upper] - values[upper - 1]);
  }

  /// <summary>AASHTO 2018's maximum side friction factor f_max for a design speed (Table 3-7), mph or km/h.</summary>
  public static double MaxSideFriction(double designSpeed, bool mph) => mph
    ? ByDesignSpeed(designSpeed, FrictionSpeedsMph, FrictionMph, "mph", "side friction")
    : ByDesignSpeed(designSpeed, FrictionSpeedsKmh, FrictionKmh, "km/h", "side friction");

  /// <summary>
  /// The minimum horizontal curve radius for a design speed at maximum superelevation <paramref name="maxSuperelevationPercent"/>,
  /// R = V² / (127 (e + f_max)) in km/h and metres, V² / (15 (e + f_max)) in mph and feet, f_max from AASHTO 2018
  /// Table 3-7. 80 km/h at 8 % gives 229 m and 50 mph 758 ft, as AASHTO's Table 3-8. A drawing in feet is worked in mph
  /// and feet, any other in km/h and metres. Before this, e + f was fixed at 0.118 at every speed, about twice too strict.
  /// </summary>
  public static double MinimumRadius(double designSpeed, string linearUnits, double maxSuperelevationPercent)
  {
    if (maxSuperelevationPercent is < 0 or > 16)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"maxSuperelevation {maxSuperelevationPercent} % is out of range: give it in percent (8 for 8 %), 0 to 16.");
    }

    var mph = SpeedInMph(linearUnits);
    var sum = maxSuperelevationPercent / 100.0 + MaxSideFriction(designSpeed, mph);
    return designSpeed * designSpeed / ((mph ? 15.0 : 127.0) * sum);
  }

  /// <summary>AASHTO 2018's maximum relative gradient for superelevation runoff (Table 3-15), in percent.</summary>
  public static double MaxRelativeGradientPercent(double designSpeed, bool mph) => mph
    ? ByDesignSpeed(designSpeed, GradientSpeedsMph, GradientMph, "mph", "maximum relative gradient")
    : ByDesignSpeed(designSpeed, GradientSpeedsKmh, GradientKmh, "km/h", "maximum relative gradient");

  /// <summary>
  /// AASHTO 2018's adjustment factor b_w for the number of lanes rotated (Eq. 3-23 and Table 3-16): (1 + 0.5 (n1 - 1)) / n1,
  /// which gives 1.00, 0.83, 0.75, 0.70, 0.67 and 0.64 for 1, 1.5, 2, 2.5, 3 and 3.5 lanes.
  /// </summary>
  public static double LanesRotatedFactor(double lanesRotated)
  {
    if (lanesRotated is < 1 or > 6)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"lanesRotated {lanesRotated} is out of range (1 to 6).");
    }

    return (1.0 + 0.5 * (lanesRotated - 1.0)) / lanesRotated;
  }

  /// <summary>
  /// The minimum superelevation runoff length, AASHTO 2018 Eq. 3-23: L_r = w n1 e_d b_w / Δ, with w the lane width (in
  /// the drawing's units), n1 the lanes rotated, e_d the design superelevation in percent and Δ the maximum relative
  /// gradient in percent. 100 km/h, one 3.6 m lane at 8 % gives 65.5 m.
  /// </summary>
  public static double RunoffLength(double laneWidth, double lanesRotated, double designSuperelevationPercent, double designSpeed, bool mph) =>
    laneWidth * lanesRotated * Math.Abs(designSuperelevationPercent) * LanesRotatedFactor(lanesRotated)
      / MaxRelativeGradientPercent(designSpeed, mph);

  /// <summary>The tangent runout length, AASHTO 2018 Eq. 3-24: L_t = (e_NC / e_d) L_r, both slopes in percent.</summary>
  public static double TangentRunoutLength(double normalCrownPercent, double designSuperelevationPercent, double runoffLength) =>
    Math.Abs(designSuperelevationPercent) < 1e-9 ? 0 : Math.Abs(normalCrownPercent / designSuperelevationPercent) * runoffLength;

  /// <summary>AASHTO's minimum length of a vertical curve for appearance: 0.6 V metres (km/h), 3 V feet (mph).</summary>
  public static double MinimumVerticalCurveLength(double designSpeed, bool mph) => mph ? 3.0 * designSpeed : 0.6 * designSpeed;

  /// <summary>
  /// The distance travelled in <paramref name="seconds"/> at a design speed, in feet for mph and metres for km/h. A
  /// tangent between two curves turning the same way that is shorter than about 6 s of travel makes a broken-back
  /// curve (a guideline AASHTO describes, not a hard limit).
  /// </summary>
  public static double TravelDistance(double designSpeed, bool mph, double seconds) =>
    mph ? designSpeed * 5280.0 / 3600.0 * seconds : designSpeed / 3.6 * seconds;

  /// <summary>
  /// How many drawing units make one unit of the design limits above (a foot in a feet drawing, a metre otherwise),
  /// from the unit's name (<c>CivilObjectUtils.UnitsName</c>: Civil 3D's drawing unit, refined by INSUNITS): 1000 for Millimeters, 100 for Centimeters, 39.37 for
  /// Inches, and so on; 1 for Feet, USSurveyFeet, Meters and anything unknown or unitless (Undefined), which is how
  /// they were worked before. 2026-12-03 review: in a millimetre drawing a 229 m minimum radius was compared with radii
  /// in millimetres, so no curve was ever flagged. The callers multiply AASHTO-derived lengths by this.
  /// </summary>
  public static double DrawingUnitsPerDesignUnit(string insunitsName) => insunitsName switch
  {
    "Millimeters" => 1000.0,
    "Centimeters" => 100.0,
    "Decimeters" => 10.0,
    "Kilometers" => 0.001,
    "Inches" => 1.0 / 0.0254,
    "USSurveyInch" => 39.37,                 // 1 survey foot = 1200/3937 m, so 39.37 survey inches per metre
    "Yards" => 1.0 / 0.9144,
    "USSurveyYard" => 39.37 / 36.0,
    "Miles" => 1.0 / 1609.344,
    "USSurveyMile" => 39.37 / 63360.0,
    _ => 1.0,
  };

  /// <summary>
  /// How many contour elevations a surface from <paramref name="minimumElevation"/> to <paramref name="maximumElevation"/>
  /// has at <paramref name="interval"/>: the multiples of the interval inside the range (0 when none). Lets
  /// extractSurfaceContours refuse an interval that would draw an unbounded number of contours.
  /// </summary>
  public static double ContourLevelCount(double minimumElevation, double maximumElevation, double interval)
  {
    if (!(interval > 0) || double.IsInfinity(interval) || maximumElevation < minimumElevation) return 0;
    var count = Math.Floor(maximumElevation / interval + 1e-9) - Math.Ceiling(minimumElevation / interval - 1e-9) + 1;
    return Math.Max(0, count);
  }

  /// <summary>
  /// An azimuth in decimal degrees as DDD°MM'SS.S" text. Worked in tenths of a second and rounded once, so seconds
  /// carry into minutes and minutes into degrees, and 360° wraps to 000°: CogoCommands' old DecimalToDms truncated and print 59'60.0".
  /// </summary>
  public static string AzimuthDms(double degrees)
  {
    const long TenthsPerTurn = 360L * 36000L;
    var tenths = (long)Math.Round(degrees * 36000.0, MidpointRounding.AwayFromZero);
    tenths = ((tenths % TenthsPerTurn) + TenthsPerTurn) % TenthsPerTurn;
    var d = tenths / 36000;
    var m = tenths % 36000 / 600;
    var s = tenths % 600 / 10.0;
    return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{d:D3}°{m:D2}'{s:00.0}\"");
  }

  /// <summary>
  /// Detention storage by the Modified Rational Method, (Qin - Qout) * t * 60 for a storm of <paramref name="minutes"/>,
  /// in the flow's cubic units (cfs gives ft³, m³/s gives m³); the triangular-hydrograph estimate is half of it.
  /// </summary>
  public static double DetentionStorage(double inflow, double outflow, double minutes, bool triangular)
  {
    var volume = (inflow - outflow) * minutes * 60.0;
    return triangular ? 0.5 * volume : volume;
  }

  /// <summary>Cubic feet to cubic meters.</summary>
  public static double CubicFeetToCubicMeters(double cubicFeet) => cubicFeet * CubicMetersPerCubicFoot;

  /// <summary>Cubic meters to cubic feet.</summary>
  public static double CubicMetersToCubicFeet(double cubicMeters) => cubicMeters / CubicMetersPerCubicFoot;

  /// <summary>
  /// The orifice that passes <paramref name="flow"/> at <paramref name="head"/>: Q = Cd A sqrt(2 g h), so
  /// A = Q / (Cd sqrt(2 g h)), and its round diameter. Units are the caller's (g in the same length unit per s²).
  /// </summary>
  public static (double Area, double Diameter) OrificeSize(double flow, double head, double dischargeCoefficient, double gravity)
  {
    var area = flow / (dischargeCoefficient * Math.Sqrt(2.0 * gravity * Math.Max(head, 1e-9)));
    return (area, Math.Sqrt(4.0 * area / Math.PI));
  }

  /// <summary>
  /// The round orifice at the bottom of water <paramref name="waterDepth"/> deep that passes <paramref name="flow"/>. Its
  /// head runs from the water to its centre, half its own diameter up, so the diameter and the head are found together (by
  /// bisection: the flow grows with the diameter as long as the opening is under water). Null when even an opening as tall
  /// as the water is deep passes less. Until 3.5.0 the head was taken from the bottom of the opening: too much head, so an
  /// opening too small for the flow.
  /// </summary>
  public static (double Area, double Diameter, double Head)? OrificeAtBottom(double flow, double waterDepth, double dischargeCoefficient, double gravity)
  {
    if (flow <= 0) return (0, 0, waterDepth);
    if (!(waterDepth > 0) || OrificeFlow(waterDepth, waterDepth, dischargeCoefficient, gravity) < flow) return null;
    double low = 0, high = waterDepth;
    for (var i = 0; i < 100; i++)
    {
      var middle = (low + high) / 2;
      if (OrificeFlow(middle, waterDepth, dischargeCoefficient, gravity) < flow) low = middle;
      else high = middle;
    }

    return (Math.PI * high * high / 4.0, high, waterDepth - high / 2.0);
  }

  /// <summary>
  /// What a round orifice whose bottom is at the bottom of the water passes, Q = Cd A sqrt(2 g h) with the head h from the
  /// water to its centre; 0 while the water is below the centre. Between the centre and the top the opening isn't covered
  /// and this is rough.
  /// </summary>
  public static double OrificeFlow(double diameter, double waterDepth, double dischargeCoefficient, double gravity) =>
    dischargeCoefficient * Math.PI * diameter * diameter / 4.0 * Math.Sqrt(2.0 * gravity * Math.Max(waterDepth - diameter / 2.0, 0));

  /// <summary>
  /// The volume of a rectangular basin with sloped sides (bottom <paramref name="bottomWidth"/> x
  /// <paramref name="bottomLength"/>, side slope z:1) filled to <paramref name="depth"/>, by the prismoidal formula
  /// d/6 (A_bottom + A_top + 4 A_mid), exact here: A d + z d² (W + L) + 4/3 z² d³.
  /// </summary>
  public static double TrapezoidalBasinVolume(double depth, double bottomWidth, double bottomLength, double sideSlope)
  {
    var topWidth = bottomWidth + 2 * sideSlope * depth;
    var topLength = bottomLength + 2 * sideSlope * depth;
    var midArea = (bottomWidth + sideSlope * depth) * (bottomLength + sideSlope * depth);
    return depth / 6.0 * (bottomWidth * bottomLength + topWidth * topLength + 4 * midArea);
  }

  /// <summary>
  /// The depth at which a basin W x 2W with side slope z:1 holds <paramref name="targetVolume"/> (cubic drawing units),
  /// by bisection on the volume, which only grows with depth. 2026-12-03 review: the old proportional update
  /// (depth *= target / volume) bounced between its 0.5 and 50 clamps and could stop at 1.0 holding ~300 ft³ when
  /// 18,000 ft³ was asked. CIVIL3D.INVALID_INPUT for a non-positive width, a negative slope or a non-positive volume.
  /// </summary>
  public static double TrapezoidalBasinDepth(double targetVolume, double bottomWidth, double sideSlope)
  {
    if (!(bottomWidth > 0) || !(sideSlope >= 0) || !(targetVolume > 0) || double.IsInfinity(targetVolume))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"A basin needs a positive bottom width, a side slope of 0 or more and a positive storage (got width {bottomWidth}, slope {sideSlope}, storage {targetVolume}).");
    }

    var bottomLength = 2.0 * bottomWidth;
    double low = 0, high = 1;
    // Grow the bracket until it holds the volume; 200 doublings is far past any real basin.
    for (var i = 0; i < 200 && TrapezoidalBasinVolume(high, bottomWidth, bottomLength, sideSlope) < targetVolume; i++)
    {
      low = high;
      high *= 2;
    }

    for (var i = 0; i < 200 && high - low > 1e-9 * Math.Max(1.0, high); i++)
    {
      var mid = 0.5 * (low + high);
      if (TrapezoidalBasinVolume(mid, bottomWidth, bottomLength, sideSlope) < targetVolume) low = mid; else high = mid;
    }

    return 0.5 * (low + high);
  }

  /// <summary>The area unit a drawing's areas are in: "sqft" in feet, "sqm" in meters, "square drawing units" otherwise.</summary>
  public static string NativeAreaUnit(string linearUnits) => linearUnits switch
  {
    "feet" => "sqft",
    "meters" => "sqm",
    _ => "square drawing units",
  };

  /// <summary>
  /// An area in the drawing's square units converted to <paramref name="targetUnit"/> (sqft, acres, sqm or ha).
  /// CIVIL3D.INVALID_INPUT for another unit, or for a drawing in neither feet nor meters (its square unit isn't known).
  /// </summary>
  public static double ConvertArea(double areaInDrawingUnits, string linearUnits, string targetUnit)
  {
    var squareMetersPerUnit = linearUnits switch
    {
      "feet" => SquareMetersPerSquareFoot,
      "meters" => 1.0,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"The drawing's units are neither feet nor meters, so its areas can't be converted to '{targetUnit}'. Leave units out to get the area in square drawing units."),
    };
    var squareMeters = areaInDrawingUnits * squareMetersPerUnit;
    return targetUnit.Trim().ToLowerInvariant() switch
    {
      "sqft" => linearUnits == "feet" ? areaInDrawingUnits : squareMeters / SquareMetersPerSquareFoot,
      "sqm" => squareMeters,
      "acres" => squareMeters / SquareMetersPerAcre,
      "ha" => squareMeters / 10000.0,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Unknown area units '{targetUnit}': send sqft, acres, sqm or ha."),
    };
  }

  /// <summary>The pay-item unit for a length: "LF" (linear feet) in a feet drawing, "M" in meters, "units" otherwise.</summary>
  public static string LengthPayUnit(string linearUnits) => linearUnits switch
  {
    "feet" => "LF",
    "meters" => "M",
    _ => "units",
  };

  /// <summary>
  /// One CSV field by RFC 4180: text with a comma, a double quote, a line break or a leading/trailing space is
  /// wrapped in quotes with its quotes doubled; numbers are written with a dot whatever the PC's culture; null is empty.
  /// </summary>
  public static string CsvField(object? value)
  {
    var text = value switch
    {
      null => string.Empty,
      string s => s,
      IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
      _ => value.ToString() ?? string.Empty,
    };

    var needsQuotes = text.IndexOfAny([',', '"', '\r', '\n']) >= 0
      || (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])));
    return needsQuotes ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
  }

  /// <summary>A CSV record: each value through <see cref="CsvField"/>, joined by commas (no line ending).</summary>
  public static string CsvLine(IEnumerable<object?> values) => string.Join(",", values.Select(CsvField));

  /// <summary>Points as "x y;x y;..." with dot decimals, for a single CSV field (CsvField quotes it when needed).</summary>
  public static string VertexList(IEnumerable<(double X, double Y)> points) =>
    string.Join(";", points.Select(point => string.Create(CultureInfo.InvariantCulture, $"{point.X} {point.Y}")));
}
