// DimensionCommands.cs - the commands of the Extras tab's Dimensions panel; DimensionLinks does the work. Part of
// ExtrasCommands (see its header).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin.Extras;

public sealed partial class ExtrasCommands
{
  /// <summary>C3DDIMATTACH: attaches dimensions to the lines and polylines they already sit on.</summary>
  [CommandMethod("C3DDIMATTACH")]
  public void AttachDimensionsCommand() => Guarded("C3DDIMATTACH", document =>
  {
    var editor = document.Editor;
    if (Select(editor, "Select dimensions, or press Enter for all of them on this tab") is not { } picked) return;
    var (dimensions, already) = FindDimensions(document, picked);
    if (dimensions.Count == 0)
    {
      editor.WriteMessage(already > 0 ? "\nThey are all attached already." : "\nNo linear, aligned or ordinate dimensions there.");
      return;
    }

    var results = DimensionLinks.Attach(document.Database, dimensions);
    var left = results.Where(result => result.Problem != null).ToList();
    editor.WriteMessage($"\nAttached {Count(results.Count - left.Count, "dimension")}.{(already > 0 ? $" {already} already were." : string.Empty)}");
    Say(editor, $"{Count(left.Count, "dimension")} not attached{SelectedNow}:", left.Select(result => $"{result.Name}: {result.Problem}").ToList());
    SelectAfterwards(document, left.Select(result => result.Id).ToArray());
  });

  /// <summary>C3DDIMCHECK: finds the dimensions that won't follow when what they measure changes. Changes nothing.</summary>
  [CommandMethod("C3DDIMCHECK")]
  public void CheckDimensionsCommand() => Guarded("C3DDIMCHECK", document =>
  {
    var (loose, attached) = FindDimensions(document, new List<ObjectId>());
    if (loose.Count == 0)
    {
      document.Editor.WriteMessage(attached > 0 ? $"\nAll {Count(attached, "dimension")} on this tab are attached." : "\nNo linear, aligned or ordinate dimensions on this tab.");
      return;
    }

    List<string> names;
    using (var transaction = document.TransactionManager.StartTransaction())
    {
      names = loose.Select(id => DimensionLinks.Name((Dimension)transaction.GetObject(id, OpenMode.ForRead))).ToList();
      transaction.Commit();
    }

    Say(document.Editor, $"{Count(loose.Count, "dimension")} not attached to anything{SelectedNow} ({attached} attached). C3DDIMATTACH attaches the ones that sit exactly on a line or polyline:", names);
    SelectAfterwards(document, loose.ToArray());
  });

  /// <summary>The selected dimensions, or all in the current space, that aren't attached, and how many are.</summary>
  private static (List<ObjectId> Loose, int Attached) FindDimensions(Document document, List<ObjectId> picked)
  {
    using var transaction = document.TransactionManager.StartTransaction();
    var from = picked.Count > 0 ? picked : ((BlockTableRecord)transaction.GetObject(document.Database.CurrentSpaceId, OpenMode.ForRead)).Cast<ObjectId>();
    var all = DimensionLinks.Dimensions(transaction, from);
    var loose = all.Where(id => !DimensionLinks.IsAttached(transaction, id)).ToList();
    transaction.Commit();
    return (loose, all.Count - loose.Count);
  }

  private static string SelectedNow => WithoutWindows ? string.Empty : ", and selected now";

  /// <summary>Leaves objects selected for the user. A selection made inside a command is cleared as it ends, so it waits
  /// for the first quiet moment after it. Not when the AI runs the command: its next one would act on the selection.</summary>
  private static void SelectAfterwards(Document document, ObjectId[] ids)
  {
    if (WithoutWindows || ids.Length == 0) return;
    EventHandler? once = null;
    once = (_, _) =>
    {
      App.Idle -= once;
      try
      {
        if (document.IsDisposed || App.DocumentManager.MdiActiveDocument != document || document.CommandInProgress.Length > 0) return;
        document.Editor.SetImpliedSelection(ids);
        document.Editor.UpdateScreen();
      }
      catch (System.Exception exception)
      {
        PluginLog.Warn("Extras", $"Could not select the dimensions: {exception.Message}");
      }
    };
    App.Idle += once;
  }
}