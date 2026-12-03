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
/// counted apart as bookkeeping so they don't hide the objects the write was about.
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

    var seedNow = _database.Handseed.Value;
    var scanEnd = Math.Min(seedNow, _firstNewHandle + MaxHandleScan);
    for (var value = _firstNewHandle; value < scanEnd; value++)
    {
      try
      {
        if (!_database.TryGetObjectId(new Handle(value), out var id) || id.IsNull || id.IsErased) continue;
        Add(added, id, open, items, bookkeeping, isNew: true);
      }
      catch (Exception)
      {
        // A handle that can't be read is left out.
      }
    }

    foreach (var id in modified) Add(changed, id, open, items, bookkeeping, isNew: false);
    foreach (var id in erased) Add(removed, id, open, items, bookkeeping, isNew: false);

    var complete = !_overflow && seedNow <= scanEnd;
    return new Dictionary<string, object?>
    {
      ["preview"] = preview,
      ["added"] = added.ToJson(),
      ["modified"] = changed.ToJson(),
      ["erased"] = removed.ToJson(),
      ["bookkeeping"] = bookkeeping.Count > 0 ? bookkeeping : null,
      ["complete"] = complete,
      ["note"] = complete ? null : "The write touched more objects than are listed; the counts may be short.",
    };
  }

  /// <summary>Counts the object by type; names it (handle, type, layer, name) while the group has room; tables,
  /// dictionaries, layout blocks and draw-order lists that were only modified go to bookkeeping.</summary>
  private void Add(Group group, ObjectId id, Func<ObjectId, DBObject?> open, int items, SortedDictionary<string, int> bookkeeping, bool isNew)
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
