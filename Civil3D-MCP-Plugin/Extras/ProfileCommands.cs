// ProfileCommands.cs - the commands of the Extras tab's Profiles panel, the same as the Sections panel's (SectionCommands)
// for profile views. Part of ExtrasCommands (see its header).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;

namespace Civil3DMcpPlugin.Extras;

public sealed partial class ExtrasCommands
{
  /// <summary>The distance used last, offered again (drawing units).</summary>
  private static double _profileReach = 50;

  /// <summary>C3DPROFILEADD: shows objects in every profile view they belong in.</summary>
  [CommandMethod("C3DPROFILEADD")]
  public void AddToProfilesCommand() => Guarded("C3DPROFILEADD", document =>
  {
    var editor = document.Editor;
    if (!InModel(document)) return;
    if (Select(editor, "Select the points, blocks, 3D polylines, feature lines, survey figures or solids to show in profile views") is not { Count: > 0 } picked) return;
    if (Select(editor, "Select profile views, or press Enter for all of them") is not { } chosen) return;
    if (!AskReach(editor, "How far from the alignment may an object be", ref _profileReach)) return;

    List<ObjectId> objects;
    List<ObjectId> views;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      objects = Addable(editor, transaction, picked, "profile view");
      views = ProfileObjects.Views(document.Database, transaction, chosen.Count > 0 ? chosen : null);
      transaction.Commit();
    }

    if (views.Count == 0)
    {
      editor.WriteMessage(chosen.Count > 0 ? "\nNo profile view was selected." : "\nThis drawing has no profile views.");
      return;
    }

    var there = ProfileMarks.Find(document, objects, views);
    List<ViewPlan> plans;
    NotShown missing;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      plans = ProfileObjects.Plan(transaction, views, objects, there, _profileReach, out missing);
      transaction.Commit();
    }

    SayOutside(editor, missing.Outside, "profile view");
    if (missing.Through > 0) editor.WriteMessage($"\nLeft out {Count(missing.Through, "placement")} of a line Civil 3D wouldn't draw there: it draws a line only from a corner inside the profile view to the next corner beside the alignment. Add a corner or elevation point on the line inside the view (and one just before the end of the alignment, if the line goes past it), then add it again.");
    if (plans.Count == 0)
    {
      if (missing != new NotShown(0, 0, 0)) return;
      editor.WriteMessage($"\nNothing to add: none of them is within {_profileReach:0.##} of the alignment and inside its profile view, or they are shown there already.");
      return;
    }

    AddAll(document, plans, plan => ProfileObjects.Add(document, plan), "profile view");
    if (missing.Cut > 0) editor.WriteMessage($"\n{Count(missing.Cut, "placement")} of a line that goes past the end of the alignment: Civil 3D doesn't draw the part from its last corner to there. Add a corner on the line just before that end to show all of it.");
  });

  /// <summary>C3DPROFILEREMOVE: takes objects out of profile views; the objects themselves stay.</summary>
  [CommandMethod("C3DPROFILEREMOVE")]
  public void RemoveFromProfilesCommand() => Guarded("C3DPROFILEREMOVE", document =>
  {
    var editor = document.Editor;
    if (!InModel(document)) return;
    if (SelectMarks(editor, "Select objects in profile views to remove, the same objects in plan to remove them from every view, or profile views to empty", ProfileMarks.IsMark) is not { Objects.Count: > 0 } picked) return;
    var (shown, wholeViews) = ChosenInProfiles(document, picked);
    if (shown.Count == 0)
    {
      editor.WriteMessage("\nNothing to remove: no added object was selected, and none of the selected objects is shown in a profile view.");
      return;
    }

    if (wholeViews && !Yes(editor, $"Remove all {Count(shown.Count, "added object")} from the selected profile views")) return;
    var (removed, locked, left) = ProfileObjects.Remove(document, shown);
    editor.WriteMessage($"\nRemoved {Count(removed, "object")} from profile views. The objects themselves are still in the drawing.");
    SayLocked(editor, locked);
    if (left > 0) editor.WriteMessage($"\n{Count(left, "mark")} couldn't be removed: something else is drawn over it, or its layer is locked. Click it in the view, right-click, Remove from Profile View.");
  });

  /// <summary>C3DPROFILELABELS: adds, restyles or removes the labels of objects shown in profile views.</summary>
  [CommandMethod("C3DPROFILELABELS")]
  public void ProfileLabelsCommand() => Guarded("C3DPROFILELABELS", document =>
  {
    var editor = document.Editor;
    if (!InModel(document)) return;
    if (AskLabelWork(editor, "Labels of objects in profile views") is not { } what) return;
    if (SelectMarks(editor, "Select the objects in the views, the same objects in plan, or profile views; Enter for every profile view", ProfileMarks.IsMark) is not { } picked) return;
    var shown = picked.Objects.Count > 0 ? ChosenInProfiles(document, picked).Shown : ProfileMarks.Find(document, null, AllProfileViews(document));
    if (shown.Count == 0)
    {
      editor.WriteMessage("\nNo added objects there. Add them to the profile views first (C3DPROFILEADD).");
      return;
    }

    if (what == "Remove" && picked.Objects.Count == 0 && !Yes(editor, "Remove the labels of all added objects in every profile view")) return;
    ObjectId style = default;
    if (what != "Remove")
    {
      List<(string Name, ObjectId Id)> styles;
      using (var transaction = document.TransactionManager.StartTransaction())
      {
        styles = ProfileObjects.LabelStyles(document.Database, transaction);
        transaction.Commit();
      }

      if (AskStyle(editor, styles, "Profile View") is not { } answer) return;
      style = answer;
    }

    if (what == "Add")
    {
      var result = ProfileObjects.AddLabels(document, shown, style);
      SayAdded(editor, (result.Added, result.Had, result.Failed));
      if (result.Lines > 0) editor.WriteMessage($"\nLeft {Count(result.Lines, "feature line or survey figure mark")} without a label: Civil 3D has none for those in profile views. Its Station Elevation labels can mark a point on one.");
      return;
    }

    using var changes = document.TransactionManager.StartTransaction();
    var (done, locked) = what == "Remove"
      ? ProfileObjects.RemoveLabels(document.Database, changes, shown)
      : ProfileObjects.RestyleLabels(document.Database, changes, shown, style);
    changes.Commit();
    editor.WriteMessage(what == "Remove" ? $"\nRemoved {Count(done, "label")}. The objects are still in the profile views." : $"\nChanged the style of {Count(done, "label")}.");
    SayLocked(editor, locked);
  });

  /// <summary>As <see cref="Chosen"/> for profile views. One ProfileProjection draws an object in several views, so the mark
  /// or label that was picked says which one is meant; picked in plan it is all of them.</summary>
  private static (List<ProfileMark> Shown, bool WholeViews) ChosenInProfiles(Document document, Picked picked)
  {
    var views = AllProfileViews(document);
    var shown = ProfileMarks.Find(document, picked.Objects, views).GroupBy(mark => mark.Shows)
      .SelectMany(marks => Meant(document, picked, marks.Key, marks, mark => (mark.View, mark.Size, mark.Spots))).ToList();
    var labeled = ProfileObjects.LabeledBy(document, picked.Clicked);
    shown.AddRange(ProfileMarks.Find(document, labeled.Select(one => one.Shows).ToHashSet(), views).Where(mark => labeled.Contains((mark.View, mark.Shows))));
    shown = shown.DistinctBy(mark => (mark.View, mark.Shows)).ToList();
    return shown.Count > 0 ? (shown, false) : (ProfileMarks.Find(document, null, views.Where(picked.Objects.Contains).ToList()), true);
  }

  private static List<ObjectId> AllProfileViews(Document document)
  {
    using var transaction = document.TransactionManager.StartOpenCloseTransaction();
    return ProfileObjects.Views(document.Database, transaction);
  }
}
