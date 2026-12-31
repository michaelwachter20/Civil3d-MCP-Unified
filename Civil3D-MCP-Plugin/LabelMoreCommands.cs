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
using Autodesk.Civil.Settings;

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
  /// A style left out is the one the drawing's settings name for that kind, else the first of the kind. CIVIL3D.INVALID_INPUT, CIVIL3D.OBJECT_NOT_FOUND.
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
      ObjectId Style(IEnumerable<ObjectId> collection, string? name, string kind, Func<ObjectId> setting)
      {
        var id = string.IsNullOrWhiteSpace(name) ? Usual(setting) : ObjectId.Null;
        if (id.IsNull) id = LabelCommands.FindNamedStyle(collection, transaction, name);
        return id.IsNull ? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"The drawing has no {kind} label style: add one, or import one from a template (civil3d_style), first.") : id;
      }

      var settings = civilDoc.Settings;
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

            var slopeStyle = Style(styles.SurfaceLabelStyles.SlopeLabelStyles, labelStyle, "surface slope", () => settings.GetSettings<SettingsSurface>().Styles.SurfaceSlopeLabelStyleId.Value);
            made.Add((point2 is { } second ? SurfaceSlopeLabel.Create(surface.ObjectId, at, second, slopeStyle) : SurfaceSlopeLabel.Create(surface.ObjectId, at, slopeStyle), slopeStyle, "slope"));
          }
          else
          {
            if (points is not { Count: > 1 }) throw Bad("Surface contour labels need points: the line to label across, 2 or more {x, y}. Every contour it crosses gets a label.");
            var major = Style(styles.SurfaceLabelStyles.ContourLabelStyles, labelStyle, "surface contour", () => settings.GetSettings<SettingsSurface>().ContourLabeling.SurfaceContourLabelStyleIdMajor.Value);
            var minor = Style(styles.SurfaceLabelStyles.ContourLabelStyles, minorLabelStyle ?? labelStyle, "surface contour", () => settings.GetSettings<SettingsSurface>().ContourLabeling.SurfaceContourLabelStyleIdMinor.Value);
            made.Add((SurfaceContourLabelGroup.Create(surface.ObjectId, new Point2dCollection(points.ToArray()), major, minor, major), major, "contour labels"));
          }

          break;
        case "alignment":
          made.AddRange(AlignmentSegments(CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, objectName!), station,
            () => Style(styles.AlignmentLabelStyles.LineLabelStyles, labelStyle, "alignment line", () => settings.GetSettings<SettingsAlignment>().StyleSettings.LineLabelStyleId.Value),
            () => Style(styles.AlignmentLabelStyles.CurveLabelStyles, curveLabelStyle, "alignment curve", () => settings.GetSettings<SettingsAlignment>().StyleSettings.CurveLabelStyleId.Value),
            () => Style(styles.AlignmentLabelStyles.SpiralLabelStyles, spiralLabelStyle, "alignment spiral", () => settings.GetSettings<SettingsAlignment>().StyleSettings.SpiralLabelStyleId.Value)));
          break;
        case "line":
          var lineObject = OpenLine(database, transaction, objectHandle);
          var isLot = lineObject is ParcelSegment;
          var lineStyle = Style(isLot ? styles.ParcelLabelStyles.LineLabelStyles : styles.GeneralLineLabelStyles, labelStyle, "line",
            () => isLot ? settings.GetSettings<SettingsParcel>().Styles.ParcelLineLabelStyleId.Value : settings.GetSettings<SettingsGeneral>().Styles.LineLabelStyleId.Value);
          var curveStyle = Style(isLot ? styles.ParcelLabelStyles.CurveLabelStyles : styles.GeneralCurveLabelStyles, curveLabelStyle, "curve",
            () => isLot ? settings.GetSettings<SettingsParcel>().Styles.ParcelCurveLabelStyleId.Value : settings.GetSettings<SettingsGeneral>().Styles.CurveLabelStyleId.Value);
          foreach (var ratio in SegmentMiddles((Curve)lineObject))
          {
            made.Add((isLot
              ? ParcelSegmentLabel.Create(lineObject.ObjectId, ratio, lineStyle, curveStyle)
              : GeneralSegmentLabel.Create(lineObject.ObjectId, ratio, lineStyle, curveStyle), lineStyle, "segment"));
          }

          break;
        default:
          var place = point ?? throw Bad("A note needs point {x, y}.");
          var noteStyle = Style(styles.GeneralNoteLabelStyles, labelStyle, "general note", () => settings.GetSettings<SettingsGeneral>().Styles.NoteLabelStyleId.Value);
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
          ["at"] = transaction.GetObject(item.Id, OpenMode.ForRead) is GeneralSegmentLabel placed ? new { x = Math.Round(placed.LabelLocation.X, 4), y = Math.Round(placed.LabelLocation.Y, 4) } : null,
          ["labelStyle"] = CivilObjectUtils.GetName(transaction.GetObject(item.Style, OpenMode.ForRead)),
          ["layer"] = (transaction.GetObject(item.Id, OpenMode.ForRead) as Autodesk.AutoCAD.DatabaseServices.Entity)?.Layer,
        }).ToList(),
        ["note"] = Same(objectType, "note") ? "The note shows its style's words: set your own with label_set_text and the handle." : null,
      };
    });
  }

  /// <summary>The style a drawing setting names; none when it names none, or this kind of setting isn't there.</summary>
  private static ObjectId Usual(Func<ObjectId> setting)
  {
    try
    {
      var id = setting();
      return id.IsNull || id.IsErased || !id.IsValid ? ObjectId.Null : id;
    }
    catch (Exception)
    {
      return ObjectId.Null;
    }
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

  /// <summary>Where the labels go: the middle of each segment, which Civil 3D counts by segment (0.5 is the middle of the
  /// first, 1.5 of the second), not by length: a share of the length put every label on the first segment. A lot line
  /// that is one closed loop (a lot made from a closed polyline) takes no label here: Civil 3D's API only allows its first
  /// corner ("range [0, 0]"), and a label moved from there is a dragged one with a leader (all seen live 2026-12-31).</summary>
  private static List<double> SegmentMiddles(Curve curve)
  {
    if (curve is ParcelSegment { Closed: true })
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", "Civil 3D's API can't label this lot line: the whole outline is one closed line, and it only allows a label at its first corner. The user can add them with Annotate > Add Labels > Parcel > Add Parcel Labels, label type Multiple Segment, then a click on the lot's area label. Lots made from corner points (civil3d_parcel create with points) have a line per side, and those can be labeled here.");
    }

    if (curve is not (Polyline or FeatureLine or ParcelSegment)) return new List<double> { 0.5 };
    var count = (int)Math.Round(curve.EndParam);
    if (count > 500) throw Bad($"That line has {count} segments, more than the 500 labels one call adds.");
    var middles = new List<double>();
    for (var index = 0; index < count; index++)
    {
      // Two vertices at one spot make a segment with nothing to label.
      if (curve.GetDistanceAtParameter(index + 1) - curve.GetDistanceAtParameter(index) > 1e-6) middles.Add(index + 0.5);
    }

    return middles.Count > 0 ? middles : throw Bad("That line has no length to label.");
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
