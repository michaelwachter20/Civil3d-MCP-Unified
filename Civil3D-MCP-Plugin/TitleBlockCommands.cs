// TitleBlockCommands.cs - puts another title block on sheets, for civil3d_plan_production sheet_set_title_block
// (src/tools/domains/planProductionDomain.ts). JSON-RPC method: setSheetTitleBlock.
// A sheet has no title block setting: its title block is a block on the layout. So the block reference there is pointed
// at another block, in the same place, and the attributes are made again with the old ones' words. One
// CivilExecution.WriteAsync (one undo step) for every layout. A block brought in from a file is read through
// FileBoundary; nothing is written to disk.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Swaps the title block on layouts of the open drawing.</summary>
public static class TitleBlockCommands
{
  /// <summary>
  /// setSheetTitleBlock (one undo step, all layouts or none): on each layout of <c>layoutNames</c> the insert of
  /// <c>oldBlock</c> (needed when the layout has more than one block) becomes an insert of <c>newBlock</c>, with the same
  /// insertion point, scale, rotation and layer. <c>newBlock</c> is a block of this drawing, or of the .dwg/.dwt
  /// <c>titleBlockPath</c>; with the file alone, its model space becomes the block. A block name this drawing already has is
  /// used as it is here. Attributes with the same tag keep their words and fields; an attribute the new block fills with a
  /// field of its own keeps that field. Returns, per layout, what was carried over, the words that had no place, and the
  /// corners before and after. CIVIL3D.INVALID_INPUT when it isn't clear which block to swap, CIVIL3D.OBJECT_NOT_FOUND for
  /// an unknown layout or block, CIVIL3D.CONFLICT for a locked layer or the block already there.
  /// </summary>
  public static Task<object?> SetSheetTitleBlockAsync(JsonObject? parameters)
  {
    var layoutNames = (PluginRuntime.GetParameter(parameters, "layoutNames") as JsonArray)?.Select(node => node?.ToString().Trim() ?? "")
      .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    if (layoutNames is not { Count: > 0 and <= 200 }) throw Invalid("layoutNames must name 1 to 200 layout tabs.");
    var oldBlock = PluginRuntime.GetOptionalString(parameters, "oldBlock")?.Trim();
    var newBlock = PluginRuntime.GetOptionalString(parameters, "newBlock")?.Trim();
    var rawPath = PluginRuntime.GetOptionalString(parameters, "titleBlockPath");
    if (string.IsNullOrEmpty(newBlock) && string.IsNullOrWhiteSpace(rawPath)) throw Invalid("Give newBlock (a block of this drawing), titleBlockPath (a .dwg or .dwt), or both.");
    var path = string.IsNullOrWhiteSpace(rawPath) ? null : FileBoundary.ResolveImportPath(rawPath, ".dwg", ".dwt");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      // Every layout is looked at before anything changes.
      var work = layoutNames.Select(name =>
      {
        var layout = PlanProductionCommands.FindLayoutByName(database, transaction, name);
        if (layout.ModelType) throw Invalid("The Model tab has no title block to swap. Nothing was changed.");
        var reference = Pick(transaction, layout, oldBlock);
        var layer = CivilObjectUtils.GetRequiredObject<LayerTableRecord>(transaction, reference.LayerId, OpenMode.ForRead);
        if (layer.IsLocked) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Layer '{layer.Name}', with the title block of '{layout.LayoutName}', is locked. Nothing was changed.");
        return (Layout: layout, Reference: reference, Name: NameOf(transaction, reference));
      }).ToList();

      var (recordId, source) = NewBlock(database, transaction, newBlock, path);
      var record = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, recordId, OpenMode.ForRead);
      if (work.Find(item => item.Reference.DynamicBlockTableRecord == recordId) is { Reference: not null } same)
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Layout '{same.Layout.LayoutName}' has '{record.Name}' already{(source == "this drawing" && path != null ? ", and a block already in the drawing isn't changed to the file's" : string.Empty)}. Nothing was changed.");

      var warnings = new List<string>();
      var results = new List<Dictionary<string, object?>>();
      foreach (var (layout, reference, was) in work)
      {
        var result = Swap(transaction, reference, record, layout.LayoutName, warnings);
        result["layoutName"] = layout.LayoutName;
        result["before"] = was;
        result["after"] = record.Name;
        results.Add(result);
        PostCommitVerification.ExpectFact<BlockReference>(reference.ObjectId, $"title block '{record.Name}' on '{layout.LayoutName}'", saved => saved.BlockTableRecord == recordId);
      }

      return new Dictionary<string, object?>
      {
        ["updated"] = true,
        ["titleBlock"] = record.Name,
        ["from"] = source,
        ["layouts"] = results,
        ["warnings"] = warnings.Count > 0 ? warnings : null,
        ["note"] = "Look at each sheet: only the block was swapped, so viewports and loose text stay where they were. The old block's definition is still in the drawing. A PDF is plotted from the saved file, so the user saves first.",
      };
    });
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);

  private static string NameOf(Transaction transaction, BlockReference reference) =>
    CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, reference.DynamicBlockTableRecord, OpenMode.ForRead).Name;

  /// <summary>The block to swap on a layout: the only one of the name given, or the only one there is.</summary>
  private static BlockReference Pick(Transaction transaction, Layout layout, string? name)
  {
    var all = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, layout.BlockTableRecordId, OpenMode.ForRead).Cast<ObjectId>()
      .Where(id => !id.IsErased).Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<BlockReference>().Where(item => item is not Table).ToList();
    if (all.Count == 0) throw Invalid($"Layout '{layout.LayoutName}' has no block on it, so no title block to swap. Nothing was changed.");
    var found = string.IsNullOrEmpty(name) ? all : all.Where(item => string.Equals(NameOf(transaction, item), name, StringComparison.OrdinalIgnoreCase)).ToList();
    if (found.Count == 1) return found[0];
    if (found.Count == 0) throw LookupUtils.NotFound("Block", name!, all.Select(item => NameOf(transaction, item)).Distinct(), $"on layout '{layout.LayoutName}'");
    if (!string.IsNullOrEmpty(name)) throw Invalid($"Layout '{layout.LayoutName}' has block '{name}' {found.Count} times, so it isn't clear which one is the title block. Nothing was changed.");
    var listed = all.GroupBy(item => NameOf(transaction, item)).Select(group => $"{group.Key} ({Size(group.First())})").Take(20);
    throw Invalid($"Layout '{layout.LayoutName}' has {all.Count} blocks: say which one is the title block with oldBlock. It has: {string.Join(", ", listed)}. Nothing was changed.");
  }

  private static string Size(BlockReference reference) =>
    reference.Bounds is { } box ? FormattableString.Invariant($"{box.MaxPoint.X - box.MinPoint.X:0.##} x {box.MaxPoint.Y - box.MinPoint.Y:0.##}") : "no size";

  /// <summary>The new title block's definition and where it came from. A name the drawing has already is that block: a
  /// definition isn't replaced, because other sheets may use it.</summary>
  private static (ObjectId Id, string From) NewBlock(Database database, Transaction transaction, string? name, string? path)
  {
    var here = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
    var wanted = string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(path)! : name;
    if (here.Has(wanted) && Usable(CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, here[wanted], OpenMode.ForRead))) return (here[wanted], "this drawing");
    if (path == null) throw LookupUtils.NotFound("Block", wanted, Names(here, transaction));

    using var file = new Database(false, true);
    file.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);
    file.CloseInput(true);
    ObjectId original;
    using (var reading = file.TransactionManager.StartTransaction())
    {
      var there = CivilObjectUtils.GetRequiredObject<BlockTable>(reading, file.BlockTableId, OpenMode.ForRead);
      var known = there.Has(wanted) && Usable(CivilObjectUtils.GetRequiredObject<BlockTableRecord>(reading, there[wanted], OpenMode.ForRead));
      if (!known && !string.IsNullOrEmpty(name)) throw LookupUtils.NotFound("Block", name, Names(there, reading), $"in {Path.GetFileName(path)}");
      original = known ? there[wanted] : ObjectId.Null;
      var modelSpace = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(reading, there[BlockTableRecord.ModelSpace], OpenMode.ForRead);
      if (!known && !modelSpace.Cast<ObjectId>().Any())
        throw Invalid($"{Path.GetFileName(path)} has nothing in model space to use as a title block. Give newBlock, one of the blocks in it: {string.Join(", ", Names(there, reading).Take(30))}. Nothing was changed.");
      reading.Commit();
    }

    if (original.IsNull) return (database.Insert(wanted, file, true), Path.GetFileName(path));
    var map = new IdMapping();
    file.WblockCloneObjects(new ObjectIdCollection(new[] { original }), database.BlockTableId, map, DuplicateRecordCloning.Ignore, false);
    return (map[original].Value, Path.GetFileName(path));
  }

  private static bool Usable(BlockTableRecord record) => !record.IsLayout && !record.IsAnonymous;

  private static List<string> Names(BlockTable table, Transaction transaction) => table.Cast<ObjectId>()
    .Select(id => CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, id, OpenMode.ForRead)).Where(Usable).Select(record => record.Name).OrderBy(name => name).ToList();

  /// <summary>One attribute as it was: its words, and the field's code when a field fills it in.</summary>
  private sealed record Words(string Text, bool IsMText, string? Field);

  private static Dictionary<string, object?> Swap(Transaction transaction, BlockReference reference, BlockTableRecord record, string layoutName, List<string> warnings)
  {
    var boxBefore = reference.Bounds;
    reference.UpgradeOpen();
    var old = new Dictionary<string, Words>(StringComparer.OrdinalIgnoreCase);
    foreach (ObjectId id in reference.AttributeCollection)
    {
      if (id.IsErased) continue;
      var attribute = CivilObjectUtils.GetRequiredObject<AttributeReference>(transaction, id, OpenMode.ForWrite);
      old.TryAdd(attribute.Tag, new Words(TextCommands.AttributeRaw(attribute), attribute.IsMTextAttribute, FieldCode(transaction, attribute)));
      attribute.Erase();
    }

    reference.BlockTableRecord = record.ObjectId;
    var kept = new List<string>();
    var ownField = new List<string>();
    foreach (var definition in record.Cast<ObjectId>().Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<AttributeDefinition>().Where(item => !item.Constant))
    {
      var attribute = new AttributeReference();
      attribute.SetAttributeFromBlock(definition, reference.BlockTransform);
      reference.AttributeCollection.AppendAttribute(attribute);
      transaction.AddNewlyCreatedDBObject(attribute, true);
      var words = old.GetValueOrDefault(definition.Tag);
      var field = words?.Field ?? FieldCode(transaction, definition);
      if (words?.Field == null && field != null && words != null) ownField.Add(definition.Tag);
      if (field != null && SetField(transaction, attribute, field))
      {
        if (words?.Field != null) kept.Add(definition.Tag);
        continue;
      }

      if (field != null) warnings.Add($"{layoutName}: the field in {definition.Tag} couldn't be carried over; it has its words now and won't update.");
      if (words == null) continue;
      TextCommands.WriteAttribute(attribute, words.IsMText == attribute.IsMTextAttribute ? words.Text
        : attribute.IsMTextAttribute ? TextReplaceMath.ToMText(words.Text) : TextReplaceMath.PlainText(words.Text));
      kept.Add(definition.Tag);
    }

    reference.RecordGraphicsModified(true);
    var dropped = old.Where(pair => !kept.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) && !ownField.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) && pair.Value.Text.Trim().Length > 0)
      .ToDictionary(pair => pair.Key, pair => (object?)(pair.Value.IsMText ? TextReplaceMath.PlainText(pair.Value.Text) : pair.Value.Text));
    if (dropped.Count > 0) warnings.Add($"{layoutName}: the new title block has no attribute {string.Join(", ", dropped.Keys)}, so those words are gone from the sheet (they are in notCarriedOver).");
    var boxAfter = reference.Bounds;
    if (boxBefore is { } one && boxAfter is { } two && (one.MinPoint.DistanceTo(two.MinPoint) > 0.05 || one.MaxPoint.DistanceTo(two.MaxPoint) > 0.05))
      warnings.Add($"{layoutName}: the new title block doesn't cover the same area as the old one; check it against the paper and the viewports.");
    return new Dictionary<string, object?>
    {
      ["handle"] = CivilObjectUtils.GetHandle(reference),
      ["attributesKept"] = kept,
      ["ownFields"] = ownField.Count > 0 ? ownField : null,
      ["notCarriedOver"] = dropped.Count > 0 ? dropped : null,
      ["cornersBefore"] = Corners(boxBefore),
      ["cornersAfter"] = Corners(boxAfter),
    };
  }

  private static Dictionary<string, object?>? Corners(Extents3d? box) => box is not { } it ? null : new()
  {
    ["minX"] = it.MinPoint.X, ["minY"] = it.MinPoint.Y, ["maxX"] = it.MaxPoint.X, ["maxY"] = it.MaxPoint.Y,
  };

  private static string? FieldCode(Transaction transaction, DBObject owner)
  {
    if (!owner.HasFields) return null;
    try
    {
      var id = owner.GetField();
      return id.IsNull ? null : CivilObjectUtils.GetRequiredObject<Field>(transaction, id, OpenMode.ForRead).GetFieldCode(FieldCodeFlags.AddMarkers | FieldCodeFlags.FieldCode);
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      return null; // its words are carried over instead
    }
  }

  private static bool SetField(Transaction transaction, AttributeReference attribute, string code)
  {
    if (attribute.IsMTextAttribute) return false; // a field in a multiline attribute sits in its hidden MText
    try
    {
      var field = new Field(code, true);
      attribute.SetField(field);
      transaction.AddNewlyCreatedDBObject(field, true);
      field.Evaluate();
      return true;
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      return false;
    }
  }
}