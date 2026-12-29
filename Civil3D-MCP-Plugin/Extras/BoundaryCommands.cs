// BoundaryCommands.cs - the commands of the Extras tab's Surfaces panel; SurfaceBoundaries does the work. Part of
// ExtrasCommands (see its header).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin.Extras;

public sealed partial class ExtrasCommands
{
  /// <summary>C3DBOUNDARYLINK: adds a closed outline to a surface as a boundary that C3DBOUNDARYUPDATE can read again.</summary>
  [CommandMethod("C3DBOUNDARYLINK")]
  public void LinkBoundaryCommand() => Guarded("C3DBOUNDARYLINK", document =>
  {
    var editor = document.Editor;
    if (PickSurface(document) is not { } surfaceId) return;
    var options = new PromptEntityOptions("\nPick the closed polyline or feature line that is its boundary: ");
    options.SetRejectMessage("\nThat isn't a polyline or feature line.");
    foreach (var type in new[] { typeof(Polyline), typeof(Polyline2d), typeof(Polyline3d), typeof(FeatureLine) }) options.AddAllowedClass(type, false);
    var picked = editor.GetEntity(options);
    if (picked.Status != PromptStatus.OK) return;

    bool there;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      there = SurfaceBoundaries.Existing((TinSurface)transaction.GetObject(surfaceId, OpenMode.ForRead), transaction, picked.ObjectId) != null;
      transaction.Commit();
    }

    // A boundary made from this outline before is linked as it is, with nothing to ask.
    var kind = SurfaceBoundaryType.Outer;
    if (!there)
    {
      if (AskType(editor, "Boundary type", places: false) is not { } answer) return;
      kind = TypeOf(answer) ?? kind;
    }

    using (var transaction = document.TransactionManager.StartTransaction())
    {
      var surface = SurfaceBoundaries.OpenForChange(transaction, surfaceId);
      var (boundary, existed) = SurfaceBoundaries.AddLinked(surface, transaction, picked.ObjectId, kind, nonDestructive: true);
      surface.Rebuild(); // also for one that was there: its outline may have been changed since
      var what = $"{SurfaceBoundaries.NameOf(boundary.BoundaryType)} boundary '{boundary.Name}' of '{surface.Name}'";
      transaction.Commit();
      editor.WriteMessage(existed ? $"\nLinked the {what} to this outline." : $"\nAdded the {what}, linked to this outline.");
      editor.WriteMessage("\nAfter you change the outline, click Update Boundaries (C3DBOUNDARYUPDATE).");
    }
  });

  /// <summary>C3DBOUNDARYUPDATE: reads every linked outline in the drawing again and changes the boundaries to match.</summary>
  [CommandMethod("C3DBOUNDARYUPDATE")]
  public void UpdateBoundariesCommand() => Guarded("C3DBOUNDARYUPDATE", document =>
  {
    var editor = document.Editor;
    using var transaction = document.TransactionManager.StartTransaction();
    var linked = TinSurfaces(document, transaction).Where(one => SurfaceBoundaries.HasLinks(one, transaction)).Select(one => one.ObjectId).ToList();
    if (linked.Count == 0)
    {
      editor.WriteMessage("\nNo surface here has a linked boundary. Link Boundary (C3DBOUNDARYLINK) makes one.");
      return;
    }

    var results = linked.Select(id => SurfaceBoundaries.Update(id, transaction)).ToList();
    transaction.Commit();
    var updated = results.Sum(result => result.Updated);
    var unchanged = results.Sum(result => result.Unchanged);
    editor.WriteMessage(updated > 0
      ? $"\nUpdated {updated} linked {(updated == 1 ? "boundary" : "boundaries")}.{(unchanged > 0 ? $" {unchanged} already matched." : string.Empty)}"
      : unchanged > 0 ? "\nThe linked boundaries already matched their outlines." : "\nNothing was updated.");
    Say(editor, "Not updated:", results.SelectMany(result => result.Problems).ToList());
  });

  /// <summary>C3DBOUNDARYEDIT: changes a boundary's type, or where it is in the surface's definition.</summary>
  [CommandMethod("C3DBOUNDARYEDIT")]
  public void EditBoundaryCommand() => Guarded("C3DBOUNDARYEDIT", document =>
  {
    var editor = document.Editor;
    if (PickSurface(document) is not { } surfaceId) return;
    List<string> texts;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      texts = SurfaceBoundaries.Of((TinSurface)transaction.GetObject(surfaceId, OpenMode.ForRead), transaction).Select(one => one.Text).ToList();
      transaction.Commit();
    }

    if (texts.Count == 0)
    {
      editor.WriteMessage("\nThat surface has no boundary.");
      return;
    }

    Say(editor, "Its boundaries, in the order Civil 3D applies them:", texts);
    if (AskNumber(editor, "Which one", texts.Count) is not { } number) return;
    if (AskType(editor, "Make it", places: true) is not { } answer) return;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      var surface = SurfaceBoundaries.OpenForChange(transaction, surfaceId);
      var boundary = SurfaceBoundaries.Of(surface, transaction)[number - 1];
      SurfaceBoundaries.Change(surface, transaction, boundary, TypeOf(answer),
        answer switch { "First" => BoundaryPlace.First, "LAst" => BoundaryPlace.Last, _ => BoundaryPlace.Same });
      surface.Rebuild();
      texts = SurfaceBoundaries.Of(surface, transaction).Select(one => one.Text).ToList();
      transaction.Commit();
    }

    Say(editor, "Its boundaries now:", texts);
  });

  /// <summary>The TIN surfaces of the drawing, by name.</summary>
  private static List<TinSurface> TinSurfaces(Document document, Transaction transaction) =>
    CivilDocument.GetCivilDocument(document.Database).GetSurfaceIds().Cast<ObjectId>()
      .Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<TinSurface>().OrderBy(one => one.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

  /// <summary>The surface the user picks, or chooses from a list with Enter (one that shows nothing can't be picked). Null
  /// when there is none or the user pressed Esc.</summary>
  private static ObjectId? PickSurface(Document document)
  {
    var editor = document.Editor;
    List<(ObjectId Id, string Name)> all;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      all = TinSurfaces(document, transaction).Select(one => (one.ObjectId, one.Name)).ToList();
      transaction.Commit();
    }

    if (all.Count == 0)
    {
      editor.WriteMessage("\nThis drawing has no TIN surface.");
      return null;
    }

    var options = new PromptEntityOptions("\nPick a TIN surface, or press Enter for a list: ") { AllowNone = true };
    options.SetRejectMessage("\nThat isn't a TIN surface.");
    options.AddAllowedClass(typeof(TinSurface), true);
    var picked = editor.GetEntity(options);
    if (picked.Status == PromptStatus.OK) return picked.ObjectId;
    if (picked.Status != PromptStatus.None) return null;
    Say(editor, "TIN surfaces:", all.Select((one, i) => $"{i + 1}. {one.Name}").ToList());
    return AskNumber(editor, "Which one", all.Count) is { } number ? all[number - 1].Id : null;
  }

  /// <summary>A number from 1 up; 1 without asking when there is only one. Null for Esc.</summary>
  private static int? AskNumber(Editor editor, string question, int last)
  {
    if (last == 1) return 1;
    var answer = editor.GetInteger(new PromptIntegerOptions($"\n{question} (1-{last}): ") { LowerLimit = 1, UpperLimit = last, AllowNone = false });
    return answer.Status == PromptStatus.OK ? answer.Value : null;
  }

  private static string? AskType(Editor editor, string question, bool places)
  {
    var ask = new PromptKeywordOptions($"\n{question}") { AllowNone = false };
    foreach (var word in new[] { "Outer", "Hide", "Show", "Clip" }) ask.Keywords.Add(word);
    // First: applied before everything else, so later data shows past it. Last: applied over everything before it.
    if (places) foreach (var word in new[] { "First", "LAst" }) ask.Keywords.Add(word);
    var answer = editor.GetKeywords(ask);
    return answer.Status == PromptStatus.OK ? answer.StringResult : null;
  }

  private static SurfaceBoundaryType? TypeOf(string answer) => answer switch
  {
    "Outer" => SurfaceBoundaryType.Outer,
    "Hide" => SurfaceBoundaryType.Hide,
    "Show" => SurfaceBoundaryType.Show,
    "Clip" => SurfaceBoundaryType.DataClip,
    _ => null,
  };
}
