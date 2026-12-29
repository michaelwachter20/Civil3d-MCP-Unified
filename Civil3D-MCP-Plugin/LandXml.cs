// LandXml.cs - writes alignments with their profiles, TIN surfaces and pipe networks as LandXML 1.2 and reads a file back to check it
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

/// <summary>A TIN surface: its points (elevation in <c>Z</c>) and the triangles that show, as three places in the points.</summary>
internal sealed record LxSurface(string Name, string Description, IReadOnlyList<(double X, double Y, double Z)> Points, IReadOnlyList<(int A, int B, int C)> Faces);

/// <summary>A pipe's end at a structure: its invert there, and whether water runs in or out ("in", "out", "both").</summary>
internal sealed record LxInvert(double Elevation, string Flow, string Pipe);

/// <summary>A structure. <paramref name="Shape"/> is "circle" (Size1 the diameter), "rectangle" (Size1 length, Size2 width) or
/// "none" (nothing built there: the free end of a pipe, or a null structure).</summary>
internal sealed record LxStructure(string Name, string Description, LxPoint Center, double Rim, double Sump, string Shape, double Size1, double Size2, IReadOnlyList<LxInvert> Inverts);

/// <summary>A pipe. <paramref name="Shape"/> is "circle", "rectangle", "ellipse" or "egg"; the sizes are inside sizes.</summary>
internal sealed record LxPipe(string Name, string Description, string From, string To, string Shape, double Width, double Height,
  double Length, string Material, double Thickness, LxPoint? CurveCenter = null);

internal sealed record LxNetwork(string Name, IReadOnlyList<LxStructure> Structures, IReadOnlyList<LxPipe> Pipes);

/// <summary>What a file holds of surfaces and pipe networks, read back.</summary>
internal sealed record LxCounts(IReadOnlyList<(string Name, int Points, int Faces, double Area)> Surfaces, IReadOnlyList<(string Name, int Structures, int Pipes)> Networks);

internal static class LandXml
{
  private static readonly XNamespace Ns = "http://www.landxml.org/schema/LandXML-1.2";

  private static string F(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

  private static string NorthEast(LxPoint point) => $"{F(point.Y)} {F(point.X)}";

  /// <summary>
  /// The LandXML 1.2 document for <paramref name="alignments"/>. <paramref name="linearUnit"/> is LandXML's name for the
  /// drawing's unit (foot, USSurveyFoot, meter, millimeter, ...); <paramref name="metric"/> picks the Metric or Imperial
  /// units element. Line, Curve (arc) and Spiral pieces in CoordGeom; a design profile as ProfAlign (PVI, ParaCurve,
  /// UnsymParaCurve, CircCurve), a surface profile as ProfSurf with its points. Surfaces as points and faces, pipe networks
  /// as structures and pipes; a kind there is none of is left out.
  /// </summary>
  public static string Write(IReadOnlyList<LxAlignment> alignments, string linearUnit, bool metric, string application, DateTime now,
    IReadOnlyList<LxSurface>? surfaces = null, IReadOnlyList<LxNetwork>? networks = null)
  {
    var units = new XElement(Ns + (metric ? "Metric" : "Imperial"),
      new XAttribute("linearUnit", linearUnit),
      new XAttribute("areaUnit", metric ? "squareMeter" : "squareFoot"),
      new XAttribute("volumeUnit", metric ? "cubicMeter" : "cubicYard"),
      new XAttribute("temperatureUnit", metric ? "celsius" : "fahrenheit"),
      new XAttribute("pressureUnit", metric ? "HPA" : "inHG"),
      new XAttribute("diameterUnit", linearUnit),
      new XAttribute("angularUnit", "decimal degrees"),
      new XAttribute("directionUnit", "decimal degrees"));

    var root = new XElement(Ns + "LandXML",
      new XAttribute("version", "1.2"),
      new XAttribute("date", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
      new XAttribute("time", now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)),
      new XElement(Ns + "Units", units),
      new XElement(Ns + "Application", new XAttribute("name", application), new XAttribute("manufacturer", "Civil 3D MCP")),
      surfaces is { Count: > 0 } ? new XElement(Ns + "Surfaces", surfaces.Select(Surface)) : null,
      alignments.Count > 0 ? new XElement(Ns + "Alignments", alignments.Select(Alignment)) : null,
      networks is { Count: > 0 } ? new XElement(Ns + "PipeNetworks", networks.Select(Network)) : null);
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

  private static XElement Surface(LxSurface surface)
  {
    var (flat, sloped) = Areas(surface);
    return new XElement(Ns + "Surface", new XAttribute("name", surface.Name), Described(surface.Description),
      new XElement(Ns + "Definition",
        new XAttribute("surfType", "TIN"),
        new XAttribute("area2DSurf", F(flat)),
        new XAttribute("area3DSurf", F(sloped)),
        new XAttribute("elevMax", F(surface.Points.Max(point => point.Z))),
        new XAttribute("elevMin", F(surface.Points.Min(point => point.Z))),
        new XElement(Ns + "Pnts", surface.Points.Select((point, i) => new XElement(Ns + "P", new XAttribute("id", i + 1), $"{F(point.Y)} {F(point.X)} {F(point.Z)}"))),
        new XElement(Ns + "Faces", surface.Faces.Select(face => new XElement(Ns + "F", $"{face.A + 1} {face.B + 1} {face.C + 1}")))));
  }

  /// <summary>The surface's area in plan and along the ground.</summary>
  public static (double Flat, double Sloped) Areas(LxSurface surface)
  {
    var (flat, sloped) = (0.0, 0.0);
    foreach (var (a, b, c) in surface.Faces)
    {
      var (p, q, r) = (surface.Points[a], surface.Points[b], surface.Points[c]);
      var (ux, uy, uz, vx, vy, vz) = (q.X - p.X, q.Y - p.Y, q.Z - p.Z, r.X - p.X, r.Y - p.Y, r.Z - p.Z);
      var (nx, ny, nz) = (uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx);
      flat += Math.Abs(nz) / 2;
      sloped += Math.Sqrt(nx * nx + ny * ny + nz * nz) / 2;
    }

    return (flat, sloped);
  }

  private static XElement Network(LxNetwork network) => new(Ns + "PipeNetwork",
    new XAttribute("name", network.Name),
    new XAttribute("pipeNetType", "other"), // Civil 3D doesn't say whether a network is storm or sanitary
    new XElement(Ns + "Structs", network.Structures.Select(structure => new XElement(Ns + "Struct",
      new XAttribute("name", structure.Name), Described(structure.Description),
      new XAttribute("elevRim", F(structure.Rim)), new XAttribute("elevSump", F(structure.Sump)),
      new XElement(Ns + "Center", NorthEast(structure.Center)),
      structure.Shape switch
      {
        "circle" => new XElement(Ns + "CircStruct", new XAttribute("diameter", F(structure.Size1))),
        "rectangle" => new XElement(Ns + "RectStruct", new XAttribute("length", F(structure.Size1)), new XAttribute("width", F(structure.Size2))),
        _ => new XElement(Ns + "Connection"),
      },
      structure.Inverts.Select(invert => new XElement(Ns + "Invert", new XAttribute("elev", F(invert.Elevation)), new XAttribute("flowDir", invert.Flow), new XAttribute("refPipe", invert.Pipe)))))),
    new XElement(Ns + "Pipes", network.Pipes.Select(pipe => new XElement(Ns + "Pipe",
      new XAttribute("name", pipe.Name), new XAttribute("refStart", pipe.From), new XAttribute("refEnd", pipe.To), Described(pipe.Description),
      new XAttribute("length", F(pipe.Length)),
      Size(pipe),
      pipe.CurveCenter is { } center ? new XElement(Ns + "Center", NorthEast(center)) : null))));

  private static XElement Size(LxPipe pipe)
  {
    var size = pipe.Shape switch
    {
      "rectangle" => new XElement(Ns + "RectPipe", new XAttribute("height", F(pipe.Height)), new XAttribute("width", F(pipe.Width))),
      "ellipse" => new XElement(Ns + "ElliPipe", new XAttribute("height", F(pipe.Height)), new XAttribute("span", F(pipe.Width))),
      "egg" => new XElement(Ns + "EggPipe", new XAttribute("height", F(pipe.Height)), new XAttribute("span", F(pipe.Width))),
      _ => new XElement(Ns + "CircPipe", new XAttribute("diameter", F(pipe.Width))),
    };
    if (pipe.Material.Length > 0) size.Add(new XAttribute("material", pipe.Material));
    if (pipe.Thickness > 0) size.Add(new XAttribute("thickness", F(pipe.Thickness)));
    return size;
  }

  private static XAttribute? Described(string text) => string.IsNullOrWhiteSpace(text) ? null : new XAttribute("desc", text);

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

  /// <summary>Reads back what a LandXML document holds of surfaces (points, faces, and the faces' area in plan worked out
  /// from the file's own numbers) and pipe networks.</summary>
  public static LxCounts ReadCounts(string xml)
  {
    var document = XDocument.Parse(xml);
    if (document.Root?.Name.LocalName != "LandXML") throw new FormatException("Not a LandXML document.");
    var ns = document.Root.Name.Namespace;
    static string NameOf(XElement element) => (string?)element.Attribute("name") ?? "";
    return new LxCounts(
      document.Root.Elements(ns + "Surfaces").Elements(ns + "Surface").Select(surface =>
      {
        var points = surface.Descendants(ns + "P").ToDictionary(point => (string)point.Attribute("id")!, point =>
        {
          var numbers = point.Value.Split(' ').Select(text => double.Parse(text, CultureInfo.InvariantCulture)).ToArray();
          return (Y: numbers[0], X: numbers[1]);
        });
        var faces = surface.Descendants(ns + "F").Select(face => face.Value.Split(' ')).ToList();
        var area = faces.Sum(face =>
        {
          var (a, b, c) = (points[face[0]], points[face[1]], points[face[2]]);
          return Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X)) / 2;
        });
        return (NameOf(surface), points.Count, faces.Count, area);
      }).ToList(),
      document.Root.Elements(ns + "PipeNetworks").Elements(ns + "PipeNetwork")
        .Select(network => (NameOf(network), network.Descendants(ns + "Struct").Count(), network.Descendants(ns + "Pipe").Count())).ToList());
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
