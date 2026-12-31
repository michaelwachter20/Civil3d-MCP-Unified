// SurfaceEditCommands.cs - edits of a TIN surface's definition that Civil 3D has no direct call for, for civil3d_surface
// (src/tools/domains/surfaceDomain.ts). JSON-RPC methods: surfaceSwapEdges (edges given by a spot on them, as the Swap Edge
// command takes them; EdgeSwapMath plans, Civil 3D swaps), surfaceEditBoundary (type, shape, place, name) and
// surfaceUpdateBoundaries (boundaries linked to their outline). Each is a CivilExecution.WriteAsync: command context,
// document lock, one transaction, one undo step. surfaceCheckEdgeSwaps only looks (a trial that is rolled back;
// EdgeSwapReview judges). The boundary work is Extras/SurfaceBoundaries.cs, shared with the ribbon.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil;
using Autodesk.Civil.DatabaseServices;
using Civil3DMcpPlugin.Extras;

namespace Civil3DMcpPlugin;

/// <summary>Swapping edges, and changing or updating boundaries.</summary>
public static class SurfaceEditCommands
{
  private const int MostSwaps = 500;

  /// <summary>
  /// surfaceSwapEdges: swaps the edges of TIN surface <c>name</c> that the spots <c>points</c> [{x, y}] (1 to 500) are on, in
  /// that order; a later spot is looked up in the triangles the earlier swaps left. A spot must be on its edge, within a
  /// tenth of the edge's length. All or nothing: when any edge can't be swapped (none there, on the border, its two
  /// triangles bend inward, part of a breakline) nothing is changed and the refusal lists every one (CIVIL3D.INVALID_INPUT).
  /// The triangles are read again afterwards to see the new edges are there. Civil 3D keeps each swap by place only: a swap
  /// stops working when the points around it change.
  /// </summary>
  public static Task<object?> SurfaceSwapEdgesAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var spots = (PluginRuntime.GetParameter(parameters, "points") as JsonArray)?.OfType<JsonObject>()
      .Select(point => new EdgeSwapMath.Spot(PluginRuntime.GetRequiredDouble(point, "x"), PluginRuntime.GetRequiredDouble(point, "y"))).ToList();
    if (spots is not { Count: > 0 and <= MostSwaps })
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"points must list 1 to {MostSwaps} spots {{x, y}}, each on the edge to swap.");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name);
      var edges = Edges(surface);
      if (edges.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{surface.Name}' shows no triangles, so it has no edges to swap.");

      // Planned first, so that a spot that can't be done stops all of them before anything changes.
      var plan = new List<(EdgeSwapMath.Edge Old, EdgeSwapMath.Edge New)>();
      var problems = new List<string>();
      foreach (var spot in spots)
      {
        var (edge, distance) = edges.Nearest(spot)!.Value;
        var problem = distance > edge.Length * EdgeSwapMath.Near
          ? $"it is {distance:0.###} from the nearest edge ({Text(edge)}), too far to be sure which one is meant"
          : edges.Swapped(edge).Problem is { } refused ? $"edge {Text(edge)} can't be swapped: {refused}" : null;
        if (problem != null)
        {
          problems.Add($"{spot.X:0.###},{spot.Y:0.###}: {problem}");
          continue;
        }

        plan.Add((edge, edges.Swapped(edge).New!.Value));
        edges.Swap(edge);
      }

      if (problems.Count > 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Nothing was changed. {string.Join("; ", problems)}.");

      foreach (var (old, _) in plan)
      {
        // The spot of an edge's middle can be nearer another edge by a hair, so what is found is compared (seen live).
        var found = surface.FindEdgeAtXY(old.Middle.X, old.Middle.Y);
        if (found == null || !Same(new EdgeSwapMath.Edge(Spot(found.Vertex1), Spot(found.Vertex2)), old))
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D gave another edge for {Text(old)}, so nothing was changed. Swap it by hand (Swap Edge).");
        }

        if (found.IsLocked)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Edge {Text(old)} is part of a breakline, which holds it. Nothing was changed.");
        }

        surface.SwapEdge(found);
      }

      var after = Edges(surface);
      // A swap undone by a later one in the same list isn't expected.
      var missing = plan.Where((swap, i) => !plan.Skip(i + 1).Any(later => later.Old == swap.New) && !after.Has(swap.New)).ToList();
      if (missing.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"Civil 3D didn't swap {missing.Count} of the edges ({Text(missing[0].Old)}), so nothing was changed.");
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["swapped"] = plan.Count,
        ["edges"] = plan.Select(swap => new Dictionary<string, object?> { ["was"] = Text(swap.Old), ["now"] = Text(swap.New) }).ToList(),
        ["note"] = "Civil 3D keeps a swap by its place, not by its points: if the surface's points change around it, check it again (check_edge_swaps).",
      };
    });
  }

  /// <summary>How long the one-by-one part of surfaceCheckEdgeSwaps may take: each swap costs a rebuild.</summary>
  private static readonly TimeSpan OneByOneTime = TimeSpan.FromSeconds(45);

  /// <summary>
  /// surfaceCheckEdgeSwaps: which of the edge swaps in the definition of TIN surface <c>name</c> still work. Reads the
  /// triangles with every swap off and on, in a trial that is rolled back, and turns off by itself each swap that seems to
  /// do nothing. Reports swaps that change nothing, ones that now flip another edge than the one they were made for, ones
  /// the user has turned off, and ones applied after a hide boundary they are inside of, whose triangles then show.
  /// </summary>
  public static Task<object?> SurfaceCheckEdgeSwapsAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    return CivilExecution.MeasureAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name);
      var swaps = new List<(int Place, EdgeSwapMath.Spot At, bool Enabled)>();
      var hides = new List<(int Place, List<EdgeSwapMath.Spot> Ring)>();
      for (var place = 0; place < surface.Operations.Count; place++)
      {
        switch (surface.Operations[place])
        {
          case SurfaceOperationSwapEdge swap:
            swaps.Add((place, new EdgeSwapMath.Spot(swap.MidLocation.X, swap.MidLocation.Y), swap.Enabled));
            break;
          case SurfaceOperationAddBoundary { BoundaryType: SurfaceBoundaryType.Hide, Enabled: true } hide:
            for (var i = 0; i < hide.Count; i++)
            {
              hides.Add((place, hide[i].Vertices.Cast<Autodesk.AutoCAD.Geometry.Point3d>().Select(corner => new EdgeSwapMath.Spot(corner.X, corner.Y)).ToList()));
            }

            break;
        }
      }

      if (swaps.Count == 0) return new Dictionary<string, object?> { ["surfaceName"] = surface.Name, ["swaps"] = 0, ["note"] = "This surface's definition has no edge swaps." };

      // Hidden triangles too: a swap under a hide boundary still works, it only doesn't show.
      EdgeSwapMath Rebuilt()
      {
        surface.Rebuild();
        return Edges(surface, hidden: true);
      }

      var on = swaps.Where(swap => swap.Enabled).ToList();
      void Turn(IEnumerable<(int Place, EdgeSwapMath.Spot At, bool Enabled)> which, bool enabled)
      {
        foreach (var swap in which) surface.Operations[swap.Place].Enabled = enabled;
      }

      var with = Rebuilt();
      var showing = Edges(surface);
      Turn(on, false);
      var without = Rebuilt();
      Turn(on, true);

      var time = System.Diagnostics.Stopwatch.StartNew();
      var (works, nothing, other, shows, unchecked_) = (0, new List<object?>(), new List<object?>(), new List<object?>(), 0);
      foreach (var (swap, finding) in on.Zip(EdgeSwapReview.Judge(without, with, on.Select(swap => swap.At))))
      {
        var row = new Dictionary<string, object?> { ["place"] = swap.Place + 1, ["x"] = swap.At.X, ["y"] = swap.At.Y };
        if (finding.Verdict == EdgeSwapReview.Verdict.NothingSeen)
        {
          if (time.Elapsed > OneByOneTime)
          {
            unchecked_++;
            continue;
          }

          Turn(new[] { swap }, false);
          var same = EdgeSwapReview.Same(Rebuilt(), with);
          Turn(new[] { swap }, true);
          if (same)
          {
            nothing.Add(row);
            continue;
          }
        }

        if (finding.Verdict == EdgeSwapReview.Verdict.OtherEdge)
        {
          row["edgeThereNow"] = Text(finding.Edge!.Value);
          other.Add(row);
        }
        else
        {
          works++;
        }

        // Only swaps later than the hide boundary escape it.
        if (finding.Edge is { } edge && showing.Has(edge) && hides.Any(hide => hide.Place < swap.Place && EdgeSwapReview.Inside(hide.Ring, swap.At))) shows.Add(row);
      }

      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["swaps"] = swaps.Count,
        ["working"] = works,
        ["noLongerApply"] = nothing,
        ["swapAnotherEdge"] = other,
        ["showInsideHideBoundary"] = shows.Count > 0 ? shows : null,
        ["turnedOff"] = swaps.Count - on.Count,
        ["notChecked"] = unchecked_ > 0 ? unchecked_ : null,
        ["note"] = nothing.Count + other.Count + shows.Count == 0 && unchecked_ == 0
          ? "Every swap that is on still does what it was made for. Nothing was changed."
          : ("Nothing was changed. place is the number in the surface's list of operations. "
            + (nothing.Count > 0 ? "noLongerApply change nothing any more: the points around them have changed, or another swap undoes them. " : string.Empty)
            + (other.Count > 0 ? "swapAnotherEdge flip an edge whose middle isn't where the swap was made: look at each. " : string.Empty)
            + (shows.Count > 0 ? "showInsideHideBoundary show triangles inside a hidden area: edit_boundary position=last puts the hide boundary after them. " : string.Empty)
            + (unchecked_ > 0 ? "notChecked seem to do nothing, but checking each takes a rebuild and time ran out." : string.Empty)).TrimEnd(),
      };
    });
  }

  /// <summary>
  /// surfaceEditBoundary: changes a boundary of TIN surface <c>name</c>, which Civil 3D can't do in place: <c>boundary</c>
  /// is its name, or its number in the order they are applied (not needed when there is only one). Any of
  /// <c>boundaryType</c> (outer, hide, show, data_clip), <c>position</c> (first, last), <c>newName</c>, and <c>handle</c>, a
  /// closed outline that gives it a new shape and that it is then linked to. It is added again in the old one's place, with
  /// its name. Rebuilds the surface. CIVIL3D.INVALID_INPUT for nothing to change or a boundary that isn't clear.
  /// </summary>
  public static Task<object?> SurfaceEditBoundaryAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var which = PluginRuntime.GetOptionalString(parameters, "boundary")?.Trim();
    var newName = PluginRuntime.GetOptionalString(parameters, "newName")?.Trim();
    var handle = PluginRuntime.GetOptionalString(parameters, "handle");
    var type = PluginRuntime.GetOptionalString(parameters, "boundaryType") is { } typeText ? BoundaryType(typeText) : (SurfaceBoundaryType?)null;
    var place = PluginRuntime.GetOptionalString(parameters, "position")?.ToLowerInvariant() switch
    {
      null => BoundaryPlace.Same,
      "first" => BoundaryPlace.First,
      "last" => BoundaryPlace.Last,
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "position must be first or last."),
    };
    if (type == null && place == BoundaryPlace.Same && string.IsNullOrEmpty(newName) && string.IsNullOrEmpty(handle))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Say what to change: boundaryType, position, newName or handle (a new outline).");
    }

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surface = Tin(civilDoc, transaction, name);
      var all = SurfaceBoundaries.Of(surface, transaction);
      var found = string.IsNullOrEmpty(which) ? all
        : all.Where(one => string.Equals(one.Operation.Name, which, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } named ? named
        : all.Where(one => one.Number.ToString() == which).ToList();
      if (found.Count != 1)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", all.Count == 0
          ? $"'{surface.Name}' has no boundary."
          : $"{(found.Count == 0 ? $"No boundary '{which}'" : "Say which boundary")} by name or number: {string.Join("; ", all.Select(one => one.Text))}.");
      }

      var (before, oldType) = (found[0].Text, found[0].Operation.BoundaryType);
      var outline = string.IsNullOrEmpty(handle) ? ObjectId.Null : IdOf(database, handle);
      var guid = Guid.Empty;
      Refusals(() => guid = SurfaceBoundaries.Change(surface, transaction, found[0], type, place, newName, outline).Guid);
      surface.Rebuild();
      var now = SurfaceBoundaries.Of(surface, transaction);
      var changed = now.First(one => one.Operation.Guid == guid);
      var (wanted, spot) = (changed.Operation.BoundaryType, changed.Place);
      PostCommitVerification.ExpectFact<TinSurface>(surface.ObjectId, $"the {changed.TypeName} boundary is in its place",
        saved => saved.Operations.Count > spot && saved.Operations[spot] is SurfaceOperationAddBoundary there && there.BoundaryType == wanted);
      return new Dictionary<string, object?>
      {
        ["surfaceName"] = surface.Name,
        ["before"] = before,
        ["after"] = changed.Text,
        ["boundaries"] = now.Select(one => one.Text).ToList(),
        ["linkedTo"] = changed.LinkedTo.IsNull ? null : changed.LinkedTo.Handle.ToString(),
        ["note"] = changed.LinkedTo.IsNull && type is { } given && given != oldType
          ? "No outline with this boundary's corners was found, so it is a fixed shape now. Give handle to tie it to an outline." : null,
      };
    });
  }

  /// <summary>
  /// surfaceUpdateBoundaries: reads the outlines of linked boundaries again (surface <c>name</c>, or every TIN surface) and
  /// gives the boundaries whose outline changed its new shape, in the same place, rebuilding those surfaces. A boundary is
  /// linked by add_boundary_from_object with <c>link</c>, edit_boundary with <c>handle</c>, or the user's C3DBOUNDARYLINK.
  /// </summary>
  public static Task<object?> SurfaceUpdateBoundariesAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetOptionalString(parameters, "name");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var surfaces = string.IsNullOrEmpty(name)
        ? civilDoc.GetSurfaceIds().Cast<ObjectId>().Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<TinSurface>().ToList()
        : new List<TinSurface> { Tin(civilDoc, transaction, name, OpenMode.ForRead) };
      var results = new List<Dictionary<string, object?>>();
      var problems = new List<string>();
      var updated = 0;
      foreach (var surface in surfaces.Where(one => SurfaceBoundaries.HasLinks(one, transaction)))
      {
        BoundaryUpdate result = null!;
        Refusals(() => result = SurfaceBoundaries.Update(surface.ObjectId, transaction));
        updated += result.Updated;
        problems.AddRange(result.Problems);
        results.Add(new Dictionary<string, object?> { ["surfaceName"] = surface.Name, ["updated"] = result.Updated, ["unchanged"] = result.Unchanged });
      }

      if (updated == 0 && results.All(one => one["unchanged"] is 0)) CivilExecution.MarkRunKeptNothing();
      return new Dictionary<string, object?>
      {
        ["updated"] = updated,
        ["surfaces"] = results,
        ["problems"] = problems.Count > 0 ? problems : null,
        ["note"] = results.Count == 0 ? "No linked boundaries here: add one with add_boundary_from_object link=true." : null,
      };
    });
  }

  /// <summary>outer, hide, show or data_clip as Civil 3D's type.</summary>
  internal static SurfaceBoundaryType BoundaryType(string text) => text.Trim().ToLowerInvariant() switch
  {
    "outer" => SurfaceBoundaryType.Outer,
    "hide" => SurfaceBoundaryType.Hide,
    "show" => SurfaceBoundaryType.Show,
    "data_clip" => SurfaceBoundaryType.DataClip,
    _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "boundaryType must be outer, hide, show or data_clip."),
  };

  /// <summary>Runs shared boundary work, its refusals answered as the AI's bad input.</summary>
  internal static void Refusals(Action work)
  {
    try { work(); }
    catch (InvalidOperationException refused) { throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", refused.Message); }
  }

  private static TinSurface Tin(Autodesk.Civil.ApplicationServices.CivilDocument civilDoc, Transaction transaction, string name, OpenMode mode = OpenMode.ForWrite)
  {
    var surface = CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, name, OpenMode.ForRead);
    if (surface is not TinSurface tin) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{surface.Name}' is a {surface.GetType().Name}; this works on TIN surfaces.");
    if (mode == OpenMode.ForWrite)
    {
      CivilObjectUtils.RequireOwnGeometry(tin);
      CivilObjectUtils.RequireEditable(tin, transaction);
      tin.UpgradeOpen();
    }

    return tin;
  }

  private static ObjectId IdOf(Database database, string handle) =>
    long.TryParse(handle, System.Globalization.NumberStyles.HexNumber, null, out var value) && database.TryGetObjectId(new Handle(value), out var id) && !id.IsErased
      ? id : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No object with handle '{handle}'.");

  /// <summary>The edges of the triangles that show. Walking the triangles of a surface without any closes Civil 3D.</summary>
  private static EdgeSwapMath Edges(TinSurface surface, bool hidden = false)
  {
    var triangles = surface.GetTriangles(hidden);
    return new EdgeSwapMath(triangles.Count == 0 ? Array.Empty<(EdgeSwapMath.Spot, EdgeSwapMath.Spot, EdgeSwapMath.Spot)>()
      : triangles.Select(triangle => (Spot(triangle.Vertex1), Spot(triangle.Vertex2), Spot(triangle.Vertex3))).ToList());
  }

  private static EdgeSwapMath.Spot Spot(TinSurfaceVertex vertex)
  {
    var location = vertex.Location;
    return new EdgeSwapMath.Spot(location.X, location.Y);
  }

  private static bool Same(EdgeSwapMath.Edge one, EdgeSwapMath.Edge other) => one.A.To(other.A) < 1e-6 && one.B.To(other.B) < 1e-6;

  private static string Text(EdgeSwapMath.Edge edge) => $"{edge.A.X:0.###},{edge.A.Y:0.###} to {edge.B.X:0.###},{edge.B.Y:0.###}";
}
