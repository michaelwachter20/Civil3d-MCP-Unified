// SectionSheetMath.cs - which cross sections go together on a sheet (SectionSheetCommands.cs). No Autodesk types, so
// tests/FileBoundaryHarness checks it with worked-out numbers.
namespace Civil3DMcpPlugin;

/// <summary>What a drawn thing takes up.</summary>
internal readonly record struct FlatBox(double MinX, double MinY, double MaxX, double MaxY)
{
  public double Width => MaxX - MinX;
  public double Height => MaxY - MinY;

  public FlatBox With(FlatBox other) => new(Math.Min(MinX, other.MinX), Math.Min(MinY, other.MinY), Math.Max(MaxX, other.MaxX), Math.Max(MaxY, other.MaxY));

  /// <summary>Whether the two share more than an edge.</summary>
  public bool Overlaps(FlatBox other) => MinX < other.MaxX && other.MinX < MaxX && MinY < other.MaxY && other.MinY < MaxY;
}

/// <summary>Some views in a row, from one index through another, and the box around them.</summary>
internal readonly record struct SectionPage(int First, int Last, FlatBox Box);

/// <summary>Puts section views on sheets.</summary>
internal static class SectionSheetMath
{
  /// <summary>
  /// What a view takes up on a sheet: its <paramref name="grid"/>, plus the room its title and labels take around it.
  /// <paramref name="drawn"/> is the view as the model draws it; the text keeps its size on paper, so at another scale
  /// that room is <paramref name="textRatio"/> times as big in drawing units (0.5 on a 20-scale sheet of a 40-scale drawing).
  /// </summary>
  public static FlatBox Labelled(FlatBox grid, FlatBox drawn, double textRatio) => new(
    grid.MinX - Math.Max(0, grid.MinX - drawn.MinX) * textRatio,
    grid.MinY - Math.Max(0, grid.MinY - drawn.MinY) * textRatio,
    grid.MaxX + Math.Max(0, drawn.MaxX - grid.MaxX) * textRatio,
    grid.MaxY + Math.Max(0, drawn.MaxY - grid.MaxY) * textRatio);

  /// <summary>
  /// Pages for the views in the order given (by station): each takes the next views while the box around them fits a
  /// window <paramref name="width"/> x <paramref name="height"/> and doesn't reach over a view of another page. The views
  /// aren't moved, so a page ends where they start a new column or row that doesn't fit. A view bigger than the window
  /// gets a page of its own; the caller compares the box with the window. <paramref name="grids"/>: the views without
  /// their titles and labels, for the check on other pages' views, since labels of neighbours may well share room.
  /// </summary>
  public static List<SectionPage> Pages(IReadOnlyList<FlatBox> views, double width, double height, IReadOnlyList<FlatBox>? grids = null)
  {
    var cores = grids ?? views;
    var pages = new List<SectionPage>();
    for (var first = 0; first < views.Count;)
    {
      var (last, box) = (first, views[first]);
      // The furthest that works, not the first that fails: a page may only be whole again once a column is complete.
      var (grown, core) = (box, cores[first]);
      for (var next = first + 1; next < views.Count; next++)
      {
        grown = grown.With(views[next]);
        core = core.With(cores[next]);
        if (grown.Width > width || grown.Height > height) break;
        var (from, to, around) = (first, next, core);
        if (!cores.Where((view, index) => (index < from || index > to) && view.Overlaps(around)).Any()) (last, box) = (next, grown);
      }

      pages.Add(new SectionPage(first, last, box));
      first = last + 1;
    }

    return pages;
  }
}
