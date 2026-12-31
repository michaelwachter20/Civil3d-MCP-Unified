// Grading criteria and feature lines; grading groups and gradings only as far as the API allows (a count).
// JSON-RPC methods (CommandDispatcher): listGradingGroups, getGradingGroup, createGradingGroup, deleteGradingGroup,
// getGradingGroupVolume, createSurfaceFromGradingGroup, listGradings, getGrading, createGrading, deleteGrading,
// listGradingCriteria, listFeatureLines, getFeatureLine, exportFeatureLineAsPolyline, createFeatureLine,
// setFeatureLineElevationsFromSurface. Called by
// src/tools/domains/gradingDomain.ts (civil3d_grading); WorkflowCommands' feature-line-to-grading workflow uses it too.
// Reads use CivilExecution.ReadAsync; createFeatureLine and exportFeatureLineAsPolyline use WriteAsync (one undo step).
// The nine grading-group/grading methods always throw CIVIL3D.API_ERROR without touching the drawing, because the
// API can't reach them. Feature lines are found in model space only. No file access; late-bound reads via CivilObjectUtils.
using System.Collections;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin;

/// <summary>
/// Handlers for Civil 3D Grading MCP tools.
///
/// Grading groups and gradings are out of reach: the .NET Grading class has no members, GradingGroup isn't public, a
/// Site has no way to them, and the COM interfaces have none either. The tools count what's in the drawing and say so,
/// because an empty list or "not found" would be false. Criteria and feature lines are ordinary objects.
/// </summary>
public static class GradingCommands
{
  /// <summary>The refusal every grading-group/grading method gives (also WorkflowCommands' feature-line-to-grading
  /// workflow). Checked against Civil 3D 2027: the .NET Grading class has no public members, there is no public
  /// GradingGroup type, Site has no grading access, and the COM land interop has only grading styles and settings.</summary>
  internal const string OutOfReach =
    "Civil 3D's API doesn't reach grading groups or gradings, in .NET or COM. Use the Grading Creation Tools. A group's surface is an ordinary surface, so the surface tools can read it and its volumes. Nothing was changed.";

  // -------------------------------------------------------------------------
  // listGradingGroups
  // -------------------------------------------------------------------------

  /// <summary>How many gradings are in model space; their groups can't be listed.</summary>
  public static Task<object?> ListGradingGroupsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var modelSpace = (BlockTableRecord)transaction.GetObject(CivilObjectUtils.GetModelSpaceBlockId(database, transaction), OpenMode.ForRead);
      var gradingClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Autodesk.Civil.DatabaseServices.Grading));
      var count = modelSpace.Cast<ObjectId>().Count(id => id.ObjectClass.IsDerivedFrom(gradingClass));

      return new Dictionary<string, object?>
      {
        ["groups"] = new List<object>(),
        ["gradingCount"] = count,
        ["note"] = "Civil 3D's API doesn't list grading groups, so this list is empty whether or not there are any: gradingCount is how many gradings the drawing has.",
      };
    });
  }

  // -------------------------------------------------------------------------
  // getGradingGroup
  // -------------------------------------------------------------------------

  /// <summary>getGradingGroup: not reachable through the API; always CIVIL3D.API_ERROR, nothing read or changed.</summary>
  public static Task<object?> GetGradingGroupAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // createGradingGroup
  // -------------------------------------------------------------------------

  /// <summary>createGradingGroup: not reachable through the API; always CIVIL3D.API_ERROR, nothing changed.</summary>
  public static Task<object?> CreateGradingGroupAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // deleteGradingGroup
  // -------------------------------------------------------------------------

  /// <summary>deleteGradingGroup: not reachable through the API; always CIVIL3D.API_ERROR, nothing changed.</summary>
  public static Task<object?> DeleteGradingGroupAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // getGradingGroupVolume
  // -------------------------------------------------------------------------

  /// <summary>getGradingGroupVolume: not reachable through the API (use the group's surface with the surface tools); always CIVIL3D.API_ERROR.</summary>
  public static Task<object?> GetGradingGroupVolumeAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // createSurfaceFromGradingGroup
  // -------------------------------------------------------------------------

  /// <summary>createSurfaceFromGradingGroup: not reachable through the API; always CIVIL3D.API_ERROR, nothing changed.</summary>
  public static Task<object?> CreateSurfaceFromGradingGroupAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // listGradings
  // -------------------------------------------------------------------------

  /// <summary>listGradings: not reachable through the API (listGradingGroups gives the count); always CIVIL3D.API_ERROR.</summary>
  public static Task<object?> ListGradingsAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // getGrading
  // -------------------------------------------------------------------------

  /// <summary>getGrading: not reachable through the API; always CIVIL3D.API_ERROR.</summary>
  public static Task<object?> GetGradingAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // createGrading
  // -------------------------------------------------------------------------

  /// <summary>createGrading: not reachable through the API; always CIVIL3D.API_ERROR, nothing changed.</summary>
  public static Task<object?> CreateGradingAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // deleteGrading
  // -------------------------------------------------------------------------

  /// <summary>deleteGrading: not reachable through the API; always CIVIL3D.API_ERROR, nothing changed.</summary>
  public static Task<object?> DeleteGradingAsync(JsonObject? parameters) => throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", OutOfReach);

  // -------------------------------------------------------------------------
  // listGradingCriteria
  // -------------------------------------------------------------------------

  /// <summary>listGradingCriteria: every grading criteria set's criteria (set name, name, handle, description). Read only; no parameters.</summary>
  public static Task<object?> ListGradingCriteriaAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var criteriaList = new List<Dictionary<string, object?>>();

      foreach (ObjectId setId in civilDoc.Styles.GradingCriteriaSets)
      {
        var setObj = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Styles.GradingCriteriaSet>(transaction, setId, OpenMode.ForRead);
        var setName = CivilObjectUtils.GetName(setObj) ?? string.Empty;

        foreach (ObjectId criteriaId in setObj.GradingCriteriaIds())
        {
          var criteriaObj = transaction.GetObject(criteriaId, OpenMode.ForRead);
          criteriaList.Add(new Dictionary<string, object?>
          {
            ["setName"] = setName,
            ["name"] = CivilObjectUtils.GetName(criteriaObj),
            ["handle"] = CivilObjectUtils.GetHandle(criteriaObj),
            ["description"] = CivilObjectUtils.GetStringProperty(criteriaObj, "Description"),
          });
        }
      }

      return new Dictionary<string, object?> { ["criteriaList"] = criteriaList };
    });
  }

  // -------------------------------------------------------------------------
  // listFeatureLines
  // -------------------------------------------------------------------------

  /// <summary>listFeatureLines: the feature lines in model space (name, handle, layer, style). Read only; no parameters.</summary>
  public static Task<object?> ListFeatureLinesAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var featureLines = EnumerateFeatureLines(database, transaction)
        .Select(featureLine => ToFeatureLineSummary(featureLine, transaction))
        .ToList();

      return new Dictionary<string, object?>
      {
        ["featureLines"] = featureLines,
      };
    });
  }

  // -------------------------------------------------------------------------
  // getFeatureLine
  // -------------------------------------------------------------------------

  /// <summary>
  /// getFeatureLine: feature line <c>name</c> (required) with layer, style, length, vertices (consecutive duplicates
  /// removed), min/max elevation and units. <c>name</c> may be the handle of one without a name. Read only.
  /// CIVIL3D.OBJECT_NOT_FOUND for an unknown name.
  /// </summary>
  public static Task<object?> GetFeatureLineAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var featureLine = FindFeatureLineByName(civilDoc, transaction, name, database)
        ?? throw FeatureLineNotFound(transaction, name, database);

      return ToFeatureLineDetail(featureLine, database, transaction);
    });
  }

  // -------------------------------------------------------------------------
  // exportFeatureLineAsPolyline
  // -------------------------------------------------------------------------

  /// <summary>
  /// exportFeatureLineAsPolyline: draws a 3D polyline through feature line <c>name</c>'s vertices (the feature line
  /// stays; an arc in it becomes the straight chord between its ends), on <c>targetLayer</c> or the feature line's
  /// layer. Changes the drawing. CIVIL3D.OBJECT_NOT_FOUND for an unknown name or layer (a misspelt layer used to be
  /// created), CIVIL3D.API_ERROR when it has fewer than two vertices.
  /// </summary>
  public static Task<object?> ExportFeatureLineAsPolylineAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var targetLayer = PluginRuntime.GetOptionalString(parameters, "targetLayer");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var featureLine = FindFeatureLineByName(civilDoc, transaction, name, database)
        ?? throw FeatureLineNotFound(transaction, name, database);

      var vertices = GetFeatureLineVertices(featureLine);
      if (vertices.Count < 2)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Feature line '{name}' does not expose enough vertices to export.");
      }

      var modelSpaceId = CivilObjectUtils.GetModelSpaceBlockId(database, transaction);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, modelSpaceId, OpenMode.ForWrite);
      var polylinePoints = new Point3dCollection();
      foreach (var vertex in vertices)
      {
        polylinePoints.Add(vertex);
      }

      using var polyline3d = new Polyline3d(Poly3dType.SimplePoly, polylinePoints, false);
      var polylineId = modelSpace.AppendEntity(polyline3d);
      transaction.AddNewlyCreatedDBObject(polyline3d, true);

      if (!string.IsNullOrWhiteSpace(targetLayer)) polyline3d.LayerId = LookupUtils.GetLayerId(database, transaction, targetLayer);
      else if (featureLine is Autodesk.AutoCAD.DatabaseServices.Entity source) polyline3d.LayerId = source.LayerId;

      var createdPolyline = CivilObjectUtils.GetRequiredObject<Polyline3d>(transaction, polylineId, OpenMode.ForRead);

      return new Dictionary<string, object?>
      {
        ["sourceFeatureLineName"] = CivilObjectUtils.GetName(featureLine) ?? name,
        ["sourceFeatureLineHandle"] = CivilObjectUtils.GetHandle(featureLine),
        ["polylineHandle"] = CivilObjectUtils.GetHandle(createdPolyline),
        ["targetLayer"] = createdPolyline.Layer,
        ["vertexCount"] = vertices.Count,
        ["exported"] = true,
      };
    });
  }

  // -------------------------------------------------------------------------
  // createFeatureLine
  // -------------------------------------------------------------------------

  /// <summary>
  /// createFeatureLine: a feature line through <c>points</c> (required, at least two <c>{x, y, z}</c>; z is required,
  /// never assumed 0), optional <c>name</c> and <c>layer</c>, siteless unless <c>site</c> names one (the answer's
  /// <c>site</c> is null for siteless). Made from a temporary 3D polyline in model space, which is erased. Changes the
  /// drawing. CIVIL3D.INVALID_INPUT for too few or malformed points, CIVIL3D.OBJECT_NOT_FOUND for an unknown layer or
  /// site.
  /// </summary>
  public static Task<object?> CreateFeatureLineAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetOptionalString(parameters, "name");
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");
    var pointsNode = PluginRuntime.GetParameter(parameters, "points") as JsonArray;

    if (pointsNode == null || pointsNode.Count < 2)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "createFeatureLine requires at least 2 points.");
    }

    var points = pointsNode.Select(node =>
    {
      if (node is not JsonObject pt)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Each point must be a JSON object with x, y, z.");
      }
      var x = pt["x"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point missing x.");
      var y = pt["y"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Point missing y.");
      var z = pt["z"]?.GetValue<double>() ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Feature-line point missing z; elevation 0 will not be assumed.");
      return new Point3d(x, y, z);
    }).ToList();

    var siteName = PluginRuntime.GetOptionalString(parameters, "site");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // 2026-12-03 review: it went into the drawing's first site, where it could split or join the feature lines,
      // parcels and alignments already there. Siteless unless a site is named.
      var siteId = LookupUtils.GetSiteId(civilDoc, transaction, siteName);

      // Build a Point3dCollection for the feature line
      var pointCollection = new Point3dCollection();
      foreach (var pt in points)
      {
        pointCollection.Add(pt);
      }

      // Model space by name, not the current space: on a layout tab the line landed in paper space, where nothing finds it.
      var layerId = LookupUtils.GetLayerId(database, transaction, layer);
      var modelSpaceId = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead)[BlockTableRecord.ModelSpace];
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, modelSpaceId, OpenMode.ForWrite);
      using var sourcePolyline = new Polyline3d(Poly3dType.SimplePoly, pointCollection, false);
      var sourceId = modelSpace.AppendEntity(sourcePolyline);
      transaction.AddNewlyCreatedDBObject(sourcePolyline, true);
      var newObjectId = siteId.IsNull
        ? Autodesk.Civil.DatabaseServices.FeatureLine.Create(name, sourceId)
        : Autodesk.Civil.DatabaseServices.FeatureLine.Create(name, sourceId, siteId);
      sourcePolyline.Erase();
      if (siteId.IsNull
        && CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.FeatureLine>(transaction, newObjectId, OpenMode.ForRead).SiteId is { IsNull: false })
      {
        // The two-argument Create isn't documented as siteless; make sure it is.
        Autodesk.Civil.DatabaseServices.FeatureLine.MoveToNoneSite(newObjectId);
      }
      var fl = transaction.GetObject(newObjectId, OpenMode.ForWrite);

      // Set name and layer
      if (!string.IsNullOrWhiteSpace(name))
      {
        CivilObjectUtils.TrySetName(fl, name);
        CivilObjectUtils.RequireAskedName(fl, name, "feature line");
      }
      ((Autodesk.AutoCAD.DatabaseServices.Entity)fl).LayerId = layerId;

      return new Dictionary<string, object?>
      {
        ["handle"] = CivilObjectUtils.GetHandle(fl),
        ["name"] = CivilObjectUtils.GetName(fl) ?? name,
        ["layer"] = layer,
        ["site"] = siteId.IsNull ? null : CivilObjectUtils.GetName(transaction.GetObject(siteId, OpenMode.ForRead)),
        ["pointCount"] = points.Count,
        ["created"] = true,
      };
    });
  }

  // -------------------------------------------------------------------------
  // setFeatureLineElevationsFromSurface
  // -------------------------------------------------------------------------

  /// <summary>
  /// setFeatureLineElevationsFromSurface: drapes feature line <c>name</c> (required) on surface <c>surfaceName</c>
  /// (required) with Civil 3D's own AssignElevationsFromSurface. <c>includeIntermediate</c> (default true) adds an
  /// elevation point wherever the line crosses a triangle edge, so it follows the ground between its PIs; false only
  /// sets the existing points. Changes the drawing. Points off the surface keep the elevation they had: the answer
  /// counts them (<c>pointsOffSurface</c>) from the surface before the change, so the caller knows the line is only
  /// partly draped. CIVIL3D.OBJECT_NOT_FOUND for an unknown feature line or surface, CIVIL3D.READ_ONLY_OBJECT when
  /// the line is on a locked layer, CIVIL3D.INVALID_INPUT when no point is on the surface.
  /// </summary>
  public static Task<object?> SetFeatureLineElevationsFromSurfaceAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var surfaceName = PluginRuntime.GetRequiredString(parameters, "surfaceName");
    var includeIntermediate = PluginRuntime.GetOptionalBool(parameters, "includeIntermediate") ?? true;

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var found = FindFeatureLineByName(civilDoc, transaction, name, database)
        ?? throw FeatureLineNotFound(transaction, name, database);
      var featureLine = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.FeatureLine>(transaction, found.ObjectId, OpenMode.ForWrite);
      var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, surfaceName, OpenMode.ForRead);

      var before = GetFeatureLineVertices(featureLine);
      var offSurface = before.Count(point => !SurfaceElevationAt(surface, point.X, point.Y).HasValue);
      if (before.Count > 0 && offSurface == before.Count)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"No point of feature line '{name}' is on surface '{surface.Name}', so nothing would change. Check that they overlap in plan.");
      }

      featureLine.AssignElevationsFromSurface(surface.ObjectId, includeIntermediate);
      var after = GetFeatureLineVertices(featureLine);

      // 2026-12-03 review: the check used the surface object of this (by then closed) transaction, so every elevation
      // read failed, every point looked off the surface and the check always passed. It reopens the surface by id.
      var surfaceId = surface.ObjectId;
      PostCommitVerification.ExpectFact<Autodesk.Civil.DatabaseServices.FeatureLine>(
        featureLine.ObjectId, "points on the surface take its elevation",
        line =>
        {
          using var reader = line.Database.TransactionManager.StartOpenCloseTransaction();
          var reread = (Autodesk.Civil.DatabaseServices.Surface)reader.GetObject(surfaceId, OpenMode.ForRead);
          var onSurface = GetFeatureLineVertices(line)
            .Select(point => (Point: point, Elevation: SurfaceElevationAt(reread, point.X, point.Y)))
            .Where(sample => sample.Elevation.HasValue)
            .ToList();
          var holds = onSurface.Count > 0 && onSurface.All(sample => Math.Abs(sample.Point.Z - sample.Elevation!.Value) < 1e-3);
          reader.Commit();
          return holds;
        },
        "a point on the surface doesn't have the surface's elevation");

      return new Dictionary<string, object?>
      {
        ["name"] = CivilObjectUtils.GetName(featureLine) ?? name,
        ["handle"] = CivilObjectUtils.GetHandle(featureLine),
        ["surfaceName"] = surface.Name,
        ["includeIntermediate"] = includeIntermediate,
        ["pointCountBefore"] = before.Count,
        ["pointCount"] = after.Count,
        ["pointsOffSurface"] = offSurface,
        ["minElevation"] = after.Count > 0 ? after.Min(point => point.Z) : null,
        ["maxElevation"] = after.Count > 0 ? after.Max(point => point.Z) : null,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["warning"] = offSurface > 0
          ? $"{offSurface} of {before.Count} point(s) are off surface '{surface.Name}' and kept their elevations."
          : null,
      };
    });
  }

  /// <summary>The surface's elevation at (x, y), or null when the point is off the surface.</summary>
  private static double? SurfaceElevationAt(Autodesk.Civil.DatabaseServices.Surface surface, double x, double y)
  {
    try
    {
      return surface.FindElevationAtXY(x, y);
    }
    catch (Exception exception) when (exception.GetType().Name == "PointNotOnEntityException" || exception is Autodesk.AutoCAD.Runtime.Exception)
    {
      return null;
    }
  }

  // -------------------------------------------------------------------------
  // Private helpers
  // -------------------------------------------------------------------------

  /// <summary>Every object in model space whose type is exactly FeatureLine (corridor feature lines aren't included).</summary>
  private static IEnumerable<DBObject> EnumerateFeatureLines(
    Database database,
    Transaction transaction)
  {
    var modelSpaceId = CivilObjectUtils.GetModelSpaceBlockId(database, transaction);
    var modelSpace = transaction.GetObject(modelSpaceId, OpenMode.ForRead) as BlockTableRecord;
    if (modelSpace == null)
    {
      yield break;
    }

    // 2026-12-03 review: the class is checked on the id first, so only feature lines are opened (it opened every
    // entity in model space).
    var featureLineClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Autodesk.Civil.DatabaseServices.FeatureLine));
    foreach (ObjectId id in modelSpace)
    {
      if (!id.ObjectClass.IsDerivedFrom(featureLineClass)) continue;
      var obj = transaction.GetObject(id, OpenMode.ForRead) as DBObject;
      if (obj?.GetType().FullName == "Autodesk.Civil.DatabaseServices.FeatureLine")
      {
        yield return obj;
      }
    }
  }

  /// <summary>The refusal for an unknown feature line, with the closest names and how many have no name.</summary>
  internal static JsonRpcDispatchException FeatureLineNotFound(Transaction transaction, string name, Database database)
  {
    var names = EnumerateFeatureLines(database, transaction).Select(line => CivilObjectUtils.GetName(line) ?? string.Empty).ToList();
    var unnamed = names.Count(string.IsNullOrWhiteSpace);
    return LookupUtils.NotFound("Feature line", name, names, "in model space" + (unnamed > 0
      ? $" ({unnamed} feature line(s) have no name: give the handle feature_line_list shows)"
      : string.Empty));
  }

  /// <summary>The model-space feature line named <paramref name="name"/> (case-insensitive), else the one with that
  /// handle (a feature line often has no name), or null. Corridor targets use it too (CorridorEditingCommands).</summary>
  internal static DBObject? FindFeatureLineByName(
    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc,
    Transaction transaction,
    string name,
    Database database)
  {
    // Feature lines are AutoCAD entities in model space — iterate BlockTableRecord
    var modelSpaceId = CivilObjectUtils.GetModelSpaceBlockId(database, transaction);
    var btr = transaction.GetObject(modelSpaceId, OpenMode.ForRead) as BlockTableRecord;
    if (btr == null) return null;

    var featureLineTypeName = "Autodesk.Civil.DatabaseServices.FeatureLine";
    var featureLineClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Autodesk.Civil.DatabaseServices.FeatureLine));
    foreach (ObjectId id in btr)
    {
      if (!id.ObjectClass.IsDerivedFrom(featureLineClass)) continue;   // opens only feature lines (2026-12-03 review)
      var obj = transaction.GetObject(id, OpenMode.ForRead);
      if (obj.GetType().FullName == featureLineTypeName)
      {
        var objName = CivilObjectUtils.GetName(obj);
        if (string.Equals(objName, name, StringComparison.OrdinalIgnoreCase))
        {
          return obj;
        }
      }
    }

    return long.TryParse(name.Trim(), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var handle)
      && database.TryGetObjectId(new Handle(handle), out var byHandle) && !byHandle.IsErased
      && transaction.GetObject(byHandle, OpenMode.ForRead) is Autodesk.Civil.DatabaseServices.FeatureLine line && line.OwnerId == modelSpaceId
      ? line
      : null;
  }

  private static Dictionary<string, object?> ToFeatureLineSummary(DBObject featureLine, Transaction transaction)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = CivilObjectUtils.GetName(featureLine),
      ["handle"] = CivilObjectUtils.GetHandle(featureLine),
      ["layer"] = CivilObjectUtils.GetStringProperty(featureLine, "Layer"),
      ["style"] = GetFeatureLineStyleName(featureLine, transaction),
    };
  }

  private static Dictionary<string, object?> ToFeatureLineDetail(
    DBObject featureLine,
    Database database,
    Transaction transaction)
  {
    var vertices = GetFeatureLineVertices(featureLine);
    var minElevation = vertices.Count > 0 ? vertices.Min(point => point.Z) : 0d;
    var maxElevation = vertices.Count > 0 ? vertices.Max(point => point.Z) : 0d;

    return new Dictionary<string, object?>
    {
      ["name"] = CivilObjectUtils.GetName(featureLine) ?? string.Empty,
      ["handle"] = CivilObjectUtils.GetHandle(featureLine),
      ["layer"] = CivilObjectUtils.GetStringProperty(featureLine, "Layer") ?? string.Empty,
      ["style"] = GetFeatureLineStyleName(featureLine, transaction) ?? string.Empty,
      ["length"] = GetFeatureLineLength(featureLine),
      ["vertexCount"] = vertices.Count,
      ["vertices"] = vertices.Select(ToPointData).ToList(),
      ["minElevation"] = minElevation,
      ["maxElevation"] = maxElevation,
      ["units"] = CivilObjectUtils.LinearUnits(database),
    };
  }

  /// <summary>The feature line's style name (StyleName, else the StyleId's name), read late-bound; null on any failure.</summary>
  private static string? GetFeatureLineStyleName(DBObject featureLine, Transaction transaction)
  {
    try
    {
      var styleName = CivilObjectUtils.GetStringProperty(featureLine, "StyleName");
      if (!string.IsNullOrWhiteSpace(styleName))
      {
        return styleName;
      }

      var styleIdObject = CivilObjectUtils.GetPropertyValue<object>(featureLine, "StyleId");
      if (styleIdObject is not ObjectId styleId || styleId == ObjectId.Null)
      {
        return null;
      }

      var style = transaction.GetObject(styleId, OpenMode.ForRead);
      return CivilObjectUtils.GetName(style);
    }
    catch
    {
      return null;
    }
  }

  /// <summary>Length3D, Length2D or Length (late-bound), else the sum of the vertex-to-vertex distances.</summary>
  private static double GetFeatureLineLength(DBObject featureLine)
  {
    foreach (var propertyName in new[] { "Length3D", "Length2D", "Length" })
    {
      var value = CivilObjectUtils.GetDoubleProperty(featureLine, propertyName);
      if (value.HasValue)
      {
        return value.Value;
      }
    }

    var vertices = GetFeatureLineVertices(featureLine);
    if (vertices.Count < 2)
    {
      return 0d;
    }

    var totalLength = 0d;
    for (var index = 1; index < vertices.Count; index++)
    {
      totalLength += vertices[index - 1].DistanceTo(vertices[index]);
    }

    return totalLength;
  }

  /// <summary>All points of a feature line (PI and elevation points) without consecutive duplicates; empty for anything else.</summary>
  private static List<Point3d> GetFeatureLineVertices(DBObject featureLine)
  {
    if (featureLine is not Autodesk.Civil.DatabaseServices.FeatureLine typedFeatureLine)
      return new List<Point3d>();
    return DeduplicateSequentialPoints(
      typedFeatureLine.GetPoints(Autodesk.Civil.FeatureLinePointType.AllPoints).Cast<Point3d>());
  }

  private static List<Point3d> DeduplicateSequentialPoints(IEnumerable<Point3d> points)
  {
    var result = new List<Point3d>();
    foreach (var point in points)
    {
      if (result.Count == 0 || !point.IsEqualTo(result[^1], new Tolerance(1e-8, 1e-8)))
      {
        result.Add(point);
      }
    }

    return result;
  }

  private static Dictionary<string, object?> ToPointData(Point3d point)
  {
    return new Dictionary<string, object?>
    {
      ["x"] = point.X,
      ["y"] = point.Y,
      ["z"] = point.Z,
    };
  }

}
