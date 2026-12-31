// LabelMoreCommands.cs - the label kinds added 2026-12-31 to addLabel (LabelCommands.AddLabelAsync hands them over, so
// civil3d_standards label_add stays one tool): surface slope and contour labels, tangent, curve and spiral labels of an
// alignment, segment labels on lines, arcs, polylines, feature lines and lot lines, and notes. Each call is one
// CivilExecution.WriteAsync (one undo step). A label is an object of its own: what it labels isn't changed, so all of
// these work on data-shortcut references. Idea from the reviews' list of label types; written fresh.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Surface slope and contour labels, alignment and line segment labels, and notes.</summary>
internal static class LabelMoreCommands
{
  /// <summary>A note belongs to no object, and a plain line has no name: these take no objectName.</summary>
  public static bool TakesNoName(string objectType) => Same(objectType, "note") || Same(objectType, "line");

  public static bool Handles(string objectType, string labelType) =>
    Same(objectType, "surface") && (Same(labelType, "slope") || Same(labelType, "contour"))
    || Same(objectType, "alignment") && Same(labelType, "segment");

  /// <summary>
  /// The label kinds of this file, by <c>objectType</c> and <c>labelType</c>:
  /// surface <c>slope</c> at <c>point</c> (with <c>point2</c>, the slope between the two); surface <c>contour</c> on the
  /// contours the line through <c>points</c> (2 or more) crosses, <c>labelStyle</c> for the major and
  /// <c>minorLabelStyle</c> for the minor ones; alignment <c>segment</c>, every tangent, curve and spiral, or only the one at
  /// <c>station</c>, with <c>labelStyle</c>, <c>curveLabelStyle</c> and <c>spiralLabelStyle</c>; <c>line</c>, the middle of
  /// every segment of the object <c>objectHandle</c>; <c>note</c> at <c>point</c> (its words are set with label_set_text).
  /// A style left out is the drawing's first one of that kind. CIVIL3D.INVALID_INPUT, CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  public static Task<object?> AddAsync(JsonObject? parameters)
  {
    var objectType = PluginRuntime.GetRequiredString(parameters, "objectType");
    var labelType = PluginRuntime.GetRequiredString(parameters, "labelType");
    var objectName = TakesNoName(objectType) ? null : PluginRuntime.GetRequiredString(parameters, "objectName");
    var objectHandle = PluginRuntime.GetOptionalString(parameters, "objectHandle");
    var labelStyle = PluginRuntime.GetOptionalString(parameters, "labelStyle");
    var minorLabelStyle = PluginRuntime.GetOptionalString(parameters, "minorLabelStyle");
    var curveLabelStyle = PluginRuntime.GetOptionalString(parameters, "curveLabelStyle");
    var spiralLabelStyle = PluginRuntime.GetOptionalString(parameters, "spiralLabelStyle");
    var station = PluginRuntime.GetOptionalDouble(parameters, "station");
    var point = ReadPoint(PluginRuntime.GetParameter(parameters, "point"), "point");
    var point2 = ReadPoint(PluginRuntime.GetParameter(parameters, "point2"), "point2");
    var points = (PluginRuntime.GetParameter(parameters, "points") as JsonArray)?.Select((node, index) => ReadPoint(node, $"points[{index}]") ?? throw Bad($"points[{index}] needs x and y.")).ToList();

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var styles = civilDoc.Styles.LabelStyles;
      ObjectId Style(IEnumerable<ObjectId> collection, string? name, string kind)
      {
        var id = LabelCommands.FindNamedStyle(collection, transaction, name);
        return id.IsNull ? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"The drawing has no {kind} label style: add one, or import one from a template (civil3d_style), first.") : id;
      }

      var made = new List<(ObjectId Id, ObjectId Style, string What)>();
      switch (objectType.ToLowerInvariant())
      {
        case "surface":
          var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, objectName!, OpenMode.ForRead);
          if (Same(labelType, "slope"))
          {
            var at = point ?? throw Bad("A surface slope label needs point {x, y}.");
            RequireOnSurface(surface, at);
            if (point2 is { } other)
            {
              RequireOnSurface(surface, other);
              if (at.GetDistanceTo(other) < 1e-6) throw Bad("point and point2 are the same spot.");
            }

            var slopeStyle = Style(styles.SurfaceLabelStyles.SlopeLabelStyles, labelStyle, "surface slope");
            made.Add((point2 is { } second ? SurfaceSlopeLabel.Create(surface.ObjectId, at, second, slopeStyle) : SurfaceSlopeLabel.Create(surface.ObjectId, at, slopeStyle), slopeStyle, "slope"));
          }
          else
          {
            if (points is not { Count: > 1 }) throw Bad("Surface contour labels need points: the line to label across, 2 or more {x, y}. Every contour it crosses gets a label.");
            var major = Style(styles.SurfaceLabelStyles.ContourLabelStyles, labelStyle, "surface contour");
            var minor = Style(styles.SurfaceLabelStyles.ContourLabelStyles, minorLabelStyle ?? labelStyle, "surface contour");
            made.Add((SurfaceContourLabelGroup.Create(surface.ObjectId, new Point2dCollection(points.ToArray()), major, minor, major), major, "contour labels"));
          }

          break;
        case "alignment":
          made.AddRange(AlignmentSegments(CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, objectName!), station,
            () => Style(styles.AlignmentLabelStyles.LineLabelStyles, labelStyle, "alignment line"),
            () => Style(styles.AlignmentLabelStyles.CurveLabelStyles, curveLabelStyle, "alignment curve"),
            () => Style(styles.AlignmentLabelStyles.SpiralLabelStyles, spiralLabelStyle, "alignment spiral")));
          break;
        case "line":
          var lineObject = OpenLine(database, transaction, objectHandle);
          var isLot = lineObject is ParcelSegment;
          var lineStyle = Style(isLot ? styles.ParcelLabelStyles.LineLabelStyles : styles.GeneralLineLabelStyles, labelStyle, "line");
          var curveStyle = Style(isLot ? styles.ParcelLabelStyles.CurveLabelStyles : styles.GeneralCurveLabelStyles, curveLabelStyle, "curve");
          foreach (var ratio in SegmentMiddles((Curve)lineObject))
          {
            made.Add((isLot
              ? ParcelSegmentLabel.Create(lineObject.ObjectId, ratio, lineStyle, curveStyle)
              : GeneralSegmentLabel.Create(lineObject.ObjectId, ratio, lineStyle, curveStyle), lineStyle, "segment"));
          }

          break;
        default:
          var place = point ?? throw Bad("A note needs point {x, y}.");
          var noteStyle = Style(styles.GeneralNoteLabelStyles, labelStyle, "general note");
          made.Add((NoteLabel.Create(new Point3d(place.X, place.Y, 0), noteStyle, LabelCommands.RequireMarkerStyle(civilDoc)), noteStyle, "note"));
          break;
      }

      return new Dictionary<string, object?>
      {
        ["objectType"] = objectType,
        ["objectName"] = objectName,
        ["labelType"] = labelType,
        ["created"] = made.Count > 0,
        ["labels"] = made.Select(item => new Dictionary<string, object?>
        {
          ["handle"] = item.Id.Handle.ToString(),
          ["what"] = item.What,
          ["labelStyle"] = CivilObjectUtils.GetName(transaction.GetObject(item.Style, OpenMode.ForRead)),
          ["layer"] = (transaction.GetObject(item.Id, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.Entity)?.Layer,
        }).ToList(),
        ["note"] = Same(objectType, "note") ? "The note shows its style's words: set your own with label_set_text and the handle." : null,
      };
    });
  }

  /// <summary>A label on every tangent, curve and spiral of the alignment, or on the one at <paramref name="station"/>.</summary>
  private static IEnumerable<(ObjectId, ObjectId, string)> AlignmentSegments(Alignment alignment, double? station, Func<ObjectId> line, Func<ObjectId> curve, Func<ObjectId> spiral)
  {
    if (station is { } asked) AlignmentCommands.RequireStation(alignment, asked);
    var parts = new List<AlignmentSubEntity>();
    foreach (AlignmentEntity entity in alignment.Entities)
    {
      for (var index = 0; index < entity.SubEntityCount; index++) parts.Add(entity[index]);
    }

    parts = parts.OrderBy(part => part.StartStation).ToList();
    if (station is { } at) parts = parts.Where(part => at >= part.StartStation - 1e-6 && at <= part.EndStation + 1e-6).Take(1).ToList();
    foreach (var part in parts)
    {
      switch (part)
      {
        case AlignmentSubEntityLine tangent:
          var lineStyle = line();
          yield return (AlignmentTangentLabel.Create(tangent, lineStyle), lineStyle, $"tangent {part.StartStation:0.##} to {part.EndStation:0.##}");
          break;
        case AlignmentSubEntityArc arc:
          var curveStyle = curve();
          yield return (AlignmentCurveLabel.Create(arc, curveStyle), curveStyle, $"curve {part.StartStation:0.##} to {part.EndStation:0.##}");
          break;
        case AlignmentSubEntitySpiral easing:
          var spiralStyle = spiral();
          yield return (AlignmentSpiralLabel.Create(easing, spiralStyle), spiralStyle, $"spiral {part.StartStation:0.##} to {part.EndStation:0.##}");
          break;
      }
    }
  }

  private static Autodesk.AutoCAD.DatabaseServices.Entity OpenLine(Database database, Transaction transaction, string? handle)
  {
    if (string.IsNullOrWhiteSpace(handle)) throw Bad("A line label needs objectHandle: the line, arc, polyline, feature line or lot line.");
    if (!long.TryParse(handle, System.Globalization.NumberStyles.HexNumber, null, out var number) || !database.TryGetObjectId(new Handle(number), out var id) || id.IsNull || id.IsErased)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"There is no object with handle {handle}.");
    }

    return transaction.GetObject(id, OpenMode.ForRead) switch
    {
      Line line => line,
      Arc arc => arc,
      Polyline polyline => polyline,
      FeatureLine feature => feature,
      ParcelSegment segment => segment,
      var other => throw Bad($"Object {handle} is a {other.GetType().Name}; a line label goes on a line, arc, polyline, feature line or lot line."),
    };
  }

  /// <summary>The middle of each segment as a share of the whole length, which is how Civil 3D takes a label's place.</summary>
  private static List<double> SegmentMiddles(Curve curve)
  {
    var total = curve.GetDistanceAtParameter(curve.EndParam) - curve.GetDistanceAtParameter(curve.StartParam);
    if (curve is not Polyline polyline || !(total > 0)) return new List<double> { 0.5 };
    var middles = new List<double>();
    for (var index = 0; index < (int)Math.Round(polyline.EndParam); index++)
    {
      double from = polyline.GetDistanceAtParameter(index), to = polyline.GetDistanceAtParameter(index + 1);
      if (to - from > 1e-6) middles.Add((from + to) / 2 / total);
    }

    if (middles.Count > 500) throw Bad($"That polyline has {middles.Count} segments, more than the 500 labels one call adds.");
    return middles;
  }

  private static void RequireOnSurface(Autodesk.Civil.DatabaseServices.Surface surface, Point2d at)
  {
    try
    {
      if (double.IsFinite(surface.FindElevationAtXY(at.X, at.Y))) return;
    }
    catch (Exception exception) when (exception is not JsonRpcDispatchException)
    {
      // Off the surface: said below.
    }

    throw Bad($"({at.X:0.###}, {at.Y:0.###}) is not on surface '{surface.Name}'.");
  }

  private static Point2d? ReadPoint(object? node, string name)
  {
    if (node is null) return null;
    double Number(string axis) => node is JsonObject item && item[axis] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
      ? number : throw Bad($"{name} needs {axis} as a number.");
    return new Point2d(Number("x"), Number("y"));
  }

  private static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

  private static JsonRpcDispatchException Bad(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
