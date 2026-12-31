// Civil 3D label handlers. JSON-RPC methods (CommandDispatcher.cs): listLabelStyles, listLabels, addLabel, setLabelText.
// Callers: civil3d_standards (src/tools/domains/standardsDomain.ts: label_list_styles, label_list, label_add).
// listLabelStyles and listLabels run in CivilExecution.ReadAsync (main thread, no undo step). addLabel runs in
// CivilExecution.WriteAsync (command context, document lock, one transaction, one undo step) and only creates labels
// and label groups (station labels at an increment, a label set: Civil 3D 2027 has no LabelSetId on alignments or
// profiles, so a set is imported on an alignment and built item by item in a profile's views); it never moves or
// reshapes the labeled object.
// COGO points and their labels are not handled here at all. Labels are made with the typed Create methods; late-bound
// lookups (some style collections, label ids, network members) go through Civil3DCompatibility only. No file access.
using System.Collections;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods behind the labeling actions of civil3d_standards (listLabelStyles, listLabels, addLabel): label
/// styles per object type, the labels on an object, and new labels on alignments, profiles, surfaces, pipes and
/// structures.
///
/// Every label is made with the typed Create methods: StationOffsetLabel (alignment station), StationElevationLabel
/// (profile station, in the first profile view of the profile's alignment), SurfaceElevationLabel, PipeLabel and
/// StructureLabel. The label classes the earlier late-bound path looked for (ProfileStationLabel and the like) don't
/// exist in Civil 3D 2027, so it always failed. Some style collections (label sets, pipe network label styles) and
/// label ids are still read late-bound through Civil3DCompatibility and CivilObjectUtils.
/// </summary>
public static class LabelCommands
{
  /// <summary>The label styles for <c>objectType</c> (required; alignment and profile give their label set styles,
  /// surface its spot elevation label styles, pipe its plan/profile label styles, structure its label styles, and
  /// pipe_network whatever late-bound collection exists). Any other type is CIVIL3D.INVALID_INPUT before the drawing
  /// is read; a supported type whose collection can't be found gives an empty list. Read only.</summary>
  public static Task<object?> ListLabelStylesAsync(JsonObject? parameters)
  {
    var objectType = PluginRuntime.GetRequiredString(parameters, "objectType");
    if (!new[] { "alignment", "profile", "surface", "pipe", "pipe_network", "structure" }.Contains(objectType, StringComparer.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No label styles for '{objectType}'. Use alignment, profile, surface, pipe, pipe_network or structure.");
    }

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // Child label styles too, each naming its parent (they were left out; LookupUtils.WithChildStyles).
      var styles = GetLabelStyleCollection(civilDoc, objectType);
      var styleItems = LookupUtils.WithChildStyles(styles, transaction)
        .Select(entry => (Style: transaction.GetObject(entry.Id, OpenMode.ForRead), entry.Parent))
        .Where(entry => entry.Style != null)
        .Select(entry => new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(entry.Style),
          ["handle"] = entry.Style is DBObject dbObject ? CivilObjectUtils.GetHandle(dbObject) : null,
          ["description"] = CivilObjectUtils.GetStringProperty(entry.Style, "Description"),
          ["parent"] = entry.Parent,
        })
        .ToList();

      return new Dictionary<string, object?>
      {
        ["objectType"] = objectType,
        ["styles"] = styleItems,
      };
    });
  }

  /// <summary>The labels attached to object <c>objectName</c> of <c>objectType</c> (both required; alignment,
  /// profile, surface, pipe, structure or pipe_network), with their type, style and text (the override when one is
  /// set). Read only. An unknown type is CIVIL3D.INVALID_INPUT; an unknown object is CIVIL3D.OBJECT_NOT_FOUND. A name
  /// several objects have needs <c>objectHandle</c> (see <see cref="ResolveTargetObject"/>). Labels
  /// come from whichever of GetLabelIds/LabelIds/Labels the object has, so an object with none gives an empty list.
  /// </summary>
  public static Task<object?> ListLabelsAsync(JsonObject? parameters)
  {
    var objectType = PluginRuntime.GetRequiredString(parameters, "objectType");
    var objectName = PluginRuntime.GetRequiredString(parameters, "objectName");
    var objectHandle = PluginRuntime.GetOptionalString(parameters, "objectHandle");

    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var target = ResolveTargetObject(civilDoc, transaction, objectType, objectName, OpenMode.ForRead, objectHandle);
      // Profiles and surfaces have no label list of their own, so labels are also found by the object they label.
      var labels = GetLabelIds(target)
        .Concat(LabelsOfFeature(database, transaction, target.ObjectId))
        .Distinct()
        .Select(objectId => transaction.GetObject(objectId, OpenMode.ForRead))
        .Where(label => label != null)
        .Select(label => new Dictionary<string, object?>
        {
          ["name"] = CivilObjectUtils.GetName(label),
          ["handle"] = label is DBObject dbObject ? CivilObjectUtils.GetHandle(dbObject) : null,
          ["type"] = label?.GetType().Name,
          ["style"] = ResolveObjectName(transaction, GetObjectId(label, "StyleId")),
          // Civil labels have no Text/TextOverride property (that read was always null): their text is per style
          // component, each with the style's contents and an optional override.
          ["textComponents"] = label is Autodesk.Civil.DatabaseServices.Label civilLabel ? TextComponents(civilLabel, transaction) : null,
        })
        .ToList();

      return new Dictionary<string, object?>
      {
        ["objectType"] = objectType,
        ["objectName"] = objectName,
        ["labels"] = labels,
      };
    });
  }

  /// <summary>
  /// Adds a label to object <c>objectName</c> of <c>objectType</c>. Supported combinations: alignment or profile with
  /// <c>labelType = "label_set"</c> (applies the label set named by <c>labelStyle</c>, replacing the object's label
  /// groups; a profile's in every profile view of its alignment), alignment or profile <c>station_labels</c> (major
  /// station labels every <c>increment</c>, minor ones every <c>minorIncrement</c> when given, styles
  /// <c>labelStyle</c> / <c>minorLabelStyle</c>; a profile's in every profile view),
  /// alignment or profile <c>station</c> (needs <c>station</c>; a profile's goes in the first profile view of its
  /// alignment, styled from the profile view Station Elevation label styles), surface <c>spot_elevation</c> / <c>spot</c> (needs
  /// <c>point</c> {x, y}), and pipe or structure labels (any <c>labelType</c>; a pipe label sits at mid-length, a
  /// structure label at the structure). Surface <c>slope</c> and <c>contour</c>, alignment <c>segment</c>, notes and lines are in LabelMoreCommands. Anything else is CIVIL3D.INVALID_INPUT listing what is supported.
  /// <c>objectType</c>, <c>objectName</c> and <c>labelType</c> are required; a name several objects have also needs
  /// <c>objectHandle</c>, and is refused without it (see <see cref="ResolveTargetObject"/>). With no <c>labelStyle</c> the
  /// collection's first style is used; a <c>labelStyle</c> that isn't there is CIVIL3D.OBJECT_NOT_FOUND listing the
  /// names that are. A missing station or point, a station off the alignment or profile, or a profile whose alignment
  /// has no profile view, is CIVIL3D.INVALID_INPUT; an unknown object, or no marker style for a label that needs one,
  /// is CIVIL3D.OBJECT_NOT_FOUND. Changes the drawing (one undo step). The
  /// answer gives the style used and the new label's handle (none for a label set).
  /// </summary>
  public static Task<object?> AddLabelAsync(JsonObject? parameters)
  {
    var objectType = PluginRuntime.GetRequiredString(parameters, "objectType");
    if (LabelMoreCommands.TakesNoName(objectType)) return LabelMoreCommands.AddAsync(parameters);
    var objectName = PluginRuntime.GetRequiredString(parameters, "objectName");
    var objectHandle = PluginRuntime.GetOptionalString(parameters, "objectHandle");
    var labelType = PluginRuntime.GetRequiredString(parameters, "labelType");
    var labelStyle = PluginRuntime.GetOptionalString(parameters, "labelStyle");
    if (LabelMoreCommands.Handles(objectType, labelType)) return LabelMoreCommands.AddAsync(parameters);

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // Read only: a label is a new object of its own, so the labelled object stays as it is, which also lets labels
      // go on data-shortcut references (the usual case in sheet drawings; opening a reference for write fails). Only
      // assigning a label set changes the object, and is opened for write there.
      var target = ResolveTargetObject(civilDoc, transaction, objectType, objectName, OpenMode.ForRead, objectHandle);
      void ForLabelSet()
      {
        if (target is Autodesk.Civil.DatabaseServices.Entity { IsReferenceObject: true })
        {
          throw new JsonRpcDispatchException("CIVIL3D.READ_ONLY_OBJECT",
            $"'{objectName}' is a data-shortcut reference, so its label set can't be changed here: change it in the source drawing, or add single labels instead.");
        }

        if (target is DBObject dbTarget && !dbTarget.IsWriteEnabled) dbTarget.UpgradeOpen();
      }

      // Pipe, structure and profile view labels are made on the current layer; put them on the drawing's label layer
      // (alignment and surface labels land there by themselves; seen on 2027).
      void ToLabelLayer(ObjectId labelId, Autodesk.Civil.Settings.SettingsObjectLayerType kind) =>
        CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Label>(transaction, labelId, OpenMode.ForWrite).LayerId =
          LookupUtils.GetObjectLayerId((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc, database, transaction, null, kind);

      if (string.Equals(objectType, "alignment", StringComparison.OrdinalIgnoreCase) && string.Equals(labelType, "label_set", StringComparison.OrdinalIgnoreCase))
      {
        ForLabelSet();
        var labelSetId = RequireLabelSet(LookupUtils.GetAlignmentLabelSetId(civilDoc, transaction, labelStyle));
        // Civil 3D 2027 has no Alignment.LabelSetId (setting it always failed): a label set is imported, which makes
        // its label groups. The alignment's own label groups go first, so the set replaces them as the dialog does.
        var alignment = (Autodesk.Civil.DatabaseServices.Alignment)target;
        var removed = EraseLabelGroups(transaction, alignment.GetAlignmentLabelGroupIds());
        alignment.ImportLabelSet(labelSetId);
        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["labelType"] = labelType,
          ["labelStyle"] = ResolveObjectName(transaction, labelSetId),
          ["labelGroupsRemoved"] = removed,
          ["labelGroups"] = alignment.GetAlignmentLabelGroupIds().Count,
          ["applied"] = true,
        };
      }

      if (string.Equals(objectType, "alignment", StringComparison.OrdinalIgnoreCase) && string.Equals(labelType, "station_labels", StringComparison.OrdinalIgnoreCase))
      {
        var alignment = (Autodesk.Civil.DatabaseServices.Alignment)target;
        var styles = ((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).Styles.LabelStyles.AlignmentLabelStyles;
        var (majorId, minorId, increment, minorIncrement) = StationLabelInputs(parameters, transaction,
          styles.MajorStationLabelStyles, styles.MinorStationLabelStyles);
        var groupId = Autodesk.Civil.DatabaseServices.AlignmentStationLabelGroup.CreateMajor(majorId, alignment.ObjectId, increment);
        var minorGroupId = minorIncrement is { } minorStep
          ? Autodesk.Civil.DatabaseServices.AlignmentMinorStationLabelGroup.Create(minorId, groupId, minorStep)
          : ObjectId.Null;
        return StationLabelAnswer(objectType, objectName, transaction, majorId, increment, groupId, minorId, minorIncrement, minorGroupId, null);
      }

      if (string.Equals(objectType, "alignment", StringComparison.OrdinalIgnoreCase) && string.Equals(labelType, "station", StringComparison.OrdinalIgnoreCase))
      {
        var station = PluginRuntime.GetOptionalDouble(parameters, "station")
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Alignment station labels require 'station'.");
        var alignment = (Autodesk.Civil.DatabaseServices.Alignment)target;
        AlignmentCommands.RequireStation(alignment, station);
        // Station offset and spot elevation labels need a marker style too; the drawing's first one is used.
        var styleId = FindNamedStyle(((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).Styles.LabelStyles.AlignmentLabelStyles.StationOffsetLabelStyles, transaction, labelStyle);
        var labelId = CreateAlignmentStationLabel(alignment, styleId, station, RequireMarkerStyle((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc));
        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["labelType"] = labelType,
          ["labelStyle"] = ResolveObjectName(transaction, styleId),
          ["station"] = station,
          ["handle"] = ResolveHandle(transaction, labelId),
          ["created"] = true,
        };
      }

      if (string.Equals(objectType, "profile", StringComparison.OrdinalIgnoreCase) && string.Equals(labelType, "label_set", StringComparison.OrdinalIgnoreCase))
      {
        if (target is Autodesk.Civil.DatabaseServices.Entity { IsReferenceObject: true })
        {
          throw new JsonRpcDispatchException("CIVIL3D.READ_ONLY_OBJECT",
            $"'{objectName}' is a data-shortcut reference, so its label set can't be changed here: change it in the source drawing, or add single labels instead.");
        }

        // Civil 3D 2027 has no Profile.LabelSetId either: a profile's labels live in each profile view as label groups,
        // so the set's items are made one by one in every profile view of the alignment, after its old groups go.
        var labelSetId = RequireLabelSet(LookupUtils.GetProfileLabelSetId(civilDoc, transaction, labelStyle));
        var profile = (Autodesk.Civil.DatabaseServices.Profile)target;
        var applied = ApplyProfileLabelSet(transaction, profile, labelSetId);
        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["labelType"] = labelType,
          ["labelStyle"] = ResolveObjectName(transaction, labelSetId),
          ["profileViews"] = applied.Views,
          ["labelGroupsRemoved"] = applied.Removed,
          ["labelGroups"] = applied.Created,
          ["skippedItems"] = applied.Skipped,
          ["applied"] = applied.Views > 0,
          ["warning"] = applied.Views == 0
            ? $"The alignment of profile '{objectName}' has no profile view, and profile labels are drawn in one. Create a profile view, then apply the set."
            : null,
        };
      }

      if (string.Equals(objectType, "profile", StringComparison.OrdinalIgnoreCase) && string.Equals(labelType, "station_labels", StringComparison.OrdinalIgnoreCase))
      {
        var profile = (Autodesk.Civil.DatabaseServices.Profile)target;
        var styles = ((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).Styles.LabelStyles.ProfileLabelStyles;
        var (majorId, minorId, increment, minorIncrement) = StationLabelInputs(parameters, transaction,
          styles.MajorStationLabelStyles, styles.MinorStationLabelStyles);
        var viewIds = ProfileViewIds(transaction, profile);
        if (viewIds.Count == 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Profile station labels are drawn in a profile view, and the alignment of profile '{objectName}' has none. Create a profile view first.");
        }

        ObjectId groupId = ObjectId.Null, minorGroupId = ObjectId.Null;
        foreach (var viewId in viewIds)
        {
          groupId = Autodesk.Civil.DatabaseServices.ProfileStationLabelGroup.CreateMajor(viewId, profile.ObjectId, majorId, increment);
          if (minorIncrement is { } minorStep)
          {
            minorGroupId = Autodesk.Civil.DatabaseServices.ProfileMinorStationLabelGroup.Create(minorId, groupId, minorStep);
          }
        }

        return StationLabelAnswer(objectType, objectName, transaction, majorId, increment, groupId, minorId, minorIncrement, minorGroupId, viewIds.Count);
      }

      if (string.Equals(objectType, "profile", StringComparison.OrdinalIgnoreCase) && string.Equals(labelType, "station", StringComparison.OrdinalIgnoreCase))
      {
        var station = PluginRuntime.GetOptionalDouble(parameters, "station")
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Profile station labels require 'station'.");
        // A label at one station of a profile is a station elevation label in a profile view, styled from the profile
        // view's Station Elevation label styles (not the profile label set styles, which are for label_set).
        var typedCivilDoc = (Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc;
        var profile = (Autodesk.Civil.DatabaseServices.Profile)target;
        var styleId = FindNamedStyle(typedCivilDoc.Styles.LabelStyles.ProfileViewLabelStyles.StationElevationLabelStyles, transaction, labelStyle);
        if (styleId.IsNull)
        {
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "The drawing has no profile view Station Elevation label style; add one (or import one from a template) first.");
        }

        var profileViewId = FirstProfileViewId(transaction, profile)
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Profile station labels are placed in a profile view, and the alignment of profile '{objectName}' has none. Create a profile view first.");
        double elevation;
        try
        {
          elevation = profile.ElevationAt(station);
        }
        catch (Exception exception) when (exception is not JsonRpcDispatchException)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"Station {station} is outside profile '{objectName}' ({profile.StartingStation:0.###} to {profile.EndingStation:0.###}).");
        }

        var labelId = Autodesk.Civil.DatabaseServices.StationElevationLabel.Create(profileViewId, styleId, RequireMarkerStyle(typedCivilDoc), station, elevation);
        ToLabelLayer(labelId, Autodesk.Civil.Settings.SettingsObjectLayerType.ProfileViewLabeling);
        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["labelType"] = labelType,
          ["labelStyle"] = ResolveObjectName(transaction, styleId),
          ["station"] = station,
          ["elevation"] = elevation,
          ["profileView"] = ResolveObjectName(transaction, profileViewId),
          ["handle"] = ResolveHandle(transaction, labelId),
          ["created"] = true,
        };
      }

      if (string.Equals(objectType, "surface", StringComparison.OrdinalIgnoreCase) && (string.Equals(labelType, "spot_elevation", StringComparison.OrdinalIgnoreCase) || string.Equals(labelType, "spot", StringComparison.OrdinalIgnoreCase)))
      {
        var pointNode = PluginRuntime.GetParameter(parameters, "point") as JsonObject
          ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Surface spot labels require 'point'.");
        var point = new Point2d(
          pointNode["x"] is JsonValue xValue && xValue.TryGetValue<double>(out var x) ? x : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Surface spot labels require point.x as a number."),
          pointNode["y"] is JsonValue yValue && yValue.TryGetValue<double>(out var y) ? y : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Surface spot labels require point.y as a number.")
        );
        var styleId = FindNamedStyle(((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).Styles.LabelStyles.SurfaceLabelStyles.SpotElevationLabelStyles, transaction, labelStyle);
        var labelId = Autodesk.Civil.DatabaseServices.SurfaceElevationLabel.Create(target.ObjectId, point, styleId, RequireMarkerStyle((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc));
        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["labelType"] = labelType,
          ["labelStyle"] = ResolveObjectName(transaction, styleId),
          ["point"] = new Dictionary<string, object?>
          {
            ["x"] = point.X,
            ["y"] = point.Y,
          },
          ["handle"] = ResolveHandle(transaction, labelId),
          ["created"] = true,
        };
      }

      if (string.Equals(objectType, "pipe", StringComparison.OrdinalIgnoreCase))
      {
        var styleId = FindLabelStyleId(civilDoc, transaction, objectType, labelStyle);
        var labelId = Autodesk.Civil.DatabaseServices.PipeLabel.Create(target.ObjectId, 0.5, styleId);
        ToLabelLayer(labelId, Autodesk.Civil.Settings.SettingsObjectLayerType.PipeLabeling);
        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["labelType"] = labelType,
          ["labelStyle"] = ResolveObjectName(transaction, styleId),
          ["handle"] = ResolveHandle(transaction, labelId),
          ["created"] = true,
        };
      }

      if (string.Equals(objectType, "structure", StringComparison.OrdinalIgnoreCase))
      {
        var styleId = FindLabelStyleId(civilDoc, transaction, objectType, labelStyle);
        var labelId = Autodesk.Civil.DatabaseServices.StructureLabel.Create(target.ObjectId, styleId, ((Autodesk.Civil.DatabaseServices.Structure)target).Position);
        ToLabelLayer(labelId, Autodesk.Civil.Settings.SettingsObjectLayerType.StructureLabeling);
        return new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["labelType"] = labelType,
          ["labelStyle"] = ResolveObjectName(transaction, styleId),
          ["handle"] = ResolveHandle(transaction, labelId),
          ["created"] = true,
        };
      }

      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        $"addLabel supports alignment/profile 'label_set', 'station_labels' and 'station', alignment 'segment', surface 'spot_elevation', 'slope' and 'contour', pipe/structure labels, and objectType 'note' or 'line' (no objectName). Requested objectType='{objectType}', labelType='{labelType}'."
      );
    });
  }

  /// <summary>
  /// Finds the object to label by type and name (case-insensitive). Two alignments can each have a profile "EG", and two
  /// networks a "Pipe - (1)": such a name is CIVIL3D.INVALID_INPUT listing where each one is with its handle (until
  /// 2026-12-29 the first one found was labelled without a word), and <paramref name="objectHandle"/> then says which. A
  /// handle that isn't the named object's is CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  private static DBObject ResolveTargetObject(object civilDoc, Transaction transaction, string objectType, string objectName, OpenMode openMode, string? objectHandle)
  {
    var target = FindTargetObject(civilDoc, transaction, objectType, objectName, openMode, objectHandle);
    if (!string.IsNullOrWhiteSpace(objectHandle) && !SameHandle(target.ObjectId, objectHandle!))
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
        $"The {objectType} named '{objectName}' has handle {target.Handle}, not {objectHandle}. Leave objectHandle out unless several objects have the name.");
    }

    return target;
  }

  private static bool SameHandle(ObjectId id, string handle) => string.Equals(id.Handle.ToString(), handle.Trim(), StringComparison.OrdinalIgnoreCase);

  /// <summary>The one object among <paramref name="found"/>, narrowed by <paramref name="objectHandle"/> when several
  /// share the name; null when there is none. Several left is CIVIL3D.INVALID_INPUT listing them.</summary>
  private static DBObject? OnlyMatch(Transaction transaction, string what, string objectName, List<(ObjectId Id, string Where)> found, OpenMode openMode, string? objectHandle)
  {
    var matches = found.DistinctBy(item => item.Id).ToList();
    if (matches.Count > 1 && !string.IsNullOrWhiteSpace(objectHandle)
      && matches.Where(item => SameHandle(item.Id, objectHandle!)).ToList() is { Count: 1 } chosen)
    {
      matches = chosen;
    }

    if (matches.Count > 1)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        $"{matches.Count} {what}s are named '{objectName}': {string.Join("; ", matches.Take(10).Select(item => $"{item.Where} (handle {item.Id.Handle})"))}{(matches.Count > 10 ? "; ..." : "")}. "
        + "Ask the user which one unless they already said, then repeat the call with its handle as objectHandle. Nothing was changed.");
    }

    return matches.Count == 0 ? null : CivilObjectUtils.GetRequiredObject<DBObject>(transaction, matches[0].Id, openMode);
  }

  private static DBObject FindTargetObject(object civilDoc, Transaction transaction, string objectType, string objectName, OpenMode openMode, string? objectHandle)
  {
    if (string.Equals(objectType, "alignment", StringComparison.OrdinalIgnoreCase))
    {
      return CivilObjectUtils.FindAlignmentByName((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc, transaction, objectName);
    }

    if (string.Equals(objectType, "profile", StringComparison.OrdinalIgnoreCase))
    {
      var found = new List<(ObjectId Id, string Where)>();
      foreach (ObjectId alignmentId in ((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).GetAlignmentIds())
      {
        var alignment = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Alignment>(transaction, alignmentId, OpenMode.ForRead);
        foreach (ObjectId profileId in alignment.GetProfileIds())
        {
          var profile = CivilObjectUtils.GetRequiredObject<DBObject>(transaction, profileId, OpenMode.ForRead);
          if (string.Equals(CivilObjectUtils.GetName(profile), objectName, StringComparison.OrdinalIgnoreCase))
          {
            found.Add((profileId, $"on alignment '{alignment.Name}'"));
          }
        }
      }

      return OnlyMatch(transaction, "profile", objectName, found, openMode, objectHandle) ?? throw LookupUtils.NotFound("Profile", objectName,
        ((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).GetAlignmentIds().Cast<ObjectId>().SelectMany(id => LookupUtils.NamesOf(transaction,
          CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Alignment>(transaction, id, OpenMode.ForRead).GetProfileIds())), "on any alignment");
    }

    if (string.Equals(objectType, "surface", StringComparison.OrdinalIgnoreCase))
    {
      return CivilObjectUtils.FindSurfaceByName((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc, transaction, objectName, openMode);
    }

    if (string.Equals(objectType, "pipe", StringComparison.OrdinalIgnoreCase))
    {
      return ResolvePipeObject(civilDoc, transaction, objectName, openMode, true, objectHandle);
    }

    if (string.Equals(objectType, "structure", StringComparison.OrdinalIgnoreCase))
    {
      return ResolvePipeObject(civilDoc, transaction, objectName, openMode, false, objectHandle);
    }

    if (string.Equals(objectType, "pipe_network", StringComparison.OrdinalIgnoreCase))
    {
      return ResolvePipeNetwork(civilDoc, transaction, objectName, openMode);
    }

    throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Unsupported label objectType '{objectType}'.");
  }

  /// <summary>The pipe network named <paramref name="objectName"/> (case-insensitive), or CIVIL3D.OBJECT_NOT_FOUND.
  /// </summary>
  private static DBObject ResolvePipeNetwork(object civilDoc, Transaction transaction, string objectName, OpenMode openMode)
  {
    foreach (var objectId in GetPipeNetworkIds(civilDoc))
    {
      var network = CivilObjectUtils.GetRequiredObject<DBObject>(transaction, objectId, openMode);
      if (string.Equals(CivilObjectUtils.GetName(network), objectName, StringComparison.OrdinalIgnoreCase))
      {
        return network;
      }
    }

    throw LookupUtils.NotFound("Pipe network", objectName, LookupUtils.NamesOf(transaction, GetPipeNetworkIds(civilDoc)));
  }

  /// <summary>The pipe (<paramref name="pipe"/> true) or structure with this name in any gravity network, or
  /// CIVIL3D.OBJECT_NOT_FOUND. Names can repeat across networks: see <see cref="OnlyMatch"/>.</summary>
  private static DBObject ResolvePipeObject(object civilDoc, Transaction transaction, string objectName, OpenMode openMode, bool pipe, string? objectHandle)
  {
    var found = new List<(ObjectId Id, string Where)>();
    foreach (var networkId in GetPipeNetworkIds(civilDoc))
    {
      var network = CivilObjectUtils.GetRequiredObject<DBObject>(transaction, networkId, OpenMode.ForRead);
      foreach (var objectId in GetPipeRelatedObjectIds(network, pipe))
      {
        var dbObject = CivilObjectUtils.GetRequiredObject<DBObject>(transaction, objectId, OpenMode.ForRead);
        if (string.Equals(CivilObjectUtils.GetName(dbObject), objectName, StringComparison.OrdinalIgnoreCase))
        {
          found.Add((objectId, $"in network '{CivilObjectUtils.GetName(network)}'"));
        }
      }
    }

    return OnlyMatch(transaction, pipe ? "pipe" : "structure", objectName, found, openMode, objectHandle) ?? throw LookupUtils.NotFound(pipe ? "Pipe" : "Structure", objectName, GetPipeNetworkIds(civilDoc).SelectMany(id => LookupUtils.NamesOf(transaction,
      GetPipeRelatedObjectIds(CivilObjectUtils.GetRequiredObject<DBObject>(transaction, id, OpenMode.ForRead), pipe))), "in any pipe network");
  }

  /// <summary>Pipe network ids, from whichever of several member names this release has; ids can repeat if more
  /// than one member exists.</summary>
  private static IEnumerable<ObjectId> GetPipeNetworkIds(object civilDoc)
  {
    var candidates = new[]
    {
      CivilObjectUtils.InvokeMethod(civilDoc, "GetPipeNetworkIds"),
      GetNamedMemberValue(civilDoc, "PipeNetworkCollection"),
      GetNamedMemberValue(civilDoc, "NetworkCollection"),
      GetNamedMemberValue(civilDoc, "PipeNetworks"),
      GetNamedMemberValue(civilDoc, "Networks"),
    };

    foreach (var candidate in candidates)
    {
      foreach (var objectId in CivilObjectUtils.ToObjectIds(candidate))
      {
        if (objectId != ObjectId.Null)
        {
          yield return objectId;
        }
      }
    }
  }

  /// <summary>The style collection for an object type, found late-bound with a fallback name for each (surface, pipe
  /// and structure are read typed). An unknown type, or a collection not found, gives no ids; no Styles object at
  /// all is CIVIL3D.TRANSACTION_FAILED.</summary>
  private static IEnumerable<ObjectId> GetLabelStyleCollection(object civilDoc, string objectType)
  {
    var styles = GetNamedMemberValue(civilDoc, "Styles") ?? throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", "Civil 3D styles collection is not available.");
    var labelSetStyles = GetNamedMemberValue(styles, "LabelSetStyles");

    object? collection = objectType.ToLowerInvariant() switch
    {
      "alignment" => GetNamedMemberValue(labelSetStyles, "AlignmentLabelSetStyles") ?? GetNamedMemberValue(styles, "AlignmentLabelStyles"),
      "profile" => GetNamedMemberValue(labelSetStyles, "ProfileLabelSetStyles") ?? GetNamedMemberValue(styles, "ProfileLabelStyles"),
      "surface" => ((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).Styles.LabelStyles.SurfaceLabelStyles.SpotElevationLabelStyles,
      "pipe_network" => GetNamedMemberValue(styles, "PipeNetworkLabelStyles") ?? GetNamedMemberValue(styles, "PipeLabelStyles"),
      "pipe" => ((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).Styles.LabelStyles.PipeLabelStyles.PlanProfileLabelStyles,
      "structure" => ((Autodesk.Civil.ApplicationServices.CivilDocument)civilDoc).Styles.LabelStyles.StructureLabelStyles.LabelStyles,
      _ => null,
    };

    if (collection == null)
    {
      return Array.Empty<ObjectId>();
    }

    return CivilObjectUtils.ToObjectIds(collection).Where(objectId => objectId != ObjectId.Null).ToList();
  }

  /// <summary>
  /// The style named <c>labelStyle</c>; with no name, the collection's first style (ObjectId.Null when there is none).
  /// A name that isn't there is refused with the names that are, as in LookupUtils.
  /// </summary>
  private static ObjectId FindLabelStyleId(object civilDoc, Transaction transaction, string objectType, string? labelStyle)
  {
    var named = !string.IsNullOrWhiteSpace(labelStyle);
    var names = new List<string>();

    foreach (var (objectId, _) in LookupUtils.WithChildStyles(GetLabelStyleCollection(civilDoc, objectType), transaction))
    {
      if (!named)
      {
        return objectId;
      }

      var name = CivilObjectUtils.GetName(transaction.GetObject(objectId, OpenMode.ForRead));
      if (string.Equals(name, labelStyle, StringComparison.OrdinalIgnoreCase))
      {
        return objectId;
      }

      if (!string.IsNullOrEmpty(name))
      {
        names.Add(name);
      }
    }

    return named ? throw LookupUtils.NotFound("Label style", labelStyle!, names) : ObjectId.Null;
  }

  /// <summary>The drawing's first marker style, which station offset, spot elevation and station elevation labels need;
  /// CIVIL3D.OBJECT_NOT_FOUND when the drawing has none (a bare drawing not started from a Civil 3D template).</summary>
  internal static ObjectId RequireMarkerStyle(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc)
  {
    foreach (ObjectId markerStyleId in civilDoc.Styles.MarkerStyles)
    {
      if (!markerStyleId.IsNull) return markerStyleId;
    }

    throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
      "This label needs a marker style and the drawing has none. Add one (Settings > General > Multipurpose Styles > Marker Styles) or import one from a template, then try again.");
  }

  /// <summary>
  /// The labels and label groups in model space whose FeatureId is <paramref name="featureId"/>. Only Civil label
  /// classes are opened (the class is checked on the id first), so other entities cost nothing.
  /// </summary>
  private static IEnumerable<ObjectId> LabelsOfFeature(Database database, Transaction transaction, ObjectId featureId)
  {
    var labelClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Autodesk.Civil.DatabaseServices.LabelBase));
    var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, CivilObjectUtils.GetModelSpaceBlockId(database, transaction), OpenMode.ForRead);
    foreach (ObjectId id in modelSpace)
    {
      if (!id.ObjectClass.IsDerivedFrom(labelClass)) continue;
      if (transaction.GetObject(id, OpenMode.ForRead) is Autodesk.Civil.DatabaseServices.LabelBase label && label.FeatureId == featureId)
      {
        yield return id;
      }
    }
  }

  /// <summary>A label set id, or CIVIL3D.OBJECT_NOT_FOUND when the lookup found none.</summary>
  private static ObjectId RequireLabelSet(ObjectId labelSetId) =>
    labelSetId.IsNull
      ? throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "The label set wasn't found; label_list_styles lists the drawing's label sets.")
      : labelSetId;

  /// <summary>Erases the given label groups (opened for write); returns how many went.</summary>
  private static int EraseLabelGroups(Transaction transaction, ObjectIdCollection groupIds)
  {
    var count = 0;
    foreach (ObjectId id in groupIds)
    {
      if (id.IsNull || id.IsErased) continue;
      transaction.GetObject(id, OpenMode.ForWrite).Erase();
      count++;
    }

    return count;
  }

  /// <summary>Every profile view of the profile's alignment.</summary>
  private static List<ObjectId> ProfileViewIds(Transaction transaction, Autodesk.Civil.DatabaseServices.Profile profile)
  {
    var alignment = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Alignment>(transaction, profile.AlignmentId, OpenMode.ForRead);
    return alignment.GetProfileViewIds().Cast<ObjectId>().Where(id => !id.IsNull && !id.IsErased).ToList();
  }

  /// <summary>
  /// Applies profile label set <paramref name="labelSetId"/> to <paramref name="profile"/> in every profile view of its
  /// alignment: the profile's label groups in that view are erased, then each item of the set becomes a label group
  /// (major and minor stations with the item's increment, horizontal geometry points, grade breaks, tangents, crest and
  /// sag curves; a plain curve item labels both). Items of any other kind are listed as skipped.
  /// </summary>
  private static (int Views, int Removed, int Created, List<string> Skipped) ApplyProfileLabelSet(
    Transaction transaction, Autodesk.Civil.DatabaseServices.Profile profile, ObjectId labelSetId)
  {
    var set = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Styles.ProfileLabelSetStyle>(transaction, labelSetId, OpenMode.ForRead);
    var items = new List<(Autodesk.Civil.DatabaseServices.Styles.LabelStyleType Type, ObjectId Style, double Increment)>();
    foreach (Autodesk.Civil.DatabaseServices.Styles.ProfileLabelSetItem item in set)
    {
      // Increment exists only on station items: reading it on a line, grade-break or curve item throws "Operation is
      // not valid due to the current state of the object" (seen live on a set of those four).
      var stationItem = item.LabelStyleType is Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileMajorStation
        or Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileMinorStation;
      items.Add((item.LabelStyleType, item.LabelStyleId, stationItem ? item.Increment : 0));
    }

    var views = ProfileViewIds(transaction, profile);
    var removed = 0;
    var created = 0;
    var skipped = new List<string>();
    foreach (var viewId in views)
    {
      var view = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.ProfileView>(transaction, viewId, OpenMode.ForRead);
      foreach (Autodesk.Civil.DatabaseServices.ProfileOverride graphOverride in view.GraphOverrides)
      {
        if (graphOverride.ProfileId == profile.ObjectId)
        {
          removed += EraseLabelGroups(transaction, graphOverride.GetProfileLabelGroupIds());
        }
      }

      var lastMajor = ObjectId.Null;
      foreach (var (type, style, increment) in items)
      {
        switch (type)
        {
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileMajorStation:
            lastMajor = Autodesk.Civil.DatabaseServices.ProfileStationLabelGroup.CreateMajor(viewId, profile.ObjectId, style, increment);
            created++;
            break;
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileMinorStation when !lastMajor.IsNull:
            Autodesk.Civil.DatabaseServices.ProfileMinorStationLabelGroup.Create(style, lastMajor, increment);
            created++;
            break;
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileHorizontalGeometryPoint:
            Autodesk.Civil.DatabaseServices.ProfileHorizontalGeometryPointLabelGroup.Create(viewId, profile.ObjectId, style);
            created++;
            break;
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileGradeBreaks:
            Autodesk.Civil.DatabaseServices.ProfilePVILabelGroup.Create(viewId, profile.ObjectId, style);
            created++;
            break;
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileLine:
            Autodesk.Civil.DatabaseServices.ProfileLineLabelGroup.Create(viewId, profile.ObjectId, style);
            created++;
            break;
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileCrestCurve:
            Autodesk.Civil.DatabaseServices.ProfileCrestCurveLabelGroup.Create(viewId, profile.ObjectId, style);
            created++;
            break;
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileSagCurve:
            Autodesk.Civil.DatabaseServices.ProfileSagCurveLabelGroup.Create(viewId, profile.ObjectId, style);
            created++;
            break;
          case Autodesk.Civil.DatabaseServices.Styles.LabelStyleType.ProfileCurve:
            Autodesk.Civil.DatabaseServices.ProfileCrestCurveLabelGroup.Create(viewId, profile.ObjectId, style);
            Autodesk.Civil.DatabaseServices.ProfileSagCurveLabelGroup.Create(viewId, profile.ObjectId, style);
            created += 2;
            break;
          default:
            if (viewId == views[0]) skipped.Add(type.ToString());
            break;
        }
      }
    }

    return (views.Count, removed, created, skipped);
  }

  /// <summary>
  /// The inputs of station_labels: <c>increment</c> (required, positive), the major style (<c>labelStyle</c>, else the
  /// first) and, with <c>minorIncrement</c> (positive and smaller than the increment), the minor style
  /// (<c>minorLabelStyle</c>, else the first). CIVIL3D.INVALID_INPUT for a bad increment.
  /// </summary>
  private static (ObjectId Major, ObjectId Minor, double Increment, double? MinorIncrement) StationLabelInputs(
    JsonObject? parameters, Transaction transaction, IEnumerable<ObjectId> majorStyles, IEnumerable<ObjectId> minorStyles)
  {
    var increment = PluginRuntime.GetOptionalDouble(parameters, "increment")
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "station_labels needs 'increment': the distance between major station labels (e.g. 100).");
    if (!(increment > 0) || double.IsInfinity(increment))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"increment must be a positive distance, not {increment}.");
    }

    var minorIncrement = PluginRuntime.GetOptionalDouble(parameters, "minorIncrement");
    if (minorIncrement is { } minor && (!(minor > 0) || minor >= increment))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"minorIncrement must be positive and smaller than increment ({increment}), not {minor}.");
    }

    var majorId = FindNamedStyle(majorStyles, transaction, PluginRuntime.GetOptionalString(parameters, "labelStyle"));
    if (majorId.IsNull)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "The drawing has no major station label style; import one from a template first.");
    }

    var minorId = minorIncrement is null ? ObjectId.Null : FindNamedStyle(minorStyles, transaction, PluginRuntime.GetOptionalString(parameters, "minorLabelStyle"));
    if (minorIncrement is not null && minorId.IsNull)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", "The drawing has no minor station label style; leave out minorIncrement or import one.");
    }

    return (majorId, minorId, increment, minorIncrement);
  }

  /// <summary>The answer of station_labels.</summary>
  private static Dictionary<string, object?> StationLabelAnswer(string objectType, string objectName, Transaction transaction,
    ObjectId majorId, double increment, ObjectId groupId, ObjectId minorId, double? minorIncrement, ObjectId minorGroupId, int? profileViews) => new()
  {
    ["objectType"] = objectType,
    ["objectName"] = objectName,
    ["labelType"] = "station_labels",
    ["labelStyle"] = ResolveObjectName(transaction, majorId),
    ["increment"] = increment,
    ["handle"] = ResolveHandle(transaction, groupId),
    ["minorLabelStyle"] = minorIncrement is null ? null : ResolveObjectName(transaction, minorId),
    ["minorIncrement"] = minorIncrement,
    ["minorHandle"] = minorIncrement is null ? null : ResolveHandle(transaction, minorGroupId),
    ["profileViews"] = profileViews,
    ["created"] = true,
  };

  /// <summary>The first profile view of the profile's alignment, or null when it has none.</summary>
  private static ObjectId? FirstProfileViewId(Transaction transaction, Autodesk.Civil.DatabaseServices.Profile profile)
  {
    var alignment = CivilObjectUtils.GetRequiredObject<Autodesk.Civil.DatabaseServices.Alignment>(transaction, profile.AlignmentId, OpenMode.ForRead);
    foreach (ObjectId profileViewId in alignment.GetProfileViewIds())
    {
      if (!profileViewId.IsNull) return profileViewId;
    }

    return null;
  }

  /// <summary>A station offset label on the alignment at <paramref name="station"/>, offset 0 (the label is placed
  /// at the alignment point for that station).</summary>
  private static ObjectId CreateAlignmentStationLabel(Autodesk.Civil.DatabaseServices.Alignment alignment, ObjectId styleId, double station, ObjectId markerStyleId)
  {
    double x = 0;
    double y = 0;
    alignment.PointLocation(station, 0, ref x, ref y);
    return Autodesk.Civil.DatabaseServices.StationOffsetLabel.Create(alignment.ObjectId, styleId, markerStyleId, new Point2d(x, y));
  }

  /// <summary>The style named <paramref name="name"/> in one kind of label style; with no name, the first.</summary>
  internal static ObjectId FindNamedStyle(IEnumerable<ObjectId> styles, Transaction transaction, string? name)
  {
    // Child label styles too (LookupUtils.WithChildStyles): "MCP CHILD TEST" under "Station and Offset" was refused
    // as not in the drawing (seen live 2026-12-10).
    var ids = LookupUtils.WithChildStyles(styles, transaction).Select(entry => entry.Id).ToList();
    if (string.IsNullOrWhiteSpace(name))
    {
      return ids.FirstOrDefault();
    }

    var names = new List<string>();
    foreach (var id in ids)
    {
      var styleName = CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead));
      if (string.Equals(styleName, name, StringComparison.OrdinalIgnoreCase))
      {
        return id;
      }

      if (styleName != null)
      {
        names.Add(styleName);
      }
    }

    throw LookupUtils.NotFound("Label style", name, names);
  }

  /// <summary>An object's handle, or null for a null id or an object that can't be opened.</summary>
  private static string? ResolveHandle(Transaction transaction, ObjectId objectId)
  {
    if (objectId == ObjectId.Null)
    {
      return null;
    }

    try
    {
      var dbObject = transaction.GetObject(objectId, OpenMode.ForRead) as DBObject;
      return dbObject == null ? null : CivilObjectUtils.GetHandle(dbObject);
    }
    catch
    {
      return null;
    }
  }

  /// <summary>A network's pipe ids (<paramref name="pipe"/> true) or structure ids, from every member name that
  /// exists (ids can repeat).</summary>
  private static IEnumerable<ObjectId> GetPipeRelatedObjectIds(DBObject network, bool pipe)
  {
    var members = pipe
      ? new[] { "GetPipeIds", "PipeIds", "Pipes", "PipeCollection" }
      : new[] { "GetStructureIds", "StructureIds", "Structures", "StructureCollection" };

    foreach (var name in members)
    {
      var value = CivilObjectUtils.InvokeMethod(network, name) ?? GetNamedMemberValue(network, name);
      foreach (var objectId in CivilObjectUtils.ToObjectIds(value))
      {
        if (objectId != ObjectId.Null)
        {
          yield return objectId;
        }
      }
    }
  }

  /// <summary>An object's label ids, from every one of GetLabelIds/LabelIds/Labels that exists (ids can repeat).
  /// </summary>
  private static IEnumerable<ObjectId> GetLabelIds(object target)
  {
    foreach (var name in new[] { "GetLabelIds", "LabelIds", "Labels" })
    {
      var value = CivilObjectUtils.InvokeMethod(target, name) ?? GetNamedMemberValue(target, name);
      foreach (var objectId in CivilObjectUtils.ToObjectIds(value))
      {
        if (objectId != ObjectId.Null)
        {
          yield return objectId;
        }
      }
    }
  }

  /// <summary>A property or field read by name through Civil3DCompatibility (null when neither exists).</summary>
  private static object? GetNamedMemberValue(object? value, string memberName)
  {
    if (value == null)
    {
      return null;
    }

    return Civil3DCompatibility.GetPropertyValue(value, memberName)
      ?? Civil3DCompatibility.GetFieldValue(value, memberName);
  }

  private static ObjectId GetObjectId(object? value, string propertyName)
  {
    return CivilObjectUtils.GetPropertyValue<ObjectId>(value, propertyName);
  }

  /// <summary>An object's name, or null for a null id or an object that can't be opened.</summary>
  private static string? ResolveObjectName(Transaction transaction, ObjectId objectId)
  {
    if (objectId == ObjectId.Null)
    {
      return null;
    }

    try
    {
      return CivilObjectUtils.GetName(transaction.GetObject(objectId, OpenMode.ForRead));
    }
    catch
    {
      return null;
    }
  }


  /// <summary>A label's text components: name, the style's contents (with its &lt;[...]&gt; fields), whether it is
  /// overridden and the override.</summary>
  private static List<Dictionary<string, object?>> TextComponents(Autodesk.Civil.DatabaseServices.Label label, Transaction transaction)
  {
    var rows = new List<Dictionary<string, object?>>();
    foreach (ObjectId componentId in label.GetTextComponentIds())
    {
      var component = transaction.GetObject(componentId, OpenMode.ForRead) as Autodesk.Civil.DatabaseServices.Styles.LabelStyleTextComponent;
      var overridden = label.IsTextComponentOverriden(componentId);
      rows.Add(new Dictionary<string, object?>
      {
        ["component"] = component?.Name,
        ["styleContents"] = component?.Text.Contents.Value,
        ["overridden"] = overridden,
        ["override"] = overridden ? label.GetTextComponentOverride(componentId) : null,
      });
    }

    return rows;
  }

  /// <summary>
  /// setLabelText (changes the drawing, one undo step): sets the text override of one text component of the Civil 3D
  /// label <c>handle</c> (required) to <c>text</c>, or with <c>clear</c> removes it so the style's text shows again.
  /// <c>component</c> names the text component (the label's only one when left out; with several it is required). Text
  /// may hold the style's &lt;[...]&gt; fields. The labelled object isn't opened, so labels on data-shortcut references
  /// work. Returns the components before and after. CIVIL3D.OBJECT_NOT_FOUND for an unknown handle or component,
  /// CIVIL3D.INVALID_INPUT for an object that isn't a Civil 3D label, neither text nor clear, or a missing component
  /// name. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, LabelsCommand.cs set_text).
  /// </summary>
  public static Task<object?> SetLabelTextAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    var text = PluginRuntime.GetOptionalString(parameters, "text");
    var clear = PluginRuntime.GetOptionalBool(parameters, "clear") ?? false;
    var componentName = PluginRuntime.GetOptionalString(parameters, "component");
    if (text == null && !clear)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give text (the override) or clear: true (back to the style's text).");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      if (!long.TryParse(handle, System.Globalization.NumberStyles.HexNumber, null, out var handleValue)
        || !database.TryGetObjectId(new Handle(handleValue), out var labelId) || labelId.IsErased)
      {
        throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No object with handle '{handle}'.");
      }

      if (transaction.GetObject(labelId, OpenMode.ForWrite) is not Autodesk.Civil.DatabaseServices.Label label)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Object '{handle}' isn't a Civil 3D label.");
      }

      var before = TextComponents(label, transaction);
      var componentIds = label.GetTextComponentIds().Cast<ObjectId>().ToList();
      var names = componentIds.Select(id => (transaction.GetObject(id, OpenMode.ForRead) as Autodesk.Civil.DatabaseServices.Styles.LabelStyleComponent)?.Name ?? "").ToList();
      int index;
      if (componentName == null)
      {
        if (componentIds.Count != 1)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"The label has {componentIds.Count} text components; name one in component: {string.Join(", ", names)}.");
        }

        index = 0;
      }
      else
      {
        index = names.FindIndex(name => string.Equals(name, componentName, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
            $"The label has no text component '{componentName}'. It has: {string.Join(", ", names)}.");
        }
      }

      var targetComponent = componentIds[index];
      if (clear)
      {
        // Civil 3D refuses a blank override and only clears all of them at once (seen live 2026-12-31), so the other
        // components' own texts are put back afterwards.
        var others = componentIds.Where(id => id != targetComponent && label.IsTextComponentOverriden(id))
          .Select(id => (Id: id, Text: label.GetTextComponentOverride(id), Justification: label.GetTextComponentJustificationOverride(id))).ToList();
        if (label.IsTextComponentOverriden(targetComponent)) label.ClearAllTextComponentOverrides();
        foreach (var other in others) label.SetTextComponentOverride(other.Id, other.Text, other.Justification);
        PostCommitVerification.ExpectFact<Autodesk.Civil.DatabaseServices.Label>(labelId, $"{names[index]} shows the style's text",
          l => !l.IsTextComponentOverriden(targetComponent) || string.IsNullOrEmpty(l.GetTextComponentOverride(targetComponent)));
      }
      else
      {
        label.SetTextComponentOverride(targetComponent, text!);
        PostCommitVerification.ExpectText<Autodesk.Civil.DatabaseServices.Label>(labelId, $"{names[index]} text", text!,
          l => l.GetTextComponentOverride(targetComponent), exactCase: true);
      }

      return new Dictionary<string, object?>
      {
        ["handle"] = handle,
        ["component"] = names[index],
        ["before"] = before,
        ["after"] = TextComponents(label, transaction),
        ["updated"] = true,
      };
    });
  }
}
