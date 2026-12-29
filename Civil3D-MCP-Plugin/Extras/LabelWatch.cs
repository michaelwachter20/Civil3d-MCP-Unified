// LabelWatch.cs - tells when labels may be drawn differently than before: a point or label was edited or dragged, a label
// style or point group changed, or the annotation scale did. Measured extents are only good until then. Public, for
// other .NET plugins; LabelCheckWindow uses it to say its list is out of date. One notice per command, not per object.
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.DatabaseServices;
using Autodesk.Civil.DatabaseServices.Styles;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin.Extras;

/// <summary>What changed. <see cref="ObjectIds"/> is empty when the annotation scale did.</summary>
public sealed class LabelsChangedEventArgs(string command, IReadOnlyCollection<ObjectId> objectIds) : EventArgs
{
  /// <summary>The command that made the change, or the system variable (CANNOSCALE).</summary>
  public string Command { get; } = command;

  /// <summary>The points, labels, label styles and point groups that were changed.</summary>
  public IReadOnlyCollection<ObjectId> ObjectIds { get; } = objectIds;
}

/// <summary>Watches one drawing for changes to how its labels look. Dispose it to stop.</summary>
public sealed class LabelWatch : IDisposable
{
  private readonly Document _document;
  private readonly HashSet<ObjectId> _changed = new();
  private bool _disposed;

  public LabelWatch(Document document)
  {
    _document = document ?? throw new ArgumentNullException(nameof(document));
    document.Database.ObjectModified += OnModified;
    document.Database.ObjectAppended += OnModified;
    document.CommandEnded += OnCommandEnded;
    document.CommandCancelled += OnCommandEnded;
    App.SystemVariableChanged += OnVariable;
  }

  /// <summary>Raised on Civil 3D's main thread after a command that changed labels, or a new annotation scale.</summary>
  public event EventHandler<LabelsChangedEventArgs>? Changed;

  public void Dispose()
  {
    if (_disposed) return;
    _disposed = true;
    App.SystemVariableChanged -= OnVariable;
    if (_document.IsDisposed) return;
    _document.CommandEnded -= OnCommandEnded;
    _document.CommandCancelled -= OnCommandEnded;
    _document.Database.ObjectModified -= OnModified;
    _document.Database.ObjectAppended -= OnModified;
  }

  private void OnModified(object sender, ObjectEventArgs e)
  {
    if (e.DBObject is CogoPoint or LabelBase or LabelStyle or PointGroup) _changed.Add(e.DBObject.ObjectId);
  }

  private void OnCommandEnded(object sender, CommandEventArgs e)
  {
    if (_changed.Count == 0) return;
    var changed = _changed.ToArray();
    _changed.Clear();
    Raise(e.GlobalCommandName, changed);
  }

  private void OnVariable(object sender, Autodesk.AutoCAD.ApplicationServices.SystemVariableChangedEventArgs e)
  {
    if (string.Equals(e.Name, "CANNOSCALE", StringComparison.OrdinalIgnoreCase) && App.DocumentManager.MdiActiveDocument == _document) Raise("CANNOSCALE", Array.Empty<ObjectId>());
  }

  private void Raise(string command, IReadOnlyCollection<ObjectId> ids)
  {
    try
    {
      Changed?.Invoke(this, new LabelsChangedEventArgs(command, ids));
    }
    catch (System.Exception exception)
    {
      // A listener's error must not escape into Civil 3D's own event.
      PluginLog.Warn("Extras", $"A label change listener failed: {exception.Message}");
    }
  }
}
