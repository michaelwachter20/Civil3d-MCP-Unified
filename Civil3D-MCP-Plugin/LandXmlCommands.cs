// LandXmlCommands.cs - civil3d_alignment action=export_landxml (plugin method exportLandXml): alignments (lines, arcs,
// spirals) and their profiles (design profiles with their vertical curves, surface profiles as points), TIN surfaces and
// gravity pipe networks written as
// LandXML 1.2 without Civil 3D's dialog, then read back from the file and compared (LandXml.cs does the writing and
// reading). Reads the drawing with CivilExecution.ReadAsync (no undo step) and writes only through
// FileBoundary.WriteAllTextAtomic (.xml, inside the export roots). Idea from the review of Andy-rba30/civil3d-mcp (no
// license: ideas only, written fresh), 2026-12-10.
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>The LandXML export behind civil3d_alignment action=export_landxml.</summary>
public static class LandXmlCommands
{
  /// <summary>
  /// exportLandXml: <c>outputPath</c> (.xml, required) for <c>alignmentNames</c> (default every alignment) with their
  /// profiles unless <c>includeProfiles</c> is false; <c>overwrite</c> default false. Raw stations. <c>surfaceNames</c> and
  /// <c>pipeNetworkNames</c> ("*" for all) write those too, and alone when no <c>alignmentNames</c> are given. A surface
  /// goes out as the triangles that show; a pipe's free end as a connection, since LandXML wants a structure at each end. After writing, the
  /// file is read back and each alignment's piece count and length, and each profile's point count, compared with the
  /// drawing: <c>verified</c> says whether they all match, <c>problems</c> what didn't. CIVIL3D.INVALID_INPUT for an
  /// unknown unit or no alignment; FileBoundary's errors for the path. Writes a file; changes no drawing.
  /// </summary>
  public static Task<object?> ExportLandXmlAsync(JsonObject? parameters)
  {
    var outputPath = PluginRuntime.GetRequiredString(parameters, "outputPath");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var includeProfiles = PluginRuntime.GetOptionalBool(parameters, "includeProfiles") ?? true;
    var names = Names(parameters, "alignmentNames");
    var surfaceNames = Names(parameters, "surfaceNames");
    var networkNames = Names(parameters, "pipeNetworkNames");
    var others = surfaceNames.Count + networkNames.Count > 0;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // Civil 3D's own drawing unit, as every other answer: by INSUNITS alone a feet drawing left Unitless was refused, and
      // one set to inches was written as inches (audit 2026-12-22).
      var unit = LandXml.Unit(CivilObjectUtils.UnitsName(database))
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"The drawing's units ({CivilObjectUtils.UnitsName(database)}) have no LandXML name; set the drawing's units (UNITS) to feet, US survey feet or meters first.");
      var alignments = new List<Alignment>();
      if (names.Count > 0 && !names.Contains("*"))
      {
        foreach (var name in names) alignments.Add(CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name));
      }
      else if (names.Count > 0 || !others)
      {
        alignments.AddRange(civilDoc.GetAlignmentIds().Cast<ObjectId>()
          .Select(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead)));
      }

      if (alignments.Count == 0 && !others) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "The drawing has no alignment to export.");

      var data = alignments.Select(alignment => new LxAlignment(alignment.Name, alignment.StartingStation, alignment.Length,
        Pieces(alignment), includeProfiles ? Profiles(alignment, transaction) : Array.Empty<LxProfile>())).ToList();
      var warnings = new List<string>();
      var surfaces = Surfaces(civilDoc, transaction, surfaceNames, warnings);
      var networks = Networks(civilDoc, transaction, networkNames, warnings);
      if (data.Count + surfaces.Count + networks.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"There is nothing to export. {string.Join(" ", warnings)}".TrimEnd());
      }

      var xml = LandXml.Write(data, unit.Unit, unit.Metric, "Civil 3D MCP", DateTime.Now, surfaces, networks);
      var written = FileBoundary.WriteAllTextAtomic(outputPath, xml, new UTF8Encoding(false), overwrite, ".xml");

      // Read the file back and compare it with what the drawing holds.
      var problems = new List<string>();
      List<LxSummary> back;
      try { back = LandXml.Read(File.ReadAllText(written, Encoding.UTF8)); }
      catch (Exception exception) { back = new List<LxSummary>(); problems.Add($"the file couldn't be read back: {exception.Message}"); }
      foreach (var expected in data)
      {
        var found = back.FirstOrDefault(item => item.Name == expected.Name);
        if (found == null) { problems.Add($"alignment '{expected.Name}' is missing from the file"); continue; }
        if (found.Pieces != expected.Pieces.Count) problems.Add($"'{expected.Name}': {found.Pieces} pieces in the file, {expected.Pieces.Count} in the drawing");
        if (Math.Abs(found.PieceLength - expected.Length) > 1e-4 * Math.Max(1, expected.Length))
          problems.Add($"'{expected.Name}': its pieces add up to {found.PieceLength:0.###} in the file, the alignment is {expected.Length:0.###} long");
        foreach (var profile in expected.Profiles)
        {
          var points = found.Profiles.FirstOrDefault(item => item.Name == profile.Name).Points;
          if (points != profile.Pvis.Count) problems.Add($"profile '{profile.Name}': {points} points in the file, {profile.Pvis.Count} in the drawing");
        }
      }

      LxCounts? counts = null;
      try { counts = LandXml.ReadCounts(File.ReadAllText(written, Encoding.UTF8)); }
      catch (Exception exception) { if (problems.Count == 0) problems.Add($"the file couldn't be read back: {exception.Message}"); }
      foreach (var surface in surfaces)
      {
        var found = counts?.Surfaces.FirstOrDefault(item => item.Name == surface.Name) ?? default;
        var flat = LandXml.Areas(surface).Flat;
        if (found.Points != surface.Points.Count || found.Faces != surface.Faces.Count || Math.Abs(found.Area - flat) > 1e-6 * Math.Max(1, flat))
          problems.Add($"surface '{surface.Name}': {found.Points} points, {found.Faces} triangles and an area of {found.Area:0.##} in the file, {surface.Points.Count}, {surface.Faces.Count} and {flat:0.##} in the drawing");
      }

      foreach (var network in networks)
      {
        var found = counts?.Networks.FirstOrDefault(item => item.Name == network.Name) ?? default;
        if (found.Structures != network.Structures.Count || found.Pipes != network.Pipes.Count)
          problems.Add($"network '{network.Name}': {found.Structures} structures and {found.Pipes} pipes in the file, {network.Structures.Count} and {network.Pipes.Count} expected");
      }

      return new Dictionary<string, object?>
      {
        ["outputPath"] = written,
        ["alignments"] = data.Select(item => new Dictionary<string, object?>
        {
          ["name"] = item.Name,
          ["pieces"] = item.Pieces.Count,
          ["length"] = Math.Round(item.Length, 4),
          ["profiles"] = item.Profiles.Select(profile => $"{profile.Name} ({(profile.Surface ? "surface" : "design")}, {profile.Pvis.Count} points)").ToList(),
        }).ToList(),
        ["surfaces"] = surfaces.Select(item => new Dictionary<string, object?> { ["name"] = item.Name, ["points"] = item.Points.Count, ["triangles"] = item.Faces.Count }).ToList(),
        ["pipeNetworks"] = networks.Select(item => new Dictionary<string, object?>
        {
          ["name"] = item.Name,
          ["structures"] = item.Structures.Count(one => one.Shape != "none"),
          ["pipes"] = item.Pipes.Count,
        }).ToList(),
        ["warnings"] = warnings.Count > 0 ? warnings : null,
        ["linearUnit"] = unit.Unit,
        ["verified"] = problems.Count == 0,
        ["problems"] = problems.Count > 0 ? problems : null,
        ["note"] = "LandXML 1.2: lines, arcs and spirals (CoordGeom), design profiles as PVIs with their vertical curves (ProfAlign), surface profiles as points (ProfSurf). Stations are raw (measured). Surfaces are the triangles that show (points and faces), without breaklines or boundaries.",
      };
    });
  }

  /// <summary>Most triangles written to one file: past this the file is hundreds of megabytes.</summary>
  private const int MostTriangles = 1_500_000;

  private static List<string> Names(JsonObject? parameters, string key) => (PluginRuntime.GetParameter(parameters, key) as JsonArray)?
    .Select(node => node?.GetValue<string>()).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).ToList() ?? new List<string>();

  /// <summary>The named TIN surfaces ("*": all) as points and the triangles that show. One that shows none is left out, said in
  /// <paramref name="warnings"/>.</summary>
  private static List<LxSurface> Surfaces(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, List<string> names, List<string> warnings)
  {
    var chosen = names.Contains("*")
      ? civilDoc.GetSurfaceIds().Cast<ObjectId>().Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<TinSurface>().ToList()
      : names.Select(name => CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead) as TinSurface
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{name}' isn't a TIN surface, so it has no triangles to write.")).ToList();
    var written = new List<LxSurface>();
    var total = 0;
    foreach (var surface in chosen)
    {
      var triangles = surface.GetTriangles(false);
      if (triangles.Count == 0) // walking none closes Civil 3D
      {
        warnings.Add($"Surface '{surface.Name}' shows no triangles, so it was left out.");
        continue;
      }

      total += triangles.Count;
      if (total > MostTriangles) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"These surfaces have more than {MostTriangles:N0} triangles: export fewer at a time. Nothing was written.");
      var places = new Dictionary<(double, double, double), int>();
      var points = new List<(double X, double Y, double Z)>();
      int Place(TinSurfaceVertex vertex)
      {
        var at = vertex.Location;
        if (places.TryGetValue((at.X, at.Y, at.Z), out var place)) return place;
        places[(at.X, at.Y, at.Z)] = points.Count;
        points.Add((at.X, at.Y, at.Z));
        return points.Count - 1;
      }

      var faces = triangles.Select(triangle => (Place(triangle.Vertex1), Place(triangle.Vertex2), Place(triangle.Vertex3))).ToList();
      written.Add(new LxSurface(surface.Name, surface.Description, points, faces));
    }

    return written;
  }

  /// <summary>The named gravity networks ("*": all) with their structures and pipes.</summary>
  private static List<LxNetwork> Networks(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, List<string> names, List<string> warnings)
  {
    var all = civilDoc.GetPipeNetworkIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetRequiredObject<Network>(transaction, id, OpenMode.ForRead)).ToList();
    var chosen = names.Contains("*") ? all
      : names.Select(name => all.FirstOrDefault(network => string.Equals(network.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw LookupUtils.NotFound("Pipe network", name, all.Select(network => network.Name).ToList())).ToList();
    var written = new List<LxNetwork>();
    foreach (var network in chosen)
    {
      var pipes = network.GetPipeIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetRequiredObject<Pipe>(transaction, id, OpenMode.ForRead)).ToList();
      if (pipes.Count == 0)
      {
        warnings.Add($"Network '{network.Name}' has no pipes, so it was left out.");
        continue;
      }

      var structures = network.GetStructureIds().Cast<ObjectId>().Select(id => CivilObjectUtils.GetRequiredObject<Structure>(transaction, id, OpenMode.ForRead)).ToDictionary(one => one.ObjectId);
      var inverts = structures.Keys.ToDictionary(id => id, _ => new List<LxInvert>());
      var free = new List<LxStructure>();
      string EndOf(Pipe pipe, ObjectId structure, bool start)
      {
        var point = start ? pipe.StartPoint : pipe.EndPoint;
        var runs = pipe.FlowDirection switch
        {
          FlowDirectionType.StartToEnd => start ? "out" : "in",
          FlowDirectionType.EndToStart => start ? "in" : "out",
          _ => "both",
        };
        var invert = new LxInvert(start ? PipeHydraulicsCommands.InvertIn(pipe) : PipeHydraulicsCommands.InvertOut(pipe), runs, pipe.Name);
        if (structures.TryGetValue(structure, out var built))
        {
          inverts[structure].Add(invert);
          return built.Name;
        }

        var name = $"{pipe.Name} {(start ? "start" : "end")}";
        free.Add(new LxStructure(name, string.Empty, new LxPoint(point.X, point.Y), invert.Elevation, invert.Elevation, "none", 0, 0, new[] { invert }));
        return name;
      }

      var lines = pipes.Select(pipe => new LxPipe(pipe.Name, pipe.Description, EndOf(pipe, pipe.StartStructureId, true), EndOf(pipe, pipe.EndStructureId, false),
        pipe.CrossSectionalShape switch { SweptShapeType.Rectangular => "rectangle", SweptShapeType.Elliptical => "ellipse", SweptShapeType.EggShaped => "egg", _ => "circle" },
        pipe.InnerDiameterOrWidth, pipe.InnerHeight, pipe.Length2D, pipe.Material ?? string.Empty, pipe.WallThickness,
        pipe.SubEntityType == PipeSubEntityType.Curved ? new LxPoint(pipe.Curve2d.Center.X, pipe.Curve2d.Center.Y) : null)).ToList();
      var parts = structures.Values.Select(one => new LxStructure(one.Name, one.Description, new LxPoint(one.Location.X, one.Location.Y), one.RimElevation, one.SumpElevation,
        one.PartType == PartType.UndefinedPartType || one.BoundingShape == BoundingShapeType.Undefined ? "none" : one.BoundingShape == BoundingShapeType.Box ? "rectangle" : "circle",
        one.BoundingShape == BoundingShapeType.Box ? one.InnerLength : one.InnerDiameterOrWidth, one.InnerDiameterOrWidth, inverts[one.ObjectId])).ToList();
      if (free.Count > 0) warnings.Add($"Network '{network.Name}': {free.Count} pipe {(free.Count == 1 ? "end has" : "ends have")} no structure; each was written as a plain connection.");
      written.Add(new LxNetwork(network.Name, parts.Concat(free).ToList(), lines));
    }

    return written;
  }

  /// <summary>The alignment's pieces in station order, as LandXML needs them.</summary>
  private static List<LxPiece> Pieces(Alignment alignment)
  {
    var pieces = new List<LxPiece>();
    for (var entityIndex = 0; entityIndex < alignment.Entities.Count; entityIndex++)
    {
      var entity = alignment.Entities.GetEntityByOrder(entityIndex);
      for (var subIndex = 0; subIndex < entity.SubEntityCount; subIndex++)
      {
        var sub = entity[subIndex];
        var start = new LxPoint(sub.StartPoint.X, sub.StartPoint.Y);
        var end = new LxPoint(sub.EndPoint.X, sub.EndPoint.Y);
        var length = sub.EndStation - sub.StartStation;
        pieces.Add(sub switch
        {
          AlignmentSubEntityArc arc => new LxPiece("arc", sub.StartStation, length, start, end,
            Center: new LxPoint(arc.CenterPoint.X, arc.CenterPoint.Y), Pi: ArcPi(arc), Radius: arc.Radius, Clockwise: arc.Clockwise),
          AlignmentSubEntitySpiral spiral => new LxPiece("spiral", sub.StartStation, length, start, end,
            Pi: new LxPoint(spiral.SPIPoint.X, spiral.SPIPoint.Y), RadiusStart: spiral.RadiusIn, RadiusEnd: spiral.RadiusOut,
            Clockwise: spiral.Direction.ToString().Contains("Right", StringComparison.OrdinalIgnoreCase), SpiralType: SpiralName(spiral.SpiralDefinition.ToString())),
          _ => new LxPiece("line", sub.StartStation, length, start, end),
        });
      }
    }

    return pieces.OrderBy(piece => piece.StartStation).ToList();
  }

  /// <summary>An arc's PI, when Civil 3D can give one (not for an arc over 180 degrees).</summary>
  private static LxPoint? ArcPi(AlignmentSubEntityArc arc)
  {
    try { return new LxPoint(arc.PIPoint.X, arc.PIPoint.Y); }
    catch (Exception) { return null; }
  }

  /// <summary>LandXML's spiral type name for Civil 3D's.</summary>
  private static string SpiralName(string civil) => civil switch
  {
    "Clothoid" => "clothoid",
    "CubicParabola" => "cubicParabola",
    "Bloss" => "bloss",
    "Sinusoidal" => "sinusoid",
    "Cosine" => "cosine",
    _ => civil.Length > 0 ? char.ToLowerInvariant(civil[0]) + civil[1..] : "clothoid",
  };

  /// <summary>The alignment's profiles: design profiles with their vertical curves, surface (EG) profiles as points.</summary>
  private static List<LxProfile> Profiles(Alignment alignment, Transaction transaction)
  {
    var profiles = new List<LxProfile>();
    foreach (ObjectId id in alignment.GetProfileIds())
    {
      var profile = CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead);
      var surface = profile.ProfileType == ProfileType.EG;
      var pvis = profile.PVIs.Cast<ProfilePVI>().Select(pvi => pvi.VerticalCurve switch
      {
        ProfileParabolaSymmetric curve => new LxPvi(pvi.RawStation, pvi.Elevation, "parabola", Length: curve.Length),
        ProfileParabolaAsymmetric curve => new LxPvi(pvi.RawStation, pvi.Elevation, "asymmetric", LengthIn: curve.AsymmetricLength1, LengthOut: curve.AsymmetricLength2),
        ProfileCircular curve => new LxPvi(pvi.RawStation, pvi.Elevation, "circular", Length: curve.Length, Radius: curve.Radius),
        _ => new LxPvi(pvi.RawStation, pvi.Elevation),
      }).ToList();
      profiles.Add(new LxProfile(profile.Name, surface, pvis));
    }

    return profiles;
  }
}