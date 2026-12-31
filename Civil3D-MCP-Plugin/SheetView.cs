// SheetView.cs - whether a sheet's paper view still shows the sheet, and the view that fits it. Used by LayoutTabs after it
// opens a tab. No Autodesk types, so tests/FileBoundaryHarness checks it with worked-out numbers.
namespace Civil3DMcpPlugin;

/// <summary>A rectangle on the sheet, in sheet units.</summary>
internal readonly record struct SheetBox(double MinX, double MinY, double MaxX, double MaxY)
{
  /// <summary>Whether it has a size (AutoCAD gives inside-out extents for an empty sheet).</summary>
  public bool HasSize => MaxX - MinX > 1e-6 && MaxY - MinY > 1e-6 && Math.Abs(MaxX) < 1e19 && Math.Abs(MinX) < 1e19;
}

/// <summary>Judges and makes paper-space views.</summary>
internal static class SheetView
{
  /// <summary>How many times wider and higher than the sheet a view must be before nobody could have meant it.</summary>
  private const double FarOut = 20;

  /// <summary>
  /// True when the view shows nothing of the sheet or of what is drawn on it, or shows them more than 20 times too small.
  /// False when the sheet has no size to judge by.
  /// </summary>
  public static bool IsLost(double centerX, double centerY, double width, double height, SheetBox sheet, SheetBox drawn)
  {
    if (!sheet.HasSize || width <= 0 || height <= 0) return false;
    var all = drawn.HasSize
      ? new SheetBox(Math.Min(sheet.MinX, drawn.MinX), Math.Min(sheet.MinY, drawn.MinY), Math.Max(sheet.MaxX, drawn.MaxX), Math.Max(sheet.MaxY, drawn.MaxY))
      : sheet;
    var misses = centerX + width / 2 < all.MinX || centerX - width / 2 > all.MaxX || centerY + height / 2 < all.MinY || centerY - height / 2 > all.MaxY;
    return misses || (width > FarOut * (all.MaxX - all.MinX) && height > FarOut * (all.MaxY - all.MinY));
  }

  /// <summary>The width and height of a view with this shape (width / height) that holds the sheet with a small margin.</summary>
  public static (double Width, double Height) Fit(SheetBox sheet, double aspect)
  {
    var height = Math.Max(sheet.MaxY - sheet.MinY, (sheet.MaxX - sheet.MinX) / aspect) * 1.05;
    return (height * aspect, height);
  }
}