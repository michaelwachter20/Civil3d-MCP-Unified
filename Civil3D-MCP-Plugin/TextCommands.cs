// TextCommands.cs - words across a whole drawing, for civil3d_drawing (src/tools/domains/drawingRuntimeDomain.ts):
// findDrawingText (a read: where words are and what a replacement would make of them), replaceDrawingText (the same
// search, changed in one undo step), checkFonts (fonts the drawing uses that this PC doesn't have), listBlockAttributes
// and setBlockAttributes. Reads run in CivilExecution.ReadAsync, writes in WriteAsync and are checked after the commit.
// The word matching is TextReplaceMath.cs (no Autodesk types, tested without Civil 3D).
// Never touched: COGO points and their descriptions, Civil 3D label text, anything inside an xref, and text whose value
// is a field (writing words over a field would freeze it). What was skipped, and why, is in the answer.
// Ideas from the 2026-12-29 review of Jjo37/new-acad (MIT); written fresh.
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;

namespace Civil3DMcpPlugin;

/// <summary>Find and replace, missing fonts and block attributes.</summary>
public static class TextCommands
{
  /// <summary>One place words are kept: how to read them, and how to write them back (null when they can't be).</summary>
  private sealed record TextSpot(Entity Owner, string Kind, string Where, string Raw, bool IsMText, string? Locked, Action<string> Write, Func<Entity, string?> Reread);

  private sealed record Search(string Find, string? Replacement, bool MatchCase, bool WholeWord, string? Space, List<string> Layers, bool IncludeBlocks, int Limit);

  /// <summary>
  /// findDrawingText: every single-line and multiline text, multileader, dimension override, table cell and block
  /// attribute holding <c>find</c> (required), in model space and every layout. <c>matchCase</c> and <c>wholeWord</c>
  /// default false; <c>space</c> = model or a layout name; <c>layers</c> (* and ? allowed) narrows it; <c>includeBlocks</c>
  /// also looks in block definitions, whose text shows in every insert. With <c>replace</c> each row also has what the
  /// text would become. <c>limit</c> (default 200) rows; the counts are of everything. Read only.
  /// </summary>
  public static Task<object?> FindDrawingTextAsync(JsonObject? parameters)
  {
    var search = ReadSearch(parameters);
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) => Run(database, transaction, search, write: false));
  }

  /// <summary>
  /// replaceDrawingText: findDrawingText with <c>replace</c> (required; "" takes the words out) written in one undo
  /// step. Format codes inside multiline text are kept. Text on a locked layer, text that is a field, and words split
  /// by a format code are left and listed. CIVIL3D.INVALID_INPUT when nothing can be changed.
  /// </summary>
  public static Task<object?> ReplaceDrawingTextAsync(JsonObject? parameters)
  {
    var search = ReadSearch(parameters);
    if (search.Replacement == null) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "replace is required (\"\" takes the words out).");
    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) => Run(database, transaction, search, write: true));
  }

  private static Search ReadSearch(JsonObject? parameters)
  {
    var find = PluginRuntime.GetParameter(parameters, "find") is JsonValue value && value.TryGetValue<string>(out var words) ? words : "";
    if (find.Length == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "find is required: the words to look for.");
    var replacement = PluginRuntime.GetParameter(parameters, "replace") is JsonValue given && given.TryGetValue<string>(out var text) ? text : null;
    return new Search(find, replacement,
      PluginRuntime.GetOptionalBool(parameters, "matchCase") ?? false,
      PluginRuntime.GetOptionalBool(parameters, "wholeWord") ?? false,
      PluginRuntime.GetOptionalString(parameters, "space"),
      Strings(parameters, "layers"),
      PluginRuntime.GetOptionalBool(parameters, "includeBlocks") ?? false,
      Math.Clamp(PluginRuntime.GetOptionalInt(parameters, "limit") ?? 200, 1, 2000));
  }

  private static Dictionary<string, object?> Run(Database database, Transaction transaction, Search search, bool write)
  {
    var rows = new List<Dictionary<string, object?>>();
    var skipped = new List<Dictionary<string, object?>>();
    var blocksChanged = new HashSet<ObjectId>();
    int found = 0, texts = 0, changed = 0, split = 0, listed = 0;
    foreach (var spot in Spots(database, transaction, search))
    {
      var (after, count) = spot.IsMText
        ? TextReplaceMath.ReplaceInMText(spot.Raw, search.Find, search.Replacement ?? search.Find, search.MatchCase, search.WholeWord)
        : TextReplaceMath.Replace(spot.Raw, search.Find, search.Replacement ?? search.Find, search.MatchCase, search.WholeWord);
      var shown = spot.IsMText ? TextReplaceMath.PlainText(spot.Raw) : spot.Raw;
      var asRead = spot.IsMText ? shown : TextReplaceMath.PlainLine(spot.Raw);
      var visible = Math.Max(count, TextReplaceMath.Replace(asRead, search.Find, "", search.MatchCase, search.WholeWord).Count);
      if (visible == 0) continue;
      found += visible;
      texts++;
      var broken = visible - count;
      split += broken;
      var row = new Dictionary<string, object?>
      {
        ["handle"] = CivilObjectUtils.GetHandle(spot.Owner),
        ["kind"] = spot.Kind,
        ["where"] = spot.Where,
        ["layer"] = spot.Owner.Layer,
        ["text"] = Short(shown),
        ["matches"] = visible,
      };
      var reason = spot.Locked ?? (broken > 0 ? $"{broken} match(es) are split by a format code inside the text (a colour, font or underline change part way through the words), or are a symbol written as one, so they can't be changed safely" : null);
      if (search.Replacement != null)
      {
        if (reason != null)
        {
          skipped.Add(new Dictionary<string, object?>(row) { ["reason"] = reason });
        }

        if (spot.Locked != null || count == 0 || after == spot.Raw) continue;
        row["after"] = after.Length == 0 && spot.Owner is Dimension ? "(the measured value: the override is gone)" : Short(spot.IsMText ? TextReplaceMath.PlainText(after) : after);
        if (write)
        {
          spot.Write(after);
          changed++;
          blocksChanged.Add(spot.Owner.BlockId);
          var expected = after;
          var reread = spot.Reread;
          if (changed <= 2000)
          {
            PostCommitVerification.ExpectFact<Entity>(spot.Owner.ObjectId, $"the new text of {spot.Kind} {spot.Owner.Handle}",
              entity => string.Equals(reread(entity), expected, StringComparison.Ordinal));
          }
        }
      }

      listed++;
      if (rows.Count < search.Limit) rows.Add(row);
    }

    if (write && changed == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", found == 0
        ? $"'{search.Find}' isn't in the text looked at{(search.Space == null && search.Layers.Count == 0 ? "" : " (space and layers narrow it)")}. Nothing was changed."
        : $"'{search.Find}' was found {found} time(s), but none of it can be changed: {string.Join("; ", skipped.Select(item => (string)item["reason"]!).Distinct().Take(5))}. Nothing was changed.");
    }

    // An insert of a dynamic block that isn't in its first state draws a copy of the definition (*U), which only this redraws.
    foreach (var blockId in blocksChanged)
    {
      if (CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockId, OpenMode.ForRead) is not { IsDynamicBlock: true } block) continue;
      block.UpgradeOpen();
      block.UpdateAnonymousBlocks();
    }

    return new Dictionary<string, object?>
    {
      ["find"] = search.Find,
      ["replace"] = search.Replacement,
      ["matches"] = found,
      ["texts"] = texts,
      ["changed"] = write ? changed : null,
      ["rows"] = rows,
      ["rowsCut"] = listed - rows.Count,
      ["skipped"] = skipped.Take(search.Limit).ToList(),
      ["skippedCount"] = skipped.Count,
      ["note"] = (write ? "Changed in one undo step. " : search.Replacement == null ? "" : "A preview: nothing was changed; replace_text does it. ")
        + "Not looked at: Civil 3D labels and points, xrefs, bubbles (multileaders that hold a block), blocks inside table cells, and constant attributes"
        + (search.IncludeBlocks ? "." : "; text drawn inside blocks (not attributes) only with includeBlocks=true.")
        + (split > 0 ? $" {split} match(es) are split by a format code and stay as they are." : ""),
    };
  }

  /// <summary>Every place with words in the spaces asked for, and with <c>IncludeBlocks</c> in the block definitions.</summary>
  private static IEnumerable<TextSpot> Spots(Database database, Transaction transaction, Search search)
  {
    var spaces = new List<(ObjectId Id, string Name)>();
    var names = new List<string>();
    var table = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
    var layoutBlocks = new HashSet<ObjectId>();
    foreach (DBDictionaryEntry entry in CivilObjectUtils.GetRequiredObject<DBDictionary>(transaction, database.LayoutDictionaryId, OpenMode.ForRead))
    {
      var layout = CivilObjectUtils.GetRequiredObject<Layout>(transaction, entry.Value, OpenMode.ForRead);
      layoutBlocks.Add(layout.BlockTableRecordId);
      names.Add(layout.LayoutName);
      if (search.Space == null || string.Equals(layout.LayoutName, search.Space, StringComparison.OrdinalIgnoreCase)) spaces.Add((layout.BlockTableRecordId, layout.LayoutName));
    }

    if (spaces.Count == 0) throw LookupUtils.NotFound("Layout", search.Space ?? "", names);
    if (search.IncludeBlocks)
    {
      foreach (var blockId in table)
      {
        var block = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockId, OpenMode.ForRead);
        // Anonymous blocks (*D of a dimension, *U of a dynamic block's state, a Civil 3D graphic) are redrawn by their owner.
        if (layoutBlocks.Contains(blockId) || block.IsLayout || block.IsFromExternalReference || block.IsDependent || block.IsAnonymous) continue;
        spaces.Add((blockId, $"block '{block.Name}'"));
      }
    }

    foreach (var (spaceId, name) in spaces)
    {
      foreach (var id in CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, spaceId, OpenMode.ForRead))
      {
        if (id.IsErased || transaction.GetObject(id, OpenMode.ForRead) is not Entity entity) continue;
        foreach (var spot in EntitySpots(transaction, entity, name))
        {
          if (search.Layers.Count > 0 && !search.Layers.Any(pattern => Wildcard(spot.Owner.Layer, pattern))) continue;
          yield return spot;
        }
      }
    }
  }

  private static IEnumerable<TextSpot> EntitySpots(Transaction transaction, Entity entity, string where)
  {

    var locked = LockedLayer(transaction, entity);
    switch (entity)
    {
      // An attribute definition's words are the block's default, not what a sheet shows (a constant one's are: the note says so).
      case AttributeDefinition:
        break;
      case DBText text:
        yield return new TextSpot(entity, "text", where, text.TextString, false, locked ?? FieldReason(text), after =>
        {
          text.UpgradeOpen();
          text.TextString = after;
          if (text.Justify != AttachmentPoint.BaseLeft) text.AdjustAlignment(text.Database);
        }, saved => ((DBText)saved).TextString);
        break;
      case MText mtext:
        yield return new TextSpot(entity, "mtext", where, mtext.Contents, true, locked ?? FieldReason(mtext), after =>
        {
          mtext.UpgradeOpen();
          mtext.Contents = after;
        }, saved => ((MText)saved).Contents);
        break;
      case MLeader { ContentType: ContentType.MTextContent } leader:
        yield return new TextSpot(entity, "multileader", where, LeaderText(leader), true, locked ?? FieldReason(leader), after =>
        {
          leader.UpgradeOpen();
          using var words = leader.MText;
          words.Contents = after;
          leader.MText = words;
        }, saved => LeaderText((MLeader)saved));
        break;
      case Dimension dimension when !string.IsNullOrEmpty(dimension.DimensionText):
        yield return new TextSpot(entity, "dimension text override", where, dimension.DimensionText, true, locked ?? FieldReason(dimension), after =>
        {
          dimension.UpgradeOpen();
          dimension.DimensionText = after;
        }, saved => ((Dimension)saved).DimensionText);
        break;
      case Table table:
        foreach (var spot in TableSpots(table, where, locked)) yield return spot;
        break;
      case BlockReference reference:
        foreach (ObjectId attributeId in reference.AttributeCollection)
        {
          if (attributeId.IsErased || transaction.GetObject(attributeId, OpenMode.ForRead) is not AttributeReference attribute) continue;
          yield return new TextSpot(attribute, $"attribute {attribute.Tag}", where, AttributeRaw(attribute), attribute.IsMTextAttribute,
            LockedLayer(transaction, attribute) ?? locked ?? FieldReason(attribute),
            after => WriteAttribute(attribute, after), saved => AttributeRaw((AttributeReference)saved));
        }

        break;
    }
  }

  /// <summary>MLeader.MText hands out a copy each time: left to the garbage collector, thousands of them can take
  /// Civil 3D down, so it is let go here.</summary>
  private static string LeaderText(MLeader leader)
  {
    using var words = leader.MText;
    return words.Contents;
  }

  private static IEnumerable<TextSpot> TableSpots(Table table, string where, string? locked)
  {
    for (var row = 0; row < table.Rows.Count; row++)
    {
      for (var column = 0; column < table.Columns.Count; column++)
      {
        var cell = table.Cells[row, column];
        // A merged cell answers for every cell under it: only its first one is read.
        if (cell.IsMerged == true && cell.GetMergeRange() is { } range && (range.TopRow != row || range.LeftColumn != column)) continue;
        var words = cell.GetTextString(FormatOption.FormatOptionNone);
        if (string.IsNullOrEmpty(words)) continue;
        int atRow = row, atColumn = column;
        var reason = locked
          ?? ((cell.State & (CellStates.ContentLocked | CellStates.ContentReadOnly)) is { } state && state != CellStates.None ? "the table cell is locked" : null)
          ?? (cell.IsLinked == true ? "the table cell is linked to a spreadsheet" : null)
          ?? (cell.Contents.Any(content => !content.FieldId.IsNull) ? FieldText : null)
          ?? (cell.Contents.Count > 1 ? "the table cell has several contents" : null);
        yield return new TextSpot(table, $"table cell {row + 1},{column + 1}", where, words, true, reason, after =>
        {
          if (!table.IsWriteEnabled) table.UpgradeOpen();
          table.Cells[atRow, atColumn].TextString = after;
        }, saved => ((Table)saved).Cells[atRow, atColumn].GetTextString(FormatOption.FormatOptionNone));
      }
    }
  }

  private const string FieldText = "its value is a field (AutoCAD fills it in), and writing over it would freeze it";

  private static string? FieldReason(DBObject owner) => owner.HasFields ? FieldText : null;

  private static string? LockedLayer(Transaction transaction, Entity entity) =>
    CivilObjectUtils.GetRequiredObject<LayerTableRecord>(transaction, entity.LayerId, OpenMode.ForRead).IsLocked ? $"layer '{entity.Layer}' is locked" : null;

  internal static string AttributeRaw(AttributeReference attribute)
  {
    if (!attribute.IsMTextAttribute) return attribute.TextString;
    using var words = attribute.MTextAttribute;
    return words.Contents;
  }

  internal static void WriteAttribute(AttributeReference attribute, string after)
  {
    attribute.UpgradeOpen();
    if (attribute.IsMTextAttribute)
    {
      using var words = attribute.MTextAttribute;
      words.Contents = after;
      attribute.MTextAttribute = words;
      attribute.UpdateMTextAttribute();
      return;
    }

    attribute.TextString = after;
    // Centred, right and fitted text keeps its place only when it is laid out again.
    if (attribute.Justify != AttachmentPoint.BaseLeft) attribute.AdjustAlignment(attribute.Database);
  }

  private static string Short(string words) => words.Length > 300 ? words[..300] + "..." : words;

  private static List<string> Strings(JsonObject? parameters, string name) =>
    (PluginRuntime.GetParameter(parameters, name) as JsonArray)?
      .Select(node => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "")
      .Where(text => text.Length > 0).ToList() ?? new List<string>();

  private static bool Wildcard(string name, string pattern) =>
    System.Text.RegularExpressions.Regex.IsMatch(name, "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$",
      System.Text.RegularExpressions.RegexOptions.IgnoreCase);

  // -------------------------------------------------------------------------
  // Fonts
  // -------------------------------------------------------------------------

  /// <summary>
  /// checkFonts: the fonts the drawing's text styles name (and fonts written into multiline text itself), and which of
  /// them this PC can't find: AutoCAD then draws another font, so text comes out wider or narrower than it was drawn.
  /// Each missing font lists the styles that use it and how much text is in them. SHX files are looked for the way
  /// AutoCAD does (its support folders), TrueType fonts among the installed ones. Read only.
  /// </summary>
  public static Task<object?> CheckFontsAsync(JsonObject? parameters)
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var perStyle = new Dictionary<ObjectId, int>();
      var inline = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
      var blocks = CivilObjectUtils.GetRequiredObject<BlockTable>(transaction, database.BlockTableId, OpenMode.ForRead);
      void Used(ObjectId styleId, string? contents)
      {
        if (!styleId.IsNull) perStyle[styleId] = perStyle.GetValueOrDefault(styleId) + 1;
        if (contents == null) return;
        foreach (var name in TextReplaceMath.InlineFonts(contents).Distinct(StringComparer.OrdinalIgnoreCase)) inline[name] = inline.GetValueOrDefault(name) + 1;
      }

      var classes = new[] { typeof(DBText), typeof(MText), typeof(MLeader), typeof(Table), typeof(Dimension), typeof(BlockReference) }
        .Select(type => Autodesk.AutoCAD.Runtime.RXObject.GetClass(type)).ToArray();
      foreach (var blockId in blocks)
      {
        foreach (var id in CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockId, OpenMode.ForRead))
        {
          if (id.IsErased || !classes.Any(id.ObjectClass.IsDerivedFrom)) continue;
          switch (transaction.GetObject(id, OpenMode.ForRead))
          {
            case DBText text:
              Used(text.TextStyleId, null);
              break;
            case MText mtext:
              Used(mtext.TextStyleId, mtext.Contents);
              break;
            case MLeader { ContentType: ContentType.MTextContent } leader:
              using (var words = leader.MText) Used(words.TextStyleId, words.Contents);
              break;
            case Dimension dimension:
              Used(dimension.TextStyleId, dimension.DimensionText);
              break;
            // A table is a block reference too, so it comes first.
            case Table table:
              for (var row = 0; row < table.Rows.Count; row++)
              {
                for (var column = 0; column < table.Columns.Count; column++)
                {
                  var cell = table.Cells[row, column];
                  var words = cell.GetTextString(FormatOption.FormatOptionNone);
                  if (!string.IsNullOrEmpty(words)) Used(cell.TextStyleId ?? ObjectId.Null, words);
                }
              }

              break;
            case BlockReference reference:
              foreach (ObjectId attributeId in reference.AttributeCollection)
              {
                if (attributeId.IsErased || transaction.GetObject(attributeId, OpenMode.ForRead) is not AttributeReference attribute) continue;
                Used(attribute.TextStyleId, attribute.IsMTextAttribute ? AttributeRaw(attribute) : null);
              }

              break;
          }
        }
      }

      // WPF files Arial Narrow and the like under their parent family, so the plain Windows list is asked as well.
      var installed = System.Windows.Media.Fonts.SystemFontFamilies
        .SelectMany(family => family.FamilyNames.Values.Append(family.Source)).ToHashSet(StringComparer.OrdinalIgnoreCase);
      using (var windows = new System.Drawing.Text.InstalledFontCollection()) installed.UnionWith(windows.Families.Select(family => family.Name));
      var fonts = new SortedDictionary<string, (string Kind, bool Found, List<string> Styles, int Texts)>(StringComparer.OrdinalIgnoreCase);
      void Note(string font, string kind, bool found, string user, int texts)
      {
        var entry = fonts.TryGetValue(font, out var known) ? known : (Kind: kind, Found: found, Styles: new List<string>(), Texts: 0);
        entry.Styles.Add(user);
        entry.Texts += texts;
        fonts[font] = entry;
      }

      var styleCount = 0;
      foreach (var styleId in CivilObjectUtils.GetRequiredObject<TextStyleTable>(transaction, database.TextStyleTableId, OpenMode.ForRead))
      {
        var style = CivilObjectUtils.GetRequiredObject<TextStyleTableRecord>(transaction, styleId, OpenMode.ForRead);
        styleCount++;
        var user = style.IsShapeFile ? "(linetype shapes)" : style.Name;
        var texts = perStyle.GetValueOrDefault(styleId);
        var face = style.Font.TypeFace;
        if (!string.IsNullOrWhiteSpace(face)) Note(face, "TrueType", installed.Contains(face) || FileFound(database, style.FileName), user, texts);
        else if (!string.IsNullOrWhiteSpace(style.FileName)) Note(style.FileName, "file", FileFound(database, style.FileName), user, texts);
        if (!string.IsNullOrWhiteSpace(style.BigFontFileName)) Note(style.BigFontFileName, "big font", FileFound(database, style.BigFontFileName), user, texts);
      }

      foreach (var (name, count) in inline)
      {
        var isFile = name.EndsWith(".shx", StringComparison.OrdinalIgnoreCase);
        Note(name, isFile ? "file" : "TrueType", isFile ? FileFound(database, name) : installed.Contains(name) || FileFound(database, name + ".shx"), "(written into multiline text)", count);
      }

      Dictionary<string, object?> Row(KeyValuePair<string, (string Kind, bool Found, List<string> Styles, int Texts)> font) => new()
      {
        ["font"] = font.Key,
        ["kind"] = font.Value.Kind,
        ["textStyles"] = font.Value.Styles.Distinct().Take(50).ToList(),
        ["texts"] = font.Value.Texts,
      };
      var missing = fonts.Where(font => !font.Value.Found).Select(Row).ToList();
      var substitute = Autodesk.AutoCAD.ApplicationServices.Application.GetSystemVariable("FONTALT") as string;
      return new Dictionary<string, object?>
      {
        ["textStyles"] = styleCount,
        ["missing"] = missing,
        ["found"] = fonts.Where(font => font.Value.Found).Select(Row).ToList(),
        ["substitute"] = string.IsNullOrWhiteSpace(substitute) ? null : substitute,
        ["note"] = missing.Count == 0
          ? "Every font this drawing names is on this PC. Another PC may lack one: SHX files travel with eTransmit, TrueType fonts don't unless asked for."
          : "Text in a missing font is drawn with another one (FONTALT, or the font mapping), so its width and look differ from what the author saw. Get the font from whoever sent the drawing, or change the text style on purpose.",
      };
    });
  }

  /// <summary>Whether AutoCAD finds a font file in its support folders, the drawing's folder or the Windows fonts.</summary>
  private static bool FileFound(Database database, string name)
  {
    if (string.IsNullOrWhiteSpace(name)) return false;
    var isTrueType = name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);
    var file = Path.HasExtension(name) ? name : name + ".shx";
    foreach (var hint in isTrueType ? new[] { FindFileHint.TrueTypeFontFile, FindFileHint.FontFile } : new[] { FindFileHint.CompiledShapeFile, FindFileHint.FontFile })
    {
      try
      {
        if (!string.IsNullOrEmpty(HostApplicationServices.Current.FindFile(file, database, hint))) return true;
      }
      catch (Autodesk.AutoCAD.Runtime.Exception)
      {
        // Not found is an exception here.
      }
    }

    return isTrueType && File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), Path.GetFileName(name)));
  }

  // -------------------------------------------------------------------------
  // Block attributes
  // -------------------------------------------------------------------------

  /// <summary>
  /// listBlockAttributes: the inserts of block <c>blockName</c> (* and ? allowed; a dynamic block by its real name), or
  /// of every block with attributes, with each attribute's tag and value: in <c>space</c> (model or a layout name) or
  /// everywhere. <c>limit</c> (default 200) inserts. Read only.
  /// </summary>
  public static Task<object?> ListBlockAttributesAsync(JsonObject? parameters)
  {
    var blockName = PluginRuntime.GetOptionalString(parameters, "blockName");
    var space = PluginRuntime.GetOptionalString(parameters, "space");
    var limit = Math.Clamp(PluginRuntime.GetOptionalInt(parameters, "limit") ?? 200, 1, 2000);
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var inserts = Inserts(database, transaction, blockName, space).ToList();
      return new Dictionary<string, object?>
      {
        ["total"] = inserts.Count,
        ["returned"] = Math.Min(limit, inserts.Count),
        ["inserts"] = inserts.Take(limit).Select(insert => new Dictionary<string, object?>
        {
          ["handle"] = CivilObjectUtils.GetHandle(insert.Reference),
          ["block"] = insert.Name,
          ["where"] = insert.Where,
          ["layer"] = insert.Reference.Layer,
          ["attributes"] = Attributes(transaction, insert.Reference).Select(attribute => new Dictionary<string, object?>
          {
            ["tag"] = attribute.Tag,
            ["value"] = attribute.IsMTextAttribute ? TextReplaceMath.PlainText(AttributeRaw(attribute)) : attribute.TextString,
            ["field"] = attribute.HasFields ? true : null,
          }).ToList(),
        }).ToList(),
      };
    });
  }

  /// <summary>
  /// setBlockAttributes: writes <c>values</c> ({TAG: text}, required) into the inserts <c>handles</c>, or into every
  /// insert of <c>blockName</c> (in <c>space</c> when given); one of the two is required. One undo step, all or nothing:
  /// a tag none of the inserts has, a locked layer, or an attribute that is a field (unless <c>replaceFields</c>) refuses
  /// the call before anything changes.
  /// </summary>
  public static Task<object?> SetBlockAttributesAsync(JsonObject? parameters)
  {
    var handles = Strings(parameters, "handles");
    var blockName = PluginRuntime.GetOptionalString(parameters, "blockName");
    var space = PluginRuntime.GetOptionalString(parameters, "space");
    var replaceFields = PluginRuntime.GetOptionalBool(parameters, "replaceFields") ?? false;
    var values = (PluginRuntime.GetParameter(parameters, "values") as JsonObject)?
      .ToDictionary(pair => pair.Key.Trim(), pair => pair.Value is JsonValue value && value.TryGetValue<string>(out var text) ? text : pair.Value?.ToJsonString() ?? "", StringComparer.OrdinalIgnoreCase)
      ?? new Dictionary<string, string>();
    if (values.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "values is required: the new text for each attribute tag, {\"TAG\": \"text\"}.");
    if (handles.Count == 0 == string.IsNullOrWhiteSpace(blockName)) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Give handles (the inserts) or blockName (every insert of it), one of the two.");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var inserts = Inserts(database, transaction, blockName, space).ToList();
      if (handles.Count > 0)
      {
        var byHandle = inserts.ToDictionary(insert => insert.Reference.Handle.ToString(), StringComparer.OrdinalIgnoreCase);
        var missing = handles.Where(handle => !byHandle.ContainsKey(handle)).ToList();
        if (missing.Count > 0) throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"No block insert with attributes has handle {string.Join(", ", missing.Take(10))}{(space == null ? "" : $" in '{space}'")}. block_attributes lists them.");
        inserts = handles.Distinct(StringComparer.OrdinalIgnoreCase).Select(handle => byHandle[handle]).ToList();
      }

      if (inserts.Count == 0) throw LookupUtils.NotFound("Block with attributes", blockName ?? "", Inserts(database, transaction, null, space).Select(insert => insert.Name).Distinct());
      var work = inserts.SelectMany(insert => Attributes(transaction, insert.Reference).Where(attribute => values.ContainsKey(attribute.Tag)).Select(attribute => (insert, attribute))).ToList();
      var unknown = values.Keys.Where(tag => work.All(item => !string.Equals(item.attribute.Tag, tag, StringComparison.OrdinalIgnoreCase))).ToList();
      if (unknown.Count > 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"No insert chosen has attribute {string.Join(", ", unknown)} (a constant one can't be changed). Their tags: {string.Join(", ", inserts.SelectMany(insert => Attributes(transaction, insert.Reference)).Select(attribute => attribute.Tag).Distinct(StringComparer.OrdinalIgnoreCase).Take(60))}. Nothing was changed.");
      }

      foreach (var (insert, attribute) in work)
      {
        var reason = LockedLayer(transaction, attribute) ?? LockedLayer(transaction, insert.Reference)
          ?? (attribute.HasFields && !replaceFields ? FieldText + "; replaceFields=true does it anyway" : null);
        if (reason != null) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Attribute {attribute.Tag} of block '{insert.Name}' (handle {insert.Reference.Handle}, {insert.Where}): {reason}. Nothing was changed.");
      }

      var changes = new List<Dictionary<string, object?>>();
      foreach (var (insert, attribute) in work)
      {
        var wanted = values[attribute.Tag];
        var before = attribute.IsMTextAttribute ? TextReplaceMath.PlainText(AttributeRaw(attribute)) : attribute.TextString;
        if (string.Equals(before, wanted, StringComparison.Ordinal) && !attribute.HasFields) continue;
        WriteAttribute(attribute, attribute.IsMTextAttribute ? TextReplaceMath.ToMText(wanted) : wanted);
        PostCommitVerification.ExpectText<AttributeReference>(attribute.ObjectId, $"attribute {attribute.Tag}", wanted,
          item => item.IsMTextAttribute ? TextReplaceMath.PlainText(AttributeRaw(item)) : item.TextString, exactCase: true);
        changes.Add(new Dictionary<string, object?> { ["handle"] = CivilObjectUtils.GetHandle(insert.Reference), ["block"] = insert.Name, ["where"] = insert.Where, ["tag"] = attribute.Tag, ["before"] = Short(before), ["after"] = Short(wanted) });
      }

      return new Dictionary<string, object?>
      {
        ["inserts"] = inserts.Count,
        ["changed"] = changes.Count,
        ["alreadyRight"] = work.Count - changes.Count,
        ["changes"] = changes.Take(500).ToList(),
      };
    });
  }

  private sealed record Insert(BlockReference Reference, string Name, string Where);

  /// <summary>The block inserts that carry attributes in model space and the layouts, by name pattern and space.</summary>
  private static IEnumerable<Insert> Inserts(Database database, Transaction transaction, string? blockName, string? space)
  {
    var names = new List<string>();
    var matched = false;
    foreach (DBDictionaryEntry entry in CivilObjectUtils.GetRequiredObject<DBDictionary>(transaction, database.LayoutDictionaryId, OpenMode.ForRead))
    {
      var layout = CivilObjectUtils.GetRequiredObject<Layout>(transaction, entry.Value, OpenMode.ForRead);
      names.Add(layout.LayoutName);
      if (space != null && !string.Equals(space, layout.LayoutName, StringComparison.OrdinalIgnoreCase)) continue;
      matched = true;
      foreach (var id in CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, layout.BlockTableRecordId, OpenMode.ForRead))
      {
        if (id.IsErased || transaction.GetObject(id, OpenMode.ForRead) is not BlockReference reference || reference.AttributeCollection.Count == 0) continue;
        var blockId = reference.IsDynamicBlock ? reference.DynamicBlockTableRecord : reference.BlockTableRecord;
        var name = CivilObjectUtils.GetRequiredObject<BlockTableRecord>(transaction, blockId, OpenMode.ForRead).Name;
        if (string.IsNullOrWhiteSpace(blockName) || Wildcard(name, blockName)) yield return new Insert(reference, name, layout.LayoutName);
      }
    }

    if (!matched) throw LookupUtils.NotFound("Layout", space ?? "", names);
  }

  private static IEnumerable<AttributeReference> Attributes(Transaction transaction, BlockReference reference) =>
    reference.AttributeCollection.Cast<ObjectId>().Where(id => !id.IsErased)
      .Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<AttributeReference>();
}
