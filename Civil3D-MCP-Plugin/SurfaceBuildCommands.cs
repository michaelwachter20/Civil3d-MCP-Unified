// SurfaceBuildCommands.cs - a TIN surface's build options and breaklines joined from survey shots, for civil3d_surface
// build_options_get, build_options_set and breaklines_from_points (src/tools/domains/surfaceDomain.ts). JSON-RPC methods:
// getSurfaceBuildOptions (read), setSurfaceBuildOptions and surfaceBreaklinesFromPoints (CivilExecution.WriteAsync, one
// undo step, checked after the commit; a dry run of the breaklines is a read). COGO points are only read.
// Joining shots by code is FieldMath.JoinByCode (no Autodesk types, tested without Civil 3D).
// Ideas from the 2026-12-29 reviews (build options: medmonie, idea only; shots by code: nezolder); written fresh.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using CivilDocument = Autodesk.Civil.ApplicationServices.CivilDocument;

namespace Civil3DMcpPlugin;

/// <summary>Build options and breaklines from shots.</summary>
public static class SurfaceBuildCommands
{
  /// <summary>getSurfaceBuildOptions: the build options of TIN surface <c>name</c> (Surface Properties, Definition tab). A
  /// limit that is off comes back null. Read only.</summary>
  public static Task<object?> GetSurfaceBuildOptionsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name, write: false);
      return new Dictionary<string, object?>
      {
        ["name"] = surface.Name,
        ["options"] = Options(surface),
        ["units"] = CivilObjectUtils.LinearUnits(database),
      };
    });
  }

  /// <summary>
  /// setSurfaceBuildOptions: changes the build options given and rebuilds TIN surface <c>name</c>:
  /// <c>maximumTriangleLength</c> (no triangle edge longer than this), <c>maximumAngle</c> (degrees between adjacent TIN
  /// lines), <c>minimumElevation</c> / <c>maximumElevation</c> (points outside are left out, except
  /// ones added straight to the surface, which the answer says), <c>crossingBreaklines</c>
  /// (first | last | average | none), and <c>turnOff</c> [option names] for limits to switch off. The answer has the
  /// options, triangle count and area before and after, since a length limit can open holes in the surface. Refuses a
  /// limit that leaves no triangles. CIVIL3D.INVALID_INPUT, CIVIL3D.READ_ONLY_OBJECT for a data-shortcut reference.
  /// </summary>
  public static Task<object?> SetSurfaceBuildOptionsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var length = PluginRuntime.GetOptionalDouble(parameters, "maximumTriangleLength");
    var angle = PluginRuntime.GetOptionalDouble(parameters, "maximumAngle");
    var lowest = PluginRuntime.GetOptionalDouble(parameters, "minimumElevation");
    var highest = PluginRuntime.GetOptionalDouble(parameters, "maximumElevation");
    var crossing = PluginRuntime.GetOptionalString(parameters, "crossingBreaklines")?.ToLowerInvariant();
    var turnOff = Strings(parameters, "turnOff");
    var limits = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase)
    {
      ["maximumTriangleLength"] = length, ["maximumAngle"] = angle, ["minimumElevation"] = lowest, ["maximumElevation"] = highest,
    };
    foreach (var option in turnOff)
    {
      if (!limits.TryGetValue(option, out var set)) throw Bad($"turnOff takes {string.Join(", ", limits.Keys)}, not '{option}'.");
      if (set != null) throw Bad($"{option} is given a value and also turned off: do one or the other.");
    }

    if (limits.Values.Any(value => value is { } number && !double.IsFinite(number))) throw Bad("The limits must be finite numbers.");
    if (length is <= 0) throw Bad("maximumTriangleLength must be above 0 (turnOff switches it off).");
    if (angle is <= 0 or > 180) throw Bad("maximumAngle is in degrees, above 0 and up to 180.");
    if (lowest >= highest) throw Bad($"minimumElevation ({lowest}) must be below maximumElevation ({highest}).");
    CrossingBreaklinesElevationType? crossingType = crossing switch
    {
      null => null,
      "first" => CrossingBreaklinesElevationType.UseFirst,
      "last" => CrossingBreaklinesElevationType.UseLast,
      "average" => CrossingBreaklinesElevationType.UseAverage,
      "none" => CrossingBreaklinesElevationType.UseNone,
      _ => throw Bad("crossingBreaklines must be first, last, average or none."),
    };
    if (turnOff.Count == 0 && crossingType == null && limits.Values.All(value => value == null)) throw Bad("Give at least one option to change.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name, write: true);
      var before = (Options: Options(surface), Size: Size(surface));
      var options = surface.BuildOptions;
      bool Off(string option) => turnOff.Contains(option, StringComparer.OrdinalIgnoreCase);
      if (length is { } longest) { options.UseMaximumTriangleLength = true; options.MaximumTriangleLength = longest; }
      if (Off("maximumTriangleLength")) options.UseMaximumTriangleLength = false;
      if (angle is { } widest) { options.UseMaximumAngle = true; options.MaximumAngleBetweenAdjacentTinLines = widest * Math.PI / 180; }
      if (Off("maximumAngle")) options.UseMaximumAngle = false;
      if (lowest is { } low) { options.ExecludeMinimumElevation = true; options.MinimumElevation = low; }
      if (Off("minimumElevation")) options.ExecludeMinimumElevation = false;
      if (highest is { } high) { options.ExecludeMaximumElevation = true; options.MaximumElevation = high; }
      if (Off("maximumElevation")) options.ExecludeMaximumElevation = false;
      if (crossingType is { } rule) options.CrossingBreaklinesElevationOption = rule;
      surface.Rebuild();

      var after = Size(surface);
      if (after.Triangles == 0 && before.Size.Triangles > 0)
      {
        throw Bad($"With these options surface '{surface.Name}' would have no triangles left (it has {before.Size.Triangles}). Nothing was changed.");
      }

      // Civil 3D holds point files, point groups, breaklines and contours to the elevation limits, but not points added
      // straight to the surface (AddVertices), and says nothing (seen live 2026-12-31).
      var general = after.Triangles == 0 ? default : surface.GetGeneralProperties();
      var outside = after.Triangles == 0 ? null
        : options.ExecludeMinimumElevation && general.MinimumElevation < options.MinimumElevation - 1e-6 ? $"as low as {general.MinimumElevation:0.###}"
        : options.ExecludeMaximumElevation && general.MaximumElevation > options.MaximumElevation + 1e-6 ? $"as high as {general.MaximumElevation:0.###}" : null;
      if (length is { } wantedLength) PostCommitVerification.ExpectNumber<TinSurface>(surface.ObjectId, "maximum triangle length", wantedLength, saved => saved.BuildOptions.MaximumTriangleLength, 1e-6);
      return new Dictionary<string, object?>
      {
        ["name"] = surface.Name,
        ["before"] = before.Options,
        ["after"] = Options(surface),
        ["triangles"] = new Dictionary<string, object?> { ["before"] = before.Size.Triangles, ["after"] = after.Triangles },
        ["area"] = new Dictionary<string, object?> { ["before"] = Math.Round(before.Size.Area, 3), ["after"] = Math.Round(after.Area, 3) },
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = (after.Area < before.Size.Area - Math.Max(1e-6, before.Size.Area * 1e-9)
          ? "The surface covers less ground than before: look at its edges and for holes in the middle, and tell the user."
          : "The surface was rebuilt.")
          + (outside == null ? "" : $" The surface still has points {outside}: Civil 3D doesn't hold points added straight to the surface to the elevation limits, only point files, point groups, breaklines and contours. Those points have to be taken out themselves."),
      };
    });
  }

  /// <summary>
  /// surfaceBreaklinesFromPoints: joins COGO points into breaklines of TIN surface <c>name</c> by the first word of their
  /// raw description: <c>codes</c> (required) such as EP takes EP, EP1, EP2, each its own line in point-number order; EP1 takes only EP1.
  /// <c>pointGroup</c> narrows the points; <c>maxGap</c> starts a new line across a longer gap; <c>beginWord</c> and
  /// <c>endWord</c> are the field crew's words for starting and ending a line (EP1 BEG). <c>dryRun</c> lists the lines
  /// and adds nothing. Standard breaklines at the points' elevations; the points themselves are never changed, and a
  /// point moved later doesn't move the breakline. CIVIL3D.INVALID_INPUT when no two shots join.
  /// </summary>
  public static Task<object?> SurfaceBreaklinesFromPointsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var codes = Strings(parameters, "codes");
    var groupName = PluginRuntime.GetOptionalString(parameters, "pointGroup");
    var maxGap = PluginRuntime.GetOptionalDouble(parameters, "maxGap");
    var beginWord = PluginRuntime.GetOptionalString(parameters, "beginWord");
    var endWord = PluginRuntime.GetOptionalString(parameters, "endWord");
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    if (codes.Count == 0) throw Bad("codes is required: the field codes to join, such as [\"EP\", \"TC\"].");
    if (maxGap is <= 0) throw Bad("maxGap must be above 0.");
    return dryRun
      ? CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) => Join(civilDoc, database, transaction, write: false))
      : CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) => Join(civilDoc, database, transaction, write: true));

    Dictionary<string, object?> Join(CivilDocument civilDoc, Database database, Transaction transaction, bool write)
    {
      var surface = Tin(civilDoc, transaction, name, write);
      var numbers = groupName == null ? null : PointCommands.GetPointNumbersForGroup(civilDoc, transaction, groupName);
      var shots = PointCommands.EnumeratePoints(civilDoc, transaction).Where(point => numbers == null || numbers.Contains(point.PointNumber))
        .Select(point => new FieldShot(point.PointNumber, point.RawDescription ?? "", point.Easting, point.Northing, point.Elevation)).ToList();
      var noHeight = shots.Where(shot => (!double.IsFinite(shot.Z) || shot.Z <= -99_999) && FieldMath.HasCode(shot.Description, codes)).Select(shot => shot.Number).ToHashSet();
      var (strings, alone) = FieldMath.JoinByCode(shots.Where(shot => !noHeight.Contains(shot.Number)), codes, maxGap, beginWord, endWord);
      if (strings.Count == 0)
      {
        var seen = shots.Select(shot => shot.Description.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()).Where(word => word != null)
          .Distinct(StringComparer.OrdinalIgnoreCase).Take(40);
        throw Bad($"No two shots join under {string.Join(", ", codes)}{(alone.Count > 0 ? $" ({alone.Count} shot(s) have the code, each on its own)" : "")}. Codes in the {(groupName == null ? "drawing" : $"group '{groupName}'")}: {string.Join(", ", seen)}.");
      }

      var warnings = new List<string>();
      if (surface.BoundariesDefinition.Count > 0)
      {
        warnings.Add("The surface already has a boundary: these breaklines come after it, so one that runs outside an outer boundary can grow the surface past it.");
      }

      if (noHeight.Count > 0) warnings.Add($"{noHeight.Count} shot(s) with these codes have no elevation and were left out: a line runs straight from the shot before to the one after.");
      if (write)
      {
        var expected = surface.BreaklinesDefinition.Count + strings.Count;
        foreach (var item in strings)
        {
          var points = new Point3dCollection(item.Shots.Select(shot => new Point3d(shot.X, shot.Y, shot.Z)).ToArray());
          surface.BreaklinesDefinition.AddStandardBreaklines(points, 1.0, 0.0, 0.0, 0.0).Description = $"{item.Code} {item.Shots[0].Number}-{item.Shots[^1].Number}";
        }

        surface.Rebuild();
        PostCommitVerification.ExpectNumber<TinSurface>(surface.ObjectId, "breakline operations", expected, saved => saved.BreaklinesDefinition.Count, 0);
      }

      return new Dictionary<string, object?>
      {
        ["name"] = surface.Name,
        ["dryRun"] = !write,
        ["breaklines"] = strings.Count,
        ["lines"] = strings.Take(200).Select(item => new Dictionary<string, object?>
        {
          ["code"] = item.Code,
          ["points"] = item.Shots.Take(200).Select(shot => shot.Number).ToList(),
          ["pointCount"] = item.Shots.Count,
          ["length"] = Math.Round(item.Shots.Zip(item.Shots.Skip(1), (a, b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y))).Sum(), 3),
          ["longestGap"] = Math.Round(item.Shots.Zip(item.Shots.Skip(1), (a, b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y))).Max(), 3),
        }).ToList(),
        ["shotsAlone"] = alone.Take(100).Select(shot => shot.Number).ToList(),
        ["shotsAloneCount"] = alone.Count,
        ["shotsWithoutElevation"] = noHeight.Order().Take(100).ToList(),
        ["shotsWithoutElevationCount"] = noHeight.Count,
        ["warnings"] = warnings,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = write
          ? "Breaklines added at the shots' elevations; the points weren't changed. Moving a point later doesn't move its breakline."
          : "Nothing was added. A longestGap far over the others is usually two lines joined by mistake: give maxGap, or the crew's beginWord / endWord.",
      };
    }
  }

  private static TinSurface Tin(CivilDocument civilDoc, Transaction transaction, string name, bool write)
  {
    if (CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead) is not TinSurface surface || surface.IsVolumeSurface)
    {
      throw Bad($"Surface '{name}' isn't a TIN surface, so it has no such build options or breaklines.");
    }

    if (!write) return surface;
    CivilObjectUtils.RequireOwnGeometry(surface);
    CivilObjectUtils.RequireEditable(surface, transaction);
    surface.UpgradeOpen();
    return surface;
  }

  private static Dictionary<string, object?> Options(TinSurface surface)
  {
    var options = surface.BuildOptions;
    return new Dictionary<string, object?>
    {
      ["maximumTriangleLength"] = options.UseMaximumTriangleLength ? Math.Round(options.MaximumTriangleLength, 6) : null,
      ["maximumAngle"] = options.UseMaximumAngle ? Math.Round(options.MaximumAngleBetweenAdjacentTinLines * 180 / Math.PI, 6) : null,
      ["minimumElevation"] = options.ExecludeMinimumElevation ? Math.Round(options.MinimumElevation, 6) : null,
      ["maximumElevation"] = options.ExecludeMaximumElevation ? Math.Round(options.MaximumElevation, 6) : null,
      ["crossingBreaklines"] = options.CrossingBreaklinesElevationOption.ToString()[3..].ToLowerInvariant(),
    };
  }

  private static (int Triangles, double Area) Size(TinSurface surface)
  {
    if (SurfaceCommands.IsEmpty(surface)) return (0, 0);
    return ((int)surface.GetTinProperties().NumberOfTriangles, surface.GetTerrainProperties().SurfaceArea2D);
  }

  private static List<string> Strings(JsonObject? parameters, string name) =>
    (PluginRuntime.GetParameter(parameters, name) as JsonArray)?.Select(node => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "")
      .Where(text => text.Length > 0).ToList() ?? new List<string>();

  private static JsonRpcDispatchException Bad(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
