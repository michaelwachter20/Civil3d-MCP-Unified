// LandXml.cs - writes alignments and their profiles as LandXML 1.2 and reads a file back to check it
// (LandXmlCommands.ExportLandXmlAsync). Civil 3D's own LandXML export opens a dialog; this writes the file directly, so
// the AI can hand a design to another program (a machine-control system, a reviewer's software) without one. Idea from
// the review of Andy-rba30/civil3d-mcp (no license: ideas only, written fresh), 2026-12-10. Plain C# with no Autodesk
// types, so the .NET harness (tests/FileBoundaryHarness) checks it. Coordinates are written "northing easting", as
// LandXML wants; stations are raw (measured).
using System.Globalization;
using System.Xml.Linq;

namespace Civil3DMcpPlugin;

/// <summary>A plan point (x east, y north).</summary>
internal sealed record LxPoint(double X, double Y);

/// <summary>One piece of an alignment: "line", "arc" or "spiral", with what LandXML needs for each.</summary>
internal sealed record LxPiece(string Kind, double StartStation, double Length, LxPoint Start, LxPoint End,
  LxPoint? Center = null, LxPoint? Pi = null, double? Radius = null, double? RadiusStart = null, double? RadiusEnd = null,
  bool? Clockwise = null, string? SpiralType = null);

/// <summary>A profile PVI and its vertical curve: "none", "parabola" (Length), "asymmetric" (LengthIn, LengthOut) or
/// "circular" (Length, Radius).</summary>
internal sealed record LxPvi(double Station, double Elevation, string Curve = "none", double? Length = null,
  double? LengthIn = null, double? LengthOut = null, double? Radius = null);

/// <summary>A profile: a design profile (PVIs and curves) or a surface profile (points only).</summary>
internal sealed record LxProfile(string Name, bool Surface, IReadOnlyList<LxPvi> Pvis);

/// <summary>An alignment with its pieces in station order and its profiles.</summary>
internal sealed record LxAlignment(string Name, double StartStation, double Length, IReadOnlyList<LxPiece> Pieces, IReadOnlyList<LxProfile> Profiles);

/// <summary>What a LandXML file holds, read back: per alignment its piece count and their total length, and its
/// profiles with their point counts.</summary>
internal sealed record LxSummary(string Name, int Pieces, double PieceLength, double Length, IReadOnlyList<(string Name, bool Surface, int Points)> Profiles);

internal static class LandXml
{
  private static readonly XNamespace Ns = "http://www.landxml.org/schema/LandXML-1.2";

  private static string F(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

  private static string NorthEast(LxPoint point) => $"{F(point.Y)} {F(point.X)}";

  /// <summary>
  /// The LandXML 1.2 document for <paramref name="alignments"/>. <paramref name="linearUnit"/> is LandXML's name for the
  /// drawing's unit (foot, USSurveyFoot, meter, millimeter, ...); <paramref name="metric"/> picks the Metric or Imperial
  /// units element. Line, Curve (arc) and Spiral pieces in CoordGeom; a design profile as ProfAlign (PVI, ParaCurve,
  /// UnsymParaCurve, CircCurve), a surface profile as ProfSurf with its points.
  /// </summary>
  public static string Write(IReadOnlyList<LxAlignment> alignments, string linearUnit, bool metric, string application, DateTime now)
  {
    var units = new XElement(Ns + (metric ? "Metric" : "Imperial"),
      new XAttribute("linearUnit", linearUnit),
      new XAttribute("areaUnit", metric ? "squareMeter" : "squareFoot"),
      new XAttribute("volumeUnit", metric ? "cubicMeter" : "cubicYard"),
      new XAttribute("angularUnit", "decimal degrees"),
      new XAttribute("directionUnit", "decimal degrees"));

    var root = new XElement(Ns + "LandXML",
      new XAttribute("version", "1.2"),
      new XAttribute("date", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
      new XAttribute("time", now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)),
      new XElement(Ns + "Units", units),
      new XElement(Ns + "Application", new XAttribute("name", application), new XAttribute("manufacturer", "Civil 3D MCP")),
      new XElement(Ns + "Alignments", alignments.Select(Alignment)));
    return new XDocument(new XDeclaration("1.0", "UTF-8", null), root).Declaration + Environment.NewLine + root;
  }

  private static XElement Alignment(LxAlignment alignment)
  {
    var element = new XElement(Ns + "Alignment",
      new XAttribute("name", alignment.Name),
      new XAttribute("length", F(alignment.Length)),
      new XAttribute("staStart", F(alignment.StartStation)),
      new XElement(Ns + "CoordGeom", alignment.Pieces.Select(Piece)));
    if (alignment.Profiles.Count > 0)
    {
      element.Add(new XElement(Ns + "Profile", new XAttribute("name", alignment.Name), alignment.Profiles.Select(Profile)));
    }

    return element;
  }

  private static XElement Piece(LxPiece piece)
  {
    XElement Point(string name, LxPoint point) => new(Ns + name, NorthEast(point));
    switch (piece.Kind)
    {
      case "arc":
        var arc = new XElement(Ns + "Curve",
          new XAttribute("rot", piece.Clockwise == true ? "cw" : "ccw"),
          new XAttribute("crvType", "arc"),
          new XAttribute("radius", F(piece.Radius ?? 0)),
          new XAttribute("length", F(piece.Length)),
          new XAttribute("staStart", F(piece.StartStation)),
          Point("Start", piece.Start), Point("Center", piece.Center ?? piece.Start), Point("End", piece.End));
        if (piece.Pi != null) arc.Add(Point("PI", piece.Pi));
        return arc;
      case "spiral":
        var spiral = new XElement(Ns + "Spiral",
          new XAttribute("length", F(piece.Length)),
          new XAttribute("radiusStart", Radius(piece.RadiusStart)),
          new XAttribute("radiusEnd", Radius(piece.RadiusEnd)),
          new XAttribute("rot", piece.Clockwise == true ? "cw" : "ccw"),
          new XAttribute("spiType", piece.SpiralType ?? "clothoid"),
          new XAttribute("staStart", F(piece.StartStation)),
          Point("Start", piece.Start));
        if (piece.Pi != null) spiral.Add(Point("PI", piece.Pi));
        spiral.Add(Point("End", piece.End));
        return spiral;
      default:
        return new XElement(Ns + "Line",
          new XAttribute("staStart", F(piece.StartStation)),
          new XAttribute("length", F(piece.Length)),
          Point("Start", piece.Start), Point("End", piece.End));
    }
  }

  /// <summary>A spiral end's radius, "INF" where it meets a tangent.</summary>
  private static string Radius(double? radius) => radius is { } value && double.IsFinite(value) && value > 0 && value < 1e9 ? F(value) : "INF";

  private static XElement Profile(LxProfile profile)
  {
    if (profile.Surface)
    {
      return new XElement(Ns + "ProfSurf", new XAttribute("name", profile.Name),
        new XElement(Ns + "PntList2D", string.Join(" ", profile.Pvis.Select(pvi => $"{F(pvi.Station)} {F(pvi.Elevation)}"))));
    }

    return new XElement(Ns + "ProfAlign", new XAttribute("name", profile.Name), profile.Pvis.Select(pvi =>
    {
      var text = $"{F(pvi.Station)} {F(pvi.Elevation)}";
      return pvi.Curve switch
      {
        "parabola" => new XElement(Ns + "ParaCurve", new XAttribute("length", F(pvi.Length ?? 0)), text),
        "asymmetric" => new XElement(Ns + "UnsymParaCurve", new XAttribute("lengthIn", F(pvi.LengthIn ?? 0)), new XAttribute("lengthOut", F(pvi.LengthOut ?? 0)), text),
        "circular" => new XElement(Ns + "CircCurve", new XAttribute("length", F(pvi.Length ?? 0)), new XAttribute("radius", F(pvi.Radius ?? 0)), text),
        _ => new XElement(Ns + "PVI", text),
      };
    }));
  }

  /// <summary>Reads a LandXML document back: each alignment's pieces and their total length, and its profiles' point
  /// counts. Throws FormatException for a document that isn't LandXML.</summary>
  public static List<LxSummary> Read(string xml)
  {
    var document = XDocument.Parse(xml);
    if (document.Root?.Name.LocalName != "LandXML") throw new FormatException("Not a LandXML document.");
    var ns = document.Root.Name.Namespace;
    return document.Root.Descendants(ns + "Alignment").Select(alignment =>
    {
      var pieces = alignment.Element(ns + "CoordGeom")?.Elements().ToList() ?? new List<XElement>();
      var profiles = alignment.Element(ns + "Profile")?.Elements().Select(profile => (
        Name: (string?)profile.Attribute("name") ?? "",
        Surface: profile.Name.LocalName == "ProfSurf",
        Points: profile.Name.LocalName == "ProfSurf"
          ? ((string?)profile.Element(ns + "PntList2D") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Length / 2
          : profile.Elements().Count())).ToList() ?? new List<(string, bool, int)>();
      return new LxSummary(
        (string?)alignment.Attribute("name") ?? "",
        pieces.Count,
        pieces.Sum(piece => double.Parse((string?)piece.Attribute("length") ?? "0", CultureInfo.InvariantCulture)),
        double.Parse((string?)alignment.Attribute("length") ?? "0", CultureInfo.InvariantCulture),
        profiles);
    }).ToList();
  }

  /// <summary>LandXML's name for an AutoCAD insertion unit, and whether it is metric. Unknown units: null.</summary>
  public static (string Unit, bool Metric)? Unit(string insunits) => insunits switch
  {
    "Feet" => ("foot", false),
    "USSurveyFeet" => ("USSurveyFoot", false),
    "Inches" => ("inch", false),
    "Meters" => ("meter", true),
    "Millimeters" => ("millimeter", true),
    "Centimeters" => ("centimeter", true),
    "Kilometers" => ("kilometer", true),
    _ => null,
  };
}
