// LabelRun.cs - one label check or fix from start to finish: goes through the view the user is in (or, from the sheet
// itself, every viewport on it), collects what LabelCheck finds in plain words for the window, and puts the user back
// where they were. Called by ExtrasCommands; always inside a command.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin.Extras;

/// <summary>One line of the results: what clashes with what, and where to zoom.</summary>
internal sealed record ClashRow(string Label, string Problem, string Other, Point3d World, P2 Paper, double PaperWidth, double WorldWidth);

/// <summary>A label's outline for the boxes on screen.</summary>
internal sealed record LabelBox(int Viewport, Point3d[] Corners, bool Clashes);

/// <summary>What a run found, for the window and the command line.</summary>
internal sealed class LabelResult
{
  public Document Document { get; init; } = null!;
  public string Tab { get; set; } = string.Empty;
  public int Labels { get; set; }
  public int Moved { get; set; }
  public bool Fixed { get; init; }
  public List<ClashRow> Clashes { get; } = new();
  public List<LabelBox> Boxes { get; } = new();

  /// <summary>Viewports that couldn't be checked, and why.</summary>
  public List<string> Notes { get; } = new();

  public string Summary
  {
    get
    {
      static string Count(int n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";
      var where = Tab == "Model" ? "in the part of the model tab on screen" : $"on {Tab}";
      var found = Clashes.Count == 0 ? "no overlaps" : Count(Clashes.Count, "overlap");
      var checkedText = Labels == 0 ? $"No labels to check {where}." : $"{Count(Labels, "label")} checked {where}: {found}{(Fixed && Clashes.Count > 0 ? " left" : string.Empty)}.";
      return Fixed ? $"{Count(Moved, "label")} moved. {checkedText}" : checkedText;
    }
  }
}

/// <summary>Runs the check or the fix.</summary>
internal static class LabelRun
{
  /// <summary>Whether lines, curves, alignments and feature lines count too (a checkbox in the window). Off to start with:
  /// on a survey sheet nearly every label touches some line.</summary>
  public static bool IncludeLinework { get; set; }

  /// <summary>Checks the labels; with <paramref name="fix"/> moves point labels to clear spots first.</summary>
  public static LabelResult Run(Document document, bool fix)
  {
    var result = new LabelResult { Document = document, Fixed = fix };
    using var visit = new ViewportVisit(document);
    var numbers = visit.Numbers(result.Notes);
    if (document.Database.TileMode) result.Tab = "Model";
    else result.Tab = LayoutManager.Current.CurrentLayout;
    if (numbers.Count == 0 && result.Notes.Count == 0) result.Notes.Add("This sheet has no viewport that is on.");
    var scenes = Read(document, visit, numbers, result.Notes);
    if (fix)
    {
      var plan = LabelFix.Plan(document, visit, scenes);
      if (plan.Count > 0)
      {
        LabelFix.Apply(document, plan);
        result.Moved = plan.Count;
        // Measured again from the drawing, so the list says what is there and not what was planned.
        scenes = Read(document, visit, numbers, result.Notes);
      }
    }

    foreach (var scene in scenes) Report(result, scene);
    return result;
  }

  /// <summary>Measures every viewport. The transaction is never kept: a measurement leaves hidden blocks in the drawing
  /// (LabelPieces), and a check must change nothing.</summary>
  private static List<Scene> Read(Document document, ViewportVisit visit, List<int> numbers, List<string> notes)
  {
    var scenes = new List<Scene>();
    foreach (var number in numbers)
    {
      try
      {
        visit.Enter(number);
        using var rolledBack = document.TransactionManager.StartTransaction();
        LabelPieces.UnlockLayers(document.Database, rolledBack);
        scenes.Add(Scene.Read(document, rolledBack, SheetView.Current(document, rolledBack), IncludeLinework));
      }
      catch (InvalidOperationException exception) when (visit.StartedOnSheet)
      {
        // One viewport that can't be checked (a 3D view, another scale) doesn't stop the others.
        notes.Add(exception.Message);
      }
    }

    return scenes;
  }

  private static void Report(LabelResult result, Scene scene)
  {
    var view = scene.View;
    var clashes = scene.Find();
    var width = 40 * scene.TextHeight;
    foreach (var clash in clashes)
    {
      result.Clashes.Add(new ClashRow(clash.Label.Name, clash.What, clash.Other?.Name ?? string.Empty,
        view.ToWorld(clash.At, 0), view.ToPaper(clash.At), view.OnPaper(width), width));
    }

    var hit = clashes.SelectMany(clash => new[] { clash.Label, clash.Other }).ToHashSet();
    foreach (var item in scene.Items.Where(item => item.Checked))
    {
      result.Labels++;
      result.Boxes.AddRange(item.Texts.Select(text => new LabelBox(view.Number, text.Select(corner => view.ToWorld(corner, 0)).ToArray(), hit.Contains(item))));
    }
  }
}
