// LabelFix.cs - moves point labels out of the clashes LabelCheck found, each to the nearest clear spot around its own
// point. Only the label moves (CogoPoint.LabelLocation); the point's position and data never do, and that is checked.
// Plan works everything out without changing the drawing: a spot is tried by really placing the label and measuring it
// (Civil 3D lays a dragged label out differently on each side), and every try is rolled back, because each measurement
// leaves hidden blocks in the drawing (hundreds of thousands in a big one, seen live). A try is slow, so once a side has
// been measured, the other spots on it are worked out from that and only a promising one is tried. Apply then makes the
// moves in one go. A label has one place for the whole drawing, so a spot must not make things worse in any other
// viewport of the sheet that shows it. A label placed by hand stays if the other one can move; a pinned label, one on a
// locked layer, and one whose point isn't in the viewport always stay. Runs in the C3DLABELFIX command, so one Undo
// takes it all back.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin.Extras;

/// <summary>Finds clear spots for the point labels of one sheet (or the model tab).</summary>
internal sealed class LabelFix
{
  /// <summary>Spots that are clear here but spoil another viewport, before a label is given up: each costs a trip there.</summary>
  private const int TripsPerLabel = 8;

  /// <summary>Tries that share one rolled-back transaction: rolling back costs more than a try itself.</summary>
  private const int TriesPerTransaction = 200;

  private readonly Document _document;
  private readonly ViewportVisit _visit;
  private readonly IReadOnlyList<Scene> _scenes;
  private readonly Dictionary<ObjectId, Point3d> _plan = new();

  /// <summary>A label as it was measured on one side of its point, in one viewport.</summary>
  private readonly Dictionary<(ObjectId Id, int View, (int, int) Side), (P2 Step, Shape Shape)> _learned = new();

  private Transaction? _tries;
  private int _tried;

  private LabelFix(Document document, ViewportVisit visit, IReadOnlyList<Scene> scenes) => (_document, _visit, _scenes) = (document, visit, scenes);
  /// <summary>Works out which labels go where. The scenes are the viewports to clear; the drawing isn't changed.</summary>
  public static IReadOnlyDictionary<ObjectId, Point3d> Plan(Document document, ViewportVisit visit, IReadOnlyList<Scene> scenes)
  {
    var fix = new LabelFix(document, visit, scenes);
    try
    {
      foreach (var scene in scenes) fix.Clear(scene);
    }
    finally
    {
      fix.RollBackTries();
    }

    return fix._plan;
  }

  /// <summary>Moves the labels to their planned places, all or none.</summary>
  public static void Apply(Document document, IReadOnlyDictionary<ObjectId, Point3d> plan)
  {
    using var transaction = document.TransactionManager.StartTransaction();
    foreach (var (id, spot) in plan)
    {
      var point = (CogoPoint)transaction.GetObject(id, OpenMode.ForWrite);
      var location = point.Location;
      Place(point, spot);
      if (!point.Location.IsEqualTo(location)) throw new InvalidOperationException("A point itself moved with its label, so nothing was kept.");
    }

    transaction.Commit();
  }

  private void Clear(Scene scene)
  {
    Enter(scene);
    var moves = new List<Box2>();
    var failed = new Dictionary<ObjectId, int>();
    // First only spots that are clear of everything. What is left sits in a cluster, where every way out crosses a label
    // that hasn't moved yet: from the second pass a leader may run through those. Later passes go on while labels move.
    for (var pass = 0; pass < 6; pass++)
    {
      var movesBefore = moves.Count;
      var tried = new HashSet<ObjectId>();
      var clashes = scene.Find();
      using var progress = new ProgressMeter();
      progress.SetLimit(clashes.Count + 1);
      progress.Start("Finding clear spots");
      try
      {
        foreach (var clash in clashes)
        {
          progress.MeterProgress();
          StopOnEsc();
          // An earlier move may have cleared it.
          if ((clash.Other == null ? scene.EdgeClash(clash.Label) : scene.Between(clash.Label, clash.Other)) == null) continue;
          foreach (var label in new[] { clash.Label, clash.Other })
          {
            if (label is not { Kind: DrawnKind.PointLabel } || _plan.ContainsKey(label.Id) || !tried.Add(label.Id)) continue;
            var reach = Reach(scene, label);
            // Nothing moved near it since it was last tried, so the answer would be the same.
            if (pass > 1 && failed.TryGetValue(label.Id, out var seen) && !moves.Skip(seen).Any(reach.Touches)) continue;
            var old = label.Box;
            if (TryMove(scene, label, reach, cluster: pass > 0))
            {
              moves.Add(old);
              moves.Add(label.Box);
              break;
            }

            failed[label.Id] = moves.Count;
          }
        }
      }
      finally
      {
        progress.Stop();
      }

      if (pass > 0 && moves.Count == movesBefore) break;
    }
  }

  /// <summary>Everywhere the label could come.</summary>
  private static Box2 Reach(Scene scene, Drawn label)
  {
    var size = Math.Max(label.Box.MaxX - label.Box.MinX, label.Box.MaxY - label.Box.MinY);
    return Box2.Empty.With(label.Anchor).Grown(LabelMath.FurthestMove * scene.TextHeight + size);
  }

  private bool TryMove(Scene scene, Drawn label, Box2 reach, bool cluster)
  {
    if (!LabelMath.Inside(label.Anchor, scene.View.Edge) || !MayMove(label.Id, out var elevation)) return false;
    var neighbours = scene.Items.Where(item => item.Box.Touches(reach) || item.Marker.Length > 0 && reach.Contains(item.Anchor)).ToList();
    var elsewhere = _scenes.Where(other => other != scene)
      .SelectMany(other => other.Items.Where(item => item.Id == label.Id).Select(item => (Scene: other, Item: item, Before: other.ClashesOf(item, other.Items))))
      .ToList();
    // The labels it is tangled up with that may still move away themselves.
    var tangle = neighbours.Where(other => cluster && other is { Kind: DrawnKind.PointLabel, Dragged: false } && other != label
      && !_plan.ContainsKey(other.Id) && scene.Between(label, other) != null).ToHashSet();
    var clashesBefore = scene.ClashesOf(label, neighbours).Count;
    bool Works(Shape shape)
    {
      label.Shape = shape;
      return scene.IsClear(label, neighbours, tangle) && scene.ClashesOf(label, neighbours).Count < clashesBefore;
    }

    var before = label.Shape;
    var trips = 0;
    foreach (var step in LabelMath.Spots(Box2.Of(label.Block).Center - label.Anchor, scene.TextHeight))
    {
      var spot = scene.View.ToWorld(label.Anchor + step, elevation);
      if (_learned.TryGetValue(Key(scene, label, step), out var known))
      {
        // Cheapest first: most spots are simply taken.
        var by = step - known.Step;
        if (!scene.Fits(label, known.Shape.Block.Select(corner => corner + by).ToArray(), neighbours)) continue;
        if (!Works(known.Shape.Slid(label.Anchor, known.Step, step)) || elsewhere.Any(other => SpoilsForSure(other.Scene, other.Item, other.Before, spot))) continue;
      }

      StopOnEsc();
      if (Try(scene, label, spot) is not { } shape) break;
      if (!Works(shape)) continue;
      if (elsewhere.Count == 0 || WorksElsewhere(elsewhere, spot, scene))
      {
        _plan[label.Id] = spot;
        return true;
      }

      if (++trips >= TripsPerLabel) break;
    }

    label.Shape = before;
    return false;
  }

  /// <summary>Whether a spot makes another viewport worse, as far as earlier tries there tell. Saves going there.</summary>
  private bool SpoilsForSure(Scene scene, Drawn item, HashSet<Drawn?> before, Point3d spot)
  {
    var step = scene.View.FromWorld(spot) - item.Anchor;
    if (!_learned.TryGetValue(Key(scene, item, step), out var known)) return false;
    var old = item.Shape;
    item.Shape = known.Shape.Slid(item.Anchor, known.Step, step);
    var spoils = !scene.ClashesOf(item, scene.Items).IsSubsetOf(before);
    item.Shape = old;
    return spoils;
  }

  /// <summary>Whether the label clashes with nothing new in the other viewports that show it (fewer clashes in all isn't
  /// enough: one of them could be with a label that was just cleared there). If so they take its new shape; either way the
  /// viewport being cleared is active again.</summary>
  private bool WorksElsewhere(List<(Scene Scene, Drawn Item, HashSet<Drawn?> Before)> elsewhere, Point3d spot, Scene back)
  {
    var old = elsewhere.Select(other => other.Item.Shape).ToList();
    var works = true;
    foreach (var (scene, item, before) in elsewhere)
    {
      Enter(scene);
      if (Try(scene, item, spot) is { } shape) item.Shape = shape;
      else works = false;
      if (works && scene.ClashesOf(item, scene.Items).IsSubsetOf(before)) continue;
      works = false;
      break;
    }

    if (!works)
    {
      for (var i = 0; i < elsewhere.Count; i++) elsewhere[i].Item.Shape = old[i];
    }

    Enter(back);
    return works;
  }

  private static (ObjectId, int, (int, int)) Key(Scene scene, Drawn label, P2 step) => (label.Id, scene.View.Number, LabelMath.Side(step));

  /// <summary>How the label is drawn at a spot in the active viewport; null when it can't be placed. The transaction is
  /// never committed.</summary>
  private Shape? Try(Scene scene, Drawn label, Point3d spot)
  {
    if (_tried >= TriesPerTransaction) RollBackTries();
    _tries ??= _document.TransactionManager.StartTransaction();
    _tried++;
    var point = (CogoPoint)_tries.GetObject(label.Id, OpenMode.ForWrite);
    try
    {
      Place(point, spot);
      var shape = scene.Draw(point);
      var step = scene.View.FromWorld(spot) - label.Anchor;
      _learned[Key(scene, label, step)] = (step, shape);
      return shape;
    }
    catch (Autodesk.AutoCAD.Runtime.Exception exception)
    {
      PluginLog.Warn("Extras", $"Point {point.PointNumber}'s label can't be moved: {exception.Message}");
      return null;
    }
  }

  private void RollBackTries()
  {
    _tries?.Dispose();
    _tries = null;
    _tried = 0;
  }

  /// <summary>Goes to a viewport, never with a transaction open.</summary>
  private void Enter(Scene scene)
  {
    RollBackTries();
    _visit.Enter(scene.View.Number);
  }
  private bool MayMove(ObjectId id, out double elevation)
  {
    using var transaction = _document.TransactionManager.StartTransaction();
    var point = (CogoPoint)transaction.GetObject(id, OpenMode.ForRead);
    var layer = (LayerTableRecord)transaction.GetObject(point.LayerId, OpenMode.ForRead);
    elevation = point.LabelLocation.Z;
    var may = !point.IsLabelPinned && !layer.IsLocked;
    transaction.Commit();
    return may;
  }

  /// <summary>Civil 3D takes a new place for a dragged label as relative to the old drag, so it is reset first.</summary>
  private static void Place(CogoPoint point, Point3d spot)
  {
    point.ResetLabelLocation();
    point.LabelLocation = spot;
  }

  private static void StopOnEsc()
  {
    if (HostApplicationServices.Current.UserBreak()) throw new OperationCanceledException();
  }
}
