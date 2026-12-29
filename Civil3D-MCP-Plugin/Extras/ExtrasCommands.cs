// ExtrasCommands.cs - the commands behind the Civil 3D Extras tab (ExtrasCatalog lists them). They are the user's own:
// they need no AI connection and aren't MCP tools. As commands they already hold the drawing's lock and are one undo step
// each, so they don't go through CivilExecution, whose host queue is for the AI's requests (MCPRUN does the same).
// When the AI runs one (acad_command), no window pops up in front of the user: the results go to the command line.
// The label commands are here; SectionCommands.cs, ProfileCommands.cs, DimensionCommands.cs and BoundaryCommands.cs have the rest.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(Civil3DMcpPlugin.Extras.ExtrasCommands))]

namespace Civil3DMcpPlugin.Extras;

/// <summary>AutoCAD commands of the Extras tab.</summary>
public sealed partial class ExtrasCommands
{
  /// <summary>How many lines of results the command line gets when there is no window.</summary>
  private const int LinesWithoutWindow = 60;

  /// <summary>Set while the AI runs a command, by ScriptCommands.RunAcadCommandAsync.</summary>
  internal static bool WithoutWindows { get; set; }

  /// <summary>C3DEXTRAS: what is on the tab.</summary>
  [CommandMethod("C3DEXTRAS")]
  public void ListCommand() => Guarded("C3DEXTRAS", document =>
  {
    if (!WithoutWindows) ExtrasWindow.Show();
    else foreach (var tool in ExtrasCatalog.Tools) document.Editor.WriteMessage($"\n{tool.Command}: {tool.Description}");
  });

  /// <summary>C3DLABELCHECK: lists overlapping labels; changes nothing.</summary>
  [CommandMethod("C3DLABELCHECK")]
  public void CheckCommand() => Guarded("C3DLABELCHECK", document => Report(LabelRun.Run(document, fix: false)));

  /// <summary>C3DLABELFIX: moves overlapping point labels to clear spots and lists what is left.</summary>
  [CommandMethod("C3DLABELFIX")]
  public void FixCommand() => Guarded("C3DLABELFIX", document => Report(LabelRun.Run(document, fix: true)));

  /// <summary>C3DLABELBOXES: turns the outlines around labels on or off.</summary>
  [CommandMethod("C3DLABELBOXES")]
  public void BoxesCommand() => Guarded("C3DLABELBOXES", document =>
  {
    if (LabelBoxes.On)
    {
      LabelBoxes.Hide();
      document.Editor.WriteMessage("\nLabel boxes off.");
      return;
    }

    var result = LabelRun.Run(document, fix: false);
    LabelBoxes.Show(result);
    document.Editor.WriteMessage($"\n{result.Summary} Red boxes overlap something, green ones are clear. Run C3DLABELBOXES again to take them off.");
    foreach (var note in result.Notes.Distinct()) document.Editor.WriteMessage($"\n{note}");
  });

  /// <summary>C3DLABELSIZE: how big one label prints and where it is.</summary>
  [CommandMethod("C3DLABELSIZE")]
  public void SizeCommand() => Guarded("C3DLABELSIZE", document =>
  {
    var editor = document.Editor;
    if (!document.Database.TileMode && SheetView.Setting("CVPORT") <= 1)
    {
      editor.WriteMessage("\nDouble-click inside a viewport first, then pick the label.");
      return;
    }

    var options = new PromptEntityOptions("\nPick a point or a Civil 3D label: ");
    options.SetRejectMessage("\nThat isn't a point or a Civil 3D label.");
    options.AddAllowedClass(typeof(CogoPoint), true);
    options.AddAllowedClass(typeof(LabelBase), false);
    var picked = editor.GetEntity(options);
    if (picked.Status != PromptStatus.OK) return;

    using var transaction = document.TransactionManager.StartTransaction();
    var entity = transaction.GetObject(picked.ObjectId, OpenMode.ForRead);
    var extents = entity is CogoPoint point ? point.GetLabelExtents() : ((LabelBase)entity).GetLabelExtents();
    var unit = SheetView.Current(document, transaction).PaperUnit;
    transaction.Commit();
    if (!extents.HasLabel || extents.World is not { } world)
    {
      editor.WriteMessage("\nNo label is drawn here for that object.");
      return;
    }

    editor.WriteMessage($"\nThe label prints {extents.PaperWidth:0.###} x {extents.PaperHeight:0.###} {unit} at {extents.AnnotationScale}.");
    editor.WriteMessage($"\nIn the drawing: {world.MinPoint.X:0.##},{world.MinPoint.Y:0.##} to {world.MaxPoint.X:0.##},{world.MaxPoint.Y:0.##}.");
    if (extents.Paper is { } paper) editor.WriteMessage($"\nOn the sheet: {paper.MinPoint.X:0.###},{paper.MinPoint.Y:0.###} to {paper.MaxPoint.X:0.###},{paper.MaxPoint.Y:0.###}.");
  });

  private static void Report(LabelResult result)
  {
    var editor = result.Document.Editor;
    if (WithoutWindows)
    {
      foreach (var row in result.Clashes.Take(LinesWithoutWindow)) editor.WriteMessage($"\n{row.Label}: {row.Problem}{(row.Other.Length > 0 ? $": {row.Other}" : string.Empty)}");
      if (result.Clashes.Count > LinesWithoutWindow) editor.WriteMessage($"\n... and {result.Clashes.Count - LinesWithoutWindow} more.");
    }

    editor.WriteMessage($"\n{result.Summary}");
    foreach (var note in result.Notes.Distinct()) editor.WriteMessage($"\n{note}");
    if (LabelBoxes.On) LabelBoxes.Show(result);
    if (!WithoutWindows || LabelCheckWindow.IsOpen) LabelCheckWindow.Show(result);
  }

  /// <summary>Asks for objects: an empty list for Enter, null when the user pressed Esc.</summary>
  private static List<ObjectId>? Select(Editor editor, string prompt)
  {
    var picked = editor.GetSelection(new PromptSelectionOptions { MessageForAdding = $"\n{prompt}: ", RejectObjectsOnLockedLayers = false });
    return picked.Status switch
    {
      PromptStatus.OK => picked.Value.GetObjectIds().ToList(),
      PromptStatus.Error or PromptStatus.None => new List<ObjectId>(), // Enter without a selection answers Error
      _ => null,
    };
  }

  private static bool Yes(Editor editor, string question)
  {
    var ask = new PromptKeywordOptions($"\n{question}?") { AllowNone = true };
    ask.Keywords.Add("Yes");
    ask.Keywords.Add("No");
    ask.Keywords.Default = "No";
    return editor.GetKeywords(ask) is { Status: PromptStatus.OK, StringResult: "Yes" };
  }

  private static string Count(int number, string one) => $"{number} {one}{(number == 1 ? string.Empty : "s")}";

  /// <summary>A heading with its lines, as many as are readable on the command line. Nothing when there are no lines.</summary>
  private static void Say(Editor editor, string heading, IReadOnlyCollection<string> lines)
  {
    if (lines.Count == 0) return;
    editor.WriteMessage($"\n{heading}");
    foreach (var line in lines.Take(LinesWithoutWindow)) editor.WriteMessage($"\n  {line}");
    if (lines.Count > LinesWithoutWindow) editor.WriteMessage($"\n  ... and {lines.Count - LinesWithoutWindow} more.");
  }

  private static void SayLocked(Editor editor, int locked)
  {
    if (locked > 0) editor.WriteMessage($"\n{locked} left as they are: they are on a locked layer.");
  }

  /// <summary>Runs a command's work; an error is logged and said on the command line instead of reaching Civil 3D.</summary>
  private static void Guarded(string command, Action<Document> work)
  {
    var document = App.DocumentManager.MdiActiveDocument;
    if (document == null) return;
    try
    {
      work(document);
    }
    catch (OperationCanceledException)
    {
      document.Editor.WriteMessage("\nStopped. Nothing was changed.");
    }
    catch (System.Exception exception)
    {
      PluginLog.Error("Extras", $"{command} failed", exception);
      document.Editor.WriteMessage($"\n{command}: {exception.Message}");
    }
  }
}
