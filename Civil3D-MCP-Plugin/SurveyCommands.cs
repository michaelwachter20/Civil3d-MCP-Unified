// SurveyCommands.cs - handlers for Civil 3D survey databases (civil3d_survey, src/tools/domains/surveyDomain.ts).
// Methods (CommandDispatcher.cs): listSurveyDatabases, createSurveyDatabase, listSurveyNetworks, createSurveyNetwork,
// listSurveyPoints, addSurveyPoint, addSurveySetup, listSurveyObservations, adjustSurveyNetwork, listSurveyFigures,
// getSurveyFigure, createSurveyFigure, addSurveyToDrawing, importSurveyLandXml, checkSurveyNetwork (an adjustment worked
// out here, SurveyAdjustment.cs, read only), addSurveyLandXmlPoints (LandXmlPoints.cs). Everything goes through SurveyCom
// (late-bound COM), and COM errors become CIVIL3D.API_ERROR. The lists and getSurveyFigure only read (databases opened
// read-only) and run on the read path (CivilExecution.OnActiveDocumentAsync: host gate, main thread, no lock, no
// command context, no transaction, no undo step); the calls that change something run through
// CivilExecution.WithDocumentLockAsync (host gate, command context, document lock, no transaction: COM opens objects
// itself). Survey databases are files in the survey working folder, so changes to them are not drawing changes and
// Undo can't take them back; only addSurveyToDrawing changes the drawing (one undo mark). adjustSurveyNetwork and
// importSurveyLandXml always refuse (checked against Civil 3D 2027's survey COM interop: it has the adjustment settings
// but no call that runs an adjustment or imports a LandXML file). Survey data is the user's: never move or edit points
// unless asked.
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Microsoft.CSharp.RuntimeBinder;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for Civil 3D's survey databases: the databases themselves, their networks, points, setups and observations,
/// and figures. All of it goes through SurveyCom, because the .NET API has none of it.
///
/// A survey database is a folder on disk, not part of the drawing, so nothing here can be undone with Undo except
/// add_to_drawing. Network adjustment and LandXML import have no call in the interface and stay in the Survey tab.
/// Angles go in and come out in decimal degrees; COM holds them in radians. Lengths and coordinates go in and come out
/// in the database's units, whatever those are; COM holds them in metres, so a foot entered as it stands lands 3.28 feet
/// out.
/// </summary>
public static class SurveyCommands
{
  private static readonly string[] AngleTypes = { "", "angle", "deflection", "face1", "face2", "azimuth", "bearing_ne", "bearing_se", "bearing_sw", "bearing_nw" };
  private static readonly string[] DistanceTypes = { "", "slope", "horizontal", "none" };
  private static readonly string[] VerticalTypes = { "", "vertical_angle", "vertical_distance", "none" };
  private static readonly string[] DirectionTypes = { "bearing_ne", "bearing_se", "bearing_sw", "bearing_nw", "azimuth" };
  private static readonly string[] DistanceUnits = { "", "feet", "meters", "survey_feet" };

  /// <summary>Said with every change to a survey database.</summary>
  private const string DiskNote = "This is in the survey database on disk, not the drawing: Undo doesn't take it back.";

  // COM enum values (index into the arrays above where one exists).
  private const int TargetPrism = 1;
  private const int VerticalAngle = 1;
  private const int VerticalNone = 3;

  /// <summary>Turns COM's metres into the database's units. Read once per call: asking COM per value is slow on a big job.</summary>
  private sealed record Units(double PerMetre, double None)
  {
    /// <summary>The open database's metres-to-units factor and its "no value" marker.</summary>
    public static Units Of(dynamic project)
    {
      return new Units((double)project.GetProjectSettings().ConvertMetricToUi(1.0), (double)project.SurveyNullValue);
    }

    public double ToMetres(double value) => value / PerMetre;

    /// <summary>A stored length, or null for the database's "no value" marker or a field that doesn't apply to this shot.</summary>
    public double? Length(Func<double> read) => Stored(read) * PerMetre;

    /// <summary>A stored angle (radians) in degrees, or null as for <see cref="Length"/>.</summary>
    public double? Angle(Func<double> read) => Stored(read) * 180.0 / Math.PI;

    /// <summary>The raw value, or null for NaN, the "no value" marker or a property COM won't read for this item.</summary>
    private double? Stored(Func<double> read)
    {
      try
      {
        var value = read();
        return double.IsNaN(value) || Math.Abs(value - None) < 1e-6 ? null : value;
      }
      catch (COMException)
      {
        // "The property is disabled in current context": a shot with no vertical has no vertical to read.
        return null;
      }
    }
  }

  /// <summary>One observation to add, already converted to COM's enum values and radians (distance still in the
  /// database's units).</summary>
  private sealed record Shot(int Point, int AngleType, double Angle, int DistanceType, double Distance, int VerticalType, double Vertical, double TargetHeight, string Description);

  // -------------------------------------------------------------------------
  // Databases
  // -------------------------------------------------------------------------

  /// <summary><c>listSurveyDatabases</c>: no parameters. The survey working folder and each database's name, path,
  /// distance unit and network/figure/point counts (a database that can't be opened shows <c>openError</c> instead).
  /// Opens each database read-only; changes nothing.</summary>
  public static Task<object?> ListSurveyDatabasesAsync()
  {
    return OnComRead(() =>
    {
      dynamic projects = SurveyCom.Document().Projects;
      var databases = new List<object?>();
      foreach (var project in SurveyCom.Items(projects))
      {
        databases.Add(DescribeDatabase((string)project.Name, (string)project.Path));
      }

      return new Dictionary<string, object?>
      {
        ["workingFolder"] = (string)projects.GetWorkingFolder(),
        ["databaseCount"] = databases.Count,
        ["databases"] = databases,
      };
    });
  }

  /// <summary>One database's summary, opened read-only; a COM error (e.g. locked by another user) is reported, not thrown.</summary>
  private static Dictionary<string, object?> DescribeDatabase(string name, string path)
  {
    try
    {
      return SurveyCom.WithDatabase<Dictionary<string, object?>>(name, false, project =>
      {
        var settings = project.GetProjectSettings();
        return new Dictionary<string, object?>
        {
          ["name"] = name,
          ["path"] = path,
          ["distanceUnit"] = Named(DistanceUnits, (int)settings.DistanceUnit),
          ["networkCount"] = (int)project.Networks.Count,
          ["figureCount"] = (int)project.Figures.Count,
          ["pointCount"] = SurveyCom.Numbers((object?)project.GetPointNumbers()).Count,
        };
      });
    }
    catch (Exception exception) when (exception is COMException || exception is JsonRpcDispatchException { Code: "CIVIL3D.CONFLICT" })
    {
      // One database another user has locked shouldn't hide the others; nor should the one open in this Civil 3D,
      // which SurveyCom refuses with CIVIL3D.CONFLICT for the rest (the whole list failed; plugin audit 2026-12-10).
      return new Dictionary<string, object?> { ["name"] = name, ["path"] = path, ["openError"] = exception.Message };
    }
  }

  /// <summary><c>createSurveyDatabase</c>: reads <c>name</c> (required; becomes a folder name) and <c>distanceUnit</c>
  /// (optional: feet, meters, survey_feet). Creates the database in the survey working folder (on disk, not in the
  /// drawing). CIVIL3D.INVALID_INPUT for a bad unit, a name that can't be a folder, or a name already in use.</summary>
  public static Task<object?> CreateSurveyDatabaseAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var distanceUnit = PluginRuntime.GetOptionalString(parameters, "distanceUnit");
    var unit = distanceUnit == null ? 0 : Array.IndexOf(DistanceUnits, distanceUnit);
    if (unit < 0 || (distanceUnit != null && unit == 0))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"distanceUnit is one of {string.Join(", ", DistanceUnits.Skip(1))}.");
    }

    if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != name.Trim().TrimEnd('.'))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{name}' can't be a survey database name: it becomes a folder name.");
    }

    return OnCom(() =>
    {
      dynamic projects = SurveyCom.Document().Projects;
      if (SurveyCom.Find(projects, name) != null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Survey database '{name}' already exists.");
      }

      var project = projects.Create(name);
      if (unit > 0)
      {
        SurveyCom.WithDatabase<object?>(name, true, opened =>
        {
          var settings = opened.GetProjectSettings();
          settings.DistanceUnit = unit;
          opened.UpdateProjectSettings(settings);
          return null;
        });
      }

      return new Dictionary<string, object?>
      {
        ["status"] = "created",
        ["name"] = (string)project.Name,
        ["path"] = (string)project.Path,
        ["distanceUnit"] = distanceUnit ?? Named(DistanceUnits, (int)project.GetProjectSettings().DistanceUnit),
        ["workingFolder"] = (string)projects.GetWorkingFolder(),
      };
    });
  }

  // -------------------------------------------------------------------------
  // Networks
  // -------------------------------------------------------------------------

  /// <summary><c>listSurveyNetworks</c>: reads <c>databaseName</c> (required). Each network's name, description,
  /// control/non-control point, setup, direction and traverse counts, and whether it is in the drawing. Read-only.
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown database.</summary>
  public static Task<object?> ListSurveyNetworksAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");

    return OnComRead(() => SurveyCom.WithDatabase<object?>(databaseName, false, project =>
    {
      dynamic drawing = SurveyCom.Document().Database;
      var networks = new List<object?>();
      foreach (var network in SurveyCom.Items(project.Networks))
      {
        networks.Add(new Dictionary<string, object?>
        {
          ["name"] = (string)network.Name,
          ["description"] = (string)network.Description,
          ["controlPoints"] = (int)network.ControlPoints.Count,
          ["nonControlPoints"] = (int)network.NonControlPoints.Count,
          ["setups"] = (int)network.Setups.Count,
          ["directions"] = (int)network.Directions.Count,
          ["traverses"] = (int)network.Traverses.Count,
          ["inDrawing"] = (bool)network.IsInDrawing(drawing),
        });
      }

      return new Dictionary<string, object?> { ["databaseName"] = databaseName, ["networkCount"] = networks.Count, ["networks"] = networks };
    }));
  }

  /// <summary><c>createSurveyNetwork</c>: reads <c>databaseName</c>, <c>networkName</c> (required), <c>description</c>.
  /// Adds and saves a network in the survey database (not the drawing). CIVIL3D.INVALID_INPUT when the name exists,
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown database.</summary>
  public static Task<object?> CreateSurveyNetworkAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var description = PluginRuntime.GetOptionalString(parameters, "description");

    return OnCom(() => SurveyCom.WithDatabase<object?>(databaseName, true, project =>
    {
      if (SurveyCom.Find(project.Networks, networkName) != null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Survey network '{networkName}' already exists in '{databaseName}'.");
      }

      var network = project.Networks.Create(networkName);
      if (description != null) network.Description = description;
      network.Save();
      return new Dictionary<string, object?> { ["status"] = "created", ["databaseName"] = databaseName, ["networkName"] = (string)network.Name };
    }));
  }

  // -------------------------------------------------------------------------
  // Points
  // -------------------------------------------------------------------------

  /// <summary><c>listSurveyPoints</c>: reads <c>databaseName</c> (required) and <c>limit</c> (default 500). Points by
  /// number with easting/northing/elevation in the database's units, control/setup flags and drawing coordinates;
  /// <c>truncated</c> when there are more. Read-only.</summary>
  public static Task<object?> ListSurveyPointsAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var limit = PluginRuntime.GetOptionalInt(parameters, "limit") ?? 500;

    return OnComRead(() => SurveyCom.WithDatabase<object?>(databaseName, false, project =>
    {
      dynamic drawing = SurveyCom.Document().Database;
      var numbers = SurveyCom.Numbers((object?)project.GetPointNumbers());
      numbers.Sort();
      var units = (Units)Units.Of(project);
      var points = new List<object?>();
      foreach (var number in numbers.Take(limit))
      {
        points.Add(DescribePoint(project.GetPointByNumber(number), units, drawing));
      }

      return new Dictionary<string, object?>
      {
        ["databaseName"] = databaseName,
        ["distanceUnit"] = Named(DistanceUnits, (int)project.GetProjectSettings().DistanceUnit),
        ["pointCount"] = numbers.Count,
        ["truncated"] = numbers.Count > limit,
        ["points"] = points,
      };
    }));
  }

  /// <summary>One survey point as JSON, including where it lands in the drawing.</summary>
  private static Dictionary<string, object?> DescribePoint(dynamic point, Units units, dynamic drawing)
  {
    var inDrawing = (double[])point.CalculateDrawingCoordinate(drawing);
    return new Dictionary<string, object?>
    {
      ["number"] = (int)point.Number,
      ["name"] = (string)point.Name,
      ["description"] = (string)point.Description,
      ["easting"] = units.Length(() => (double)point.Easting),
      ["northing"] = units.Length(() => (double)point.Northing),
      ["elevation"] = units.Length(() => (double)point.Elevation),
      ["isControl"] = (bool)point.IsControlPoint,
      ["isSetup"] = (bool)point.IsSetupPoint,
      ["drawingX"] = inDrawing[0],
      ["drawingY"] = inDrawing[1],
    };
  }

  /// <summary><c>addSurveyPoint</c>: reads <c>databaseName</c>, <c>networkName</c>, <c>pointNumber</c>,
  /// <c>easting</c>, <c>northing</c> (required), <c>elevation</c>, <c>pointName</c>, <c>description</c>,
  /// <c>control</c> (default true). Adds a control or non-control point to the network in the survey database, in the
  /// database's units. CIVIL3D.INVALID_INPUT (missing number, number in use), CIVIL3D.OBJECT_NOT_FOUND.</summary>
  public static Task<object?> AddSurveyPointAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var number = PluginRuntime.GetOptionalInt(parameters, "pointNumber")
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "pointNumber is required.");
    var easting = PluginRuntime.GetRequiredDouble(parameters, "easting");
    var northing = PluginRuntime.GetRequiredDouble(parameters, "northing");
    var elevation = PluginRuntime.GetOptionalDouble(parameters, "elevation");
    var name = PluginRuntime.GetOptionalString(parameters, "pointName") ?? string.Empty;
    var description = PluginRuntime.GetOptionalString(parameters, "description") ?? string.Empty;
    var control = PluginRuntime.GetOptionalBool(parameters, "control") ?? true;

    return OnCom(() => WithNetwork(databaseName, networkName, true, (project, network) =>
    {
      if (SurveyCom.Numbers((object?)project.GetPointNumbers()).Contains(number))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Point {number} already exists in '{databaseName}'.");
      }

      var units = (Units)Units.Of(project);
      var collection = control ? network.ControlPoints : network.NonControlPoints;
      var point = collection.Create(number, name, description, units.ToMetres(easting), units.ToMetres(northing), elevation.HasValue ? units.ToMetres(elevation.Value) : units.None);
      point.Save();
      network.Save();
      return new Dictionary<string, object?>
      {
        ["status"] = "added",
        ["databaseName"] = databaseName,
        ["networkName"] = networkName,
        ["pointNumber"] = number,
        ["control"] = control,
        ["undo"] = DiskNote,
      };
    }));
  }

  // -------------------------------------------------------------------------
  // Setups and observations
  // -------------------------------------------------------------------------

  /// <summary><c>addSurveySetup</c>: reads <c>databaseName</c>, <c>networkName</c>, <c>stationPoint</c>,
  /// <c>backsightPoint</c> (required), <c>instrumentHeight</c> (database units) and <c>backsightCircleDegrees</c> (the
  /// horizontal circle reading on the backsight) (optional; without the height, elevations from vertical angles leave
  /// it out, seen in the review of KevinGriffin-new/civil3d-mcp, 2026-12-10) and <c>observations</c> (array, see
  /// <see cref="ReadShots"/>). Adds a setup and its
  /// shots to the survey database. CIVIL3D.INVALID_INPUT when the station or backsight point isn't in the database or
  /// an observation is malformed, CIVIL3D.OBJECT_NOT_FOUND.</summary>
  public static Task<object?> AddSurveySetupAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var station = PluginRuntime.GetOptionalInt(parameters, "stationPoint")
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "stationPoint is required.");
    var backsight = PluginRuntime.GetOptionalInt(parameters, "backsightPoint")
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "backsightPoint is required.");
    var shots = ReadShots(parameters);
    var instrumentHeight = PluginRuntime.GetOptionalDouble(parameters, "instrumentHeight");
    var backsightCircle = PluginRuntime.GetOptionalDouble(parameters, "backsightCircleDegrees");
    if (instrumentHeight is < 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "instrumentHeight can't be negative: give the height of the instrument above the station point.");
    }

    return OnCom(() => WithNetwork(databaseName, networkName, true, (project, network) =>
    {
      var known = SurveyCom.Numbers((object?)project.GetPointNumbers());
      var missing = new[] { station, backsight }.Where(number => !known.Contains(number)).ToList();
      if (missing.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Point(s) {string.Join(", ", missing)} are not in '{databaseName}'. A setup needs its station and backsight first.");
      }

      var units = (Units)Units.Of(project);
      var setup = network.Setups.Create(station, backsight);
      // Before the shots, so their elevations count it. COM takes metres and radians, as for the observations.
      if (instrumentHeight.HasValue) setup.InstrumentHeight = units.ToMetres(instrumentHeight.Value);
      if (backsightCircle.HasValue) setup.BacksightFace1 = backsightCircle.Value * Math.PI / 180.0;
      // Saved before the shots: unsaved, the points the shots make were placed without the height (an observation
      // computed 105.25, its point stored 100, seen live 2026-12-10).
      if (instrumentHeight.HasValue || backsightCircle.HasValue) setup.Save();
      foreach (var shot in shots)
      {
        setup.Observations.Create(shot.Point, shot.AngleType, shot.Angle, shot.DistanceType, units.ToMetres(shot.Distance), shot.VerticalType, shot.Vertical, TargetPrism, units.ToMetres(shot.TargetHeight), shot.Description);
      }

      setup.Save();
      network.Save();
      return new Dictionary<string, object?>
      {
        ["status"] = "added",
        ["databaseName"] = databaseName,
        ["networkName"] = networkName,
        ["stationPoint"] = station,
        ["backsightPoint"] = backsight,
        // Read back from the setup, in the database's units and degrees.
        ["instrumentHeight"] = units.Length(() => (double)setup.InstrumentHeight),
        ["backsightCircleDegrees"] = units.Angle(() => (double)setup.BacksightFace1),
        ["observationCount"] = (int)setup.Observations.Count,
        ["undo"] = DiskNote,
      };
    }));
  }

  /// <summary>Parses <c>observations</c>: each needs <c>pointNumber</c>, <c>angleDegrees</c>, <c>distance</c>;
  /// optional <c>angleType</c> (default "angle"), <c>distanceType</c> (default "horizontal"), <c>verticalDegrees</c>,
  /// <c>targetHeight</c>, <c>description</c>. Degrees become radians. CIVIL3D.INVALID_INPUT on a missing field or an
  /// unknown type.</summary>
  private static List<Shot> ReadShots(JsonObject? parameters)
  {
    var shots = new List<Shot>();
    if (PluginRuntime.GetParameter(parameters, "observations") is not JsonArray items) return shots;

    foreach (var item in items)
    {
      if (item is not JsonObject shot)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Each observation must be a JSON object.");
      }

      var point = shot["pointNumber"]?.GetValue<int>()
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "An observation is missing pointNumber.");
      var angle = shot["angleDegrees"]?.GetValue<double>()
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "An observation is missing angleDegrees.");
      var distance = shot["distance"]?.GetValue<double>()
        ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "An observation is missing distance.");
      var angleType = Array.IndexOf(AngleTypes, shot["angleType"]?.GetValue<string>() ?? "angle");
      var distanceType = Array.IndexOf(DistanceTypes, shot["distanceType"]?.GetValue<string>() ?? "horizontal");
      if (angleType < 1 || distanceType < 1)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "angleType or distanceType isn't one Civil 3D has.");
      }

      var vertical = shot["verticalDegrees"]?.GetValue<double>();
      shots.Add(new Shot(
        point,
        angleType,
        angle * Math.PI / 180.0,
        distanceType,
        distance,
        vertical.HasValue ? VerticalAngle : VerticalNone,
        (vertical ?? 0) * Math.PI / 180.0,
        shot["targetHeight"]?.GetValue<double>() ?? 0,
        shot["description"]?.GetValue<string>() ?? string.Empty));
    }

    return shots;
  }

  /// <summary><c>listSurveyObservations</c>: reads <c>databaseName</c> (required), <c>networkName</c> (optional, all
  /// networks when absent) and <c>observationType</c> (all, angles, distances, directions, gps; default all). Read-only.
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown database or network.</summary>
  public static Task<object?> ListSurveyObservationsAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var networkName = PluginRuntime.GetOptionalString(parameters, "networkName");
    var observationType = PluginRuntime.GetOptionalString(parameters, "observationType") ?? "all";

    return OnComRead(() => SurveyCom.WithDatabase<object?>(databaseName, false, project =>
    {
      var units = (Units)Units.Of(project);
      var rows = new List<object?>();
      var found = false;
      foreach (var network in SurveyCom.Items(project.Networks))
      {
        var name = (string)network.Name;
        if (networkName != null && !string.Equals(name, networkName, StringComparison.OrdinalIgnoreCase)) continue;

        found = true;
        foreach (var row in ReadObservations(network, name, units, observationType)) rows.Add(row);
      }

      if (networkName != null && !found)
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Survey network '{networkName}' not found in '{databaseName}'.");
      }

      return new Dictionary<string, object?>
      {
        ["databaseName"] = databaseName,
        ["networkName"] = networkName ?? string.Empty,
        ["observationCount"] = rows.Count,
        ["observations"] = rows,
        ["note"] = observationType == "gps" ? "Civil 3D's survey interface doesn't give out GPS vectors, so this list is empty whatever the database holds: look in the Survey tab." : null,
      };
    }));
  }

  /// <summary>
  /// A network's field book: each setup's shots, then its stand-alone directions. "angles" and "distances" keep the
  /// shots that hold one. COM has no GPS vectors, so "gps" finds nothing.
  /// </summary>
  private static IEnumerable<Dictionary<string, object?>> ReadObservations(dynamic network, string networkName, Units units, string filter)
  {
    if (filter is "all" or "angles" or "distances")
    {
      foreach (var setup in SurveyCom.Items(network.Setups))
      {
        foreach (var shot in SurveyCom.Items(setup.Observations))
        {
          var distanceType = (int)shot.DistanceType;
          var verticalType = (int)shot.VerticalType;
          if (filter == "distances" && distanceType == 3) continue;

          yield return new Dictionary<string, object?>
          {
            ["networkName"] = networkName,
            ["kind"] = "observation",
            ["fromPoint"] = (int)setup.StationPointNumber,
            ["backsightPoint"] = (int)setup.BacksightPointNumber,
            ["toPoint"] = (int)shot.PointNumber,
            ["angleDegrees"] = units.Angle(() => (double)shot.Angle),
            ["angleType"] = Named(AngleTypes, (int)shot.AngleType),
            ["distance"] = units.Length(() => (double)shot.Distance),
            ["distanceType"] = Named(DistanceTypes, distanceType),
            ["verticalType"] = Named(VerticalTypes, verticalType),
            ["vertical"] = verticalType == VerticalAngle ? units.Angle(() => (double)shot.Vertical) : units.Length(() => (double)shot.Vertical),
            ["targetHeight"] = units.Length(() => (double)shot.TargetHeight),
            ["description"] = (string)shot.Description,
            ["easting"] = units.Length(() => (double)shot.Easting),
            ["northing"] = units.Length(() => (double)shot.Northing),
            ["elevation"] = units.Length(() => (double)shot.Elevation),
          };
        }
      }
    }

    if (filter is "all" or "directions")
    {
      foreach (var direction in SurveyCom.Items(network.Directions))
      {
        yield return new Dictionary<string, object?>
        {
          ["networkName"] = networkName,
          ["kind"] = "direction",
          ["fromPoint"] = (int)direction.FromPointNumber,
          ["toPoint"] = (int)direction.ToPointNumber,
          ["angleDegrees"] = units.Angle(() => (double)direction.Direction),
          ["angleType"] = Named(DirectionTypes, (int)direction.DirectionType),
        };
      }
    }
  }

  /// <summary><c>adjustSurveyNetwork</c>: checks <c>databaseName</c> and <c>networkName</c> are given, then always
  /// throws CIVIL3D.API_ERROR: the COM API can't run an adjustment, so the user does it in the Survey tab. Changes
  /// nothing.</summary>
  public static Task<object?> AdjustSurveyNetworkAsync(JsonObject? parameters)
  {
    _ = PluginRuntime.GetRequiredString(parameters, "databaseName");
    _ = PluginRuntime.GetRequiredString(parameters, "networkName");
    throw new JsonRpcDispatchException(
      "CIVIL3D.API_ERROR",
      "Civil 3D's survey interface holds the adjustment settings but has no call that runs an adjustment. Nothing was adjusted; use Network Adjustment in the Survey tab.");
  }

  /// <summary>
  /// <c>checkSurveyNetwork</c>: a horizontal least-squares adjustment of one network's shots, worked out here
  /// (SurveyAdjustment) because the survey interface can't run Civil 3D's own. Changes nothing. Reads <c>databaseName</c>,
  /// <c>networkName</c> (required), and the expected errors <c>angleSeconds</c> (5), <c>distanceMm</c> (5),
  /// <c>distancePpm</c> (2) and <c>centeringMm</c> (1.5). Control points are held; a point shot once from one setup has
  /// nothing to check it and is left out. Each shot's angle and distance come from the position Civil 3D computed for it, so
  /// its own corrections are in them. CIVIL3D.INVALID_INPUT for a bad error value, CIVIL3D.CONFLICT when the network can't be
  /// adjusted (no redundancy, a loose point), CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  public static Task<object?> CheckSurveyNetworkAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    static double Checked(string name, double value, bool zero)
    {
      if (!double.IsFinite(value) || value < 0 || value == 0 && !zero) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{name} must be {(zero ? "0 or more" : "above 0")}.");
      return value;
    }

    var angleSeconds = Checked("angleSeconds", PluginRuntime.GetOptionalDouble(parameters, "angleSeconds") ?? 5, zero: false);
    var distanceMm = Checked("distanceMm", PluginRuntime.GetOptionalDouble(parameters, "distanceMm") ?? 5, zero: false);
    var distancePpm = Checked("distancePpm", PluginRuntime.GetOptionalDouble(parameters, "distancePpm") ?? 2, zero: true);
    var centeringMm = Checked("centeringMm", PluginRuntime.GetOptionalDouble(parameters, "centeringMm") ?? 1.5, zero: true);

    return OnComRead(() => WithNetwork(databaseName, networkName, false, (project, network) =>
    {
      var units = (Units)Units.Of(project);
      var millimetre = units.PerMetre / 1000;
      var places = new Dictionary<int, (double E, double N)>();
      (double E, double N)? Place(int number)
      {
        if (places.TryGetValue(number, out var known)) return known;
        var point = project.GetPointByNumber(number);
        if (units.Length(() => (double)point.Easting) is not { } east || units.Length(() => (double)point.Northing) is not { } north) return null;
        return places[number] = (east, north);
      }

      var control = new HashSet<int>();
      foreach (var point in SurveyCom.Items(network.ControlPoints)) control.Add((int)point.PointNumber);
      var measured = new List<SurveyAdjustment.Measurement>();
      var skipped = 0;
      var occupied = new HashSet<int>();
      var setupsSeeing = new Dictionary<int, HashSet<int>>();
      var setupIndex = 0;
      foreach (var setup in SurveyCom.Items(network.Setups))
      {
        setupIndex++;
        var station = (int)setup.StationPointNumber;
        var backsight = (int)setup.BacksightPointNumber;
        if (Place(station) is not { } here) continue;
        occupied.Add(station);
        var back = backsight > 0 && !(bool)setup.AzimuthFlag ? Place(backsight) : null;
        if (back != null) occupied.Add(backsight);
        // Where Civil 3D had the instrument when it placed the shots.
        var from = units.Length(() => (double)setup.Easting) is { } se && units.Length(() => (double)setup.Northing) is { } sn ? (E: se, N: sn) : here;
        foreach (var shot in SurveyCom.Items(setup.Observations))
        {
          var to = (int)shot.PointNumber;
          if (to == station || Place(to) == null || units.Length(() => (double)shot.Easting) is not { } east || units.Length(() => (double)shot.Northing) is not { } north)
          {
            skipped++;
            continue;
          }

          var seen = (E: east, N: north);
          var length = SurveyAdjustment.Distance(from, seen);
          if (length < 1e-6)
          {
            skipped++;
            continue;
          }

          if (!setupsSeeing.TryGetValue(to, out var setups)) setupsSeeing[to] = setups = new HashSet<int>();
          setups.Add(setupIndex);
          if ((int)shot.DistanceType != 3)
          {
            var sigma = Math.Sqrt(Math.Pow(distanceMm * millimetre, 2) + Math.Pow(length * distancePpm / 1e6, 2) + 2 * Math.Pow(centeringMm * millimetre, 2));
            measured.Add(new(SurveyAdjustment.Measurement.Distance, station, to, 0, length, sigma));
          }

          if (to == backsight) continue; // its angle is the zero of the setup
          var pointing = angleSeconds / 3600 * Math.PI / 180;
          var absolute = (int)shot.AngleType >= 5 || back == null;
          var direction = SurveyAdjustment.Azimuth(from, seen);
          var backLength = back is { } b ? SurveyAdjustment.Distance(from, b) : double.PositiveInfinity;
          var angleSigma = Math.Sqrt(pointing * pointing + Math.Pow(centeringMm * millimetre / length, 2) + (absolute ? 0 : Math.Pow(centeringMm * millimetre / backLength, 2)));
          measured.Add(absolute
            ? new(SurveyAdjustment.Measurement.Azimuth, station, to, 0, direction, angleSigma)
            : new(SurveyAdjustment.Measurement.Angle, station, to, backsight, direction - SurveyAdjustment.Azimuth(from, back!.Value), angleSigma));
        }
      }

      // A point shot once from one setup moves with it and checks nothing: its two measurements only add two unknowns.
      var sideShots = setupsSeeing.Where(one => one.Value.Count == 1 && !occupied.Contains(one.Key) && !control.Contains(one.Key)
        && measured.Count(item => item.To == one.Key) <= 2).Select(one => one.Key).ToHashSet();
      var used = measured.Where(item => !sideShots.Contains(item.To)).ToList();
      var free = used.SelectMany(item => new[] { item.At, item.To, item.Back }).Where(point => point > 0 && !control.Contains(point)).Distinct().ToList();
      if (free.Count > 400) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"This network has {free.Count} points to adjust; the check takes at most 400. Use Network Adjustment in the Survey tab.");
      if (used.Count <= 2 * free.Count || free.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Nothing in network '{networkName}' checks itself: {used.Count} measurements for {free.Count} points that aren't control ({sideShots.Count} points shot only once were left out). An adjustment needs a closed traverse, a second control point at the end, or points shot from two setups.");
      }

      SurveyAdjustment.Outcome outcome;
      try
      {
        outcome = SurveyAdjustment.Solve(places, free, used);
      }
      catch (InvalidOperationException exception)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Network '{networkName}' can't be adjusted: {exception.Message}. Nothing was changed.");
      }

      var worst = outcome.Residuals.OrderByDescending(item => Math.Abs(item.Sigmas ?? 0)).ToList();
      var suspect = worst.FirstOrDefault() is { Sigmas: { } sigmas } first && Math.Abs(sigmas) > 3.29 ? first : null;
      static string Name(SurveyAdjustment.Measurement item) => item.Kind switch
      {
        SurveyAdjustment.Measurement.Distance => $"distance {item.At} to {item.To}",
        SurveyAdjustment.Measurement.Azimuth => $"azimuth {item.At} to {item.To}",
        _ => $"angle at {item.At} from {item.Back} to {item.To}",
      };
      return new Dictionary<string, object?>
      {
        ["databaseName"] = databaseName,
        ["networkName"] = networkName,
        ["changed"] = false,
        ["controlPoints"] = control.OrderBy(point => point).ToList(),
        ["measurements"] = used.Count,
        ["redundancy"] = outcome.Redundancy,
        ["referenceFactor"] = Math.Round(outcome.ReferenceFactor, 3),
        ["expectedRange95"] = new[] { Math.Round(outcome.Low, 3), Math.Round(outcome.High, 3) },
        ["verdict"] = outcome.ReferenceFactor > outcome.High
          ? "The misses are bigger than the errors expected: look at the worst residuals first, or the expected errors are too small for this instrument and crew."
          : outcome.ReferenceFactor < outcome.Low
            ? "The misses are smaller than expected: good work, or the expected errors are too large."
            : "The misses are as big as the errors expected.",
        ["suspect"] = suspect == null ? null : $"The {Name(suspect.Of)} misses by {Math.Abs(suspect.Sigmas!.Value):0.0} times its expected error: check it before trusting the rest, since one wrong measurement pulls the others.",
        ["points"] = outcome.Points.Select(point => new Dictionary<string, object?>
        {
          ["point"] = point.Point,
          ["easting"] = Math.Round(point.Easting, 4),
          ["northing"] = Math.Round(point.Northing, 4),
          ["shiftEast"] = Math.Round(point.ShiftEast, 4),
          ["shiftNorth"] = Math.Round(point.ShiftNorth, 4),
          ["sigmaEast"] = Math.Round(point.SigmaEast, 4),
          ["sigmaNorth"] = Math.Round(point.SigmaNorth, 4),
        }).ToList(),
        ["worstResiduals"] = worst.Take(15).Select(item => new Dictionary<string, object?>
        {
          ["measurement"] = Name(item.Of),
          ["miss"] = item.Of.Kind == SurveyAdjustment.Measurement.Distance ? Math.Round(item.Miss, 4) : Math.Round(item.Miss * 180 / Math.PI * 3600, 2),
          ["unit"] = item.Of.Kind == SurveyAdjustment.Measurement.Distance ? Named(DistanceUnits, (int)project.GetProjectSettings().DistanceUnit) : "seconds",
          ["timesExpected"] = item.Sigmas is { } times ? Math.Round(times, 2) : null,
        }).ToList(),
        ["leftOut"] = sideShots.Count + skipped == 0 ? null : $"{sideShots.Count} points shot only once (nothing checks them)" + (skipped > 0 ? $", {skipped} shots Civil 3D has no position for" : string.Empty) + ".",
        ["expectedErrors"] = new Dictionary<string, object?> { ["angleSeconds"] = angleSeconds, ["distanceMm"] = distanceMm, ["distancePpm"] = distancePpm, ["centeringMm"] = centeringMm },
        ["note"] = "A check worked out by this plugin, horizontal only. It isn't Civil 3D's Network Adjustment and nothing in the survey database changed. To adjust the database, a person runs Least Squares Analysis or the traverse analysis in the Survey tab; the surveyor in charge decides which result is used.",
      };
    }));
  }

  /// <summary>
  /// <c>addSurveyLandXmlPoints</c>: the points (CgPoint) of a LandXML file into one network of a survey database, the part of
  /// Import Survey Data the survey interface has no call for. Reads <c>filePath</c> (.xml or .landxml, import roots),
  /// <c>databaseName</c>, <c>networkName</c> (required), <c>control</c> (default false), <c>ifNumberExists</c> (refuse,
  /// default, or skip) and <c>dryRun</c>. A point whose name isn't a number gets the next free one, its name kept. Lengths go
  /// from the file's unit to the database's. Setups, observations and figures in the file aren't read. Everything is checked
  /// before the first point is added. CIVIL3D.INVALID_INPUT for a file that can't be read or a number in use.
  /// </summary>
  public static Task<object?> AddLandXmlPointsAsync(JsonObject? parameters)
  {
    var filePath = FileBoundary.ResolveImportPath(PluginRuntime.GetRequiredString(parameters, "filePath"), ".xml", ".landxml");
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var control = PluginRuntime.GetOptionalBool(parameters, "control") ?? false;
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;
    var ifExists = PluginRuntime.GetOptionalString(parameters, "ifNumberExists") ?? "refuse";
    if (ifExists is not ("refuse" or "skip")) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "ifNumberExists must be refuse or skip.");

    IReadOnlyList<LandXmlPoints.Point> points;
    string unit;
    try
    {
      using var stream = File.OpenRead(filePath);
      (points, unit) = LandXmlPoints.Read(stream);
    }
    catch (FormatException exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{Path.GetFileName(filePath)}' can't be used: {exception.Message}. Nothing was added.");
    }

    if (points.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{Path.GetFileName(filePath)}' holds no points (CgPoint). Nothing was added.");
    if (points.Where(point => point.Number != null).GroupBy(point => point.Number).FirstOrDefault(group => group.Count() > 1) is { } twice)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Point {twice.Key} is in the file {twice.Count()} times. Nothing was added.");
    }

    object? Work(dynamic project, dynamic network)
    {
      var taken = SurveyCom.Numbers((object?)project.GetPointNumbers()).ToHashSet();
      // A point whose name isn't a number gets a new number, so its name is what says it is already there: without this,
      // a second import added it again (live 2026-12-31). Names are read only when the file has such points.
      var named = points.Any(point => point.Number == null)
        ? taken.Select(number => (string?)project.GetPointByNumber(number).Name).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
        : new HashSet<string>();
      var clash = points.Where(point => point.Number is { } number ? taken.Contains(number) : named.Contains(point.Name.Trim())).ToList();
      if (clash.Count > 0 && ifExists == "refuse")
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"{clash.Count} of the file's {points.Count} points are already in '{databaseName}' ({string.Join(", ", clash.Take(10).Select(point => point.Name))}{(clash.Count > 10 ? ", ..." : string.Empty)}). Nothing was added. Give ifNumberExists=skip to add only the others.");
      }

      var units = (Units)Units.Of(project);
      var numbers = new HashSet<int>(taken.Concat(points.Where(point => point.Number != null).Select(point => point.Number!.Value)));
      var next = numbers.Count == 0 ? 1 : numbers.Max() + 1;
      var adding = points.Except(clash).Select(point => (Number: point.Number ?? next++, Point: point)).ToList();
      if (!dryRun)
      {
        var collection = control ? network.ControlPoints : network.NonControlPoints;
        foreach (var (number, point) in adding)
        {
          var made = collection.Create(number, point.Number == null ? point.Name : string.Empty, point.Description, point.Easting, point.Northing, point.Elevation ?? units.None);
          made.Save();
        }

        network.Save();
      }

      return new Dictionary<string, object?>
      {
        ["status"] = dryRun ? "dryRun" : "added",
        ["databaseName"] = databaseName,
        ["networkName"] = networkName,
        ["count"] = adding.Count,
        ["skipped"] = clash.Count > 0 ? clash.Select(point => point.Name).ToList() : null,
        ["control"] = control,
        ["fileUnit"] = unit,
        ["databaseUnit"] = Named(DistanceUnits, (int)project.GetProjectSettings().DistanceUnit),
        ["first"] = adding.Take(5).Select(item => new Dictionary<string, object?>
        {
          ["number"] = item.Number,
          ["easting"] = Math.Round(item.Point.Easting * units.PerMetre, 4),
          ["northing"] = Math.Round(item.Point.Northing * units.PerMetre, 4),
          ["elevation"] = item.Point.Elevation is { } height ? Math.Round(height * units.PerMetre, 4) : null,
          ["description"] = item.Point.Description,
        }).ToList(),
        ["note"] = "Only the file's points: its setups, observations and figures weren't read (Import Survey Data in the Survey tab does those).",
        ["undo"] = dryRun ? null : DiskNote,
      };
    }

    return dryRun
      ? OnComRead(() => WithNetwork(databaseName, networkName, false, (project, network) => (object?)Work(project, network)))
      : OnCom(() => WithNetwork(databaseName, networkName, true, (project, network) => (object?)Work(project, network)));
  }

  // -------------------------------------------------------------------------
  // Figures
  // -------------------------------------------------------------------------

  /// <summary><c>listSurveyFigures</c>: reads <c>databaseName</c> (optional; every database when absent). Each
  /// figure's summary (no vertices). Read-only. CIVIL3D.OBJECT_NOT_FOUND for an unknown database.</summary>
  public static Task<object?> ListSurveyFiguresAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetOptionalString(parameters, "databaseName");

    return OnComRead(() =>
    {
      var names = new List<string>();
      foreach (var project in SurveyCom.Items(SurveyCom.Document().Projects))
      {
        names.Add((string)project.Name);
      }

      if (databaseName != null && !names.Contains(databaseName, StringComparer.OrdinalIgnoreCase))
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Survey database '{databaseName}' was not found in the survey working folder.");
      }

      var figures = new List<object?>();
      var skipped = new List<string>();
      foreach (var name in names.Where(name => databaseName == null || string.Equals(name, databaseName, StringComparison.OrdinalIgnoreCase)))
      {
        try
        {
          SurveyCom.WithDatabase<object?>(name, false, project =>
          {
            var units = (Units)Units.Of(project);
            foreach (var figure in SurveyCom.Items(project.Figures))
            {
              figures.Add(DescribeFigure(figure, name, units, false));
            }

            return null;
          });
        }
        catch (Exception exception) when (databaseName == null && CannotOpen(exception))
        {
          // Searching every database: one Civil 3D won't open next to the one the user has open is skipped and named,
          // instead of failing the whole list (plugin audit 2026-12-10).
          skipped.Add(name);
        }
      }

      return new Dictionary<string, object?>
      {
        ["figureCount"] = figures.Count,
        ["figures"] = figures,
        ["skippedDatabases"] = skipped.Count > 0 ? skipped : null,
        ["note"] = skipped.Count > 0 ? "Some survey databases couldn't be opened (another one is open in Civil 3D, or someone else has them open), so their figures may be missing here." : null,
      };
    });
  }

  /// <summary><c>getSurveyFigure</c>: reads <c>name</c> (required) and <c>databaseName</c> (optional; searches every
  /// database, first match wins). The figure with its vertices and point numbers. Read-only.
  /// CIVIL3D.OBJECT_NOT_FOUND when no database has it.</summary>
  public static Task<object?> GetSurveyFigureAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var databaseName = PluginRuntime.GetOptionalString(parameters, "databaseName");

    return OnComRead(() =>
    {
      var names = new List<string>();
      foreach (var project in SurveyCom.Items(SurveyCom.Document().Projects))
      {
        names.Add((string)project.Name);
      }

      foreach (var candidate in names.Where(item => databaseName == null || string.Equals(item, databaseName, StringComparison.OrdinalIgnoreCase)))
      {
        object? answer;
        try
        {
          answer = SurveyCom.WithDatabase<object?>(candidate, false, project =>
          {
            var figure = SurveyCom.Find(project.Figures, name);
            return figure == null ? null : (object?)DescribeFigure(figure, candidate, (Units)Units.Of(project), true);
          });
        }
        catch (Exception exception) when (databaseName == null && CannotOpen(exception))
        {
          // Searching every database: go on to the next (it failed even when the figure was in the open one).
          continue;
        }

        if (answer != null) return answer;
      }

      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Survey figure '{name}' not found.");
    });
  }

  /// <summary>Whether a survey database just couldn't be opened: another one is open here (CONFLICT), or Civil 3D's COM
  /// refused it, as it does one locked by someone else. That failed the whole search (audit 2026-12-22).</summary>
  private static bool CannotOpen(Exception exception) =>
    exception is System.Runtime.InteropServices.COMException or JsonRpcDispatchException { Code: "CIVIL3D.CONFLICT" };

  /// <summary>A figure's summary (name, counts, closed/breakline/lot-line flags, layer, style); with
  /// <paramref name="withNodes"/> also its vertices (database units) and point numbers.</summary>
  private static Dictionary<string, object?> DescribeFigure(dynamic figure, string databaseName, Units units, bool withNodes)
  {
    var description = new Dictionary<string, object?>
    {
      ["name"] = (string)figure.Name,
      ["databaseName"] = databaseName,
      ["vertexCount"] = (int)figure.FigureNodes.Count,
      ["pointCount"] = (int)figure.PointCount,
      ["isClosed"] = (bool)figure.IsClosed,
      ["isBreakline"] = (bool)figure.IsBreakline,
      ["isLotLine"] = (bool)figure.IsLotLine,
      ["layer"] = (string)figure.Layer,
      ["style"] = (string)figure.Style,
    };

    if (withNodes)
    {
      var vertices = new List<object?>();
      foreach (var node in SurveyCom.Items(figure.FigureNodes))
      {
        vertices.Add(new Dictionary<string, object?>
        {
          ["x"] = units.Length(() => (double)node.X),
          ["y"] = units.Length(() => (double)node.Y),
          ["z"] = units.Length(() => (double)node.Z),
          ["bulge"] = (double)node.Bulge,
          ["point"] = (int)node.Point0,
        });
      }

      description["vertices"] = vertices;
      description["pointNumbers"] = SurveyCom.Numbers((object?)figure.AccumulatePointNumbers());
    }

    return description;
  }

  /// <summary><c>createSurveyFigure</c>: reads <c>databaseName</c>, <c>figureName</c> (required), <c>pointNumbers</c>
  /// (array, at least two, all already in the database), <c>closed</c>, <c>figureStyle</c>, <c>layer</c>. Creates the
  /// figure through those points in the survey database (not the drawing); on a COM failure the half-made figure is
  /// removed. CIVIL3D.INVALID_INPUT (too few points, name in use, unknown points), CIVIL3D.API_ERROR.</summary>
  public static Task<object?> CreateSurveyFigureAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var figureName = PluginRuntime.GetRequiredString(parameters, "figureName");
    var closed = PluginRuntime.GetOptionalBool(parameters, "closed") ?? false;
    var style = PluginRuntime.GetOptionalString(parameters, "figureStyle");
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");
    if (PluginRuntime.GetParameter(parameters, "pointNumbers") is not JsonArray items || items.Count < 2)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "pointNumbers needs at least two points.");
    }

    var numbers = items.Select(item => item!.GetValue<int>()).ToList();

    return OnCom(() => SurveyCom.WithDatabase<object?>(databaseName, true, project =>
    {
      var figures = project.Figures;
      if (SurveyCom.Find(figures, figureName) != null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Survey figure '{figureName}' already exists in '{databaseName}'.");
      }

      var known = SurveyCom.Numbers((object?)project.GetPointNumbers());
      var missing = numbers.Where(number => !known.Contains(number)).ToList();
      if (missing.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Point(s) {string.Join(", ", missing)} are not in '{databaseName}'.");
      }

      var figure = figures.Create(figureName);
      try
      {
        foreach (var number in numbers)
        {
          var point = project.GetPointByNumber(number);
          figure.AddLineByPoint((double)point.Easting, (double)point.Northing, number);
        }

        if (closed) figure.IsClosed = true;
        if (layer != null) figure.Layer = layer;
        if (style != null) figure.Style = style;
        figure.Save();
      }
      catch (COMException)
      {
        // Half a figure is worse than none.
        figures.Remove(figureName);
        throw;
      }

      var answer = DescribeFigure(figure, databaseName, (Units)Units.Of(project), true);
      answer["status"] = "created";
      answer["undo"] = DiskNote;
      return answer;
    }));
  }

  // -------------------------------------------------------------------------
  // Drawing
  // -------------------------------------------------------------------------

  /// <summary><c>addSurveyToDrawing</c>: inserts a figure or a network into the active drawing as one undo step (COM
  /// undo marks around AddToDrawing). Reads <c>databaseName</c> (required) and exactly one of <c>figureName</c> /
  /// <c>networkName</c>. Changes the drawing; returns the new object's handle. CIVIL3D.INVALID_INPUT (neither or both
  /// names), CIVIL3D.OBJECT_NOT_FOUND. First asks the user in Civil 3D (PointCreationGate), as the data brings points
  /// in: CIVIL3D.USER_DECLINED / POINT_CREATION_OFF and nothing changes when not allowed.</summary>
  public static async Task<object?> AddSurveyToDrawingAsync(JsonObject? parameters)
  {
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    var figureName = PluginRuntime.GetOptionalString(parameters, "figureName");
    var networkName = PluginRuntime.GetOptionalString(parameters, "networkName");
    if ((figureName == null) == (networkName == null))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give either figureName or networkName.");
    }

    // 2026-12-03 review: inserting survey data puts its points into the drawing as COGO points, which went in
    // without the "Allow points?" question every other way of making points asks. Asked before anything changes.
    await PointCreationGate.RequireAsync(figureName != null
      ? $"the survey figure '{figureName}' from survey database '{databaseName}', inserted into the drawing with its points (civil3d_survey add_to_drawing)."
      : $"the survey network '{networkName}' from survey database '{databaseName}', inserted into the drawing with its survey points (civil3d_survey add_to_drawing).");

    return await OnCom(() => SurveyCom.WithDatabase<object?>(databaseName, false, project =>
    {
      var collection = figureName != null ? project.Figures : project.Networks;
      var name = figureName ?? networkName!;
      var item = SurveyCom.Find(collection, name)
        ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"'{name}' not found in '{databaseName}'.");

      dynamic document = SurveyCom.Document();
      document.StartUndoMark();
      try
      {
        var id = new ObjectId(new IntPtr((long)item.AddToDrawing(document.Database)));
        return new Dictionary<string, object?>
        {
          ["status"] = "added",
          ["databaseName"] = databaseName,
          ["name"] = name,
          ["handle"] = id.Handle.ToString(),
        };
      }
      finally
      {
        document.EndUndoMark();
      }
    }));
  }

  /// <summary><c>importSurveyLandXml</c>: checks <c>filePath</c> (through FileBoundary.ResolveImportPath, .xml or
  /// .landxml; CIVIL3D.PATH_NOT_ALLOWED etc.) and <c>databaseName</c>, then always throws CIVIL3D.API_ERROR: the COM
  /// API has no LandXML import, so the user uses Import Survey Data. Imports nothing.</summary>
  public static Task<object?> ImportSurveyLandXmlAsync(JsonObject? parameters)
  {
    var filePath = FileBoundary.ResolveImportPath(
      PluginRuntime.GetRequiredString(parameters, "filePath"),
      ".xml", ".landxml");
    var databaseName = PluginRuntime.GetRequiredString(parameters, "databaseName");
    throw new JsonRpcDispatchException(
      "CIVIL3D.API_ERROR",
      $"Civil 3D's survey interface has no LandXML import. '{filePath}' was not imported into '{databaseName}'; use Import Survey Data in the Survey tab.");
  }

  // -------------------------------------------------------------------------
  // Helpers
  // -------------------------------------------------------------------------

  /// <summary>Opens the database and finds the network; CIVIL3D.OBJECT_NOT_FOUND when either is missing.</summary>
  private static T WithNetwork<T>(string databaseName, string networkName, bool forWrite, Func<dynamic, dynamic, T> action)
  {
    return SurveyCom.WithDatabase<T>(databaseName, forWrite, project =>
    {
      var network = SurveyCom.Find(project.Networks, networkName)
        ?? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Survey network '{networkName}' not found in '{databaseName}'.");
      return action(project, network);
    });
  }

  /// <summary>Survey calls that change something (a survey database, or the drawing for addSurveyToDrawing), with what
  /// COM raises turned into an answer the AI can read. Runs through CivilExecution.WithDocumentLockAsync (host gate,
  /// command context, lock, no transaction); see <see cref="RunCom"/> for the errors.</summary>
  private static Task<object?> OnCom(Func<object?> action)
  {
    return CivilExecution.WithDocumentLockAsync<object?>((_, _) => RunCom(action));
  }

  /// <summary>Survey calls that only read (lists and gets: databases opened read-only, nothing saved). Runs through
  /// CivilExecution.OnActiveDocumentAsync, the read path (host gate, main thread, the verified drawing) with no lock,
  /// no command context and no transaction, since COM opens what it reads itself: no undo step, as for any read.</summary>
  private static Task<object?> OnComRead(Func<object?> action)
  {
    return CivilExecution.OnActiveDocumentAsync<object?>(_ => RunCom(action));
  }

  /// <summary>Runs a survey COM call: COM and late-binding errors become CIVIL3D.API_ERROR; COM objects are released
  /// after every call.</summary>
  private static object? RunCom(Func<object?> action)
  {
    try
    {
      return action();
    }
    catch (COMException exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D's survey interface refused: {exception.Message}");
    }
    catch (RuntimeBinderException exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D's survey interface has no such member: {exception.Message}");
    }
    finally
    {
      SurveyCom.ReleaseObjects();
    }
  }

  /// <summary>The name for a COM enum value, or the number when it has none.</summary>
  private static string Named(string[] names, int value) => value >= 0 && value < names.Length ? names[value] : value.ToString();
}
