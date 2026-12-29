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
    if (!AskReach(editor, "How far from a sample line may a point or block be", ref _reach)) return;

    List<ObjectId> objects;
    List<ObjectId> views;
    List<ViewPlan> plans;
    int outside;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      objects = Addable(editor, transaction, picked, "section view");
      views = SectionObjects.Views(document.Database, transaction, chosen.Count > 0 ? chosen : null);
      plans = SectionObjects.Plan(transaction, views, objects, _reach, out outside);
      transaction.Commit();
    }

    if (views.Count == 0)
    {
      editor.WriteMessage(chosen.Count > 0 ? "\nNo section view was selected." : "\nThis drawing has no section views.");
      return;
    }

    SayOutside(editor, outside, "section view");
    if (plans.Count == 0)
    {
      editor.WriteMessage($"\nNothing to add: none of them is within {_reach:0.##} of a sample line and inside its section view, or they are shown there already.");
      return;
    }

    AddAll(document, plans, plan => SectionObjects.Add(document, plan), "section view");
  });

  /// <summary>C3DSECTIONREMOVE: takes objects out of section views; the objects themselves stay.</summary>
  [CommandMethod("C3DSECTIONREMOVE")]
  public void RemoveFromSectionsCommand() => Guarded("C3DSECTIONREMOVE", document =>
  {
    var editor = document.Editor;
    if (!InModel(document)) return;
    if (SelectMarks(editor, "Select objects in section views to remove, the same objects in plan to remove them from every view, or section views to empty", SectionMarks.IsMark) is not { Objects.Count: > 0 } picked) return;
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
    if (AskLabelWork(editor, "Labels of objects in section views") is not { } what) return;
    if (SelectMarks(editor, "Select the objects in the views, the same objects in plan, or section views; Enter for every section view", SectionMarks.IsMark) is not { } picked) return;

    using var transaction = document.TransactionManager.StartTransaction();
    var shown = picked.Objects.Count > 0
      ? Chosen(document, transaction, picked).Shown
      : AllShown(document, transaction, SectionObjects.Views(document.Database, transaction));
    if (shown.Count == 0)
    {
      editor.WriteMessage("\nNo added objects there. Add them to the section views first (C3DSECTIONADD).");
      return;
    }

    if (what == "Remove")
    {
      if (picked.Objects.Count == 0 && !Yes(editor, "Remove the labels of all added objects in every section view")) return;
      var (removed, locked) = SectionObjects.RemoveLabels(transaction, shown);
      transaction.Commit();
      editor.WriteMessage($"\nRemoved {Count(removed, "label")}. The objects are still in the section views.");
      SayLocked(editor, locked);
      return;
    }

    if (AskStyle(editor, SectionObjects.LabelStyles(document.Database, transaction), "Section View") is not { } style) return;
    if (what == "Style")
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
    SayAdded(editor, result);
  });

  /// <summary>Selected objects, and for those picked by their mark in a view, that mark's number (MarkPicker.MarkerAt): the
  /// mark selects the object itself, or what draws it in every view, and Civil 3D doesn't say where it was picked.
  /// <paramref name="Clicked"/>: those not caught by a window. A label among them means its object in that view (a point's dot
  /// lies under its label); in a window it means nothing, as a neighbor's long label can cross it.</summary>
  private sealed record Picked(List<ObjectId> Objects, Dictionary<ObjectId, IntPtr> Marks, HashSet<ObjectId> Clicked);

  /// <summary>As <see cref="Select"/>, with which marks were picked.</summary>
  private static Picked? SelectMarks(Editor editor, string prompt, Func<SelectedObject, bool> isMark)
  {
    var picked = editor.GetSelection(new PromptSelectionOptions { MessageForAdding = $"\n{prompt}: ", RejectObjectsOnLockedLayers = false });
    if (picked.Status is PromptStatus.Error or PromptStatus.None) return new Picked(new(), new(), new());
    if (picked.Status != PromptStatus.OK) return null;
    var marks = new Dictionary<ObjectId, IntPtr>();
    var clicked = new HashSet<ObjectId>();
    foreach (SelectedObject one in picked.Value)
    {
      if (one.SelectionMethod is not (SelectionMethod.Window or SelectionMethod.Crossing or SelectionMethod.Fence)) clicked.Add(one.ObjectId);
      if (one.GraphicsSystemMarkerPtr != IntPtr.Zero && isMark(one)) marks[one.ObjectId] = one.GraphicsSystemMarkerPtr;
    }

    return new Picked(picked.Value.GetObjectIds().ToList(), marks, clicked);
  }

  /// <summary>Of one object's marks, those in the view it was picked in; all of them when it was picked in plan. Never a
  /// guess: when the view can't be told, nothing is done.</summary>
  private static List<T> Meant<T>(Document document, Picked picked, ObjectId id, IEnumerable<T> marks, Func<T, (ObjectId View, double Size, IReadOnlyList<Point3d> Spots)> about)
  {
    var views = marks.GroupBy(mark => about(mark).View).ToList();
    if (views.Count < 2 || !picked.Marks.TryGetValue(id, out var marker)) return views.SelectMany(view => view).ToList();
    var meant = new List<T>();
    MarkPicker.KeepView(document.Editor, () =>
    {
      if (views.FirstOrDefault(view => view.Any(mark => MarkPicker.MarkerAt(document.Editor, id, about(mark).Size, about(mark).Spots) == marker)) is { } view) meant.AddRange(view);
    });
    if (meant.Count == 0) throw new InvalidOperationException("Civil 3D doesn't say which view one of the objects was selected in, and it is shown in several. Nothing was changed. Zoom in and click its mark, or select the object itself in plan to mean every view.");
    return meant;
  }

  /// <summary>
  /// The shown objects a selection means: marks or labels in the views, or the objects themselves wherever they are shown. A window
  /// around marks always catches the section view too, so views count only when nothing else was selected.
  /// </summary>
  private static (List<ShownObject> Shown, bool WholeViews) Chosen(Document document, Transaction transaction, Picked picked)
  {
    var chosen = picked.Objects.ToHashSet();
    var views = SectionObjects.Views(document.Database, transaction);
    var labeled = SectionObjects.LabeledBy(transaction, views, picked.Clicked);
    var shown = SectionObjects.Shown(transaction, views).Where(one => chosen.Contains(one.Id) || chosen.Contains(one.Source) || labeled.Contains((one.View, one.Id))).ToList();
    var own = picked.Objects.Where(id => SectionMarks.KeepsItsOwn(transaction.GetObject(id, OpenMode.ForRead))).ToList();
    foreach (var marks in SectionMarks.Find(document, own, views).GroupBy(mark => mark.Source))
    {
      shown.AddRange(Meant(document, picked, marks.Key, marks, mark => (mark.View, mark.Size, mark.Spots)).Select(AsShown));
    }

    own = labeled.Select(one => one.Shows).Distinct().Where(id => SectionMarks.KeepsItsOwn(transaction.GetObject(id, OpenMode.ForRead))).ToList();
    shown.AddRange(SectionMarks.Find(document, own, views).Where(mark => labeled.Contains((mark.View, mark.Source))).Select(AsShown));
    shown = shown.DistinctBy(one => (one.View, one.Id)).ToList();
    return shown.Count > 0 ? (shown, false) : (AllShown(document, transaction, views.Where(chosen.Contains).ToList()), true);
  }

  private static List<ShownObject> AllShown(Document document, Transaction transaction, List<ObjectId> views)
  {
    var shown = SectionObjects.Shown(transaction, views);
    if (views.Count > 0) shown.AddRange(SectionMarks.Find(document, SectionObjects.KeepingTheirOwn(document.Database, transaction), views).Select(AsShown));
    return shown;
  }

  private static ShownObject AsShown(SectionMark mark) => new(mark.Source, mark.Source, mark.View, mark);

  private static bool InModel(Document document)
  {
    if (document.Database.TileMode) return true;
    document.Editor.WriteMessage("\nOpen the Model tab first: the views and their objects are there.");
    return false;
  }

  /// <summary>Asks for a distance, offering the last one; false when the user pressed Esc.</summary>
  private static bool AskReach(Editor editor, string question, ref double reach)
  {
    var answer = editor.GetDistance(new PromptDistanceOptions($"\n{question}")
    {
      DefaultValue = reach, UseDefaultValue = true, AllowNegative = false, AllowZero = true, Only2d = true,
    });
    if (answer.Status != PromptStatus.OK) return false;
    reach = answer.Value;
    return true;
  }

  /// <summary>Asks what to do with labels: Add (Enter), Style or Remove; null when the user pressed Esc.</summary>
  private static string? AskLabelWork(Editor editor, string question)
  {
    var ask = new PromptKeywordOptions($"\n{question}") { AllowNone = true };
    foreach (var word in new[] { "Add", "Style", "Remove" }) ask.Keywords.Add(word);
    ask.Keywords.Default = "Add";
    var answer = editor.GetKeywords(ask);
    return answer.Status switch { PromptStatus.OK => answer.StringResult, PromptStatus.None => "Add", _ => null };
  }

  /// <summary>The selected objects Civil 3D can show in a view, saying how many it can't.</summary>
  private static List<ObjectId> Addable(Editor editor, Transaction transaction, List<ObjectId> picked, string view)
  {
    var objects = picked.Where(id => ViewObjects.CanAdd((Entity)transaction.GetObject(id, OpenMode.ForRead))).ToList();
    if (picked.Count > objects.Count) editor.WriteMessage($"\n{Count(picked.Count - objects.Count, "selected object")} can't be shown in a {view} and will be left out.");
    // Civil 3D writes these objects' marks into the object itself, which a locked layer doesn't allow (seen live).
    var locked = objects.RemoveAll(id => transaction.GetObject(id, OpenMode.ForRead) is Entity entity && SectionMarks.KeepsItsOwn(entity) && ViewObjects.OnLockedLayer(transaction, entity));
    if (locked > 0) editor.WriteMessage($"\n{Count(locked, "selected object")} will be left out: Civil 3D can't show a COGO point, feature line or survey figure that is on a locked layer.");
    return objects;
  }

  /// <summary>Adds the planned objects view by view, with a progress bar, and says how it went.</summary>
  private static void AddAll(Document document, List<ViewPlan> plans, Func<ViewPlan, int> add, string view)
  {
    int added = 0, done = 0;
    var missing = new List<string>();
    var stopped = false;
    using (var progress = new ProgressMeter())
    {
      progress.Start($"Adding objects to {view}s (Esc stops)...");
      progress.SetLimit(plans.Count);
      foreach (var plan in plans)
      {
        if (HostApplicationServices.Current.UserBreak())
        {
          stopped = true;
          break;
        }

        var gained = add(plan);
        added += gained;
        done++;
        if (gained < plan.Objects.Length) missing.Add($"{plan.Name}: {gained} of {plan.Objects.Length}");
        progress.MeterProgress();
      }

      progress.Stop();
    }

    document.Editor.WriteMessage($"\nAdded {Count(added, "object")} in {Count(done, view)}{(stopped ? $"; stopped before the other {plans.Count - done}" : string.Empty)}.");
    Say(document.Editor, "Civil 3D didn't add everything here (its own message above may say why; something may be partly outside the view):", missing);
  }

  /// <summary>Counted per view: the same object can be inside one and above another.</summary>
  private static void SayOutside(Editor editor, int outside, string view)
  {
    if (outside > 0) editor.WriteMessage($"\nLeft out {Count(outside, "placement")} above or below a {view} whose elevation range is fixed. To show them, widen the range or set it to automatic in the view's properties.");
  }

  private static void SayAdded(Editor editor, (int Added, int Had, int Failed) labels)
  {
    editor.WriteMessage($"\nAdded {Count(labels.Added, "label")}.{(labels.Had > 0 ? $" {Count(labels.Had, "object")} already had one." : string.Empty)}");
    if (labels.Failed > 0) editor.WriteMessage($"\nCivil 3D wouldn't label {Count(labels.Failed, "object")}.");
  }

  private static ObjectId? AskStyle(Editor editor, List<(string Name, ObjectId Id)> styles, string view)
  {
    if (styles.Count == 0)
    {
      editor.WriteMessage($"\nThis drawing has no projection label style for {view.ToLowerInvariant()}s. Make one on the Toolspace Settings tab, under {view} > Label Styles > Projection.");
      return null;
    }

    if (styles.Count == 1) return styles[0].Id;
    for (var i = 0; i < styles.Count; i++) editor.WriteMessage($"\n  {i + 1}  {styles[i].Name}");
    var answer = editor.GetInteger(new PromptIntegerOptions("\nLabel style number") { DefaultValue = 1, UseDefaultValue = true, LowerLimit = 1, UpperLimit = styles.Count });
    return answer.Status == PromptStatus.OK ? styles[answer.Value - 1].Id : null;
  }
}