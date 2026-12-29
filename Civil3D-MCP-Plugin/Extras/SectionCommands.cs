// SectionCommands.cs - the commands of the Extras tab's Sections panel: ask what and where, then let SectionObjects do it.
// Nothing here needs a click on an object's mark in a section view: choose the object itself in plan, its mark in a view,
// or whole section views. Part of ExtrasCommands (see its header).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

public sealed partial class ExtrasCommands
{
  /// <summary>The distance used last, offered again (drawing units).</summary>
  private static double _reach = 10;

  /// <summary>C3DSECTIONADD: shows objects in every section view they belong in.</summary>
  [CommandMethod("C3DSECTIONADD")]
  public void AddToSectionsCommand() => Guarded("C3DSECTIONADD", document =>
  {
    var editor = document.Editor;
    if (!InModel(document)) return;
    if (Select(editor, "Select the points, blocks, 3D polylines, feature lines, survey figures or solids to show in section views") is not { Count: > 0 } picked) return;
    if (Select(editor, "Select section views, or press Enter for all of them") is not { } chosen) return;
    var ask = new PromptDistanceOptions("\nHow far from a sample line may a point or block be")
    {
      DefaultValue = _reach, UseDefaultValue = true, AllowNegative = false, AllowZero = true, Only2d = true,
    };
    var answer = editor.GetDistance(ask);
    if (answer.Status != PromptStatus.OK) return;
    _reach = answer.Value;

    List<ObjectId> objects;
    List<ObjectId> views;
    List<ViewPlan> plans;
    int lockedPoints;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      objects = picked.Where(id => SectionObjects.CanAdd((Entity)transaction.GetObject(id, OpenMode.ForRead))).ToList();
      // Civil 3D writes these objects' marks into the object itself, which a locked layer doesn't allow (seen live).
      lockedPoints = objects.RemoveAll(id => transaction.GetObject(id, OpenMode.ForRead) is Entity entity && SectionMarks.KeepsItsOwn(entity) && SectionObjects.OnLockedLayer(transaction, entity));
      views = SectionObjects.Views(document.Database, transaction, chosen.Count > 0 ? chosen : null);
      plans = SectionObjects.Plan(transaction, views, objects, _reach);
      transaction.Commit();
    }

    if (lockedPoints > 0) editor.WriteMessage($"\n{Count(lockedPoints, "selected object")} will be left out: Civil 3D can't show a COGO point, feature line or survey figure that is on a locked layer.");
    if (picked.Count > objects.Count + lockedPoints) editor.WriteMessage($"\n{Count(picked.Count - objects.Count - lockedPoints, "selected object")} can't be shown in a section view and will be left out.");
    if (views.Count == 0)
    {
      editor.WriteMessage(chosen.Count > 0 ? "\nNo section view was selected." : "\nThis drawing has no section views.");
      return;
    }

    if (plans.Count == 0)
    {
      editor.WriteMessage($"\nNothing to add: none of them is within {_reach:0.##} of a sample line and inside its section view, or they are shown there already.");
      return;
    }

    int added = 0, done = 0;
    var short_ = new List<string>();
    var stopped = false;
    using (var progress = new ProgressMeter())
    {
      progress.Start("Adding objects to section views (Esc stops)...");
      progress.SetLimit(plans.Count);
      foreach (var plan in plans)
      {
        if (HostApplicationServices.Current.UserBreak())
        {
          stopped = true;
          break;
        }

        var gained = SectionObjects.Add(document, plan);
        added += gained;
        done++;
        if (gained < plan.Objects.Length) short_.Add($"{plan.Name}: {gained} of {plan.Objects.Length}");
        progress.MeterProgress();
      }

      progress.Stop();
    }

    editor.WriteMessage($"\nAdded {Count(added, "object")} in {Count(done, "section view")}{(stopped ? $"; stopped before the other {plans.Count - done}" : string.Empty)}.");
    Say(editor, "Civil 3D didn't add everything here:", short_);
  });

  /// <summary>C3DSECTIONREMOVE: takes objects out of section views; the objects themselves stay.</summary>
  [CommandMethod("C3DSECTIONREMOVE")]
  public void RemoveFromSectionsCommand() => Guarded("C3DSECTIONREMOVE", document =>
  {
    var editor = document.Editor;
    if (!InModel(document)) return;
    if (SelectMarks(editor, "Select objects in section views to remove, the same objects in plan to remove them from every view, or section views to empty") is not { Objects.Count: > 0 } picked) return;
    int removed, locked;
    List<SectionMark> marks;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      var (shown, wholeViews) = Chosen(document, transaction, picked);
      if (shown.Count == 0)
      {
        editor.WriteMessage("\nNothing to remove: no added object was selected, and none of the selected objects is shown in a section view.");
        return;
      }

      if (wholeViews && !Yes(editor, $"Remove all {Count(shown.Count, "added object")} from the selected section views")) return;
      marks = shown.Select(one => one.Mark).OfType<SectionMark>().ToList();
      (removed, locked) = SectionObjects.Remove(transaction, shown);
      transaction.Commit();
    }

    var left = SectionMarks.Remove(document, marks);
    editor.WriteMessage($"\nRemoved {Count(removed + marks.Count - left.Count, "object")} from section views. The objects themselves are still in the drawing.");
    SayLocked(editor, locked);
    if (left.Count > 0) editor.WriteMessage($"\n{Count(left.Count, "mark")} couldn't be removed: something else is drawn over it, or its layer is locked. Click it in the view, right-click, Remove from Section View.");
  });

  /// <summary>C3DSECTIONLABELS: adds, restyles or removes the labels of objects shown in section views.</summary>
  [CommandMethod("C3DSECTIONLABELS")]
  public void SectionLabelsCommand() => Guarded("C3DSECTIONLABELS", document =>
  {
    var editor = document.Editor;
    if (!InModel(document)) return;
    var ask = new PromptKeywordOptions("\nLabels of objects in section views") { AllowNone = true };
    foreach (var word in new[] { "Add", "Style", "Remove" }) ask.Keywords.Add(word);
    ask.Keywords.Default = "Add";
    var what = editor.GetKeywords(ask);
    if (what.Status is not (PromptStatus.OK or PromptStatus.None)) return;
    if (SelectMarks(editor, "Select the objects in the views, the same objects in plan, or section views; Enter for every section view") is not { } picked) return;

    using var transaction = document.TransactionManager.StartTransaction();
    var shown = picked.Objects.Count > 0
      ? Chosen(document, transaction, picked).Shown
      : AllShown(document, transaction, SectionObjects.Views(document.Database, transaction));
    if (shown.Count == 0)
    {
      editor.WriteMessage("\nNo added objects there. Add them to the section views first (C3DSECTIONADD).");
      return;
    }

    if (what.StringResult == "Remove")
    {
      if (picked.Objects.Count == 0 && !Yes(editor, "Remove the labels of all added objects in every section view")) return;
      var (removed, locked) = SectionObjects.RemoveLabels(transaction, shown);
      transaction.Commit();
      editor.WriteMessage($"\nRemoved {Count(removed, "label")}. The objects are still in the section views.");
      SayLocked(editor, locked);
      return;
    }

    if (AskStyle(editor, SectionObjects.LabelStyles(document.Database, transaction)) is not { } style) return;
    if (what.StringResult == "Style")
    {
      var (changed, others, locked) = SectionObjects.RestyleLabels(transaction, shown, style);
      transaction.Commit();
      editor.WriteMessage($"\nChanged the style of {Count(changed, "label")}.");
      if (others > 0) editor.WriteMessage($"\n{Count(others, "label")} that Civil 3D added by itself can't take this style. To match them, remove the labels, then add them again.");
      SayLocked(editor, locked);
      return;
    }

    var result = SectionObjects.AddLabels(transaction, shown, style);
    transaction.Commit();
    editor.WriteMessage($"\nAdded {Count(result.Added, "label")}.{(result.Had > 0 ? $" {Count(result.Had, "object")} already had one." : string.Empty)}");
    if (result.Failed > 0) editor.WriteMessage($"\nCivil 3D wouldn't label {Count(result.Failed, "object")}.");
  });

  /// <summary>Selected objects, and for those picked by their mark in a section view, where: a COGO point's mark selects the
  /// point itself, so this tells which of its views was meant.</summary>
  private sealed record Picked(List<ObjectId> Objects, Dictionary<ObjectId, Box2> Marks);

  /// <summary>As <see cref="Select"/>, with where marks were picked.</summary>
  private static Picked? SelectMarks(Editor editor, string prompt)
  {
    var picked = editor.GetSelection(new PromptSelectionOptions { MessageForAdding = $"\n{prompt}: ", RejectObjectsOnLockedLayers = false });
    if (picked.Status is PromptStatus.Error or PromptStatus.None) return new Picked(new(), new());
    if (picked.Status != PromptStatus.OK) return null;
    var marks = new Dictionary<ObjectId, Box2>();
    foreach (SelectedObject one in picked.Value)
    {
      if (!SectionMarks.IsMark(one)) continue;
      var at = one switch
      {
        PickPointSelectedObject click => new[] { click.PickPoint.PointOnLine },
        CrossingOrWindowSelectedObject window => window.GetPickPoints().Select(corner => corner.PointOnLine).ToArray(),
        _ => Array.Empty<Point3d>(),
      };
      if (at.Length > 0) marks[one.ObjectId] = Box2.Of(at.Select(point => new P2(point.X, point.Y)));
    }

    return new Picked(picked.Value.GetObjectIds().ToList(), marks);
  }

  /// <summary>
  /// The shown objects a selection means: marks in the views, or the objects themselves wherever they are shown. A window
  /// around marks always catches the section view too, so views count only when nothing else was selected.
  /// </summary>
  private static (List<ShownObject> Shown, bool WholeViews) Chosen(Document document, Transaction transaction, Picked picked)
  {
    var chosen = picked.Objects.ToHashSet();
    var views = SectionObjects.Views(document.Database, transaction);
    var shown = SectionObjects.Shown(transaction, views).Where(one => chosen.Contains(one.Id) || chosen.Contains(one.Source)).ToList();
    var own = picked.Objects.Where(id => SectionMarks.KeepsItsOwn(transaction.GetObject(id, OpenMode.ForRead))).ToList();
    foreach (var marks in SectionMarks.Find(document, own, views).GroupBy(mark => mark.Source))
    {
      var meant = picked.Marks.TryGetValue(marks.Key, out var at) ? marks.Where(mark => at.Touches(BoxOf(mark))).ToList() : new List<SectionMark>();
      shown.AddRange((meant.Count > 0 ? meant : marks.ToList()).Select(AsShown));
    }

    return shown.Count > 0 ? (shown, false) : (AllShown(document, transaction, views.Where(chosen.Contains).ToList()), true);
  }

  private static List<ShownObject> AllShown(Document document, Transaction transaction, List<ObjectId> views)
  {
    var shown = SectionObjects.Shown(transaction, views);
    if (views.Count > 0) shown.AddRange(SectionMarks.Find(document, SectionObjects.KeepingTheirOwn(document.Database, transaction), views).Select(AsShown));
    return shown;
  }

  private static ShownObject AsShown(SectionMark mark) => new(mark.Source, mark.Source, mark.View, mark);

  private static Box2 BoxOf(SectionMark mark) =>
    Box2.Of(new[] { new P2(mark.Box.MinPoint.X, mark.Box.MinPoint.Y), new P2(mark.Box.MaxPoint.X, mark.Box.MaxPoint.Y) }).Grown((mark.Box.MaxPoint - mark.Box.MinPoint).Length * 0.25);

  private static bool InModel(Document document)
  {
    if (document.Database.TileMode) return true;
    document.Editor.WriteMessage("\nOpen the Model tab first: section views and their objects are there.");
    return false;
  }

  private static ObjectId? AskStyle(Editor editor, List<(string Name, ObjectId Id)> styles)
  {
    if (styles.Count == 0)
    {
      editor.WriteMessage("\nThis drawing has no projection label style for section views. Make one on the Toolspace Settings tab, under Section View > Label Styles > Projection.");
      return null;
    }

    if (styles.Count == 1) return styles[0].Id;
    for (var i = 0; i < styles.Count; i++) editor.WriteMessage($"\n  {i + 1}  {styles[i].Name}");
    var answer = editor.GetInteger(new PromptIntegerOptions("\nLabel style number") { DefaultValue = 1, UseDefaultValue = true, LowerLimit = 1, UpperLimit = styles.Count });
    return answer.Status == PromptStatus.OK ? styles[answer.Value - 1].Id : null;
  }
}