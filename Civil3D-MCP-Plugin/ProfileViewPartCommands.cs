// ProfileViewPartCommands.cs - profileViewAddPipeParts (civil3d_pipe action=add_to_profile_view and automate_profile_view,
// src/tools/domains/pipeDomain.ts): draws chosen pipes and structures of a gravity network in a profile view and labels
// them. One CivilExecution.WriteAsync (one undo step). Idea from the review of arihov/civil3d-mcp-bridge (MIT) and
// medmonie's server (ideas only); written fresh, 2026-12-29. No file access.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Drawing a pipe run in a profile view, with labels.</summary>
public static class ProfileViewPartCommands
{
  /// <summary>
  /// profileViewAddPipeParts (changes the drawing, one undo step): draws parts of gravity network <c>networkName</c> in
  /// model-space profile view <c>profileViewName</c> (both required). Which parts must be said, one way: the run from
  /// <c>startStructure</c> to <c>endStructure</c> (Civil 3D's shortest path), <c>partNames</c>, or <c>allParts</c> true.
  /// Parts beyond the view's stations aren't drawn (<c>outsideView</c>). Pipes and structures get a label unless
  /// <c>labels</c> is false, in <c>pipeLabelStyle</c> / <c>structureLabelStyle</c>, else the network's profile label
  /// style, else the drawing's default; a part that already has one in this view keeps it. A part whose drawing in
  /// this view can't be told from another view's isn't labelled, and is listed. CIVIL3D.INVALID_INPUT when no or more
  /// than one way is given or nothing is alongside the view; CIVIL3D.OBJECT_NOT_FOUND for an unknown name;
  /// CIVIL3D.API_ERROR when Civil 3D refuses a part (nothing kept).
  /// </summary>
  public static Task<object?> AddPipePartsAsync(JsonObject? parameters)
  {
    var viewName = PluginRuntime.GetRequiredString(parameters, "profileViewName");
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var startName = PluginRuntime.GetOptionalString(parameters, "startStructure");
    var endName = PluginRuntime.GetOptionalString(parameters, "endStructure");
    var partNames = (PluginRuntime.GetParameter(parameters, "partNames") as JsonArray)?
      .Select(node => node?.GetValue<string>()).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!)
      .Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();
    var allParts = PluginRuntime.GetOptionalBool(parameters, "allParts") ?? false;
    var labels = PluginRuntime.GetOptionalBool(parameters, "labels") ?? true;
    var pipeLabelStyle = PluginRuntime.GetOptionalString(parameters, "pipeLabelStyle");
    var structureLabelStyle = PluginRuntime.GetOptionalString(parameters, "structureLabelStyle");
    var isRun = !string.IsNullOrWhiteSpace(startName) || !string.IsNullOrWhiteSpace(endName);
    if ((isRun ? 1 : 0) + (partNames.Count > 0 ? 1 : 0) + (allParts ? 1 : 0) != 1
      || isRun && (string.IsNullOrWhiteSpace(startName) || string.IsNullOrWhiteSpace(endName)))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "Say which parts to draw, one way: startStructure and endStructure (the run between them), partNames, or allParts=true for the whole network.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var viewId = ProfileEditCommands.FindProfileViewByName(civilDoc, transaction, viewName).ObjectId;
      var view = CivilObjectUtils.GetRequiredObject<ProfileView>(transaction, viewId, OpenMode.ForWrite);
      var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, view.AlignmentId, OpenMode.ForRead);
      var network = PipeNetworkCommands.FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForRead);
      var chosen = ChooseParts(transaction, network, startName, endName, partNames);

      // The styles before anything is drawn, so an unknown name changes nothing.
      var pipeStyleId = labels ? LabelStyle(network.PipeProfileLabelStyleId, () => LookupUtils.GetPipeLabelStyleId(civilDoc, transaction, pipeLabelStyle), pipeLabelStyle) : ObjectId.Null;
      var structureStyleId = labels ? LabelStyle(network.StructureProfileLabelStyleId, () => LookupUtils.GetStructureLabelStyleId(civilDoc, transaction, structureLabelStyle), structureLabelStyle) : ObjectId.Null;

      var drawnBefore = PartsInViews(database, transaction);
      var added = new List<string>();
      var alreadyDrawn = new List<string>();
      var outsideView = new List<string>();
      var newlyDrawn = new HashSet<ObjectId>();
      var largestOffset = 0.0;
      foreach (var part in chosen)
      {
        if (part.GetProfileViewsDisplayingMe().Contains(viewId))
        {
          alreadyDrawn.Add(part.Name);
          continue;
        }

        var places = PlacesOf(part).Select(point => StationOffset(alignment, point)).ToList();
        // A pipe can also cross the whole view with both ends outside it.
        var stations = places.Where(place => place.HasValue).Select(place => place!.Value.Station).ToList();
        var alongside = stations.Count > 0 && (stations.Count == places.Count
          ? stations.Min() <= view.StationEnd + 1e-6 && stations.Max() >= view.StationStart - 1e-6
          : stations.Any(station => station >= view.StationStart - 1e-6 && station <= view.StationEnd + 1e-6));
        if (!alongside)
        {
          outsideView.Add(part.Name);
          continue;
        }

        largestOffset = Math.Max(largestOffset, places.Max(place => Math.Abs(place?.Offset ?? 0)));
        try
        {
          part.UpgradeOpen();
          part.AddToProfileView(viewId);
        }
        catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or ArgumentException or InvalidOperationException)
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D refused to draw '{part.Name}' in profile view '{view.Name}' ({exception.Message}). Nothing was changed.");
        }

        added.Add(part.Name);
        newlyDrawn.Add(part.ObjectId);
        PostCommitVerification.ExpectFact<Part>(part.ObjectId, $"'{part.Name}' drawn in profile view '{view.Name}'",
          saved => saved.GetProfileViewsDisplayingMe().Contains(viewId));
      }

      if (added.Count == 0 && alreadyDrawn.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"None of the {chosen.Count} part(s) is alongside profile view '{view.Name}' (stations {view.StationStart:0.###} to {view.StationEnd:0.###} of '{alignment.Name}'). Nothing was changed.");
      }

      var labelled = new List<string>();
      var labelledBefore = 0;
      var notLabelled = new List<string>();
      var notFound = 0;
      if (labels)
      {
        var drawnNow = PartsInViews(database, transaction);
        var withLabel = PipeProfileLabel.GetAvailableLabelIds(viewId).Cast<ObjectId>()
          .Concat(StructureProfileLabel.GetAvailableLabelIds(viewId).Cast<ObjectId>())
          .Select(id => CivilObjectUtils.GetRequiredObject<PartProfileLabel>(transaction, id, OpenMode.ForRead).FeatureId)
          .ToHashSet();
        foreach (var part in chosen.Where(part => newlyDrawn.Contains(part.ObjectId) || part.GetProfileViewsDisplayingMe().Contains(viewId)))
        {
          var candidates = drawnNow.GetValueOrDefault(part.ObjectId) ?? new List<ObjectId>();
          if (newlyDrawn.Contains(part.ObjectId)) candidates = candidates.Except(drawnBefore.GetValueOrDefault(part.ObjectId) ?? new List<ObjectId>()).ToList();
          if (candidates.Any(withLabel.Contains))
          {
            labelledBefore++;
            continue;
          }

          // A part drawn in several views has one drawing in each, and a drawing doesn't say which view it is in.
          if (candidates.Count != 1)
          {
            notLabelled.Add(part.Name);
            if (candidates.Count == 0) notFound++;
            continue;
          }

          try
          {
            // The two take their ids in opposite order.
            if (part is Pipe)
            {
              if (pipeStyleId.IsNull) PipeProfileLabel.Create(candidates[0], viewId); else PipeProfileLabel.Create(candidates[0], viewId, 0.5, pipeStyleId);
            }
            else if (structureStyleId.IsNull) StructureProfileLabel.Create(viewId, candidates[0]);
            else StructureProfileLabel.Create(viewId, candidates[0], structureStyleId);
          }
          catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or ArgumentException or InvalidOperationException)
          {
            throw new JsonRpcDispatchException("CIVIL3D.API_ERROR",
              $"Civil 3D refused a label for '{part.Name}' in profile view '{view.Name}' ({exception.Message}). Nothing was changed; labels=false draws the parts without labels.");
          }

          labelled.Add(part.Name);
        }
      }

      return new Dictionary<string, object?>
      {
        ["profileViewName"] = view.Name,
        ["networkName"] = network.Name,
        ["alignmentName"] = alignment.Name,
        ["drawn"] = added,
        ["alreadyDrawn"] = alreadyDrawn,
        ["outsideView"] = outsideView,
        ["labelled"] = labelled.Count,
        ["alreadyLabelled"] = labelledBefore,
        ["notLabelled"] = notLabelled,
        ["largestOffset"] = Math.Round(largestOffset, 3),
        ["note"] = notLabelled.Count == 0
          ? null
          : "Label the parts in notLabelled by hand: "
            + (notLabelled.Count > notFound ? $"{notLabelled.Count - notFound} are drawn in more than one profile view, and Civil 3D doesn't say which drawing belongs to which view. " : string.Empty)
            + (notFound > 0 ? $"For {notFound}, the drawing in this view wasn't found." : string.Empty),
      };
    });
  }

  /// <summary>The parts asked for, each once: the run, the named ones, or all. Names are matched ignoring case; a name
  /// that a pipe and a structure share means both.</summary>
  private static List<Part> ChooseParts(Transaction transaction, Network network, string? startName, string? endName, IReadOnlyList<string> partNames)
  {
    if (!string.IsNullOrWhiteSpace(startName))
    {
      var start = PipeNetworkCommands.FindStructureByName(network, transaction, startName, OpenMode.ForRead);
      var end = PipeNetworkCommands.FindStructureByName(network, transaction, endName!, OpenMode.ForRead);
      if (start.ObjectId == end.ObjectId)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "startStructure and endStructure are the same structure.");
      }

      ObjectIdCollection path;
      try
      {
        var length = 0.0;
        path = Network.FindShortestNetworkPath(start.ObjectId, end.ObjectId, ref length);
      }
      catch (Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or ArgumentException or InvalidOperationException)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Civil 3D found no run from '{start.Name}' to '{end.Name}' ({exception.Message}): they must be connected by pipes.");
      }

      if (path.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No run of pipes connects '{start.Name}' to '{end.Name}'.");
      }

      return path.Cast<ObjectId>().Append(start.ObjectId).Append(end.ObjectId).Distinct()
        .Select(id => CivilObjectUtils.GetRequiredObject<Part>(transaction, id, OpenMode.ForRead)).ToList();
    }

    var all = network.GetPipeIds().Cast<ObjectId>().Concat(network.GetStructureIds().Cast<ObjectId>())
      .Select(id => CivilObjectUtils.GetRequiredObject<Part>(transaction, id, OpenMode.ForRead)).ToList();
    if (partNames.Count == 0) return all;

    var unknown = partNames.FirstOrDefault(name => !all.Any(part => string.Equals(part.Name, name, StringComparison.OrdinalIgnoreCase)));
    if (unknown != null) throw LookupUtils.NotFound("Pipe or structure", unknown, all.Select(part => part.Name), $"in network '{network.Name}'");
    return all.Where(part => partNames.Contains(part.Name, StringComparer.OrdinalIgnoreCase)).ToList();
  }

  /// <summary>The style named, else the network's own profile label style; Null lets Civil 3D use the drawing's default.</summary>
  private static ObjectId LabelStyle(ObjectId networkStyleId, Func<ObjectId> named, string? name) =>
    !string.IsNullOrWhiteSpace(name) ? named() : networkStyleId.IsNull || networkStyleId.IsErased ? ObjectId.Null : networkStyleId;

  /// <summary>Every drawing of a pipe or structure in a profile view (ProfileViewPart), by the part it draws.</summary>
  private static Dictionary<ObjectId, List<ObjectId>> PartsInViews(Database database, Transaction transaction)
  {
    var found = new Dictionary<ObjectId, List<ObjectId>>();
    var wanted = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(ProfileViewPart));
    var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead);
    foreach (ObjectId id in modelSpace)
    {
      if (id.IsErased || !id.ObjectClass.IsDerivedFrom(wanted)) continue;
      var drawing = CivilObjectUtils.GetRequiredObject<ProfileViewPart>(transaction, id, OpenMode.ForRead);
      if (!found.TryGetValue(drawing.ModelPartId, out var list)) found[drawing.ModelPartId] = list = new List<ObjectId>();
      list.Add(id);
    }

    return found;
  }

  private static IEnumerable<Point3d> PlacesOf(Part part) => part is Pipe pipe ? new[] { pipe.StartPoint, pipe.EndPoint } : new[] { ((Structure)part).Position };

  /// <summary>Station and offset, or null beyond the alignment's ends.</summary>
  private static (double Station, double Offset)? StationOffset(Alignment alignment, Point3d point)
  {
    try
    {
      return AlignmentCommands.StationOffsetOf(alignment, point.X, point.Y);
    }
    catch (JsonRpcDispatchException)
    {
      return null;
    }
  }
}
