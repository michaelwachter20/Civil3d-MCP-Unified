// LandXmlPoints.cs - the survey points (CgPoint) of a LandXML file, in metres, for SurveyCommands.AddLandXmlPointsAsync:
// Civil 3D's survey interface has no LandXML import. Reads any LandXML version (the namespace isn't looked at) and never
// follows a DTD. No Autodesk types: tests/FileBoundaryHarness checks it.
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Civil3DMcpPlugin;

internal static class LandXmlPoints
{
  /// <summary>A point: its number when its name is one, name, description, and metres.</summary>
  internal sealed record Point(int? Number, string Name, string Description, double Easting, double Northing, double? Elevation);

  /// <summary>The points and the file's length unit. Throws FormatException, in plain words, for a file that isn't LandXML,
  /// has no known unit or holds a point that can't be read. Points that only refer to another (pntRef) are left out.</summary>
  internal static (IReadOnlyList<Point> Points, string Unit) Read(Stream stream)
  {
    XDocument document;
    try
    {
      using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
      document = XDocument.Load(reader);
    }
    catch (XmlException exception)
    {
      throw new FormatException($"it isn't readable XML ({exception.Message})");
    }

    if (document.Root?.Name.LocalName != "LandXML") throw new FormatException("it isn't a LandXML file");
    var unit = document.Root.Elements().FirstOrDefault(item => item.Name.LocalName == "Units")?.Elements().FirstOrDefault()?.Attribute("linearUnit")?.Value ?? string.Empty;
    double metres = unit.ToLowerInvariant() switch
    {
      "meter" => 1,
      "foot" => 0.3048,
      "ussurveyfoot" => 1200.0 / 3937.0,
      "millimeter" => 0.001,
      "centimeter" => 0.01,
      "kilometer" => 1000,
      "inch" => 0.0254,
      _ => throw new FormatException(unit.Length == 0 ? "it doesn't say its length unit" : $"its length unit '{unit}' isn't one known here"),
    };

    var points = new List<Point>();
    foreach (var element in document.Descendants().Where(item => item.Name.LocalName == "CgPoint" && item.Attribute("pntRef") == null))
    {
      var name = element.Attribute("name")?.Value.Trim() ?? string.Empty;
      // LandXML writes northing first, then easting and elevation.
      var words = string.Concat(element.Nodes().OfType<XText>().Select(text => text.Value)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
      var numbers = new List<double>();
      foreach (var word in words)
      {
        if (!double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) throw new FormatException($"point '{name}' has '{word}' where a number belongs");
        numbers.Add(number * metres);
      }

      if (numbers.Count is not (2 or 3)) throw new FormatException($"point '{name}' has {numbers.Count} coordinates instead of 2 or 3");
      points.Add(new Point(
        int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null,
        name, element.Attribute("desc")?.Value.Trim() is { Length: > 0 } description ? description : element.Attribute("code")?.Value.Trim() ?? string.Empty,
        numbers[1], numbers[0], numbers.Count == 3 ? numbers[2] : null));
    }

    return (points, unit);
  }
}