// LandXmlCommands.cs - civil3d_alignment action=export_landxml (plugin method exportLandXml): alignments (lines, arcs,
// spirals) and their profiles (design profiles with their vertical curves, surface profiles as points) written as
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
  /// profiles unless <c>includeProfiles</c> is false; <c>overwrite</c> default false. Raw stations. After writing, the
  /// file is read back and each alignment's piece count and length, and each profile's point count, compared with the
  /// drawing: <c>verified</c> says whether they all match, <c>problems</c> what didn't. CIVIL3D.INVALID_INPUT for an
  /// unknown unit or no alignment; FileBoundary's errors for the path. Writes a file; changes no drawing.
  /// </summary>
  public static Task<object?> ExportLandXmlAsync(JsonObject? parameters)
  {
    var outputPath = PluginRuntime.GetRequiredString(parameters, "outputPath");
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var includeProfiles = PluginRuntime.GetOptionalBool(parameters, "includeProfiles") ?? true;
    var names = (PluginRuntime.GetParameter(parameters, "alignmentNames") as JsonArray)?
      .Select(node => node?.GetValue<string>()).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!).ToList();

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // Civil 3D's own drawing unit, as every other answer: by INSUNITS alone a feet drawing left Unitless was refused, and
      // one set to inches was written as inches (audit 2026-12-22).
      var unit = LandXml.Unit(CivilObjectUtils.UnitsName(database))
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"The drawing's units ({CivilObjectUtils.UnitsName(database)}) have no LandXML name; set the drawing's units (UNITS) to feet, US survey feet or meters first.");
      var alignments = new List<Alignment>();
      if (names is { Count: > 0 })
      {
        foreach (var name in names) alignments.Add(CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name));
      }
      else
      {
        alignments.AddRange(civilDoc.GetAlignmentIds().Cast<ObjectId>()
          .Select(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead)));
      }

      if (alignments.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "The drawing has no alignment to export.");

      var data = alignments.Select(alignment => new LxAlignment(alignment.Name, alignment.StartingStation, alignment.Length,
        Pieces(alignment), includeProfiles ? Profiles(alignment, transaction) : Array.Empty<LxProfile>())).ToList();
      var xml = LandXml.Write(data, unit.Unit, unit.Metric, "Civil 3D MCP", DateTime.Now);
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
        ["linearUnit"] = unit.Unit,
        ["verified"] = problems.Count == 0,
        ["problems"] = problems.Count > 0 ? problems : null,
        ["note"] = "LandXML 1.2: lines, arcs and spirals (CoordGeom), design profiles as PVIs with their vertical curves (ProfAlign), surface profiles as points (ProfSurf). Stations are raw (measured).",
      };
    });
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