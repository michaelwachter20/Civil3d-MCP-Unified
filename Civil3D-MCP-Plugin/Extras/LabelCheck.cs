// LabelCheck.cs - finds every label that runs into something in the view: another label's text, a leader through a text,
// other annotation, linework (when asked), or the viewport's edge. Read-only; it measures with LabelPieces, so it sees
// what is drawn, at the angle it is drawn. LabelFix moves point labels out of the clashes found here, and
// LabelCheckWindow lists them. Runs inside the C3DLABEL... commands (ExtrasCommands).
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;
using CadEntity = Autodesk.AutoCAD.DatabaseServices.Entity;

namespace Civil3DMcpPlugin.Extras;

internal enum DrawnKind
{
  /// <summary>A COGO point's label: checked, and the only thing LabelFix moves.</summary>
  PointLabel,

  /// <summary>Any other single Civil 3D label: checked, never moved.</summary>
  CivilLabel,

  /// <summary>Text, dimensions, multileaders and groups of labels: something a label must stay off.</summary>
  Annotation,

  Linework,
}

/// <summary>What the view draws of one object, in view coordinates.</summary>
internal sealed record Shape(P2[][] Texts, Seg[] Lines, Seg[] Leaders, double TextHeight)
{
  public static readonly Shape Nothing = new(Array.Empty<P2[]>(), Array.Empty<Seg>(), Array.Empty<Seg>(), 0);

  /// <summary>The smallest rectangle around all the texts: a new spot is chosen for the label as a whole.</summary>
  public P2[] Block { get; } = LabelMath.SmallestRectangle(Texts.SelectMany(text => text));

  public Box2 Box { get; } = Box2.Of(Texts.SelectMany(text => text).Concat(Lines.Concat(Leaders).SelectMany(line => new[] { line.A, line.B })));

  /// <summary>The shape with the label's end moved from one step to another on the same side of its point.</summary>
  public Shape Slid(P2 anchor, P2 from, P2 to)
  {
    P2 End(P2 p) => LabelMath.Slide(p, anchor, from, to);
    Seg[] Ends(Seg[] lines) => lines.Select(line => new Seg(End(line.A), End(line.B))).ToArray();
    return new Shape(Texts.Select(text => text.Select(corner => corner + (to - from)).ToArray()).ToArray(), Ends(Lines), Ends(Leaders), TextHeight);
  }

  public static Shape Of(LabelPieces pieces, Func<Point3d, P2> map)
  {
    Seg[] Map(List<(Point3d A, Point3d B)> lines) => lines.Select(line => new Seg(map(line.A), map(line.B))).ToArray();
    var texts = pieces.Texts.Select(text => LabelMath.Hull(text.Select(map))).Where(text => text.Length >= 3).ToArray();
    return new Shape(texts, Map(pieces.Lines), Map(pieces.Leaders), pieces.TextHeight);
  }
}

/// <summary>One object in the view.</summary>
internal sealed class Drawn
{
  public ObjectId Id { get; init; }
  public DrawnKind Kind { get; init; }
  public string Name { get; init; } = string.Empty;

  /// <summary>The point's location.</summary>
  public P2 Anchor { get; init; }

  /// <summary>The label was placed by hand (or by an earlier fix), so others move first.</summary>
  public bool Dragged { get; init; }

  /// <summary>The point's marker, which stays where it is.</summary>
  public P2[] Marker { get; init; } = Array.Empty<P2>();

  /// <summary>How it is drawn; LabelFix changes it while it tries spots.</summary>
  public Shape Shape { get; set; } = Shape.Nothing;

  public P2[][] Texts => Shape.Texts;
  public Seg[] Lines => Shape.Lines;
  public Seg[] Leaders => Shape.Leaders;
  public P2[] Block => Shape.Block;
  public double TextHeight => Shape.TextHeight;
  public Box2 Box => Shape.Box;

  /// <summary>Whether this is one of the labels the check is about.</summary>
  public bool Checked => Kind is DrawnKind.PointLabel or DrawnKind.CivilLabel;
}

/// <summary>One thing wrong with a label. <see cref="Other"/> is null at the viewport's edge.</summary>
internal sealed record Clash(Drawn Label, Drawn? Other, string What, P2 At);

/// <summary>Everything one view draws that matters for labels.</summary>
internal sealed class Scene
{
  /// <summary>Overlaps less deep than this share of the text height are only the space around the letters.</summary>
  private const double Tolerance = 0.25;

  public SheetView View { get; }
  public List<Drawn> Items { get; } = new();

  /// <summary>The usual text height of the labels, in view coordinates: what tolerances and moves are measured in.</summary>
  public double TextHeight { get; private set; } = 1;

  private Scene(SheetView view) => View = view;

  /// <summary>
  /// Measures every label and annotation in the view. <paramref name="linework"/> adds lines, polylines, arcs, curves,
  /// alignments and feature lines (not surfaces, blocks or xrefs). Esc stops it.
  /// </summary>
  public static Scene Read(Document document, Transaction transaction, SheetView view, bool linework)
  {
    var scene = new Scene(view);
    var database = document.Database;
    var modelSpace = (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead);
    var ids = modelSpace.Cast<ObjectId>().ToList();
    using (var progress = new ProgressMeter())
    {
      progress.SetLimit(ids.Count / 50 + 1);
      progress.Start("Measuring labels");
      try
      {
        for (var i = 0; i < ids.Count; i++)
        {
          if (i % 50 == 0)
          {
            progress.MeterProgress();
            if (HostApplicationServices.Current.UserBreak()) throw new OperationCanceledException();
          }

          if (transaction.GetObject(ids[i], OpenMode.ForRead) is CadEntity entity) scene.Add(entity, linework, view.FromWorld, onSheet: false);
        }
      }
      finally
      {
        progress.Stop();
      }
    }

    // Notes placed on the sheet itself, over the viewport.
    if (!view.IsModelTab)
    {
      var viewport = (Viewport)transaction.GetObject(view.ViewportId, OpenMode.ForRead);
      foreach (var id in (BlockTableRecord)transaction.GetObject(viewport.OwnerId, OpenMode.ForRead))
      {
        if (transaction.GetObject(id, OpenMode.ForRead) is CadEntity entity) scene.Add(entity, false, view.FromPaper, onSheet: true);
      }
    }

    var heights = scene.Items.Where(item => item.Checked && item.TextHeight > 0).Select(item => item.TextHeight).OrderBy(height => height).ToList();
    if (heights.Count > 0) scene.TextHeight = heights[heights.Count / 2];
    return scene;
  }

  /// <summary>How a point's label is drawn now. Its viewport must be the active one.</summary>
  public Shape Draw(CogoPoint point) => Shape.Of(LabelPieces.Read(point, View.HiddenLayers, point.Location), View.FromWorld);

  /// <summary>What one label clashes with among the others given; null stands for the viewport's edge.</summary>
  public HashSet<Drawn?> ClashesOf(Drawn label, IEnumerable<Drawn> others)
  {
    var clashes = others.Where(other => !ReferenceEquals(other, label) && Between(label, other) != null).ToHashSet<Drawn?>();
    if (EdgeClash(label) != null) clashes.Add(null);
    return clashes;
  }

  /// <summary>Every clash that involves a point label or another single Civil 3D label.</summary>
  public List<Clash> Find()
  {
    var clashes = new List<Clash>();
    for (var i = 0; i < Items.Count; i++)
    {
      if (EdgeClash(Items[i]) is { } edge) clashes.Add(edge);
      for (var j = i + 1; j < Items.Count; j++)
      {
        if (Between(Items[i], Items[j]) is { } clash) clashes.Add(clash);
      }
    }

    return clashes;
  }

  /// <summary>What is wrong between two objects, or null. The clash names the label that should move first: the point
  /// label, and of two the one that wasn't placed by hand.</summary>
  public Clash? Between(Drawn a, Drawn b)
  {
    if (!a.Checked && !b.Checked || !a.Box.Touches(b.Box)) return null;
    if (Rank(b) < Rank(a)) (a, b) = (b, a);
    var deep = Tolerance * TextHeight;
    if (b.Kind == DrawnKind.Linework)
    {
      // Other labels sit on their own line by design (a segment's label, a station tick).
      if (a.Kind != DrawnKind.PointLabel) return null;
      return a.Texts.Any(text => b.Lines.Any(line => LabelMath.LengthInside(line, text) > deep)) ? Make(a, b, "over linework", a.Texts) : null;
    }

    foreach (var text in a.Texts)
    {
      foreach (var other in b.Texts)
      {
        if (LabelMath.Overlap(text, other) > deep) return Make(a, b, b.Checked ? "text over text" : "over other annotation", new[] { text });
      }
    }

    if (b.Leaders.Concat(b.Lines).Any(line => a.Texts.Any(text => LabelMath.LengthInside(line, text) > deep)))
    {
      return Make(a, b, b.Leaders.Length > 0 ? "text over a leader" : "text over a line", a.Texts);
    }

    return a.Leaders.Concat(a.Lines).Any(line => b.Texts.Any(text => LabelMath.LengthInside(line, text) > deep))
      ? Make(a, b, "leader through text", b.Texts)
      : null;
  }

  /// <summary>A label cut off by the viewport's edge, or null. The model tab's screen isn't an edge.</summary>
  public Clash? EdgeClash(Drawn item) =>
    !View.IsModelTab && item.Checked && item.Texts.Any(text => LabelMath.OutsideBy(text, View.Edge) > Tolerance * TextHeight)
      ? Make(item, null, "cut off by the viewport's edge", item.Texts)
      : null;

  /// <summary>
  /// Whether a point label where it is now is really clear, with a small gap: stricter than <see cref="Between"/>, for
  /// choosing a new spot. Labels count as whole blocks, so none slips in between another one's lines. It also stays off
  /// markers (its own too), and its leader crosses no other leader and not its own text. Its leader may run through the
  /// labels in <paramref name="mayCross"/>.
  /// </summary>
  public bool IsClear(Drawn label, IReadOnlyList<Drawn> neighbours, IReadOnlySet<Drawn> mayCross)
  {
    if (label.Texts.Length == 0 || !Fits(label, label.Block, neighbours)) return false;
    if (label.Leaders.Any(line => LabelMath.Strikes(line, label.Block, TextHeight))) return false;
    foreach (var other in neighbours)
    {
      if (ReferenceEquals(other, label) || !label.Box.Touches(other.Box)) continue;
      foreach (var line in label.Leaders)
      {
        if (!mayCross.Contains(other) && Solid(other).Any(text => LabelMath.LengthInside(line, text) > 0)) return false;
        if (other.Leaders.Any(leader => LabelMath.Cross(line, leader))) return false;
      }
    }

    return true;
  }

  /// <summary>Whether a label's text would be clear at <paramref name="block"/>, whatever its leader does.</summary>
  public bool Fits(Drawn label, P2[] block, IReadOnlyList<Drawn> neighbours)
  {
    var gap = 0.1 * TextHeight;
    if (LabelMath.Overlap(block, label.Marker) > 0) return false;
    if (!View.IsModelTab && LabelMath.OutsideBy(block, View.Edge) > 0) return false;
    var reach = Box2.Of(block).Grown(gap);
    foreach (var other in neighbours)
    {
      if (ReferenceEquals(other, label)) continue;
      if (other.Marker.Length > 0 && (label.Anchor - other.Anchor).Length > 0.5 * TextHeight && LabelMath.Overlap(block, other.Marker) > 0) return false;
      if (!reach.Touches(other.Box)) continue;
      if (Solid(other).Any(text => LabelMath.Overlap(block, text) > -gap)) return false;
      if (other.Leaders.Concat(other.Lines).Any(line => LabelMath.LengthInside(line, block) > 0)) return false;
    }

    return true;
  }

  /// <summary>What a label must stay off: a single label as a whole, other annotation text by text.</summary>
  private static IEnumerable<P2[]> Solid(Drawn item) => item.Checked && item.Texts.Length > 0 ? new[] { item.Block } : item.Texts;

  private static int Rank(Drawn item) => item.Kind == DrawnKind.PointLabel ? item.Dragged ? 1 : 0 : 1 + (int)item.Kind;

  private static Clash Make(Drawn label, Drawn? other, string what, IEnumerable<P2[]> at) =>
    new(label, other, what, Box2.Of(at.SelectMany(text => text)).Center);

  private void Add(CadEntity entity, bool linework, Func<Point3d, P2> map, bool onSheet)
  {
    // The user's own check draws in a viewport too; a viewport, surface or block is nothing to test against.
    if (!entity.Visible || View.HiddenLayers.Contains(entity.Layer)) return;
    switch (entity)
    {
      case CogoPoint point:
        // Cheap test first: a drawing can hold tens of thousands of points, and a sheet shows a few hundred.
        if (!Near(map(point.Location)) && !Near(map(point.LabelLocation))) return;
        AddMeasured(entity, DrawnKind.PointLabel, map, point.IsLabelDragged, words => $"Point {point.PointNumber}" + (words.Length > 0 ? $" ({words})" : string.Empty));
        break;
      case LabelBase label:
        var single = label is Label;
        AddMeasured(entity, single ? DrawnKind.CivilLabel : DrawnKind.Annotation, map, single && ((Label)label).Dragged, words => $"{Spaced(label.GetType().Name)}" + (words.Length > 0 && single ? $" ({words})" : string.Empty));
        break;
      case MText or DBText or MLeader or Dimension or Autodesk.AutoCAD.DatabaseServices.Table or Leader or FeatureControlFrame:
        if (entity is AttributeDefinition || !View.ShowsScale(entity)) return;
        var kind = entity switch { MLeader => "Multileader", Dimension => "Dimension", Autodesk.AutoCAD.DatabaseServices.Table => "Table", Leader => "Leader", _ => "Text" };
        AddMeasured(entity, DrawnKind.Annotation, map, false, words => (onSheet ? $"{kind} on the sheet" : kind) + (words.Length > 0 ? $" ({words})" : string.Empty));
        break;
      default:
        if (linework && !onSheet) AddLinework(entity, map);
        break;
    }
  }

  private void AddMeasured(CadEntity entity, DrawnKind kind, Func<Point3d, P2> map, bool dragged, Func<string, string> name)
  {
    var anchor = LabelExtentsExtensions.Anchor(entity);
    LabelPieces pieces;
    if (entity is MText or DBText or Leader)
    {
      pieces = LabelPieces.Of(entity, View.HiddenLayers);
    }
    else
    {
      pieces = LabelPieces.Read(entity, View.HiddenLayers, anchor);
    }

    var item = new Drawn
    {
      Id = entity.ObjectId,
      Kind = kind,
      Dragged = dragged,
      Name = name(Short(pieces.Words)),
      Anchor = anchor == null ? default : map(anchor.Value),
      Marker = LabelMath.Hull(pieces.Marker.SelectMany(line => new[] { map(line.A), map(line.B) })),
      Shape = Shape.Of(pieces, map),
    };
    // On screen here? A long leader's far end doesn't count: a text must be in view, or a leader pass through it.
    if (item.Box.IsEmpty || !item.Box.Touches(View.EdgeBox)) return;
    if (item.Checked && !item.Texts.Any(text => text.Any(corner => LabelMath.Inside(corner, View.Edge)))) return;
    Items.Add(item);
  }

  private void AddLinework(CadEntity entity, Func<Point3d, P2> map)
  {
    if (entity is not (Curve or Alignment or FeatureLine) || entity is Xline or Ray) return;
    var paths = new List<List<Point3d>>();
    try
    {
      if (entity is Curve curve)
      {
        paths.Add(LabelPieces.Path(curve));
      }
      else
      {
        var pieces = LabelPieces.Read(entity, View.HiddenLayers);
        paths.AddRange(pieces.Lines.Select(line => new List<Point3d> { line.A, line.B }));
      }
    }
    catch (Autodesk.AutoCAD.Runtime.Exception)
    {
      return; // no usable shape
    }

    var segments = new List<Seg>();
    foreach (var path in paths)
    {
      for (var i = 0; i + 1 < path.Count; i++)
      {
        var segment = new Seg(map(path[i]), map(path[i + 1]));
        if (Box2.Of(new[] { segment.A, segment.B }).Touches(View.EdgeBox)) segments.Add(segment);
      }
    }

    if (segments.Count == 0) return;
    Items.Add(new Drawn
    {
      Id = entity.ObjectId,
      Kind = DrawnKind.Linework,
      Name = $"{Spaced(entity.GetType().Name)} on {entity.Layer}",
      Shape = new Shape(Array.Empty<P2[]>(), segments.ToArray(), Array.Empty<Seg>(), 0),
    });
  }

  private bool Near(P2 p) => View.EdgeBox.Grown(0.15 * Math.Max(View.EdgeBox.MaxX - View.EdgeBox.MinX, View.EdgeBox.MaxY - View.EdgeBox.MinY)).Contains(p);

  private static string Short(List<string> words)
  {
    var text = string.Join(" ", words);
    return text.Length > 40 ? text[..40] + "..." : text;
  }

  /// <summary>"StationOffsetLabel" as "Station offset label".</summary>
  private static string Spaced(string typeName)
  {
    var spaced = System.Text.RegularExpressions.Regex.Replace(typeName, "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant();
    return char.ToUpperInvariant(spaced[0]) + spaced[1..];
  }
}
