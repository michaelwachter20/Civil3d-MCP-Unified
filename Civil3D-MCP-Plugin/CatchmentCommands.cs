// Catchments and catchment groups: list, inspect, edit hydrology properties, copy to another group, flow path and
// boundary geometry. JSON-RPC methods (CommandDispatcher): listCatchmentGroups, getCatchmentGroup, listCatchments,
// getCatchmentProperties, setCatchmentProperties, copyCatchmentToGroup, getCatchmentFlowPath, getCatchmentBoundary.
// Called by src/tools/domains/hydrologyDomain.ts (civil3d_hydrology catchment actions).
// Reads use CivilExecution.ReadAsync; setCatchmentProperties and copyCatchmentToGroup use WriteAsync (one undo step).
// Everything is typed: CivilDocument.GetCatchmentGroups, CatchmentGroup.GetAllCatchmentIds and the Catchment
// properties are public in 2027 (they went late-bound through Civil3DCompatibility until 2026-12-11, for releases this
// plugin no longer loads in). Properties Civil 3D can't answer come back as null rather than failing. No file access.
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;

namespace Civil3DMcpPlugin;

/// <summary>
/// Backend commands for Civil 3D catchment management.
/// Uses the typed Catchment, CatchmentGroup and CivilDocument.GetCatchmentGroups members from AeccDbMgd.dll.
/// A catchment is found by <c>catchmentName</c> in any group, or in <c>groupName</c> when given; a name used in more
/// than one group without <c>groupName</c> is CIVIL3D.INVALID_INPUT (<see cref="FindCatchmentByName"/>).
/// </summary>
public static class CatchmentCommands
{
  // ──────────────────────────────────────────────
  //  List Catchment Groups
  // ──────────────────────────────────────────────
  /// <summary>
  /// listCatchmentGroups: every catchment group with handle and the names of its catchments, plus
  /// <c>totalGroups</c>. Read only; no parameters.
  /// </summary>
  public static Task<object?> ListCatchmentGroupsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groupIds = GetCatchmentGroupIds(civilDoc, database);
      var groups = new List<Dictionary<string, object?>>();

      foreach (var groupId in groupIds)
      {
        var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
        if (groupObj == null) continue;

        var name = CivilObjectUtils.GetName(groupObj) ?? "(unnamed)";
        var handle = CivilObjectUtils.GetHandle(groupObj);

        // Enumerate catchments in this group
        var catchmentIds = GetCatchmentIdsInGroup(groupObj);
        var catchmentNames = new List<string>();
        foreach (var cId in catchmentIds)
        {
          var cObj = transaction.GetObject(cId, OpenMode.ForRead);
          var cName = CivilObjectUtils.GetName(cObj);
          if (cName != null) catchmentNames.Add(cName);
        }

        groups.Add(new Dictionary<string, object?>
        {
          ["name"] = name,
          ["handle"] = handle,
          ["catchmentCount"] = catchmentNames.Count,
          ["catchmentNames"] = catchmentNames,
        });
      }

      return new Dictionary<string, object?>
      {
        ["groups"] = groups,
        ["totalGroups"] = groups.Count,
      };
    });
  }

  // ──────────────────────────────────────────────
  //  Get Catchment Group (detailed)
  // ──────────────────────────────────────────────
  /// <summary>
  /// getCatchmentGroup: group <c>groupName</c> (required) with a summary of each catchment (area, perimeter, runoff
  /// coefficient, curve number, Tc, reference surface). Read only. CIVIL3D.OBJECT_NOT_FOUND for an unknown group.
  /// </summary>
  public static Task<object?> GetCatchmentGroupAsync(JsonObject? parameters)
  {
    var groupName = PluginRuntime.GetRequiredString(parameters, "groupName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groupId = FindCatchmentGroupByName(civilDoc, database, transaction, groupName);
      var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
      var catchmentIds = GetCatchmentIdsInGroup(groupObj);

      var catchments = new List<Dictionary<string, object?>>();
      foreach (var cId in catchmentIds)
      {
        var catchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, cId, OpenMode.ForRead);
        catchments.Add(ToCatchmentSummary(catchment));
      }

      return new Dictionary<string, object?>
      {
        ["groupName"] = CivilObjectUtils.GetName(groupObj),
        ["handle"] = CivilObjectUtils.GetHandle(groupObj!),
        ["catchments"] = catchments,
        ["catchmentCount"] = catchments.Count,
      };
    });
  }

  // ──────────────────────────────────────────────
  //  List All Catchments (across all groups)
  // ──────────────────────────────────────────────
  /// <summary>listCatchments: a summary of every catchment in every group, each with its <c>groupName</c>. Read only; no parameters.</summary>
  public static Task<object?> ListCatchmentsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var groupIds = GetCatchmentGroupIds(civilDoc, database);
      var allCatchments = new List<Dictionary<string, object?>>();

      foreach (var groupId in groupIds)
      {
        var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
        var groupName = CivilObjectUtils.GetName(groupObj) ?? "(unnamed)";
        var catchmentIds = GetCatchmentIdsInGroup(groupObj);

        foreach (var cId in catchmentIds)
        {
          var catchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, cId, OpenMode.ForRead);
          var summary = ToCatchmentSummary(catchment);
          summary["groupName"] = groupName;
          allCatchments.Add(summary);
        }
      }

      return new Dictionary<string, object?>
      {
        ["catchments"] = allCatchments,
        ["totalCatchments"] = allCatchments.Count,
      };
    });
  }

  // ──────────────────────────────────────────────
  //  Get Catchment Properties (detailed)
  // ──────────────────────────────────────────────
  /// <summary>
  /// getCatchmentProperties: the full detail of catchment <c>catchmentName</c> (required): summary plus description,
  /// Manning's n, impervious areas, soil group, discharge and most distant points, containing group and more. Read
  /// only. CIVIL3D.OBJECT_NOT_FOUND for an unknown catchment.
  /// </summary>
  public static Task<object?> GetCatchmentPropertiesAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead, PluginRuntime.GetOptionalString(parameters, "groupName"));
      return ToCatchmentDetail(catchment, transaction);
    });
  }

  // ──────────────────────────────────────────────
  //  Set Catchment Properties (edit)
  // ──────────────────────────────────────────────
  /// <summary>
  /// setCatchmentProperties: changes catchment <c>catchmentName</c> (required). Optional <c>runoffCoefficient</c>,
  /// <c>manningsCoefficient</c>, <c>curveNumber</c> (rounded to an integer), <c>description</c>, <c>newName</c>; at
  /// least one is needed. Changes the drawing. Returns the list of <c>changes</c>, <c>notChanged</c> (what Civil 3D
  /// refused or didn't keep, with its reason) and the updated summary. Manning's n and the curve number
  /// (Catchment.ManningsCoefficient, Catchment.CurveNumber) are read back, so they are listed as changed only when the
  /// new value is really there. CIVIL3D.INVALID_INPUT when nothing
  /// is given, CIVIL3D.API_ERROR when nothing asked for could be set, CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// catchment.
  /// </summary>
  public static Task<object?> SetCatchmentPropertiesAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    // Optional editable properties
    var runoffCoefficient = PluginRuntime.GetOptionalDouble(parameters, "runoffCoefficient");
    var manningsCoefficient = PluginRuntime.GetOptionalDouble(parameters, "manningsCoefficient");
    var curveNumber = PluginRuntime.GetOptionalDouble(parameters, "curveNumber");
    var description = PluginRuntime.GetOptionalString(parameters, "description");
    var newName = PluginRuntime.GetOptionalString(parameters, "newName");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForWrite, PluginRuntime.GetOptionalString(parameters, "groupName"));
      var changes = new List<string>();
      var notChanged = new List<string>();

      if (runoffCoefficient.HasValue)
      {
        catchment.RunoffCoefficient = runoffCoefficient.Value;
        changes.Add($"RunoffCoefficient={runoffCoefficient.Value}");
      }

      // Manning's n and the curve number are listed as changed only when the value reads back; a refusal says why.
      if (manningsCoefficient.HasValue)
      {
        var value = manningsCoefficient.Value;
#pragma warning disable CS0618 // Obsolete with no catchment-level replacement (SWMM has pervious/impervious n, flow
        // segments ManningRoughness); it still sets and reads back (checked live 2026-12-11).
        if (TrySet(() => catchment.ManningsCoefficient = value, () => catchment.ManningsCoefficient, value) is { } refused)
#pragma warning restore CS0618
          notChanged.Add($"manningsCoefficient: {refused}");
        else
          changes.Add($"ManningsCoefficient={value}");
      }

      if (curveNumber.HasValue)
      {
        var rounded = Math.Round(curveNumber.Value);
        if (SetCurveNumber(catchment, rounded) is { } refused)
          notChanged.Add($"curveNumber: {refused}");
        else
          changes.Add($"CurveNumber={rounded} ({catchment.RunoffMethod} runoff)");
      }

      if (!string.IsNullOrWhiteSpace(description))
      {
        catchment.Description = description;
        changes.Add($"Description={description}");
      }

      if (!string.IsNullOrWhiteSpace(newName))
      {
        catchment.Name = newName;
        changes.Add($"Name={newName}");
      }

      if (changes.Count == 0 && notChanged.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Nothing was changed: {string.Join(" ", notChanged)}");
      }

      if (changes.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          "setCatchmentProperties requires at least one property to change (runoffCoefficient, manningsCoefficient, curveNumber, description, newName).");
      }

      return new Dictionary<string, object?>
      {
        ["catchmentName"] = catchment.Name,
        ["handle"] = CivilObjectUtils.GetHandle(catchment),
        ["changes"] = changes,
        ["notChanged"] = notChanged,
        ["updatedProperties"] = ToCatchmentSummary(catchment),
      };
    });
  }

  // ──────────────────────────────────────────────
  //  Copy Catchment To Group
  // ──────────────────────────────────────────────
  /// <summary>
  /// copyCatchmentToGroup: copies catchment <c>catchmentName</c> into group <c>targetGroupName</c> (both required) with
  /// Catchment.CreateCopy. Changes the drawing. Returns the new catchment's name and handle. CIVIL3D.OBJECT_NOT_FOUND
  /// for an unknown catchment or group.
  /// </summary>
  public static Task<object?> CopyCatchmentToGroupAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");
    var targetGroupName = PluginRuntime.GetRequiredString(parameters, "targetGroupName");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead, PluginRuntime.GetOptionalString(parameters, "groupName"));
      var targetGroupId = FindCatchmentGroupByName(civilDoc, database, transaction, targetGroupName);

      // Catchment.CreateCopy is a static method: Catchment.CreateCopy(ObjectId catchmentId, ObjectId groupId)
      var newCatchmentId = Catchment.CreateCopy(catchment.ObjectId, targetGroupId);
      var newCatchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, newCatchmentId, OpenMode.ForRead);

      return new Dictionary<string, object?>
      {
        ["sourceCatchment"] = catchmentName,
        ["targetGroup"] = targetGroupName,
        ["newCatchmentName"] = newCatchment.Name,
        ["newCatchmentHandle"] = CivilObjectUtils.GetHandle(newCatchment),
      };
    });
  }

  // ──────────────────────────────────────────────
  //  Get Catchment Flow Path
  // ──────────────────────────────────────────────
  /// <summary>
  /// getCatchmentFlowPath: the flow path of catchment <c>catchmentName</c> (required): length, 3D points and segments
  /// (type, length, slope, travel time when computed). A catchment without a flow path answers
  /// <c>hasFlowPath</c> false instead of failing. Read only. CIVIL3D.OBJECT_NOT_FOUND for an unknown catchment.
  /// </summary>
  public static Task<object?> GetCatchmentFlowPathAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead, PluginRuntime.GetOptionalString(parameters, "groupName"));

      List<Dictionary<string, double>> points;
      List<Dictionary<string, object?>> segments;
      double length;
      try
      {
        var flowPath = catchment.FlowPath;
        length = catchment.FlowPathLength;
        points = flowPath.GetPath().Cast<Point3d>()
          .Select(point => new Dictionary<string, double> { ["x"] = point.X, ["y"] = point.Y, ["z"] = point.Z })
          .ToList();
        try { segments = FlowSegments(flowPath); }
        catch (MissingMethodException) { segments = OlderFlowSegments(flowPath); }
      }
      catch (Autodesk.Civil.CivilException)
      {
        // A catchment with no flow path hands back an object that throws when it's read.
        return new Dictionary<string, object?>
        {
          ["catchmentName"] = catchmentName,
          ["hasFlowPath"] = false,
          ["pointCount"] = 0,
          ["points"] = new List<object>(),
          ["segments"] = new List<object>(),
        };
      }

      return new Dictionary<string, object?>
      {
        ["catchmentName"] = catchmentName,
        ["hasFlowPath"] = points.Count > 0,
        ["length"] = length,
        ["pointCount"] = points.Count,
        ["points"] = points,
        ["segments"] = segments,
      };
    });
  }

  // Civil 3D 2027 without its updates (Autodesk's 13.9.628 package) has no FlowPath.GetFlowSegments and no runoff data on
  // a catchment. .NET looks a method's calls up when the method first runs, so each such call sits in a method of its own
  // that is never folded into its caller, and the caller catches MissingMethodException (found 2026-12-31 by compiling
  // against that package).

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static List<Dictionary<string, object?>> FlowSegments(FlowPath flowPath) => flowPath.GetFlowSegments()
    .Select(segment => new Dictionary<string, object?>
    {
      ["index"] = segment.Index,
      ["type"] = segment.GetType().Name,
      ["length"] = segment.Length,
      ["slope"] = segment.Slope,
      ["travelTime"] = segment.IsTravelTimeCalculated ? segment.TravelTime : null,
    })
    .ToList();

  /// <summary>The same segments through the member every 2027 has.</summary>
  private static List<Dictionary<string, object?>> OlderFlowSegments(FlowPath flowPath) =>
#pragma warning disable CS0618 // replaced by GetFlowSegments in the 2027 update, which this is the fallback for
    Enumerable.Range(0, flowPath.FlowSegmentCount).Select(flowPath.GetFlowSegmentAt).Select(segment => new Dictionary<string, object?>
    {
      ["index"] = segment.Index,
      ["type"] = segment.FlowType.ToString(),
      ["length"] = segment.Length,
      ["slope"] = segment.Slope,
      ["travelTime"] = segment.IsTravelTimeCalculated ? segment.TravelTime : null,
    }).ToList();
#pragma warning restore CS0618

  // ──────────────────────────────────────────────
  //  Get Catchment Boundary
  // ──────────────────────────────────────────────
  /// <summary>
  /// getCatchmentBoundary: the 2D and 3D boundary vertices of catchment <c>catchmentName</c> (required); a boundary
  /// Civil 3D can't give comes back empty. Read only. CIVIL3D.OBJECT_NOT_FOUND for an unknown catchment.
  /// </summary>
  public static Task<object?> GetCatchmentBoundaryAsync(JsonObject? parameters)
  {
    var catchmentName = PluginRuntime.GetRequiredString(parameters, "catchmentName");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var catchment = FindCatchmentByName(civilDoc, database, transaction, catchmentName, OpenMode.ForRead, PluginRuntime.GetOptionalString(parameters, "groupName"));

      var points2d = new List<Dictionary<string, double>>();
      try
      {
        var boundary2d = catchment.BoundaryPolyline2d;
        if (boundary2d != null)
        {
          foreach (Point2d pt in boundary2d)
          {
            points2d.Add(new Dictionary<string, double>
            {
              ["x"] = pt.X,
              ["y"] = pt.Y,
            });
          }
        }
      }
      catch
      {
        // Boundary extraction failed
      }

      var points3d = new List<Dictionary<string, double>>();
      try
      {
        var boundary3d = catchment.BoundaryPolyline3d;
        if (boundary3d != null)
        {
          foreach (Point3d pt in boundary3d)
          {
            points3d.Add(new Dictionary<string, double>
            {
              ["x"] = pt.X,
              ["y"] = pt.Y,
              ["z"] = pt.Z,
            });
          }
        }
      }
      catch
      {
        // 3D boundary extraction failed
      }

      return new Dictionary<string, object?>
      {
        ["catchmentName"] = catchmentName,
        ["boundary2dPointCount"] = points2d.Count,
        ["boundary2dPoints"] = points2d,
        ["boundary3dPointCount"] = points3d.Count,
        ["boundary3dPoints"] = points3d,
      };
    });
  }

  // ──────────────────────────────────────────────
  //  Helpers
  // ──────────────────────────────────────────────

  /// <summary>The ids of the drawing's catchment groups (CivilDocument.GetCatchmentGroups).</summary>
  private static List<ObjectId> GetCatchmentGroupIds(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database)
  {
    var ids = new List<ObjectId>();
    foreach (ObjectId id in civilDoc.GetCatchmentGroups())
    {
      ids.Add(id);
    }

    return ids;
  }

  /// <summary>The ids of the catchments in a group (CatchmentGroup.GetAllCatchmentIds); empty for anything else.</summary>
  private static List<ObjectId> GetCatchmentIdsInGroup(AcDbObject? groupObj)
  {
    var ids = new List<ObjectId>();
    if (groupObj is not CatchmentGroup group) return ids;
    foreach (ObjectId id in group.GetAllCatchmentIds())
    {
      ids.Add(id);
    }

    return ids;
  }

  /// <summary>The catchment group named <paramref name="name"/> (case-insensitive). CIVIL3D.OBJECT_NOT_FOUND when there is none.</summary>
  private static ObjectId FindCatchmentGroupByName(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction, string name)
  {
    var groupIds = GetCatchmentGroupIds(civilDoc, database);
    foreach (var gId in groupIds)
    {
      var groupObj = transaction.GetObject(gId, OpenMode.ForRead);
      var gName = CivilObjectUtils.GetName(groupObj);
      if (string.Equals(gName, name, StringComparison.OrdinalIgnoreCase))
      {
        return gId;
      }
    }

    throw LookupUtils.NotFound("Catchment group", name, LookupUtils.NamesOf(transaction, groupIds));
  }

  /// <summary>
  /// The catchment named <paramref name="name"/> (case-insensitive), in group <paramref name="groupName"/> when
  /// given, else in any group, opened with <paramref name="openMode"/>. CIVIL3D.OBJECT_NOT_FOUND when there is none;
  /// CIVIL3D.INVALID_INPUT, naming the groups, when the name is in more than one group and no group is given
  /// (2026-12-03 review: names are unique only within a group, and the first group's was used).
  /// </summary>
  private static Catchment FindCatchmentByName(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Database database, Transaction transaction, string name, OpenMode openMode, string? groupName = null)
  {
    var matches = new List<(Catchment Catchment, string? Group)>();
    var groupIds = GetCatchmentGroupIds(civilDoc, database);
    foreach (var gId in groupIds)
    {
      var groupObj = transaction.GetObject(gId, OpenMode.ForRead);
      var group = CivilObjectUtils.GetName(groupObj);
      if (!string.IsNullOrWhiteSpace(groupName) && !string.Equals(group, groupName, StringComparison.OrdinalIgnoreCase)) continue;
      var catchmentIds = GetCatchmentIdsInGroup(groupObj);

      foreach (var cId in catchmentIds)
      {
        // 2026-12-03 review: search with each catchment open for read, upgrade only the match.
        var catchment = CivilObjectUtils.GetRequiredObject<Catchment>(transaction, cId, OpenMode.ForRead);
        if (string.Equals(catchment.Name, name, StringComparison.OrdinalIgnoreCase))
        {
          matches.Add((catchment, group));
        }
      }
    }

    if (matches.Count > 1)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Catchment '{name}' is in more than one group ({string.Join(", ", matches.Select(match => match.Group ?? "?"))}). Send groupName to say which. Nothing was changed.");
    }

    if (matches.Count == 1)
    {
      if (openMode == OpenMode.ForWrite) matches[0].Catchment.UpgradeOpen();
      return matches[0].Catchment;
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
      string.IsNullOrWhiteSpace(groupName) ? $"Catchment '{name}' was not found in any group." : $"Catchment '{name}' was not found in group '{groupName}'.");
  }

  /// <summary>A catchment's short answer shape; each value is null when Civil 3D can't give it.</summary>
  private static Dictionary<string, object?> ToCatchmentSummary(Catchment catchment)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = catchment.Name,
      ["handle"] = CivilObjectUtils.GetHandle(catchment),
      ["area2d"] = SafeGet(() => catchment.Area2d),
      ["perimeter2d"] = SafeGet(() => catchment.Perimeter2d),
      ["runoffCoefficient"] = SafeGet(() => catchment.RunoffCoefficient),
      // The curve number of the catchment's runoff method; null for a method without one (rational, TOC).
      ["curveNumber"] = CurveNumberOf(catchment),
      ["runoffMethod"] = SafeGetStr(() => catchment.RunoffMethod.ToString()),
      ["timeOfConcentration"] = SafeGet(() => catchment.TimeOfConcentration),
      ["referenceSurfaceName"] = SafeGetStr(() => catchment.ReferenceSurfaceName),
    };
  }

  /// <summary>The summary plus every detail property, each read through its typed member.</summary>
  private static Dictionary<string, object?> ToCatchmentDetail(Catchment catchment, Transaction transaction)
  {
    var detail = ToCatchmentSummary(catchment);

    // Additional detailed properties
    detail["description"] = SafeGetStr(() => catchment.Description);
    detail["imperviousArea"] = SafeGet(() => catchment.ImperviousArea);
#pragma warning disable CS0618 // Obsolete in 2027 with no replacement on the catchment; still read so the answer keeps them.
    detail["manningsCoefficient"] = SafeGet(() => catchment.ManningsCoefficient);
    detail["unconnectedImperviousArea"] = SafeGet(() => catchment.UnconnectedImperviousArea);
    detail["hydrologicalSoilGroup"] = SafeGetStr(() => catchment.HydrologicalSoilGroup.ToString());
    detail["antecedentWetness"] = SafeGetStr(() => catchment.AntecedentWetness.ToString());
#pragma warning restore CS0618
    // Kept under its old key; FlowPathLength is what Civil 3D 2027 names as its replacement.
    detail["hydrologicallyMostDistantLength"] = SafeGet(() => catchment.FlowPathLength);
    detail["exclusionary"] = SafeGet(() => catchment.Exclusionary);
    detail["referencePipeNetworkName"] = SafeGetStr(() => catchment.ReferencePipeNetworkName);
    detail["referencePipeNetworkStructureName"] = NonEmpty(SafeGetStr(() => catchment.ReferenceDischargeObjectName));
    detail["timeOfConcentrationCalculationMethod"] = SafeGetStr(() => catchment.TimeOfConcentrationCalculationMethod.ToString());

    // Discharge point
    try
    {
      var dp = catchment.DischargePoint;
      detail["dischargePoint"] = new Dictionary<string, double>
      {
        ["x"] = dp.X,
        ["y"] = dp.Y,
        ["z"] = dp.Z,
      };
    }
    catch
    {
      detail["dischargePoint"] = null;
    }

    // Hydrologically most distant point
    try
    {
      var hmdp = catchment.HydrologicallyMostDistantPoint;
      detail["hydrologicallyMostDistantPoint"] = new Dictionary<string, double>
      {
        ["x"] = hmdp.X,
        ["y"] = hmdp.Y,
        ["z"] = hmdp.Z,
      };
    }
    catch
    {
      detail["hydrologicallyMostDistantPoint"] = null;
    }

    // Containing group name
    try
    {
      var groupId = catchment.ContainingGroupId;
      if (!groupId.IsNull)
      {
        var groupObj = transaction.GetObject(groupId, OpenMode.ForRead);
        detail["containingGroupName"] = CivilObjectUtils.GetName(groupObj);
      }
    }
    catch
    {
      detail["containingGroupName"] = null;
    }

    return detail;
  }

  private static double? SafeGet(Func<double> getter)
  {
    try { return getter(); }
    catch { return null; }
  }

  private static bool? SafeGet(Func<bool> getter)
  {
    try { return getter(); }
    catch { return null; }
  }

  private static string? SafeGetStr(Func<string?> getter)
  {
    try { return getter(); }
    catch { return null; }
  }

  private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

  /// <summary>
  /// The curve number of the catchment's runoff method: SCSRunoffData, SBUHRunoffData or SWMM's CurveNumberData
  /// CompositeCurveNumber. Null for a method without one (rational, modified rational, time of concentration) or SWMM
  /// with another infiltration method. The obsolete Catchment.CurveNumber is a separate stored value that runoff
  /// doesn't use (checked live 2026-12-11: setting it left the SCS curve number as it was), so it isn't read.
  /// </summary>
  private static double? CurveNumberOf(Catchment catchment)
  {
    try { return ReadCurveNumber(catchment); }
    catch (Exception) { return null; }
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static double? ReadCurveNumber(Catchment catchment) => catchment.RunoffMethod switch
  {
    RunoffMethod.SoilConservationService => catchment.SCSRunoffData?.CompositeCurveNumber,
    RunoffMethod.SantaBarbaraUrbanHydrograph => catchment.SBUHRunoffData?.CompositeCurveNumber,
    RunoffMethod.SWMM => catchment.SWMMRunoffData?.CurveNumberData?.CompositeCurveNumber,
    _ => null,
  };

  /// <summary>
  /// Sets the curve number of the catchment's runoff method and reads it back; null when it took, else why not. The
  /// runoff method is never changed here: a method without a curve number is refused with what to change first.
  /// </summary>
  private static string? SetCurveNumber(Catchment catchment, double value)
  {
    try { return WriteCurveNumber(catchment, value); }
    catch (MissingMethodException) { return "this Civil 3D 2027 has no updates installed, and a catchment's curve number can be set only from the 2027.1 update on. Install the update, or set it in Civil 3D."; }
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static string? WriteCurveNumber(Catchment catchment, double value)
  {
    var method = catchment.RunoffMethod;
    switch (method)
    {
      case RunoffMethod.SoilConservationService when catchment.SCSRunoffData is { } scs:
        return TrySet(() => scs.CompositeCurveNumber = (int)value, () => scs.CompositeCurveNumber, value);
      case RunoffMethod.SantaBarbaraUrbanHydrograph when catchment.SBUHRunoffData is { } sbuh:
        return TrySet(() => sbuh.CompositeCurveNumber = (int)value, () => sbuh.CompositeCurveNumber, value);
      case RunoffMethod.SWMM when catchment.SWMMRunoffData?.CurveNumberData is { } swmm:
        return TrySet(() => swmm.CompositeCurveNumber = (int)value, () => swmm.CompositeCurveNumber, value);
      case RunoffMethod.SWMM:
        return "its SWMM runoff uses an infiltration method other than SCS curve number, so it has no curve number. Change its infiltration method in Civil 3D first.";
      default:
        return $"its runoff method ({method}) has no curve number (it uses the runoff coefficient). Change the runoff method to SCS, SBUH or SWMM in Civil 3D first.";
    }
  }

  /// <summary>
  /// Runs a typed set and reads the value back. Returns null when <paramref name="value"/> is now there, else why not
  /// (Civil 3D's message when it refused, or the value it kept), so the caller reports only real changes.
  /// </summary>
  private static string? TrySet(Action set, Func<double> read, double value)
  {
    try
    {
      set();
    }
    catch (Exception exception)
    {
      return $"Civil 3D refused it ({exception.Message}).";
    }

    double readBack;
    try
    {
      readBack = read();
    }
    catch (Exception exception)
    {
      return $"set, but it can't be read back ({exception.Message}).";
    }

    return Math.Abs(readBack - value) <= 1e-9 * Math.Max(1.0, Math.Abs(value))
      ? null
      : $"Civil 3D kept {readBack.ToString(System.Globalization.CultureInfo.InvariantCulture)}, not {value.ToString(System.Globalization.CultureInfo.InvariantCulture)}.";
  }
}
