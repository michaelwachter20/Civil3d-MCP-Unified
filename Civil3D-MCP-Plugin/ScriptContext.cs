// ScriptContext.cs - the globals a Roslyn script sees (civil3d_execute, civil3d_query, saved scripts, MCPRUN).
// ScriptEngine.RunInDocumentAsync creates one per run with the active document, its database, the one transaction
// the run uses, the call's args, the mode and the cancellation token. Every public member is a name scripts can use
// (Document, CivilDoc, Database, Transaction, Editor, Args, ModelSpace, IsWriteMode, CancellationToken, Get<T>,
// AddToModelSpace, FromHandle, Print, FocusOn, Reference, OpenDrawings and safe Civil 3D helpers). Write helpers refuse
// in read mode; whatever a script does, the transaction is committed only for write runs and aborted for reads.
// Also here: ScriptArgs (typed argument reads), ScriptJson (number/point parsing shared with ScriptCommands and
// ScriptLibrary) and SectionSourceInfo. Nothing here touches files; other drawings open only read-only (ReferenceDrawing).
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;

namespace Civil3DMcpPlugin;

/// <summary>
/// Globals exposed to Roslyn scripts. Every public member is usable by name in
/// script code, e.g. <c>Transaction.GetObject(id, OpenMode.ForRead)</c> or
/// <c>Print("done")</c>.
/// </summary>
/// <remarks>Ported from barbosaihan/civil3d-mcp (MIT) and extended.</remarks>
public sealed class ScriptContext
{
  private const int MaxOutputLines = 500;
  private const int MaxOutputCharacters = 64 * 1024;

  private readonly List<string> _output = new();
  private int _outputCharacters;
  private bool _outputTruncated;
  private BlockTableRecord? _modelSpace;
  private readonly Dictionary<string, ReferenceDrawing> _references = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>The first handle this run can hand out: an object from here on was made by the run itself.
  /// (DBObject.IsNewObject is false for a sample line made a moment ago.)</summary>
  private readonly long _firstNewHandle;

  /// <summary>Built by ScriptEngine for one run; the transaction belongs to the engine, which commits or aborts it.</summary>
  public ScriptContext(
    Document document,
    CivilDocument civilDoc,
    Database database,
    Transaction transaction,
    JsonObject? args,
    bool isWriteMode,
    CancellationToken cancellationToken)
  {
    Document = document;
    CivilDoc = civilDoc;
    Database = database;
    Transaction = transaction;
    Editor = document.Editor;
    Args = new ScriptArgs(args);
    IsWriteMode = isWriteMode;
    CancellationToken = cancellationToken;
    _firstNewHandle = database.Handseed.Value;
  }

  /// <summary>Active AutoCAD document.</summary>
  public Document Document { get; }

  /// <summary>Active Civil 3D document (surfaces, alignments, styles, ...).</summary>
  public CivilDocument CivilDoc { get; }

  /// <summary>Drawing database.</summary>
  public Database Database { get; }

  /// <summary>Open transaction. Committed after an execute/write run, aborted after a query.</summary>
  public Transaction Transaction { get; }

  /// <summary>Document editor (selection, prompts, messages).</summary>
  public Editor Editor { get; }

  /// <summary>Named arguments passed with the call or saved-script run.</summary>
  public ScriptArgs Args { get; }

  /// <summary>True when changes will be committed.</summary>
  public bool IsWriteMode { get; }

  /// <summary>Signalled when the caller cancels or the request times out. Check it in long loops.</summary>
  public CancellationToken CancellationToken { get; }

  /// <summary>Model space, opened for write in write mode and for read otherwise.</summary>
  public BlockTableRecord ModelSpace => _modelSpace ??= (BlockTableRecord)Transaction.GetObject(
    SymbolUtilityServices.GetBlockModelSpaceId(Database),
    IsWriteMode ? OpenMode.ForWrite : OpenMode.ForRead);

  /// <summary>Opens an object through the script transaction.</summary>
  public T Get<T>(ObjectId id, OpenMode mode = OpenMode.ForRead) where T : DBObject
  {
    return Transaction.GetObject(id, mode) as T
      ?? throw new InvalidOperationException($"Object {id.Handle} is not a {typeof(T).Name}.");
  }

  /// <summary>Adds an entity to model space and the transaction; returns its ObjectId.</summary>
  public ObjectId AddToModelSpace(Entity entity)
  {
    if (!IsWriteMode)
    {
      throw new InvalidOperationException("AddToModelSpace requires write mode (civil3d_execute or a write-mode saved script).");
    }

    var id = ModelSpace.AppendEntity(entity);
    Transaction.AddNewlyCreatedDBObject(entity, true);
    return id;
  }

  /// <summary>
  /// Names the area this run is about, so after a committed write the view zooms to it (in or out)
  /// instead of to every object the change touched. Calls accumulate.
  /// </summary>
  public void FocusOn(Point3d min, Point3d max)
  {
    var extents = new Extents3d(
      new Point3d(Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), Math.Min(min.Z, max.Z)),
      new Point3d(Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), Math.Max(min.Z, max.Z)));
    if (Focus == null)
    {
      Focus = extents;
    }
    else
    {
      var combined = Focus.Value;
      combined.AddExtents(extents);
      Focus = combined;
    }
  }

  /// <summary>Focuses on a set of points (e.g. the points a change was built from).</summary>
  public void FocusOn(IEnumerable<Point3d> points)
  {
    var list = points.ToList();
    if (list.Count == 0) return;
    FocusOn(new Point3d(list.Min(p => p.X), list.Min(p => p.Y), list.Min(p => p.Z)),
            new Point3d(list.Max(p => p.X), list.Max(p => p.Y), list.Max(p => p.Z)));
  }

  /// <summary>Focuses on entities (their bounds).</summary>
  public void FocusOn(IEnumerable<ObjectId> ids)
  {
    foreach (var id in ids)
    {
      if (Transaction.GetObject(id, OpenMode.ForRead) is Entity entity && entity.Bounds is Extents3d bounds && ViewFollower.IsRealBox(bounds))
      {
        FocusOn(bounds.MinPoint, bounds.MaxPoint);
      }
    }
  }

  /// <summary>The area named with FocusOn, if any; ViewFollower zooms to it after a committed write.</summary>
  internal Extents3d? Focus { get; private set; }

  /// <summary>
  /// Deletes a point group the right way, through the point group collection. Erasing a PointGroup
  /// object directly leaves an empty slot in the display order that breaks the Point Groups dialog
  /// until the drawing is reopened. Returns false if no group has that name. Points are not touched.
  /// </summary>
  public bool RemovePointGroup(string name)
  {
    if (!IsWriteMode)
    {
      throw new InvalidOperationException("RemovePointGroup requires write mode (civil3d_execute).");
    }

    if (!CivilDoc.PointGroups.Contains(name))
    {
      return false;
    }

    CivilDoc.PointGroups.Remove(CivilDoc.PointGroups[name]);
    return true;
  }

  /// <summary>
  /// The sources a sample line group samples (surfaces, corridors, ...), read safely.
  /// SampleLineGroup.GetSectionSources() updates the group internally, so calling it on a group opened
  /// for read crashes Civil 3D (eNotOpenForWrite). This opens the group for write first and returns a copy.
  /// </summary>
  public IReadOnlyList<SectionSourceInfo> SectionSources(ObjectId sampleLineGroupId)
  {
    if (!IsWriteMode)
    {
      throw new InvalidOperationException("SectionSources requires write mode (civil3d_execute): reading a sample line group's sources updates the group.");
    }

    var group = Get<Autodesk.Civil.DatabaseServices.SampleLineGroup>(sampleLineGroupId, OpenMode.ForWrite);
    var result = new List<SectionSourceInfo>();
    foreach (Autodesk.Civil.DatabaseServices.SectionSource source in group.GetSectionSources())
    {
      string? name = null;
      if (!source.SourceId.IsNull)
      {
        var item = Get<DBObject>(source.SourceId);
        name = item is Autodesk.Civil.DatabaseServices.Entity civilEntity ? civilEntity.Name : null;
      }

      result.Add(new SectionSourceInfo(source.SourceId, name, source.SourceType.ToString(), source.IsSampled, source.StyleId));
    }

    return result;
  }

  /// <summary>
  /// Turns sampling on for the named sources of a sample line group (surfaces, corridors, ...) and optionally sets
  /// their section style; sources not named are left as they are. A name that is also in an attached xref means the
  /// drawing's own object (<see cref="SectionCommands.SourcesToSample"/>). Opens the group for write first (see
  /// <see cref="SectionSources"/>). Like the dialog's "move to sampled" arrows, a source that is already sampled is
  /// unsampled and sampled again. Sample lines that existed before a source was sampled may still get no section
  /// data through the API; with <paramref name="rebuildExistingLines"/> those lines are recreated (same name,
  /// vertices, layer, style) together with their section views (same location, style, layer, ranges), which always
  /// gives them sections. Returns the resulting sources. Refused, before anything changes, when a rebuild would erase
  /// lines this same run made in a group that was already there: that can't be rolled back (see below).
  /// </summary>
  public IReadOnlyList<SectionSourceInfo> SetSectionSources(ObjectId sampleLineGroupId, IEnumerable<string> sampledNames, ObjectId sectionStyleId, bool rebuildExistingLines = true)
  {
    if (!IsWriteMode)
    {
      throw new InvalidOperationException("SetSectionSources requires write mode (civil3d_execute).");
    }

    var names = new HashSet<string>(sampledNames, StringComparer.OrdinalIgnoreCase);
    var group = Get<Autodesk.Civil.DatabaseServices.SampleLineGroup>(sampleLineGroupId, OpenMode.ForWrite);
    var changed = false;
    var sources = group.GetSectionSources().Cast<Autodesk.Civil.DatabaseServices.SectionSource>().ToList();
    var wanted = SectionCommands.SourcesToSample(
      sources.Select(source => source.SourceId),
      id => Get<DBObject>(id) is Autodesk.Civil.DatabaseServices.Entity civilEntity ? civilEntity.Name : null,
      names, Database);
    // A line made in this run, then a sampling change, then that line erased: rolling that back (a preview, or an error
    // later in the script) left the group listing erased lines and its real lines renamed "(1)", so reads of it failed
    // (live 2026-12-29). A group made in the same run goes away whole and is fine, and so is sampling first.
    if (rebuildExistingLines && wanted.Count > 0 && !IsFromThisRun(sampleLineGroupId)
      && group.GetSampleLineIds().Cast<ObjectId>().Any(id => !id.IsErased && IsFromThisRun(id)))
    {
      throw new InvalidOperationException(
        $"SetSectionSources would rebuild sample lines this script made itself in group '{group.Name}' (an earlier SetSectionSources call makes them too), and Civil 3D can't take that back. "
        + "Turn on all the sampling before the script makes lines: name every source in one call, or, for a style per source, pass rebuildExistingLines: false in every call but the last. Create new sample lines after that.");
    }

    foreach (var source in sources)
    {
      if (!wanted.Contains(source.SourceId))
      {
        continue;
      }

      if (source.IsSampled)
      {
        source.IsSampled = false;
      }

      source.IsSampled = true;
      changed = true;
      if (!sectionStyleId.IsNull)
      {
        source.StyleId = sectionStyleId;
      }
    }

    if (changed && rebuildExistingLines)
    {
      RecreateSampleLines(group);
    }

    return SectionSources(sampleLineGroupId);
  }

  private bool IsFromThisRun(ObjectId id) => id.Handle.Value >= _firstNewHandle;

  /// <summary>Erases and recreates every sample line of the group (same name, vertices, layer, style) and its section
  /// views (same name, location, style, layer, offset and elevation ranges), so lines made before a source was sampled
  /// get its sections. Changes the drawing (write mode only, inside the run's transaction).</summary>
  private void RecreateSampleLines(Autodesk.Civil.DatabaseServices.SampleLineGroup group)
  {
    // Not the erased ones: until the commit the group still lists the lines an earlier call in this script erased, and
    // recreating one of those fails on its name.
    foreach (var lineId in group.GetSampleLineIds().Cast<ObjectId>().Where(id => !id.IsErased).ToList())
    {
      var line = Get<Autodesk.Civil.DatabaseServices.SampleLine>(lineId, OpenMode.ForWrite);
      var views = new List<(Point3d Location, ObjectId Style, string Layer, string Name, bool OffsetAuto, double OffsetLeft, double OffsetRight, bool ElevationAuto, double ElevationMin, double ElevationMax)>();
      foreach (ObjectId viewId in line.GetSectionViewIds())
      {
        var view = Get<Autodesk.Civil.DatabaseServices.SectionView>(viewId, OpenMode.ForWrite);
        views.Add((view.Location, view.StyleId, view.Layer, view.Name, view.IsOffsetRangeAutomatic, view.OffsetLeft, view.OffsetRight, view.IsElevationRangeAutomatic, view.ElevationMin, view.ElevationMax));
        view.Erase();
      }

      var name = line.Name;
      var layer = line.Layer;
      var style = line.StyleId;
      var points = new Point2dCollection();
      foreach (Autodesk.Civil.DatabaseServices.SampleLineVertex vertex in line.Vertices)
      {
        points.Add(new Point2d(vertex.Location.X, vertex.Location.Y));
      }

      line.Erase();
      var newLineId = Autodesk.Civil.DatabaseServices.SampleLine.Create(name, group.ObjectId, points);
      var newLine = Get<Autodesk.Civil.DatabaseServices.SampleLine>(newLineId, OpenMode.ForWrite);
      newLine.Layer = layer;
      newLine.StyleId = style;
      foreach (var v in views)
      {
        var newViewId = Autodesk.Civil.DatabaseServices.SectionView.Create(v.Name, newLineId, v.Location);
        var newView = Get<Autodesk.Civil.DatabaseServices.SectionView>(newViewId, OpenMode.ForWrite);
        newView.StyleId = v.Style;
        newView.Layer = v.Layer;
        newView.IsOffsetRangeAutomatic = v.OffsetAuto;
        if (!v.OffsetAuto)
        {
          newView.OffsetLeft = v.OffsetLeft;
          newView.OffsetRight = v.OffsetRight;
        }

        newView.IsElevationRangeAutomatic = v.ElevationAuto;
        if (!v.ElevationAuto)
        {
          newView.ElevationMin = v.ElevationMin;
          newView.ElevationMax = v.ElevationMax;
        }

        // Last: setting OffsetLeft keeps the view's left edge, so it moves the origin sideways (10 ft on a view narrower
        // than its sample line, seen on 2027).
        newView.Location = v.Location;
      }
    }
  }

  /// <summary>
  /// Makes "Model" or a sheet the current tab. The only way a script may switch tabs: setting
  /// LayoutManager.CurrentLayout from inside a sheet viewport can freeze Civil 3D for good, so this steps out to paper
  /// space first (LayoutTabs.SwitchTo) and the raw setters are refused (ScriptSandbox, ScriptSymbolCheck).
  /// </summary>
  public void SwitchTab(string layoutName)
  {
    if (!IsWriteMode)
    {
      throw new InvalidOperationException("SwitchTab requires write mode (civil3d_execute).");
    }

    LayoutTabs.SwitchTo(Document, layoutName);
  }

  /// <summary>Drawings open in this Civil 3D window (Name, Path, Active).</summary>
  public IReadOnlyList<OpenDrawingInfo> OpenDrawings => ReferenceDrawing.ListOpen();

  /// <summary>
  /// Opens another drawing for reading, such as a go-by: an open drawing by name ("Site-GoBy"),
  /// or any .dwg by full path (read in the background, not opened in the editor). Changes to it
  /// are always rolled back. Repeated calls with the same name return the same reference.
  /// </summary>
  public ReferenceDrawing Reference(string nameOrPath)
  {
    var key = (nameOrPath ?? string.Empty).Trim();
    if (_references.TryGetValue(key, out var existing))
    {
      return existing;
    }

    var reference = ReferenceDrawing.Open(key, Document);
    _references[key] = reference;
    return reference;
  }

  /// <summary>Closes every reference drawing this run opened (their changes are rolled back); called by ScriptEngine
  /// after every run.</summary>
  internal void CloseReferences()
  {
    foreach (var reference in _references.Values)
    {
      reference.Close();
    }

    _references.Clear();
  }

  /// <summary>Finds an object by its hexadecimal handle string (e.g. "2A4F").</summary>
  public ObjectId FromHandle(string handle)
  {
    var value = Convert.ToInt64(handle, 16);
    return Database.GetObjectId(false, new Handle(value), 0);
  }

  /// <summary>Appends a line to the output returned with the result (also usable from MCPRUN). Numbers use the
  /// invariant culture. After 500 lines or 64 KB a "... output truncated ..." line is added and later calls are
  /// ignored.</summary>
  public void Print(object? value)
  {
    if (_outputTruncated)
    {
      return;
    }

    var text = value switch
    {
      null => "null",
      string s => s,
      IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
      _ => value.ToString() ?? string.Empty,
    };

    if (_output.Count >= MaxOutputLines || _outputCharacters + text.Length > MaxOutputCharacters)
    {
      _output.Add("... output truncated ...");
      _outputTruncated = true;
      return;
    }

    _output.Add(text);
    _outputCharacters += text.Length;
  }

  /// <summary>The Print lines so far, returned as <c>output</c> with the run's result.</summary>
  internal IReadOnlyList<string> Output => _output;
}

/// <summary>
/// Read-only view of script arguments with typed accessors.
/// <code>var name = Args.GetString("surface", "EG"); var step = Args.GetDouble("interval", 25);</code>
/// </summary>
public sealed class ScriptArgs
{
  private readonly JsonObject _values;

  internal ScriptArgs(JsonObject? values)
  {
    _values = values ?? new JsonObject();
  }

  /// <summary>True when the argument is present and not null.</summary>
  public bool Has(string name) => _values.ContainsKey(name) && _values[name] != null;

  /// <summary>The names of every argument passed.</summary>
  public IEnumerable<string> Names => _values.Select(pair => pair.Key);

  /// <summary>The argument's JSON as passed, or null.</summary>
  public JsonNode? Raw(string name) => _values[name];

  /// <summary>The argument as text (non-strings as their JSON text). Missing: the default, else ArgumentException.</summary>
  public string GetString(string name, string? defaultValue = null)
  {
    var node = _values[name];
    if (node == null)
    {
      return defaultValue ?? throw new ArgumentException($"Missing required argument '{name}'.");
    }

    return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node.ToJsonString();
  }

  /// <summary>The argument as a number (a numeric string is parsed with the invariant culture). Missing: the default,
  /// else ArgumentException; not a number: ArgumentException.</summary>
  public double GetDouble(string name, double? defaultValue = null)
  {
    var node = _values[name];
    if (node == null)
    {
      return defaultValue ?? throw new ArgumentException($"Missing required argument '{name}'.");
    }

    if (ScriptJson.TryGetDouble(node, out var number)) return number;
    if (node is JsonValue value && value.TryGetValue<string>(out var text) &&
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return number;

    throw new ArgumentException($"Argument '{name}' is not a number.");
  }

  /// <summary>The argument as a number rounded to an int. Missing: the default, else ArgumentException.</summary>
  public int GetInt(string name, int? defaultValue = null)
  {
    if (!Has(name))
    {
      return defaultValue ?? throw new ArgumentException($"Missing required argument '{name}'.");
    }

    return (int)Math.Round(GetDouble(name));
  }

  /// <summary>The argument as a bool: true/false, "true"/"false", or a number (non-zero is true). Missing: the default,
  /// else ArgumentException.</summary>
  public bool GetBool(string name, bool? defaultValue = null)
  {
    var node = _values[name];
    if (node == null)
    {
      return defaultValue ?? throw new ArgumentException($"Missing required argument '{name}'.");
    }

    if (node is JsonValue value)
    {
      if (value.TryGetValue<bool>(out var flag)) return flag;
      if (value.TryGetValue<string>(out var text) && bool.TryParse(text, out flag)) return flag;
      if (ScriptJson.TryGetDouble(value, out var number)) return number != 0;
    }

    throw new ArgumentException($"Argument '{name}' is not a boolean.");
  }

  /// <summary>Reads {x, y, z?} as a Point3d.</summary>
  public Point3d GetPoint(string name)
  {
    if (_values[name] is not JsonObject point)
    {
      throw new ArgumentException($"Argument '{name}' must be an object with x and y.");
    }

    return ScriptJson.ToPoint3d(point, name);
  }

  /// <summary>Reads an array of strings (or a single string) as a list.</summary>
  public List<string> GetStringList(string name)
  {
    return _values[name] switch
    {
      null => new List<string>(),
      JsonArray array => array.Select(item => item?.ToString() ?? string.Empty).ToList(),
      var single => new List<string> { single.ToString() },
    };
  }

  /// <summary>Deserializes an argument into any JSON-compatible type.</summary>
  public T? Get<T>(string name, T? defaultValue = default)
  {
    var node = _values[name];
    return node == null ? defaultValue : node.Deserialize<T>();
  }

  /// <summary>All arguments as one JSON object.</summary>
  public override string ToString() => _values.ToJsonString();
}

/// <summary>
/// Numeric reads that work for both parsed JSON and values built in code.
/// <c>TryGetValue&lt;double&gt;</c> only converts parsed numbers; a value created with
/// <c>JsonValue.Create(21L)</c> reports false, so check the JSON kind instead.
/// </summary>
internal static class ScriptJson
{
  /// <summary>True, with the value, when the node is a JSON number (parsed or built in code).</summary>
  public static bool TryGetDouble(JsonNode? node, out double number)
  {
    number = 0;
    return node is JsonValue value &&
      value.GetValueKind() == JsonValueKind.Number &&
      double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
  }

  /// <summary>Reads {x, y, z?} (z defaults to 0); ArgumentException naming <paramref name="name"/> when x or y is
  /// missing or a coordinate isn't a number.</summary>
  public static Point3d ToPoint3d(JsonObject point, string name)
  {
    return new Point3d(
      Coordinate(point, "x", name, required: true),
      Coordinate(point, "y", name, required: true),
      Coordinate(point, "z", name, required: false));
  }

  private static double Coordinate(JsonObject point, string axis, string name, bool required)
  {
    var node = point[axis];
    if (node == null)
    {
      return required ? throw new ArgumentException($"'{name}.{axis}' is required.") : 0;
    }

    return TryGetDouble(node, out var number) ? number : throw new ArgumentException($"'{name}.{axis}' must be a number.");
  }
}

/// <summary>One source a sample line group samples (see ScriptContext.SectionSources).</summary>
public sealed record SectionSourceInfo(ObjectId SourceId, string? Name, string SourceType, bool IsSampled, ObjectId StyleId);
