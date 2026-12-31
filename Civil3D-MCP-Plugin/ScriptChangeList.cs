// ScriptChangeList.cs - what an AI-written write actually did to the drawing, returned with the run as `changes`.
// ScriptEngine.RunInDocumentAsync starts one before the script's transaction (write and preview runs) and, after a
// commit, reads it back in an open-close transaction; for a preview (civil3d_execute preview: true) it describes the
// still-open transaction just before the transaction is aborted. It comes from the drawing, not from the script, so a
// script that reports success but changed nothing (or changed more than it says) is visible. Main thread only; nothing
// here may fail the write: every step is guarded and a failure leaves only `available: false`.
// How added objects are found (the handle seed before and after, which also catches what Civil 3D creates on its own)
// and how a preview is described (the transaction's objects opened for write) follow nezolder/civil3d-mcp-roslyn
// (MIT, DrawingChangeTracker.cs), which credits ctrlxbruce/Autocad-Civil3D-MCP (MIT); written for this plugin, with
// the database events it already uses for ViewFollower and no reflection (names come from known API types).
using Autodesk.AutoCAD.DatabaseServices;
using AcEntity = Autodesk.AutoCAD.DatabaseServices.Entity;
using CivilEntity = Autodesk.Civil.DatabaseServices.Entity;
using CogoPoint = Autodesk.Civil.DatabaseServices.CogoPoint;

namespace Civil3DMcpPlugin;

/// <summary>
/// Records one write's added, modified and erased objects. Added: every handle the drawing handed out after the start
/// that still leads to a live object. Modified and erased: the database's ObjectModified / ObjectErased events (they
/// fire when objects close, which for a transaction is the commit), or for a preview the transaction's own write-opened
/// objects. Tables, dictionaries, layout blocks and draw-order lists change whenever something is put into them; they are
/// counted apart as bookkeeping so they don't hide the objects the write was about. So are the parts of other objects
/// (entities in block definitions and in the anonymous blocks of dimensions, tables and pipe parts, vertices,
/// attributes), counted as <c>inside</c>.
/// </summary>
internal sealed class ScriptChangeList : IDisposable
{
  /// <summary>How many objects of each group are named by handle, type, layer and name, unless the call asks otherwise.</summary>
  public const int DefaultItems = 10;
  public const int MaxItems = 100;
  private const long MaxHandleScan = 1_000_000;
  private const int MaxTouched = 100_000;

  private readonly Database _database;
  private readonly long _firstNewHandle;
  private readonly HashSet<ObjectId> _modified = new();
  private readonly HashSet<ObjectId> _erased = new();
  private readonly Dictionary<string, string> _typeNames = new(StringComparer.Ordinal);
  private bool _overflow;
  private bool _subscribed;

  private ScriptChangeList(Database database)
  {
    _database = database;
    _firstNewHandle = database.Handseed.Value;
    _database.ObjectModified += OnModified;
    _database.ObjectErased += OnErased;
    _subscribed = true;
  }

  /// <summary>Starts watching <paramref name="database"/>; call before the script's transaction. Null when it can't.</summary>
  public static ScriptChangeList? Start(Database database)
  {
    try
    {
      return new ScriptChangeList(database);
    }
    catch (Exception exception)
    {
      PluginLog.Warn("ScriptChangeList", $"Could not watch the write: {exception.Message}");
      return null;
    }
  }

  /// <summary>After a commit: reads the drawing as it is now and lists what the write added, modified and erased.</summary>
  public Dictionary<string, object?> ReadBack(int items)
  {
    Unsubscribe();
    try
    {
      using var reader = _database.TransactionManager.StartOpenCloseTransaction();
      var list = Describe(id => reader.GetObject(id, OpenMode.ForRead, true, true), items, preview: false,
        _modified.Where(id => !_erased.Contains(id)), _erased);
      reader.Commit();
      return list;
    }
    catch (Exception exception)
    {
      return Unavailable(exception);
    }
  }

  /// <summary>
  /// For a preview, while its transaction is still open (new objects vanish when it is aborted): what the script would
  /// add, modify and erase, from the handles handed out and the transaction's objects opened for write.
  /// </summary>
  public Dictionary<string, object?> DescribeOpenTransaction(Transaction transaction, int items)
  {
    Unsubscribe();
    try
    {
      var modified = new List<ObjectId>();
      var erased = new List<ObjectId>();
      foreach (DBObject opened in _database.TransactionManager.GetAllObjects())
      {
        // Each item is a second .NET object for one the transaction has open, and it believes it owns it. Cleaned up by
        // .NET later, on a thread of its own, it reached for an object that wasn't its to touch: a new corridor nobody
        // could read or save, or a crash when Civil 3D closed (nezolder/civil3d-mcp-roslyn, MIT, live 2025.2.6; 2026-12-29).
        if (opened != null) GC.SuppressFinalize(opened);
        try
        {
          // An object opened for read may carry an erased flag from long before; only write-opened ones count.
          if (opened == null || opened.IsDisposed || !opened.IsWriteEnabled || opened.ObjectId.Handle.Value >= _firstNewHandle) continue;
          if (opened.IsErased) erased.Add(opened.ObjectId);
          else if (opened.IsModified) modified.Add(opened.ObjectId);
        }
        catch (Exception)
        {
          // One unreadable object must not hide the others.
        }
      }

      var list = Describe(id => transaction.GetObject(id, OpenMode.ForRead, true, true), items, preview: true, modified, erased);
      list["note"] = "Preview: nothing was kept. What Civil 3D would update only when a change is kept (rebuilds of " +
        "dependent objects) isn't listed, and side effects outside the drawing aren't taken back.";
      return list;
    }
    catch (Exception exception)
    {
      return Unavailable(exception);
    }
  }

  public void Dispose() => Unsubscribe();

  private void Unsubscribe()
  {
    if (!_subscribed) return;
    _subscribed = false;
    try
    {
      _database.ObjectModified -= OnModified;
      _database.ObjectErased -= OnErased;
    }
    catch (Exception)
    {
      // A database that is going away has dropped its handlers already.
    }
  }

  // Inside Civil 3D's own notifications: remember the id, nothing else, never throw.
  private void OnModified(object? sender, ObjectEventArgs args) => Remember(_modified, args?.DBObject);

  private void OnErased(object? sender, ObjectErasedEventArgs args)
  {
    if (args?.Erased == true) Remember(_erased, args.DBObject);
    else if (args?.DBObject != null) Remember(_modified, args.DBObject);
  }

  private void Remember(HashSet<ObjectId> into, DBObject? changed)
  {
    try
    {
      if (changed == null || changed.IsDisposed) return;
      var id = changed.ObjectId;
      if (id.IsNull || id.Handle.Value >= _firstNewHandle) return; // new objects are found by their handles
      if (_modified.Count + _erased.Count >= MaxTouched)
      {
        _overflow = true;
        return;
      }

      into.Add(id);
    }
    catch (Exception)
    {
      // Never let a notification handler throw into the host.
    }
  }

  private Dictionary<string, object?> Describe(
    Func<ObjectId, DBObject?> open, int items, bool preview, IEnumerable<ObjectId> modified, IEnumerable<ObjectId> erased)
  {
    var added = new Group();
    var changed = new Group();
    var removed = new Group();
    var bookkeeping = new SortedDictionary<string, int>(StringComparer.Ordinal);
    var inside = new SortedDictionary<string, int>(StringComparer.Ordinal);
    var ownerIsInside = new Dictionary<ObjectId, bool>();
    bool Inside(ObjectId id, string className) => IsInsideObject(id, open, ownerIsInside, className, inside);

    var seedNow = _database.Handseed.Value;
    var scanEnd = Math.Min(seedNow, _firstNewHandle + MaxHandleScan);
    for (var value = _firstNewHandle; value < scanEnd; value++)
    {
      try
      {
        if (!_database.TryGetObjectId(new Handle(value), out var id) || id.IsNull || id.IsErased) continue;
        Add(added, id, open, items, bookkeeping, isNew: true, Inside);
      }
      catch (Exception)
      {
        // A handle that can't be read is left out.
      }
    }

    foreach (var id in modified) Add(changed, id, open, items, bookkeeping, isNew: false, Inside);
    foreach (var id in erased) Add(removed, id, open, items, bookkeeping, isNew: false, Inside);

    var complete = !_overflow && seedNow <= scanEnd;
    return new Dictionary<string, object?>
    {
      ["preview"] = preview,
      ["added"] = added.ToJson(),
      ["modified"] = changed.ToJson(),
      ["erased"] = removed.ToJson(),
      ["bookkeeping"] = bookkeeping.Count > 0 ? bookkeeping : null,
      // Parts of other objects (block definitions, the graphics Civil 3D and AutoCAD keep for dimensions, tables and
      // pipe parts, polyline vertices, attributes), added, changed or erased with them: counted, not listed.
      ["inside"] = inside.Count > 0 ? inside : null,
      // Civil 3D renames a new object without a word when its name is taken, and a script then goes on with the wrong one.
      ["maybeRenamed"] = added.Renamed.Count == 0 ? null
        : $"{string.Join(", ", added.Renamed.Select(name => $"'{name}'"))}: Civil 3D adds a number like this when the name asked for is taken. If the script didn't ask for it, an object of that name was already there: check that it worked on the right one, and undo it if not.",
      ["complete"] = complete,
      ["note"] = complete ? null : "The write touched more objects than are listed; the counts may be short.",
    };
  }

  /// <summary>Counts the object by type; names it (handle, type, layer, name) while the group has room; tables,
  /// dictionaries, layout blocks and draw-order lists that were only modified, and new anonymous blocks (*D, *U, *T),
  /// go to bookkeeping; parts of other objects go to <paramref name="inside"/>'s count instead.</summary>
  private void Add(
    Group group, ObjectId id, Func<ObjectId, DBObject?> open, int items, SortedDictionary<string, int> bookkeeping, bool isNew,
    Func<ObjectId, string, bool> inside)
  {
    try
    {
      var objectClass = id.ObjectClass;
      var className = objectClass?.Name ?? "?";
      // Decided from the drawing class, so the (possibly many) modified objects needn't be opened.
      if (!isNew && IsBookkeeping(objectClass))
      {
        bookkeeping[className] = bookkeeping.TryGetValue(className, out var count) ? count + 1 : 1;
        return;
      }

      if (IsDerived(objectClass, EntityClass) && inside(id, className))
      {
        return;
      }

      // A new anonymous block (the graphics of a dimension, table or pipe part) comes with its owner.
      if (isNew && IsDerived(objectClass, BlockRecordClass) && TryOpen(open, id) is BlockTableRecord { IsAnonymous: true })
      {
        bookkeeping[className] = bookkeeping.TryGetValue(className, out var count) ? count + 1 : 1;
        return;
      }

      var wantsItem = group.Items.Count < items;
      DBObject? opened = wantsItem || !_typeNames.ContainsKey(className) ? TryOpen(open, id) : null;
      var type = TypeName(className, opened);

      group.Count(type);
      if (!wantsItem || opened == null) return;
      group.Items.Add(new Dictionary<string, object?>
      {
        ["handle"] = id.Handle.ToString(),
        ["type"] = type,
        ["layer"] = Guarded(() => (opened as AcEntity)?.Layer),
        ["name"] = Guarded(() => NameOf(opened)),
      });
      if (isNew && opened is CivilEntity named && Guarded(() => named.Name) is { } name && NameHints.LooksRenamed(name)) group.Renamed.Add(name);
    }
    catch (Exception)
    {
      // An object that can't be described is left out.
    }
  }

  private static readonly Lazy<Autodesk.AutoCAD.Runtime.RXClass?[]> BookkeepingClasses = new(() => new[]
  {
    ClassOf(typeof(SymbolTable)), ClassOf(typeof(DBDictionary)), ClassOf(typeof(DrawOrderTable)), ClassOf(typeof(BlockTableRecord)),
  });

  private static readonly Lazy<Autodesk.AutoCAD.Runtime.RXClass?> EntityClass = new(() => ClassOf(typeof(AcEntity)));
  private static readonly Lazy<Autodesk.AutoCAD.Runtime.RXClass?> BlockRecordClass = new(() => ClassOf(typeof(BlockTableRecord)));

  private static bool IsDerived(Autodesk.AutoCAD.Runtime.RXClass? objectClass, Lazy<Autodesk.AutoCAD.Runtime.RXClass?> parent)
  {
    try
    {
      return objectClass != null && parent.Value != null && objectClass.IsDerivedFrom(parent.Value);
    }
    catch (Exception)
    {
      return false;
    }
  }

  /// <summary>
  /// True, after counting it in <paramref name="inside"/>, when the entity is a part of something else rather than an
  /// object of its own: it belongs to a block that isn't a layout (a block definition, or the anonymous block AutoCAD
  /// and Civil 3D keep a dimension's, table's or pipe part's graphics in), or to another object (a polyline's vertex, a
  /// block reference's attribute, a sequence end). A live run listed 66 dimension lines "added" for a 7-dimension edit.
  /// Owners are looked up once each.
  /// </summary>
  private bool IsInsideObject(
    ObjectId id, Func<ObjectId, DBObject?> open, Dictionary<ObjectId, bool> ownerIsInside, string className, SortedDictionary<string, int> inside)
  {
    try
    {
      if (TryOpen(open, id) is not AcEntity entity) return false;
      var ownerId = entity.OwnerId;
      if (!ownerIsInside.TryGetValue(ownerId, out var isInside))
      {
        isInside = TryOpen(open, ownerId) switch
        {
          BlockTableRecord block => !block.IsLayout,
          null => false,
          _ => true,
        };
        ownerIsInside[ownerId] = isInside;
      }

      if (!isInside) return false;
      var type = TypeName(className, entity);
      inside[type] = inside.TryGetValue(type, out var count) ? count + 1 : 1;
      return true;
    }
    catch (Exception)
    {
      return false;
    }
  }

  private static Autodesk.AutoCAD.Runtime.RXClass? ClassOf(Type type)
  {
    try
    {
      return Autodesk.AutoCAD.Runtime.RXObject.GetClass(type);
    }
    catch (Exception)
    {
      return null;
    }
  }

  /// <summary>Tables, dictionaries, draw-order lists and block records: containers that change whenever something is
  /// put into them or taken out.</summary>
  private static bool IsBookkeeping(Autodesk.AutoCAD.Runtime.RXClass? objectClass)
  {
    if (objectClass == null) return false;
    try
    {
      return BookkeepingClasses.Value.Any(parent => parent != null && objectClass.IsDerivedFrom(parent));
    }
    catch (Exception)
    {
      return false;
    }
  }

  /// <summary>The .NET type name scripts use; learned once per drawing class, the class name when it can't be opened
  /// or the wrapper is a generic one.</summary>
  private string TypeName(string className, DBObject? opened)
  {
    if (_typeNames.TryGetValue(className, out var known)) return known;
    if (opened == null) return className;
    var name = opened.GetType().Name;
    var type = name is "DBObject" or "Entity" or "ImpEntity" or "ImpDBObject" or "ImpCurve" or "ProxyEntity" or "ProxyObject"
      ? className
      : name;
    _typeNames[className] = type;
    return type;
  }

  /// <summary>A layer, style or block name, a Civil 3D object's name, or a COGO point's number.</summary>
  private static string? NameOf(DBObject opened) => opened switch
  {
    SymbolTableRecord record => record.Name,
    CogoPoint point => $"point {point.PointNumber}",
    CivilEntity civil => civil.Name,
    _ => null,
  };

  private static DBObject? TryOpen(Func<ObjectId, DBObject?> open, ObjectId id)
  {
    try
    {
      return open(id);
    }
    catch (Exception)
    {
      return null;
    }
  }

  private static string? Guarded(Func<string?> read)
  {
    try
    {
      return read();
    }
    catch (Exception)
    {
      return null;
    }
  }

  private static Dictionary<string, object?> Unavailable(Exception exception) => new()
  {
    ["available"] = false,
    ["reason"] = $"{exception.GetType().Name}: {exception.Message}",
  };

  /// <summary>One of added / modified / erased: a total, counts by type and the first objects named.</summary>
  private sealed class Group
  {
    private readonly SortedDictionary<string, int> _byType = new(StringComparer.Ordinal);
    private int _total;
    public List<Dictionary<string, object?>> Items { get; } = new();
    public List<string> Renamed { get; } = new();

    public void Count(string type)
    {
      _total++;
      _byType[type] = _byType.TryGetValue(type, out var count) ? count + 1 : 1;
    }

    public Dictionary<string, object?> ToJson() => new()
    {
      ["count"] = _total,
      ["byType"] = _byType,
      ["items"] = Items,
    };
  }
}

/// <summary>
/// Keeps a request that must keep nothing (a civil3d_query run, a preview, a view picture) from leaving the drawing
/// marked as modified. AutoCAD raises DBMOD for a rolled-back transaction or a plot too (seen live: 0 to 1 after a
/// preview, then 5 after a picture); the drawing would then ask to be saved, and a write with requireSaved would be
/// refused, although nothing changed. Remember before the request; RestoreIfNothingKept afterwards puts DBMOD back to
/// its earlier value (never below it, so the user's own unsaved work stays marked) when no object the request created
/// is still in the drawing. Main thread only; never throws.
/// </summary>
internal sealed class ModifiedMarkGuard
{
  private const long MaxHandleScan = 1_000_000;
  private readonly Database _database;
  private readonly int? _before;
  private readonly long _firstNewHandle;

  private ModifiedMarkGuard(Database database, int? before, long firstNewHandle)
  {
    _database = database;
    _before = before;
    _firstNewHandle = firstNewHandle;
  }

  /// <summary>Notes DBMOD and the handle seed of the active drawing before the request.</summary>
  public static ModifiedMarkGuard Remember(Database database)
  {
    long seed = 0;
    try { seed = database.Handseed.Value; } catch (Exception) { }
    return new ModifiedMarkGuard(database, ReadDbmod(), seed);
  }

  /// <summary>Puts DBMOD back when it rose during the request and nothing new is left; true when it did.</summary>
  public bool RestoreIfNothingKept()
  {
    try
    {
      if (_before is not int before || ReadDbmod() is not int now || now == before) return false;
      if (!NothingLeft()) return false;
      // AutoCAD's managed SetDbmod (acmgd, Autodesk.AutoCAD.Internal.Utils). Until 2026-12-11 this looked up the
      // native acdbSetDbmod export by its decorated name in acdbNN.dll, whose name changes with every release.
      Autodesk.AutoCAD.Internal.Utils.SetDbmod(before, _database);
      var restored = ReadDbmod() == before;
      PluginLog.Info("ModifiedMarkGuard", restored
        ? $"Put DBMOD back from {now} to {before}: the request kept nothing."
        : $"Tried to put DBMOD back from {now} to {before}, but it reads {ReadDbmod()}.");
      return restored;
    }
    catch (Exception)
    {
      return false;
    }
  }

  private static int? ReadDbmod()
  {
    try
    {
      return Convert.ToInt32(Autodesk.AutoCAD.ApplicationServices.Application.GetSystemVariable("DBMOD"), System.Globalization.CultureInfo.InvariantCulture);
    }
    catch (Exception)
    {
      return null;
    }
  }

  /// <summary>
  /// True when no object created since the start is still in the drawing. A new handle that isn't marked erased isn't
  /// enough: after an aborted transaction a sub-object (a 3D polyline's end marker) can keep a live-looking id while
  /// its owner is gone. So an object counts only when it opens, isn't erased, and its owner still holds it. Any doubt
  /// counts as left, so a doubt never clears the mark.
  /// </summary>
  private bool NothingLeft()
  {
    var seedNow = _database.Handseed.Value;
    if (seedNow - _firstNewHandle > MaxHandleScan) return false;
    using var reader = _database.TransactionManager.StartOpenCloseTransaction();
    for (var value = _firstNewHandle; value < seedNow; value++)
    {
      if (StillThere(reader, value, depth: 0)) return false;
    }

    reader.Commit();
    return true;
  }

  private bool StillThere(Transaction reader, long handle, int depth)
  {
    ObjectId id;
    try
    {
      if (!_database.TryGetObjectId(new Handle(handle), out id) || id.IsNull || id.IsErased) return false;
    }
    catch (Exception)
    {
      return false;
    }

    try
    {
      var opened = reader.GetObject(id, OpenMode.ForRead, true, true);
      if (opened == null || opened.IsErased) return false;
      var owner = opened.OwnerId;
      if (owner.IsNull || owner.Database != _database) return true;
      if (owner.Handle.Value >= _firstNewHandle)
      {
        // Part of something the request created: left only if that is.
        return depth < 16 && StillThere(reader, owner.Handle.Value, depth + 1);
      }

      return reader.GetObject(owner, OpenMode.ForRead, true, true) switch
      {
        BlockTableRecord block => block.Cast<ObjectId>().Contains(id),
        SymbolTable table => table.Has(id),
        DBDictionary dictionary => dictionary.Contains(id),
        _ => true,
      };
    }
    catch (Autodesk.AutoCAD.Runtime.Exception exception) when (exception.ErrorStatus is Autodesk.AutoCAD.Runtime.ErrorStatus.WasErased
      or Autodesk.AutoCAD.Runtime.ErrorStatus.PermanentlyErased or Autodesk.AutoCAD.Runtime.ErrorStatus.NullObjectId)
    {
      return false;
    }
    catch (Exception)
    {
      return true;
    }
  }
}
