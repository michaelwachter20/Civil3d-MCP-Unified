// Shared name -> ObjectId lookups for layers, sites and styles, and the standard "not found, available: ..." error.
// Called by the *Commands handlers (profiles, alignments, surfaces, sections, parcels, labels, plan production,
// workflows, ...) inside their own CivilExecution.ReadAsync/WriteAsync transaction; serves no JSON-RPC method.
// Rules: only reads (never creates a layer or style); a named item that isn't in the drawing is refused with
// CIVIL3D.OBJECT_NOT_FOUND rather than replaced by a default. With no name, the drawing's own Civil 3D defaults
// (feature settings and object layers, what Civil 3D's commands use) come first, then the collection's first style.
// The one late-bound read (ProfileViewStyles) goes through CivilObjectUtils.GetPropertyValue.
using System.Collections;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.Settings;

namespace Civil3DMcpPlugin;

/// <summary>
/// Name-to-id lookups for the optional layer, site and style arguments the create and edit commands take (profile,
/// alignment, surface, section, parcel, label set, band set and group plot styles). Used throughout the *Commands
/// classes; it never creates anything.
/// <para>
/// A create call still succeeds without naming a style: no name gives a default - the style the drawing's Civil 3D
/// settings name for that kind of object (Edit Feature Settings, e.g. alignment style "Proposed"), or when it names
/// none that is in the drawing, the first style in the collection; <c>ObjectId.Null</c> for sites, band sets and plot
/// styles, which callers read as "leave it". Layers likewise: the object layer of the drawing's settings (e.g.
/// C-ROAD for alignments) when that layer exists, else the current layer. A name that isn't in the drawing is refused with the names that are (<c>CIVIL3D.OBJECT_NOT_FOUND</c>), so a
/// misspelled "Elm Stret Design" isn't quietly replaced by the first style. Names compare case-insensitively. The
/// lookups run inside the command's transaction, so a refusal leaves the drawing as it was.
/// </para>
/// </summary>
public static class LookupUtils
{

  /// <summary>The layer named <paramref name="layerName"/>, or the current layer (CLAYER) when none is named. Throws
  /// CIVIL3D.OBJECT_NOT_FOUND, listing the layers, for a name that isn't there.</summary>
  public static ObjectId GetLayerId(Database database, Transaction transaction, string? layerName)
  {
    if (string.IsNullOrWhiteSpace(layerName))
    {
      return database.Clayer;
    }

    var layerTable = CivilObjectUtils.GetRequiredObject<LayerTable>(transaction, database.LayerTableId, OpenMode.ForRead);
    if (layerTable.Has(layerName))
    {
      return layerTable[layerName];
    }

    var names = new List<string>();
    foreach (ObjectId layerId in layerTable)
    {
      names.Add(CivilObjectUtils.GetRequiredObject<LayerTableRecord>(transaction, layerId, OpenMode.ForRead).Name);
    }

    throw NotFound("Layer", layerName, names);
  }

  /// <summary>
  /// The layer for a new Civil 3D object of kind <paramref name="objectType"/>: the layer named
  /// <paramref name="layerName"/> (as <see cref="GetLayerId"/>), else the object layer in the drawing's settings
  /// (Drawing Settings, Object Layers: e.g. C-ROAD for alignments) when it has no prefix or suffix and the layer
  /// exists, else the current layer. Never creates a layer.
  /// </summary>
  public static ObjectId GetObjectLayerId(
    CivilDocument civilDoc,
    Database database,
    Transaction transaction,
    string? layerName,
    SettingsObjectLayerType objectType)
  {
    if (!string.IsNullOrWhiteSpace(layerName))
    {
      return GetLayerId(database, transaction, layerName);
    }

    var defaultName = SettingsDefault(() =>
    {
      var setting = civilDoc.Settings.DrawingSettings.ObjectLayerSettings.GetObjectLayerSetting(objectType);
      // A prefix or suffix makes a per-object layer that Civil 3D would create; we never create layers.
      return setting.Modifier == ObjectLayerModifierType.None ? setting.LayerName : null;
    });
    var layerTable = CivilObjectUtils.GetRequiredObject<LayerTable>(transaction, database.LayerTableId, OpenMode.ForRead);
    return !string.IsNullOrWhiteSpace(defaultName) && layerTable.Has(defaultName)
      ? layerTable[defaultName]
      : database.Clayer;
  }

  /// <summary>
  /// Reads one default from the drawing's Civil 3D settings, or null when the settings can't say (a settings object
  /// that throws or an empty value): the caller then falls back to its older default.
  /// </summary>
  private static string? SettingsDefault(Func<string?> read)
  {
    try
    {
      var value = read();
      return string.IsNullOrWhiteSpace(value) ? null : value;
    }
    catch (Exception)
    {
      return null;
    }
  }

  /// <summary>The name of the style a settings ObjectId points at, or null for none or an erased one.</summary>
  private static string? StyleName(Transaction transaction, ObjectId styleId)
  {
    return styleId.IsNull || styleId.IsErased
      ? null
      : CivilObjectUtils.GetName(transaction.GetObject(styleId, OpenMode.ForRead));
  }

  /// <summary>The site named <paramref name="siteName"/> (ignoring case), or <c>ObjectId.Null</c> (no site, i.e.
  /// siteless) when none is named. Throws CIVIL3D.OBJECT_NOT_FOUND, listing the sites, for a name that isn't there.</summary>
  public static ObjectId GetSiteId(CivilDocument civilDoc, Transaction transaction, string? siteName)
  {
    if (string.IsNullOrWhiteSpace(siteName))
    {
      return ObjectId.Null;
    }

    var names = new List<string>();
    foreach (ObjectId objectId in civilDoc.GetSiteIds())
    {
      var site = CivilObjectUtils.GetRequiredObject<Site>(transaction, objectId, OpenMode.ForRead);
      if (string.Equals(site.Name, siteName, StringComparison.OrdinalIgnoreCase))
      {
        return objectId;
      }

      names.Add(site.Name);
    }

    throw NotFound("Site", siteName, names);
  }

  /// <summary>
  /// The refusal for a name that isn't in the drawing (or <paramref name="where"/>), with the names that are, the closest
  /// first (<see cref="NameHints"/>; e.g. "Style 'Elm Stret Design' is not in this drawing. Available: Elm Street
  /// Design, Standard.").
  /// </summary>
  internal static JsonRpcDispatchException NotFound(string what, string name, IEnumerable<string> available, string where = "in this drawing") =>
    new("CIVIL3D.OBJECT_NOT_FOUND", $"{what} '{name}' is not {where}. {NameHints.Describe(name, available)}");

  /// <summary>The names of these objects, for <see cref="NotFound"/>; one that can't be opened is left out.</summary>
  internal static List<string> NamesOf(Transaction transaction, System.Collections.IEnumerable ids)
  {
    var names = new List<string>();
    foreach (var id in ids.Cast<ObjectId>())
    {
      if (id.IsNull || id.IsErased) continue;
      try
      {
        if (CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead)) is { Length: > 0 } name) names.Add(name);
      }
      catch (Autodesk.AutoCAD.Runtime.Exception)
      {
        // Only a hint is lost.
      }
    }

    return names;
  }

  // The style lookups below return the named style (a name that isn't there is refused), else with no name the
  // drawing's settings default, else the collection's first style (see GetStyleId), unless their own comment says
  // otherwise.

  /// <summary>An alignment style by name, else the drawing's default alignment style, else the first.</summary>
  public static ObjectId GetAlignmentStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.AlignmentStyles, transaction, styleName,
      () => civilDoc.Settings.GetSettings<SettingsAlignment>().StyleSettings.AlignmentStyle.Value);
  }

  /// <summary>A profile style by name, else the drawing's default profile style, else the first.</summary>
  public static ObjectId GetProfileStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.ProfileStyles, transaction, styleName,
      () => civilDoc.Settings.GetSettings<SettingsProfile>().StyleSettings.ProfileStyle.Value);
  }

  /// <summary>A surface style by name, else the drawing's default surface style, else the first.</summary>
  public static ObjectId GetSurfaceStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.SurfaceStyles, transaction, styleName,
      () => StyleName(transaction, civilDoc.Settings.GetSettings<SettingsSurface>().Styles.SurfaceStyleId.Value));
  }

  /// <summary>An alignment label set style by name, else the drawing's default alignment label set, else the first.</summary>
  public static ObjectId GetAlignmentLabelSetId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelSetStyles.AlignmentLabelSetStyles, transaction, styleName,
      () => civilDoc.Settings.GetSettings<SettingsAlignment>().StyleSettings.AlignmentLabelSet.Value);
  }

  /// <summary>A profile label set style by name, else the drawing's default profile label set, else the first.</summary>
  public static ObjectId GetProfileLabelSetId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelSetStyles.ProfileLabelSetStyles, transaction, styleName,
      () => civilDoc.Settings.GetSettings<SettingsProfile>().StyleSettings.ProfileLabelSet.Value);
  }

  /// <summary>A profile view style by name, else the drawing's default profile view style, else the first; the
  /// collection is read by property name, and the result is <c>ObjectId.Null</c> when the collection isn't there.</summary>
  public static ObjectId GetProfileViewStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    var styles = CivilObjectUtils.GetPropertyValue<object>(civilDoc.Styles, "ProfileViewStyles");
    return styles != null
      ? GetStyleId(styles, transaction, styleName,
        () => civilDoc.Settings.GetSettings<SettingsProfileView>().Styles.ProfileViewStyle.Value)
      : ObjectId.Null;
  }

  /// <summary>A profile view band set; <c>ObjectId.Null</c> (no band set) when none is named.</summary>
  public static ObjectId GetProfileViewBandSetId(CivilDocument civilDoc, Transaction transaction, string? bandSetName)
  {
    if (string.IsNullOrWhiteSpace(bandSetName))
    {
      return ObjectId.Null;
    }

    return GetStyleId(civilDoc.Styles.ProfileViewBandSetStyles, transaction, bandSetName);
  }

  /// <summary>The band set for a new profile view when none is named: the drawing's default band set (Edit Feature
  /// Settings, Profile View), else its first; <c>ObjectId.Null</c> when it has none.</summary>
  public static ObjectId GetDefaultProfileViewBandSetId(CivilDocument civilDoc, Transaction transaction)
  {
    return GetStyleId(civilDoc.Styles.ProfileViewBandSetStyles, transaction, null,
      () => civilDoc.Settings.GetSettings<SettingsProfileView>().Styles.ProfileViewBandStyle.Value);
  }

  /// <summary>A parcel style by name, else the first.</summary>
  public static ObjectId GetParcelStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.ParcelStyles, transaction, styleName);
  }

  /// <summary>A parcel area label style by name, else the first.</summary>
  public static ObjectId GetParcelAreaLabelStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelStyles.ParcelLabelStyles.AreaLabelStyles, transaction, styleName);
  }

  /// <summary>A pipe plan and profile label style by name, else the first.</summary>
  public static ObjectId GetPipeLabelStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelStyles.PipeLabelStyles.PlanProfileLabelStyles, transaction, styleName);
  }

  /// <summary>A structure label style by name, else the first.</summary>
  public static ObjectId GetStructureLabelStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelStyles.StructureLabelStyles.LabelStyles, transaction, styleName);
  }

  /// <summary>A section view style by name, else the drawing's default section view style, else the first.</summary>
  public static ObjectId GetSectionViewStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.SectionViewStyles, transaction, styleName,
      () => StyleName(transaction, civilDoc.Settings.GetSettings<SettingsSectionView>().Styles.SectionViewStyleId.Value));
  }

  /// <summary>A section view band set; <c>ObjectId.Null</c> (leave the bands) when none is named.</summary>
  public static ObjectId GetSectionViewBandSetId(CivilDocument civilDoc, Transaction transaction, string? bandSetName)
  {
    return string.IsNullOrWhiteSpace(bandSetName)
      ? ObjectId.Null
      : GetStyleId(civilDoc.Styles.SectionViewBandSetStyles, transaction, bandSetName);
  }

  /// <summary>A section view group plot style; <c>ObjectId.Null</c> (keep the default) when none is named.</summary>
  public static ObjectId GetGroupPlotStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return string.IsNullOrWhiteSpace(styleName)
      ? ObjectId.Null
      : GetStyleId(civilDoc.Styles.GroupPlotStyles, transaction, styleName);
  }

  /// <summary>The name of the first style in a style collection, or null when it is empty (getDrawingSettings' default styles).</summary>
  public static string? GetFirstStyleName(object? collection, Transaction transaction)
  {
    foreach (var objectId in EnumerateObjectIds(collection))
    {
      if (objectId == ObjectId.Null)
      {
        continue;
      }

      var style = transaction.GetObject(objectId, OpenMode.ForRead);
      return CivilObjectUtils.GetName(style);
    }

    return null;
  }

  /// <summary>
  /// The style in <paramref name="collection"/> whose name matches <paramref name="styleName"/> (case-insensitive).
  /// With no name: the style <paramref name="settingsDefault"/> names (the drawing's Civil 3D settings) when it is in
  /// the collection, else the first style, or <c>ObjectId.Null</c> for an empty collection. A name that isn't there
  /// is refused (<see cref="NotFound"/>).
  /// </summary>
  private static ObjectId GetStyleId(object collection, Transaction transaction, string? styleName, Func<string?>? settingsDefault = null)
  {
    if (string.IsNullOrWhiteSpace(styleName) && settingsDefault != null)
    {
      var defaultName = SettingsDefault(settingsDefault);
      if (defaultName != null)
      {
        foreach (var objectId in EnumerateObjectIds(collection))
        {
          if (objectId != ObjectId.Null
            && string.Equals(CivilObjectUtils.GetName(transaction.GetObject(objectId, OpenMode.ForRead)), defaultName, StringComparison.OrdinalIgnoreCase))
          {
            return objectId;
          }
        }
      }
    }

    var named = !string.IsNullOrWhiteSpace(styleName);
    var names = new List<string>();

    // Child label styles count too (WithChildStyles); other style collections have none.
    foreach (var (objectId, _) in WithChildStyles(EnumerateObjectIds(collection), transaction))
    {
      if (objectId == ObjectId.Null)
      {
        continue;
      }

      if (!named)
      {
        return objectId;
      }

      var name = CivilObjectUtils.GetName(transaction.GetObject(objectId, OpenMode.ForRead));
      if (string.Equals(name, styleName, StringComparison.OrdinalIgnoreCase))
      {
        return objectId;
      }

      if (!string.IsNullOrEmpty(name))
      {
        names.Add(name);
      }
    }

    return named ? throw NotFound("Style", styleName!, names) : ObjectId.Null;
  }

  /// <summary>
  /// The styles of a collection with every child label style after its parent (depth first), each with its parent's
  /// name (null at the top). Label styles form a tree, and a collection lists only the top level: a child style was
  /// "not in this drawing" by name and missing from the lists (seen live 2026-12-10, five-repo review).
  /// </summary>
  public static IEnumerable<(ObjectId Id, string? Parent)> WithChildStyles(IEnumerable<ObjectId> ids, Transaction transaction)
  {
    foreach (var id in ids)
    {
      if (id == ObjectId.Null) continue;
      yield return (id, null);
      foreach (var child in ChildStyles(id, transaction, 0)) yield return child;
    }
  }

  private static IEnumerable<(ObjectId Id, string? Parent)> ChildStyles(ObjectId parentId, Transaction transaction, int depth)
  {
    // A depth limit only as a guard: Civil 3D's style trees are a few levels deep.
    if (depth > 16 || transaction.GetObject(parentId, OpenMode.ForRead) is not Autodesk.Civil.DatabaseServices.Styles.LabelStyle parent) yield break;
    for (var index = 0; index < parent.ChildrenCount; index++)
    {
      var childId = parent[index];
      if (childId == ObjectId.Null) continue;
      yield return (childId, parent.Name);
      foreach (var grandchild in ChildStyles(childId, transaction, depth + 1)) yield return grandchild;
    }
  }

  /// <summary>The ObjectIds in any Civil 3D style collection (they share no common type, so this takes whatever enumerates ids).</summary>
  private static IEnumerable<ObjectId> EnumerateObjectIds(object? collection)
  {
    if (collection is ObjectIdCollection objectIds)
    {
      foreach (ObjectId objectId in objectIds)
      {
        yield return objectId;
      }

      yield break;
    }

    if (collection is IEnumerable enumerable)
    {
      foreach (var item in enumerable)
      {
        if (item is ObjectId objectId)
        {
          yield return objectId;
        }
      }
    }
  }
}
