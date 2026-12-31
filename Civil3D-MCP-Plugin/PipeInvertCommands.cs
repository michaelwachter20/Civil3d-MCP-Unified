// PipeInvertCommands.cs - setting a gravity pipe's inverts or slope, for civil3d_pipe set_pipe_inverts
// (src/tools/domains/pipeDomain.ts). JSON-RPC method: setPipeInverts, a CivilExecution.WriteAsync (one undo step)
// checked again after the commit. Which end moves is worked out in PipeMath.InvertsAfter (no Autodesk types, tested
// without Civil 3D). Idea from the 2026-12-29 review of arihov/civil3d-mcp-bridge; written fresh.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Moves the ends of a gravity pipe up or down to asked-for inverts or a slope.</summary>
public static class PipeInvertCommands
{
  /// <summary>
  /// setPipeInverts: pipe <c>pipeName</c> of network <c>networkName</c> (both required) gets <c>startInvert</c> and/or
  /// <c>endInvert</c> (drawing elevations of the inside bottom), or <c>slopePercent</c> (the fall from start to end,
  /// positive downhill toward the end) with one invert, or with <c>hold</c> start | end saying which end stays. One
  /// invert alone leaves the other end where it is. Only elevations change: the ends stay where they are in plan and
  /// stay on their structures, and no other pipe moves. Civil 3D may fit a structure's rim or sump to the pipe; the answer
  /// says when it did. It has the inverts and slope before and after, the other pipes at each structure, and warnings
  /// for what the change may upset (a pipe outside its structure, a pipe that now runs the other way).
  /// CIVIL3D.INVALID_INPUT for too much or too little asked, CIVIL3D.OBJECT_NOT_FOUND, CIVIL3D.READ_ONLY_OBJECT for a
  /// data-shortcut reference.
  /// </summary>
  public static Task<object?> SetPipeInvertsAsync(JsonObject? parameters)
  {
    var networkName = PluginRuntime.GetRequiredString(parameters, "networkName");
    var pipeName = PluginRuntime.GetRequiredString(parameters, "pipeName");
    var startInvert = PluginRuntime.GetOptionalDouble(parameters, "startInvert");
    var endInvert = PluginRuntime.GetOptionalDouble(parameters, "endInvert");
    var slopePercent = PluginRuntime.GetOptionalDouble(parameters, "slopePercent");
    var hold = PluginRuntime.GetOptionalString(parameters, "hold");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var network = PipeNetworkCommands.FindPipeNetworkByName(civilDoc, transaction, networkName, OpenMode.ForRead);
      var pipe = PipeNetworkCommands.FindPipeByName(network, transaction, pipeName, OpenMode.ForRead);
      CivilObjectUtils.RequireOwnGeometry(pipe);
      CivilObjectUtils.RequireEditable(pipe, transaction);

      var before = (Start: PipeHydraulicsCommands.InvertIn(pipe), End: PipeHydraulicsCommands.InvertOut(pipe));
      var planLength = PlanLength(pipe);
      var (newStart, newEnd, problem) = PipeMath.InvertsAfter(planLength, before.Start, before.End, startInvert, endInvert, slopePercent, hold);
      if (problem != null) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", problem);

      // Civil 3D fits a structure to its pipes: it can lift the rim over a raised pipe or take the sump down to a lowered one.
      var fitBefore = new[] { Fit(transaction, pipe.StartStructureId), Fit(transaction, pipe.EndStructureId) };

      // The ends are on the centerline, half the inside height above the invert.
      var half = pipe.InnerHeight / 2;
      pipe.UpgradeOpen();
      pipe.StartPoint = new Point3d(pipe.StartPoint.X, pipe.StartPoint.Y, newStart + half);
      pipe.EndPoint = new Point3d(pipe.EndPoint.X, pipe.EndPoint.Y, newEnd + half);
      PostCommitVerification.ExpectNumber<Pipe>(pipe.ObjectId, "start invert", newStart, PipeHydraulicsCommands.InvertIn, 1e-4);
      PostCommitVerification.ExpectNumber<Pipe>(pipe.ObjectId, "end invert", newEnd, PipeHydraulicsCommands.InvertOut, 1e-4);

      var warnings = new List<string>();
      var slopeBefore = Slope(before.Start, before.End, planLength);
      var slopeAfter = Slope(newStart, newEnd, planLength);
      if (slopeBefore is { } was && slopeAfter is { } now && was * now < 0)
      {
        warnings.Add($"The pipe now falls the other way: {was:0.###}% before, {now:0.###}% after (positive = down toward the end).");
      }

      if (slopeAfter is 0) warnings.Add("The pipe is now flat.");
      return new Dictionary<string, object?>
      {
        ["networkName"] = network.Name,
        ["pipeName"] = pipe.Name,
        ["before"] = new Dictionary<string, object?> { ["startInvert"] = Math.Round(before.Start, 4), ["endInvert"] = Math.Round(before.End, 4), ["slopePercent"] = slopeBefore },
        ["after"] = new Dictionary<string, object?> { ["startInvert"] = Math.Round(newStart, 4), ["endInvert"] = Math.Round(newEnd, 4), ["slopePercent"] = slopeAfter },
        ["planLength"] = Math.Round(planLength, 4),
        ["startStructure"] = AtStructure(transaction, pipe, pipe.StartStructureId, newStart, fitBefore[0], warnings),
        ["endStructure"] = AtStructure(transaction, pipe, pipe.EndStructureId, newEnd, fitBefore[1], warnings),
        ["warnings"] = warnings,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = "No other pipe moved. Check the other pipes at its structures (otherPipes), and the cover with civil3d_qc check_pipe_network.",
      };
    });
  }

  /// <summary>The horizontal length the slope is measured on: between the ends, or along the curve of a curved pipe.</summary>
  private static double PlanLength(Pipe pipe)
  {
    var chord = Math.Sqrt(Math.Pow(pipe.EndPoint.X - pipe.StartPoint.X, 2) + Math.Pow(pipe.EndPoint.Y - pipe.StartPoint.Y, 2));
    return pipe.SubEntityType == PipeSubEntityType.Curved ? Math.Max(chord, pipe.Length2DCenterToCenter) : chord;
  }

  private static double? Slope(double start, double end, double planLength) =>
    planLength < 1e-9 ? null : Math.Round((start - end) / planLength * 100.0, 4);

  /// <summary>A structure's rim and sump; null for a loose end or a null structure, which has neither.</summary>
  private static (double Rim, double Sump)? Fit(Transaction transaction, ObjectId structureId)
  {
    if (structureId.IsNull) return null;
    var structure = CivilObjectUtils.GetRequiredObject<Structure>(transaction, structureId, OpenMode.ForRead);
    return structure.PartType == PartType.StructNull ? null : (structure.RimElevation, structure.SumpElevation);
  }

  /// <summary>The structure at one end with its rim and sump and the other pipes in it. Warns when Civil 3D moved the rim
  /// or the sump to fit the pipe (seen live 2026-12-31: a rim lifted for a pipe stayed up when the pipe went down again),
  /// and when the pipe still lies below the sump or its top above the rim. Null for a loose end.</summary>
  private static Dictionary<string, object?>? AtStructure(Transaction transaction, Pipe pipe, ObjectId structureId, double invert, (double Rim, double Sump)? before, List<string> warnings)
  {
    if (structureId.IsNull) return null;
    var structure = CivilObjectUtils.GetRequiredObject<Structure>(transaction, structureId, OpenMode.ForRead);
    if (before is { } old)
    {
      if (Math.Abs(structure.RimElevation - old.Rim) > 1e-4)
      {
        warnings.Add($"Civil 3D moved the rim of '{structure.Name}' from {old.Rim:0.###} to {structure.RimElevation:0.###} to fit the pipe. It doesn't go back by itself: undo this step, or set the rim again.");
      }

      if (Math.Abs(structure.SumpElevation - old.Sump) > 1e-4)
      {
        warnings.Add($"Civil 3D moved the sump of '{structure.Name}' from {old.Sump:0.###} to {structure.SumpElevation:0.###} with the pipe.");
      }
    }

    // A null structure has no rim or sump of its own to compare with.
    if (structure.PartType != PartType.StructNull)
    {
      if (invert < structure.SumpElevation - 1e-4)
      {
        warnings.Add($"The pipe's invert {invert:0.###} is below the sump of '{structure.Name}' ({structure.SumpElevation:0.###}): the structure needs to go deeper.");
      }

      if (invert + pipe.InnerHeight > structure.RimElevation + 1e-4)
      {
        warnings.Add($"The top of the pipe ({invert + pipe.InnerHeight:0.###}) is above the rim of '{structure.Name}' ({structure.RimElevation:0.###}).");
      }
    }

    var others = new List<Dictionary<string, object?>>();
    for (var index = 0; index < structure.ConnectedPipesCount; index++)
    {
      if (Civil3DCompatibility.GetIndexedPropertyValue(structure, "ConnectedPipe", index) is not ObjectId otherId || otherId == pipe.ObjectId) continue;
      if (transaction.GetObject(otherId, OpenMode.ForRead) is not Pipe other) continue;
      others.Add(new Dictionary<string, object?>
      {
        ["name"] = other.Name,
        ["invertHere"] = Math.Round(other.StartStructureId == structureId ? PipeHydraulicsCommands.InvertIn(other) : PipeHydraulicsCommands.InvertOut(other), 4),
      });
    }

    return new Dictionary<string, object?>
    {
      ["name"] = structure.Name,
      ["rimElevation"] = Math.Round(structure.RimElevation, 4),
      ["sumpElevation"] = Math.Round(structure.SumpElevation, 4),
      ["rimBefore"] = before is { } earlier ? Math.Round(earlier.Rim, 4) : null,
      ["sumpBefore"] = before is { } previous ? Math.Round(previous.Sump, 4) : null,
      ["otherPipes"] = others,
    };
  }
}
