// LabelExtents.cs - the missing API: point.GetLabelExtents() and label.GetLabelExtents(viewportId), the smallest rectangle
// around what Civil 3D draws for a label, without the point's marker. Public, so saved scripts (MCPRUN, civil3d_execute)
// and other .NET plugins can call it; ScriptSymbolCheck lets scripts use these types and nothing else in this folder.
// Measured from LabelPieces, so style, text overrides, drag, rotation and annotation scale are all in it.
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;
using CadEntity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

/// <summary>Where a label is drawn in one viewport.</summary>
public sealed class LabelExtents
{
  private readonly P2[][] _texts;
  private readonly Seg[] _leaders;

  internal LabelExtents(LabelPieces pieces, SheetView view)
  {
    ViewportId = view.ViewportId;
    AnnotationScale = view.AnnotationScale;
    Texts = pieces.Texts.ToArray();
    Leader = pieces.Leaders.Select(line => new[] { line.A, line.B }).ToArray();
    _texts = pieces.Texts.Select(text => LabelMath.Hull(text.Select(view.FromWorld))).ToArray();
    _leaders = pieces.Leaders.Select(line => new Seg(view.FromWorld(line.A), view.FromWorld(line.B))).ToArray();
    HasLabel = pieces.Texts.Count > 0 || pieces.Lines.Count > 0;
    if (!HasLabel) return;

    var drawn = pieces.Texts.SelectMany(text => text).Concat(pieces.Lines.SelectMany(line => new[] { line.A, line.B })).ToList();
    var box = new Extents3d();
    foreach (var point in drawn) box.AddPoint(point);
    World = box;
    var elevation = drawn[0].Z;
    var corners = LabelMath.SmallestRectangle(drawn.Select(view.FromWorld));
    Outline = corners.Select(corner => view.ToWorld(corner, elevation)).ToArray();
    if (corners.Length == 4)
    {
      var sides = new[] { view.OnPaper((corners[1] - corners[0]).Length), view.OnPaper((corners[2] - corners[1]).Length) };
      PaperWidth = sides.Max();
      PaperHeight = sides.Min();
    }

    if (view.IsModelTab) return;
    var paper = Box2.Of(drawn.Select(point => view.ToPaper(view.FromWorld(point))));
    Paper = new Extents2d(paper.MinX, paper.MinY, paper.MaxX, paper.MaxY);
  }

  /// <summary>False when no label is drawn there: no label style, the label is off, or its layer is hidden.</summary>
  public bool HasLabel { get; }

  /// <summary>Level box around the label in drawing coordinates, without its marker and leader; null without a label.</summary>
  public Extents3d? World { get; }

  /// <summary>The four corners of the smallest rectangle around the label, turned the way the label is, in drawing
  /// coordinates (empty without a label).</summary>
  public Point3d[] Outline { get; } = Array.Empty<Point3d>();

  /// <summary>Level box around the label on the sheet, in the sheet's own (paper) coordinates; null on the model tab.</summary>
  public Extents2d? Paper { get; }

  /// <summary>The longer side of <see cref="Outline"/> as it prints, in the sheet's units.</summary>
  public double PaperWidth { get; }

  /// <summary>The shorter side of <see cref="Outline"/> as it prints, in the sheet's units.</summary>
  public double PaperHeight { get; }

  /// <summary>Each text's corners, in drawing coordinates.</summary>
  public Point3d[][] Texts { get; }

  /// <summary>A dragged label's leader as start and end pairs, in drawing coordinates.</summary>
  public Point3d[][] Leader { get; }

  /// <summary>The viewport it was measured in; null on the model tab.</summary>
  public ObjectId ViewportId { get; }

  /// <summary>The annotation scale it was measured at.</summary>
  public string AnnotationScale { get; }

  /// <summary>
  /// Whether the two labels run into each other: text on text, or one's leader through the other's text. Exact for turned
  /// labels. Both must come from the same viewport.
  /// </summary>
  public bool Overlaps(LabelExtents other)
  {
    ArgumentNullException.ThrowIfNull(other);
    if (other.ViewportId != ViewportId) throw new ArgumentException("The two labels were measured in different viewports.", nameof(other));
    return _texts.Any(a => other._texts.Any(b => LabelMath.Overlap(a, b) > 0)) ||
      _leaders.Any(line => other._texts.Any(text => LabelMath.LengthInside(line, text) > 0)) ||
      other._leaders.Any(line => _texts.Any(text => LabelMath.LengthInside(line, text) > 0));
  }
}

/// <summary>Adds GetLabelExtents to COGO points and to every Civil 3D label.</summary>
public static class LabelExtentsExtensions
{
  /// <summary>The point's label as the active viewport (or the model tab) draws it. The point itself is only read.</summary>
  public static LabelExtents GetLabelExtents(this CogoPoint point) => Measure(point, ObjectId.Null);

  /// <summary>The point's label as <paramref name="viewportId"/> draws it, a viewport of the sheet that is open. The
  /// viewport is active for a moment and the one that was active comes back.</summary>
  public static LabelExtents GetLabelExtents(this CogoPoint point, ObjectId viewportId) => Measure(point, viewportId);

  /// <summary>A Civil 3D label (station/offset, segment, surface, pipe, ...) as the active viewport draws it.</summary>
  public static LabelExtents GetLabelExtents(this LabelBase label) => Measure(label, ObjectId.Null);

  /// <summary>A Civil 3D label as <paramref name="viewportId"/> draws it, a viewport of the sheet that is open.</summary>
  public static LabelExtents GetLabelExtents(this LabelBase label, ObjectId viewportId) => Measure(label, viewportId);

  /// <summary>Where the object is tied to the ground: the point, or the label's anchor; null for a group of labels.</summary>
  internal static Point3d? Anchor(CadEntity entity)
  {
    try
    {
      return entity switch
      {
        CogoPoint point => point.Location,
        Label label => label.AnchorInfo.Location,
        _ => null,
      };
    }
    catch (System.Exception)
    {
      return null; // some label types have no single anchor
    }
  }

  private static LabelExtents Measure(CadEntity entity, ObjectId viewportId)
  {
    ArgumentNullException.ThrowIfNull(entity);
    if (App.DocumentManager.IsApplicationContext)
    {
      throw new InvalidOperationException("Civil 3D only draws labels for measuring while a command runs. Call GetLabelExtents from a command, MCPRUN or civil3d_execute (not civil3d_query).");
    }

    var document = App.DocumentManager.MdiActiveDocument;
    if (document == null || entity.Database != document.Database) throw new InvalidOperationException("The label isn't in the drawing that is active.");
    using var visit = new ViewportVisit(document);
    if (!viewportId.IsNull)
    {
      using var transaction = document.TransactionManager.StartTransaction();
      var viewport = (Viewport)transaction.GetObject(viewportId, OpenMode.ForRead);
      var sheet = LayoutManager.Current.GetLayoutId(LayoutManager.Current.CurrentLayout);
      if (document.Database.TileMode || viewport.OwnerId != ((Layout)transaction.GetObject(sheet, OpenMode.ForRead)).BlockTableRecordId || viewport.Number <= 1)
      {
        throw new InvalidOperationException("The viewport must be on, on the sheet that is open, and on screen. Open its sheet and zoom to all of it first.");
      }

      var number = viewport.Number;
      transaction.Commit();
      visit.Enter(number);
    }

    // Not committed on purpose: measuring leaves hidden blocks in the drawing (LabelPieces).
    using var rolledBack = document.TransactionManager.StartTransaction();
    LabelPieces.UnlockLayers(document.Database, rolledBack);
    var view = SheetView.Current(document, rolledBack);
    var pieces = view.HiddenLayers.Contains(entity.Layer) ? new LabelPieces() : LabelPieces.Read(entity, view.HiddenLayers, Anchor(entity));
    return new LabelExtents(pieces, view);
  }
}
