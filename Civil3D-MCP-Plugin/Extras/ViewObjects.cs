// ViewObjects.cs - what adding objects to section views and to profile views has in common: which objects Civil 3D takes,
// and running its command for one view with its windows hidden and answered (DialogButtonPresser), as it has no .NET call
// for this. Used by SectionObjects and ProfileObjects.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.Civil.DatabaseServices;
using CogoPoint = Autodesk.Civil.DatabaseServices.CogoPoint;
using Entity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

/// <summary>The objects one view gets.</summary>
internal sealed record ViewPlan(ObjectId View, string Name, ObjectId[] Objects);

internal static class ViewObjects
{
  /// <summary>Asked first when something is above or below the view (seen live). Such objects are left out before the
  /// command runs; this is for one that is partly outside.</summary>
  private const string LimitsTitle = "Projected/Crossing Objects Outside of View Limits";
  private const string LimitsButton = "Do not add objects outside of limits";

  /// <summary>Whether Civil 3D's commands take this kind of object.</summary>
  public static bool CanAdd(Entity entity) =>
    entity is CogoPoint or DBPoint or BlockReference or Polyline3d or Solid3d or FeatureLine or SurveyFigure;

  /// <summary>Runs Civil 3D's command for one view, pressing OK in its window.</summary>
  public static void Add(Document document, string command, string windowTitle, ViewPlan plan)
  {
    using (DialogButtonPresser.Start(LimitsTitle, LimitsButton, 1))
    using (DialogButtonPresser.Start(windowTitle, "OK", 1))
    {
      document.Editor.Command(command, SelectionSet.FromObjectIds(plan.Objects), string.Empty, plan.View);
    }
  }

  /// <summary>Hides a section view, profile view or Civil 3D label for a moment, or shows it again, so that a pick reaches the
  /// mark under it. False for anything else, which is never changed: a COGO point or a surface can lie there too.</summary>
  public static bool Show(Database database, ObjectId id, bool visible)
  {
    if (id.IsErased) return false; // a label goes with its mark
    using var transaction = database.TransactionManager.StartTransaction();
    if (transaction.GetObject(id, OpenMode.ForRead) is not Entity entity || entity is not (ProfileView or SectionView or Autodesk.Civil.DatabaseServices.Label)) return false;
    // On a locked layer too: it ends up as it was.
    transaction.GetObject(id, OpenMode.ForWrite, false, true);
    entity.Visible = visible;
    transaction.TransactionManager.QueueForGraphicsFlush();
    transaction.Commit();
    return true;
  }

  public static IEnumerable<ObjectId> ModelSpace(Database database, Transaction transaction) =>
    ((BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead)).Cast<ObjectId>();

  public static bool OnLockedLayer(Transaction transaction, Entity entity) =>
    ((LayerTableRecord)transaction.GetObject(entity.LayerId, OpenMode.ForRead)).IsLocked;
}
