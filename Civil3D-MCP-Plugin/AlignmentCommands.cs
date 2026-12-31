// Alignment reads, station/point conversion, create and delete.
// JSON-RPC methods (CommandDispatcher): listAlignments, getAlignment, alignmentPiTable, alignmentStationToPoint, alignmentSampleStations,
// alignmentPointToStation, createAlignment, createCurbReturn, deleteAlignment. Called by src/tools/domains/alignmentDomain.ts
// (civil3d_alignment; its report action samples stations through these in TypeScript).
// Reads use CivilExecution.ReadAsync (no undo step); createAlignment and deleteAlignment use WriteAsync (one undo
// step each; delete is approval-gated in TypeScript). RequireStation and StationOffsetOf are shared with
// AlignmentEditCommands and others. Late-bound reads go through CivilObjectUtils/Civil3DCompatibility; no file access.
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods behind civil3d_alignment's read, create and delete actions (src/tools/domains/alignmentDomain.ts):
/// list, get with entities and dependents, station to point and back, sampling stations, create from points, delete.
/// Geometry edits (tangents, spirals, station equations, offsets, widenings) are in AlignmentEditCommands.
/// Every station taken or given is a raw (measured) station, as Civil 3D's API uses them; on an alignment with
/// station equations the answers carry <c>stationNote</c> saying so (<see cref="RawStationNote"/>).
/// </summary>
public static class AlignmentCommands
{
  /// <summary>How far past either end a station may be and still count as on the alignment (drawing units).</summary>
  private const double StationTolerance = 0.001;

  /// <summary>
  /// listAlignments: every alignment in the drawing as a summary (name, handle, type, length, start/end station, site,
  /// profile count, isReference) under <c>alignments</c>. Read only; takes no parameters.
  /// </summary>
  public static Task<object?> ListAlignmentsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignments = new List<Dictionary<string, object?>>();
      foreach (ObjectId objectId in civilDoc.GetAlignmentIds())
      {
        var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, objectId, OpenMode.ForRead);
        alignments.Add(ToAlignmentSummary(alignment));
      }

      return new Dictionary<string, object?>
      {
        ["alignments"] = alignments,
      };
    });
  }

  /// <summary>
  /// getAlignment: one alignment in detail. Reads <c>name</c> (required). Returns name, handle, type, style, layer,
  /// length, stations, its entities (index, type line/arc/spiral, stations, length) sorted by start station, the
  /// profiles and corridors that depend on it, and isReference. Read only. CIVIL3D.OBJECT_NOT_FOUND for an unknown name.
  /// </summary>
  public static Task<object?> GetAlignmentAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var entities = new List<Dictionary<string, object?>>();
      var entityCollection = CivilObjectUtils.GetPropertyValue<object>(alignment, "Entities");
      if (entityCollection is System.Collections.IEnumerable enumerable)
      {
        var index = 0;
        foreach (var entity in enumerable)
        {
          entities.Add(new Dictionary<string, object?>
          {
            ["index"] = index++,
            ["type"] = MapAlignmentEntityType(CivilObjectUtils.GetStringProperty(entity, "EntityType") ?? entity?.GetType().Name),
            ["startStation"] = CivilObjectUtils.GetPropertyValue<double?>(entity, "StartStation") ?? 0,
            ["endStation"] = CivilObjectUtils.GetPropertyValue<double?>(entity, "EndStation") ?? 0,
            ["length"] = CivilObjectUtils.EntityLength(entity),
          });
        }
      }

      // Civil 3D keeps entities in the order they were made, so a curve added between two tangents comes last. Read
      // down the road instead; index stays the entity's own, the number delete_entity takes.
      entities = entities.OrderBy(entity => (double)entity["startStation"]!).ToList();

      var dependentProfiles = alignment.GetProfileIds()
        .Cast<ObjectId>()
        .Select(id => CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead).Name)
        .ToList();

      return new Dictionary<string, object?>
      {
        ["name"] = alignment.Name,
        ["handle"] = CivilObjectUtils.GetHandle(alignment),
        ["type"] = MapAlignmentType(CivilObjectUtils.GetStringProperty(alignment, "AlignmentType") ?? alignment.GetType().Name),
        ["style"] = CivilObjectUtils.GetName(transaction.GetObject(alignment.StyleId, OpenMode.ForRead)) ?? string.Empty,
        ["layer"] = alignment.Layer,
        ["length"] = alignment.Length,
        ["startStation"] = alignment.StartingStation,
        ["endStation"] = alignment.EndingStation,
        ["entityCount"] = entities.Count,
        ["entities"] = entities,
        ["dependentProfiles"] = dependentProfiles,
        ["dependentCorridors"] = CorridorsUsing(civilDoc, transaction, alignment.ObjectId),
        ["isReference"] = CivilObjectUtils.GetPropertyValue<bool?>(alignment, "IsReferenceObject") ?? false,
        // Read back so a station equation's direction can be checked (it was set wrong once and nothing showed it).
        ["stationEquations"] = alignment.StationEquations.Cast<StationEquation>().Select(equation => new Dictionary<string, object?>
        {
          ["rawStationBack"] = equation.RawStationBack,
          ["stationBack"] = equation.StationBack,
          ["stationAhead"] = equation.StationAhead,
          ["type"] = equation.EquationType.ToString(),
        }).ToList(),
        ["stationNote"] = RawStationNote(alignment),
      };
    });
  }

  /// <summary>
  /// alignmentPiTable: the PI table of alignment <c>name</c> (required), a standard deliverable: the start, each PI
  /// (station, x, y, deflection in degrees and side, radii, back tangent T, curve length, PC/TS and PT/ST stations), the
  /// end. Worked out from the pieces in station order by AlignmentPiMath, since Civil 3D keeps a PI only on a simple
  /// arc; where it does, <c>civil3dPi</c> gives Civil 3D's own PI point and station beside the computed one, as a check.
  /// Raw (measured) stations. Read only. CIVIL3D.OBJECT_NOT_FOUND for an unknown name.
  /// </summary>
  public static Task<object?> GetAlignmentPiTableAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var pieces = new List<AlignmentPiece>();
      var stored = new Dictionary<double, (double X, double Y, double Station)>();
      for (var entityIndex = 0; entityIndex < alignment.Entities.Count; entityIndex++)
      {
        var entity = alignment.Entities.GetEntityByOrder(entityIndex);
        for (var subIndex = 0; subIndex < entity.SubEntityCount; subIndex++)
        {
          var sub = entity[subIndex];
          var (kind, radius) = sub switch
          {
            AlignmentSubEntityLine => ("line", (double?)null),
            AlignmentSubEntityArc arc => ("arc", arc.Radius),
            AlignmentSubEntitySpiral => ("spiral", (double?)null),
            _ => ("other", (double?)null),
          };
          if (sub is AlignmentSubEntityArc simple)
          {
            try { stored[Math.Round(sub.StartStation, 6)] = (simple.PIPoint.X, simple.PIPoint.Y, simple.PIStation); }
            catch (Exception) { /* an arc Civil 3D can't give a PI for (over 180 degrees) */ }
          }

          pieces.Add(new AlignmentPiece(kind, sub.StartStation, sub.EndStation, sub.StartPoint.X, sub.StartPoint.Y, sub.EndPoint.X, sub.EndPoint.Y, radius));
        }
      }

      pieces = pieces.OrderBy(piece => piece.StartStation).ToList();
      var rows = AlignmentPiMath.Table(pieces).Select(row =>
      {
        var answer = new Dictionary<string, object?>
        {
          ["kind"] = row.Kind,
          ["station"] = Math.Round(row.Station, 4),
          ["x"] = Math.Round(row.X, 4),
          ["y"] = Math.Round(row.Y, 4),
          ["deflection"] = row.Deflection,
          ["side"] = row.Side,
          ["radii"] = row.Radii.Count > 0 ? row.Radii.Select(radius => Math.Round(radius, 4)).ToList() : null,
          ["tangent"] = row.Tangent is { } tangent ? Math.Round(tangent, 4) : null,
          ["curveLength"] = row.CurveLength is { } length ? Math.Round(length, 4) : null,
          ["curveStart"] = row.CurveStart is { } start ? Math.Round(start, 4) : null,
          ["curveEnd"] = row.CurveEnd is { } end ? Math.Round(end, 4) : null,
          ["note"] = row.Note,
        };
        // A simple arc's own PI from Civil 3D, beside the computed one.
        if (row.Kind == "PI" && row.CurveStart is { } curveStart && row.Radii.Count == 1
          && stored.TryGetValue(Math.Round(curveStart, 6), out var own))
        {
          answer["civil3dPi"] = new Dictionary<string, object?>
          {
            ["x"] = Math.Round(own.X, 4),
            ["y"] = Math.Round(own.Y, 4),
            ["station"] = Math.Round(own.Station, 4),
          };
        }

        return answer;
      }).ToList();

      return new Dictionary<string, object?>
      {
        ["name"] = alignment.Name,
        ["rows"] = rows,
        ["piCount"] = rows.Count(row => (string?)row["kind"] == "PI"),
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["stationNote"] = RawStationNote(alignment),
        ["note"] = "Deflection is in degrees, positive to the left; tangent is the back tangent from the curve's start (PC or TS) to the PI; stations are raw (measured).",
      };
    });
  }

  /// <summary>
  /// alignmentStationToPoint: the x/y at <c>station</c> and <c>offset</c> (default 0, right positive) on alignment
  /// <c>name</c> (both required except offset), with the drawing's linear units. Read only. CIVIL3D.OBJECT_NOT_FOUND for
  /// an unknown alignment, CIVIL3D.INVALID_INPUT for a station off the alignment.
  /// </summary>
  public static Task<object?> StationToPointAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var station = PluginRuntime.GetRequiredDouble(parameters, "station");
    var offset = PluginRuntime.GetOptionalDouble(parameters, "offset") ?? 0;

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      RequireStation(alignment, station);
      double x = 0;
      double y = 0;
      alignment.PointLocation(station, offset, ref x, ref y);

      return new Dictionary<string, object?>
      {
        ["x"] = x,
        ["y"] = y,
        ["station"] = station,
        ["offset"] = offset,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["stationNote"] = RawStationNote(alignment),
      };
    });
  }

  /// <summary>
  /// alignmentSampleStations: x/y for each of <c>stations</c> (required, 1 to 200 numbers) at one <c>offset</c>
  /// (default 0) on alignment <c>name</c> (required), as <c>samples</c>. Read only. CIVIL3D.INVALID_INPUT for an empty,
  /// too long or non-numeric list or any station off the alignment (the whole call fails), CIVIL3D.OBJECT_NOT_FOUND
  /// for an unknown alignment.
  /// </summary>
  public static Task<object?> SampleStationsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var offset = PluginRuntime.GetOptionalDouble(parameters, "offset") ?? 0;
    var stationsNode = PluginRuntime.GetParameter(parameters, "stations") as JsonArray;
    if (stationsNode == null || stationsNode.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "alignmentSampleStations requires at least one station.");
    }
    if (stationsNode.Count > 200)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "alignmentSampleStations accepts at most 200 stations.");
    }

    var stations = stationsNode.Select(node =>
      node?.GetValue<double>()
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Every station must be numeric."))
      .ToArray();

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var units = CivilObjectUtils.LinearUnits(database);
      var samples = new List<Dictionary<string, object?>>(stations.Length);

      foreach (var station in stations)
      {
        RequireStation(alignment, station);
        double x = 0;
        double y = 0;
        alignment.PointLocation(station, offset, ref x, ref y);
        samples.Add(new Dictionary<string, object?>
        {
          ["x"] = x,
          ["y"] = y,
          ["station"] = station,
          ["offset"] = offset,
          ["units"] = units,
        });
      }

      return new Dictionary<string, object?> { ["samples"] = samples, ["stationNote"] = RawStationNote(alignment) };
    });
  }

  /// <summary>
  /// alignmentPointToStation: the station and signed offset of point <c>x</c>, <c>y</c> on alignment <c>name</c> (all
  /// required), plus <c>distanceFromAlignment</c> and units. Read only. CIVIL3D.INVALID_INPUT for a point beyond the
  /// alignment's ends, CIVIL3D.OBJECT_NOT_FOUND for an unknown alignment.
  /// </summary>
  public static Task<object?> PointToStationAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var x = PluginRuntime.GetRequiredDouble(parameters, "x");
    var y = PluginRuntime.GetRequiredDouble(parameters, "y");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var (station, offset) = StationOffsetOf(alignment, x, y);

      return new Dictionary<string, object?>
      {
        ["station"] = station,
        ["offset"] = offset,
        ["distanceFromAlignment"] = Math.Abs(offset),
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["stationNote"] = RawStationNote(alignment),
      };
    });
  }

  /// <summary>
  /// Creates alignment <c>name</c> through <c>points</c> (at least two): a temporary polyline is drawn and converted
  /// with curves added between tangents, and the polyline is erased. With <c>radii</c> (one per interior point, null
  /// for none) or one <c>radius</c> for all, those curves are added instead (free curves, so the tangents stay
  /// attached), after StationMath.CurveFitProblems has checked that each fits its tangents. Optional <c>style</c>, <c>layer</c>,
  /// <c>labelSet</c> and <c>site</c> fall back to the drawing's defaults (LookupUtils). A write (one undo step).
  /// Returns name, handle, <c>created</c> and a note when curves were added. Throws CIVIL3D.INVALID_INPUT for fewer
  /// than two points, a point that isn't an object or lacks a numeric x/y (naming the point; StationMath.ReadVertices)
  /// or <c>type</c> = offset (use alignmentOffsetCreate), CIVIL3D.OBJECT_NOT_FOUND for an unknown
  /// style, layer, label set or site.
  /// </summary>
  public static Task<object?> CreateAlignmentAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    if (string.Equals(PluginRuntime.GetOptionalString(parameters, "type"), "offset", StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "An offset alignment is made from its parent: use action=offset_create.");
    }

    // Read and checked before the host queue: every point becomes a vertex, so its index is the vertex index.
    var vertices = StationMath.ReadVertices(PluginRuntime.GetParameter(parameters, "points") as JsonArray, "createAlignment");

    // Radii: one per interior point (null = no curve there), or one radius for all; checked to fit before drawing.
    var interiorCount = Math.Max(0, vertices.Count - 2);
    List<double?>? radii = null;
    if (PluginRuntime.GetParameter(parameters, "radii") is JsonArray radiiNode)
    {
      radii = radiiNode.Select(node => node is JsonValue value && value.TryGetValue<double>(out var number) ? number : (double?)null).ToList();
    }
    else if (PluginRuntime.GetOptionalDouble(parameters, "radius") is { } oneRadius)
    {
      radii = Enumerable.Repeat<double?>(oneRadius, interiorCount).ToList();
    }

    if (radii != null)
    {
      var problems = StationMath.CurveFitProblems(vertices, radii);
      if (problems.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "The curves don't fit: " + string.Join(" ", problems) + " Nothing was drawn.");
      }
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var blockTable = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockTable[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

      using var polyline = new Polyline();
      for (var index = 0; index < vertices.Count; index++)
      {
        polyline.AddVertexAt(index, new Point2d(vertices[index].X, vertices[index].Y), 0, 0, 0);
      }

      var polylineId = modelSpace.AppendEntity(polyline);
      transaction.AddNewlyCreatedDBObject(polyline, true);

      var polylineOptions = new PolylineOptions
      {
        AddCurvesBetweenTangents = radii == null,
        EraseExistingEntities = true,
        PlineId = polylineId,
      };

      var layerId = LookupUtils.GetObjectLayerId(civilDoc, database, transaction, PluginRuntime.GetOptionalString(parameters, "layer"), SettingsObjectLayerType.Alignment);
      var styleId = LookupUtils.GetAlignmentStyleId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "style"));
      var labelSetId = LookupUtils.GetAlignmentLabelSetId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "labelSet"));
      var siteId = LookupUtils.GetSiteId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "site"));

      var alignmentId = Alignment.Create(civilDoc, polylineOptions, name, siteId, layerId, styleId, labelSetId);
      var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignmentId, OpenMode.ForRead);
      CivilObjectUtils.RequireAskedName(alignment, name, "alignment");
      var curvesAdded = new List<Dictionary<string, object?>>();
      if (radii != null)
      {
        // Tangents only so far, one per segment in order. Free curves keep the tangents attached, as Civil 3D's
        // own layout tools do; ids are taken first because each curve added shifts the order.
        alignment.UpgradeOpen();
        var tangentIds = Enumerable.Range(0, alignment.Entities.Count).Select(i => alignment.Entities.GetEntityByOrder(i).EntityId).ToList();
        for (var k = 0; k < radii.Count && k + 1 < tangentIds.Count; k++)
        {
          if (radii[k] is not { } radius) continue;
          try
          {
            var arc = alignment.Entities.AddFreeCurve(tangentIds[k], tangentIds[k + 1], radius, CurveParamType.Radius, false, CurveType.Compound);
            curvesAdded.Add(new Dictionary<string, object?> { ["atPoint"] = k + 1, ["radius"] = arc.Radius, ["length"] = arc.Length });
          }
          catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or ArgumentException)
          {
            throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
              $"Civil 3D could not fit the radius {radius} curve at point {k + 1} ({exception.Message}). Nothing was drawn.");
          }
        }

        var curveCount = radii.Count(radius => radius != null);
        PostCommitVerification.ExpectFact<Alignment>(alignmentId, $"{curveCount} curve(s) at the radii asked for",
          a => a.Entities.Cast<AlignmentEntity>().OfType<AlignmentArc>().Count() == curveCount);
      }
      PostCommitVerification.ExpectText<Alignment>(alignmentId, "alignment name", name, a => a.Name, exactCase: true);
      PostCommitVerification.ExpectFact<Alignment>(alignmentId, "alignment has geometry", a => a.Entities.Count > 0 && a.Length > 0);
      PostCommitVerification.ExpectFact<Alignment>(alignmentId, "on the layer chosen", a => a.LayerId == layerId);
      PostCommitVerification.ExpectFact<Alignment>(alignmentId, "with the style chosen", a => a.StyleId == styleId);

      return new Dictionary<string, object?>
      {
        ["name"] = alignment.Name,
        ["handle"] = CivilObjectUtils.GetHandle(alignment),
        ["created"] = true,
        ["length"] = alignment.Length,
        ["curves"] = radii != null ? curvesAdded : null,
        ["note"] = radii == null && vertices.Count > 2
          ? "Curves were added between the tangents, at the radius in the drawing's alignment settings, so the alignment passes near the interior points, not through them. Send radii (one per interior point) to choose them."
          : null,
      };
    });
  }

  /// <summary>
  /// createCurbReturn: a curb return between two road alignments, as Civil 3D's connected alignment (idea from the
  /// review of Andy-rba30/civil3d-mcp, ideas only, written fresh, 2026-12-10). The API can't create an Intersection
  /// object, but Alignment.CreateConnectedAlignment makes the curb return itself, tied to both roads: it leaves
  /// <c>incomingAlignment</c> at <c>incomingStation</c> (<c>offsetIn</c> from it, right positive) and joins
  /// <c>outgoingAlignment</c> at <c>outgoingStation</c> (<c>offsetOut</c>), with one arc of <c>radius</c> and straight
  /// overlaps <c>overlapIn</c> / <c>overlapOut</c> onto each road (required and more than 0: Civil 3D refuses 0). <c>curveType</c> three_centered makes
  /// three arcs instead (CurbReturnCurveGroupType.CCC): <c>radiusIn</c> for <c>arcInLength</c>, <c>radius</c> in the
  /// middle, <c>radiusOut</c> for <c>arcOutLength</c>. <c>name</c> is required; style, layer and label set default to
  /// the incoming road's (labels to the drawing's default), the site to the incoming road's. Spiral returns (SCS and
  /// the others) aren't offered: Civil 3D refused the one tried ("No solution because of invalid parameters"). A write
  /// (one undo step); verified after the commit. CIVIL3D.INVALID_INPUT for a station off its road, a radius or length
  /// of 0 or less, an overlap missing or of 0 or less, a three-centred return without its four values, the same road twice or a name in use;
  /// CIVIL3D.API_ERROR when Civil 3D can't fit the return (nothing is made).
  /// Checked live: 2026-12-10, R 25 between a road and a crossing one gave an arc between two 5 ft overlaps,
  /// AlignmentType CurbReturn; 2026-12-11, three-centred R 60 / 25 / 60 with 10 ft end arcs gave those three arcs.
  /// </summary>
  public static Task<object?> CreateCurbReturnAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var incomingName = PluginRuntime.GetRequiredString(parameters, "incomingAlignment");
    var outgoingName = PluginRuntime.GetRequiredString(parameters, "outgoingAlignment");
    var incomingStation = PluginRuntime.GetRequiredDouble(parameters, "incomingStation");
    var outgoingStation = PluginRuntime.GetRequiredDouble(parameters, "outgoingStation");
    var radius = PluginRuntime.GetRequiredDouble(parameters, "radius");
    var offsetIn = PluginRuntime.GetOptionalDouble(parameters, "offsetIn") ?? 0;
    var offsetOut = PluginRuntime.GetOptionalDouble(parameters, "offsetOut") ?? 0;
    var overlapIn = PluginRuntime.GetRequiredDouble(parameters, "overlapIn");
    var overlapOut = PluginRuntime.GetRequiredDouble(parameters, "overlapOut");
    var curveType = (PluginRuntime.GetOptionalString(parameters, "curveType") ?? "arc").Trim().ToLowerInvariant();
    var threeCentred = curveType switch
    {
      "arc" or "" => false,
      "three_centered" or "three-centered" or "three_centred" or "ccc" => true,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"curveType '{curveType}' isn't offered: give arc or three_centered."),
    };
    if (!double.IsFinite(radius) || radius <= 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "radius must be more than 0.");
    double radiusIn = 0, radiusOut = 0, arcInLength = 0, arcOutLength = 0;
    if (threeCentred)
    {
      static double Required(double? value, string key)
      {
        if (value is not { } given || !double.IsFinite(given) || given <= 0)
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"A three-centred curb return needs {key} more than 0 (radiusIn, radiusOut, arcInLength and arcOutLength; radius is the middle arc).");
        return given;
      }

      radiusIn = Required(PluginRuntime.GetOptionalDouble(parameters, "radiusIn"), "radiusIn");
      radiusOut = Required(PluginRuntime.GetOptionalDouble(parameters, "radiusOut"), "radiusOut");
      arcInLength = Required(PluginRuntime.GetOptionalDouble(parameters, "arcInLength"), "arcInLength");
      arcOutLength = Required(PluginRuntime.GetOptionalDouble(parameters, "arcOutLength"), "arcOutLength");
    }
    // Civil 3D refuses 0 ("ConnectionOverlapLengthIn should be greater than 0.0", checked live 2026-12-11).
    if (!double.IsFinite(overlapIn) || !double.IsFinite(overlapOut) || overlapIn <= 0 || overlapOut <= 0)
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "overlapIn and overlapOut must be more than 0: Civil 3D refuses a curb return without a straight overlap onto each road (e.g. 5 in a feet drawing, 1.5 in metres).");
    if (string.Equals(incomingName, outgoingName, StringComparison.OrdinalIgnoreCase))
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "A curb return joins two different alignments.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      if (civilDoc.GetAlignmentIds().Cast<ObjectId>().Any(id =>
        string.Equals(CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead).Name, name, StringComparison.OrdinalIgnoreCase)))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"An alignment named '{name}' already exists. Give another name.");
      }

      var incoming = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, incomingName);
      var outgoing = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, outgoingName);
      RequireStation(incoming, incomingStation);
      RequireStation(outgoing, outgoingStation);

      var layerId = string.IsNullOrWhiteSpace(PluginRuntime.GetOptionalString(parameters, "layer"))
        ? incoming.LayerId
        : LookupUtils.GetObjectLayerId(civilDoc, database, transaction, PluginRuntime.GetOptionalString(parameters, "layer"), SettingsObjectLayerType.Alignment);
      var styleId = string.IsNullOrWhiteSpace(PluginRuntime.GetOptionalString(parameters, "style"))
        ? incoming.StyleId
        : LookupUtils.GetAlignmentStyleId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "style"));
      var labelSetId = LookupUtils.GetAlignmentLabelSetId(civilDoc, transaction, PluginRuntime.GetOptionalString(parameters, "labelSet"));
      var settings = new ConnectedAlignmentParams
      {
        IncomingParentAlignmentId = incoming.ObjectId,
        IncomingParentAlignmentStation = incomingStation,
        OutgoingParentAlignmentId = outgoing.ObjectId,
        OutgoingParentAlignmentStation = outgoingStation,
        OffsetIn = offsetIn,
        OffsetOut = offsetOut,
        ConnectionOverlapLengthIn = overlapIn,
        ConnectionOverlapLengthOut = overlapOut,
      };
      if (threeCentred)
      {
        settings.CurveGroupType = Autodesk.Civil.CurbReturnCurveGroupType.CCC;
        settings.ArcInRadius = radiusIn;
        settings.ArcMiddleRadius = radius;
        settings.ArcOutRadius = radiusOut;
        settings.ArcInLength = arcInLength;
        settings.ArcOutLength = arcOutLength;
      }
      else
      {
        settings.CurveGroupType = Autodesk.Civil.CurbReturnCurveGroupType.Arc;
        settings.CurveRadius = radius;
      }

      ObjectId returnId;
      try
      {
        returnId = Alignment.CreateConnectedAlignment(name, incoming.SiteId, layerId, styleId, labelSetId, settings);
      }
      catch (Exception exception) when (exception is not JsonRpcDispatchException)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
          $"Civil 3D couldn't fit a {(threeCentred ? $"three-centred curb return of radii {radiusIn} / {radius} / {radiusOut}" : $"curb return of radius {radius}")} there ({exception.Message}): check that the stations and offsets put the return in a corner both roads reach, or try other radii or arc lengths. Nothing was made.");
      }

      var curbReturn = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, returnId, OpenMode.ForRead);
      CivilObjectUtils.RequireAskedName(curbReturn, name, "alignment");
      var pieces = new List<Dictionary<string, object?>>();
      for (var entityIndex = 0; entityIndex < curbReturn.Entities.Count; entityIndex++)
      {
        var entity = curbReturn.Entities.GetEntityByOrder(entityIndex);
        for (var subIndex = 0; subIndex < entity.SubEntityCount; subIndex++)
        {
          var sub = entity[subIndex];
          pieces.Add(new Dictionary<string, object?>
          {
            ["type"] = sub.SubEntityType.ToString().ToLowerInvariant(),
            ["startStation"] = Math.Round(sub.StartStation, 4),
            ["endStation"] = Math.Round(sub.EndStation, 4),
            ["radius"] = sub is AlignmentSubEntityArc arc ? Math.Round(arc.Radius, 4) : null,
          });
        }
      }

      PostCommitVerification.ExpectFact<Alignment>(returnId, "a connected (curb return) alignment", a => a.IsConnectedAlignment && a.Length > 0);
      // Read the arcs as sub-entities: a three-centred return is one entity holding three arcs, so looking only for
      // AlignmentArc entities missed them (found live 2026-12-11).
      var expectedRadii = threeCentred ? new[] { radiusIn, radius, radiusOut } : new[] { radius };
      PostCommitVerification.ExpectFact<Alignment>(returnId,
        threeCentred ? $"arcs of radius {radiusIn} / {radius} / {radiusOut}" : $"an arc of radius {radius}",
        a => expectedRadii.All(expected => ArcRadii(a).Any(found => Math.Abs(found - expected) < 1e-6)));

      return new Dictionary<string, object?>
      {
        ["name"] = curbReturn.Name,
        ["handle"] = CivilObjectUtils.GetHandle(curbReturn),
        ["created"] = true,
        ["incomingAlignment"] = incoming.Name,
        ["outgoingAlignment"] = outgoing.Name,
        ["length"] = Math.Round(curbReturn.Length, 4),
        ["start"] = new Dictionary<string, object?> { ["x"] = Math.Round(curbReturn.StartPoint.X, 4), ["y"] = Math.Round(curbReturn.StartPoint.Y, 4) },
        ["end"] = new Dictionary<string, object?> { ["x"] = Math.Round(curbReturn.EndPoint.X, 4), ["y"] = Math.Round(curbReturn.EndPoint.Y, 4) },
        ["curveType"] = threeCentred ? "three_centered" : "arc",
        ["pieces"] = pieces,
        ["note"] = "A connected alignment: it follows both roads when they move. Spiral returns are set up in Civil 3D's dialog.",
      };
    });
  }

  /// <summary>The radius of every arc in an alignment, read from the sub-entities so arcs inside a compound entity
  /// (a three-centred curve group) count too.</summary>
  private static IEnumerable<double> ArcRadii(Alignment alignment)
  {
    for (var entityIndex = 0; entityIndex < alignment.Entities.Count; entityIndex++)
    {
      var entity = alignment.Entities.GetEntityByOrder(entityIndex);
      for (var subIndex = 0; subIndex < entity.SubEntityCount; subIndex++)
      {
        if (entity[subIndex] is AlignmentSubEntityArc arc)
          yield return arc.Radius;
      }
    }
  }

  /// <summary>
  /// Erases alignment <c>name</c> and the profiles on it (the answer names them); approval-gated on the TypeScript
  /// side. A corridor built on it or targeting it, or an offset alignment made from it, is refused with
  /// CIVIL3D.CONFLICT: Civil 3D would erase the alignment and leave the corridor (or offset) broken. A write (one undo
  /// step). CIVIL3D.OBJECT_NOT_FOUND for an unknown name.
  /// </summary>
  public static Task<object?> DeleteAlignmentAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var alignment = CivilObjectUtils.FindAlignmentByName(civilDoc, transaction, name);
      var corridors = CorridorsUsing(civilDoc, transaction, alignment.ObjectId);
      if (corridors.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Alignment '{alignment.Name}' is used by corridor {string.Join(", ", corridors)}. Delete or change the corridor first.");
      }

      // 2026-12-03 review: an offset alignment that follows this one would lose its parent; what Civil 3D then does
      // with it isn't checked here, so it is refused and the user decides.
      var offsetChildren = ChildOffsetAlignmentNames(transaction, alignment);
      if (offsetChildren.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT",
          $"Alignment '{alignment.Name}' is the parent of offset alignment {string.Join(", ", offsetChildren)}. Delete those first, or ask the user how to handle them.");
      }

      var profiles = alignment.GetProfileIds()
        .Cast<ObjectId>()
        .Select(id => CivilObjectUtils.GetRequiredObject<Profile>(transaction, id, OpenMode.ForRead).Name)
        .ToList();
      var writeAlignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, alignment.ObjectId, OpenMode.ForWrite);
      writeAlignment.Erase();

      return new Dictionary<string, object?>
      {
        ["name"] = name,
        ["deleted"] = true,
        ["profilesDeleted"] = profiles,
      };
    });
  }

  /// <summary>
  /// The corridors that use this alignment: a baseline on it, or a region target (offset, width, elevation) mapped
  /// to it. 2026-12-03 review: only baselines were checked, so deleting a width/offset target alignment went through
  /// and left the corridor's targets dangling.
  /// </summary>
  internal static List<string> CorridorsUsing(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, ObjectId alignmentId)
  {
    var names = new List<string>();
    foreach (ObjectId corridorId in civilDoc.CorridorCollection)
    {
      var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, corridorId, OpenMode.ForRead);
      var usesIt = corridor.Baselines.Any(baseline => baseline.AlignmentId == alignmentId)
        || corridor.Baselines.SelectMany(baseline => baseline.BaselineRegions)
          .SelectMany(region => region.GetTargets())
          .Any(target => target.TargetIds.Cast<ObjectId>().Contains(alignmentId));
      if (usesIt)
      {
        names.Add(corridor.Name);
      }
    }

    return names;
  }

  /// <summary>The names of the offset alignments made from this one (dynamic or not).</summary>
  private static List<string> ChildOffsetAlignmentNames(Transaction transaction, Alignment alignment)
  {
    return alignment.GetChildOffsetAlignmentIds()
      .Cast<ObjectId>()
      .Where(id => !id.IsNull && !id.IsErased)
      .Select(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead).Name)
      .ToList();
  }

  /// <summary>
  /// A note for answers on an alignment with station equations, else null. 2026-12-03 review: every station the
  /// plugin takes and gives is a raw (measured) station, the one Civil 3D's API works in, measured on from the
  /// alignment's start station; nothing converts to or from the stations the labels show after an equation. Rather
  /// than convert (and risk converting twice), the answers say so where it matters.
  /// </summary>
  internal static string? RawStationNote(Alignment alignment)
  {
    var count = alignment.StationEquations.Count;
    return count == 0
      ? null
      : $"Alignment '{alignment.Name}' has {count} station equation(s): the stations here are raw (measured) stations, not the stations its labels show past an equation. civil3d_alignment action=get lists the equations (rawStationBack, stationBack, stationAhead) to convert between them.";
  }

  /// <summary>Refuses a station off the alignment, which Civil 3D reports only as "PointNotOnEntity".</summary>
  internal static void RequireStation(Alignment alignment, double station)
  {
    if (station < alignment.StartingStation - StationTolerance || station > alignment.EndingStation + StationTolerance)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"Station {station} is off alignment '{alignment.Name}', which runs from {alignment.StartingStation} to {alignment.EndingStation}.");
    }
  }

  /// <summary>The station and offset of a point, or a plain refusal for one beyond the alignment's ends.</summary>
  internal static (double Station, double Offset) StationOffsetOf(Alignment alignment, double x, double y)
  {
    double station = 0;
    double offset = 0;
    try
    {
      alignment.StationOffset(x, y, ref station, ref offset);
    }
    catch (Exception exception) when (exception.GetType().Name == "PointNotOnEntityException")
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Point ({x}, {y}) isn't alongside alignment '{alignment.Name}': it is beyond the alignment's ends.");
    }

    return (station, offset);
  }

  /// <summary>The short form of an alignment used by listAlignments.</summary>
  private static Dictionary<string, object?> ToAlignmentSummary(Alignment alignment)
  {
    return new Dictionary<string, object?>
    {
      ["name"] = alignment.Name,
      ["handle"] = CivilObjectUtils.GetHandle(alignment),
      ["type"] = MapAlignmentType(CivilObjectUtils.GetStringProperty(alignment, "AlignmentType") ?? alignment.GetType().Name),
      ["length"] = alignment.Length,
      ["startStation"] = alignment.StartingStation,
      ["endStation"] = alignment.EndingStation,
      ["site"] = CivilObjectUtils.GetStringProperty(alignment, "SiteName"),
      ["profileCount"] = alignment.GetProfileIds().Count,
      ["isReference"] = CivilObjectUtils.GetPropertyValue<bool?>(alignment, "IsReferenceObject") ?? false,
    };
  }

  /// <summary>Civil 3D's alignment type text as the tool's word: offset, rail, curb_return or centerline (default).</summary>
  private static string MapAlignmentType(string? value)
  {
    var text = value?.ToLowerInvariant() ?? string.Empty;
    if (text.Contains("offset"))
    {
      return "offset";
    }

    if (text.Contains("rail"))
    {
      return "rail";
    }

    if (text.Contains("curb"))
    {
      return "curb_return";
    }

    return "centerline";
  }

  /// <summary>An alignment entity's type text as spiral, arc (curves) or line (default).</summary>
  private static string MapAlignmentEntityType(string? value)
  {
    var text = value?.ToLowerInvariant() ?? string.Empty;
    if (text.Contains("spiral"))
    {
      return "spiral";
    }

    if (text.Contains("curve") || text.Contains("arc"))
    {
      return "arc";
    }

    return "line";
  }
}
