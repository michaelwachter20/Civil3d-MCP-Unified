// WorldFile.cs - reads a world file (.tfw, .jgw, .pgw, .wld ...), the six numbers beside an aerial image that say where it
// goes, and works out the picture's corner and edges in the drawing. Used by ImageCommands.cs. No Autodesk types, so the
// .NET harness checks it (tests/FileBoundaryHarness/ApprovedIdeasChecks.cs). Idea from the review of other AutoCAD servers
// (OTHER-MCP-SERVERS.md), written fresh.
using System.Globalization;

namespace Civil3DMcpPlugin;

/// <summary>Where a picture goes: its lower left corner, and its whole bottom and left edges as vectors.</summary>
internal readonly record struct ImagePlace(double X, double Y, double AlongX, double AlongY, double UpX, double UpY)
{
  public double Width => Math.Sqrt(AlongX * AlongX + AlongY * AlongY);
  public double Height => Math.Sqrt(UpX * UpX + UpY * UpY);
  public double RotationDegrees => Math.Atan2(AlongY, AlongX) * 180 / Math.PI;

  /// <summary>The box around the four corners.</summary>
  public (double MinX, double MinY, double MaxX, double MaxY) Box()
  {
    double[] xs = [X, X + AlongX, X + UpX, X + AlongX + UpX], ys = [Y, Y + AlongY, Y + UpY, Y + AlongY + UpY];
    return (xs.Min(), ys.Min(), xs.Max(), ys.Max());
  }
}

/// <summary>The six numbers of a world file, in the file's order: pixel width, two turning terms, pixel height (negative
/// for a picture stored top down) and the middle of the upper left pixel.</summary>
internal readonly record struct WorldFile(double PixelX, double TurnY, double TurnX, double PixelY, double CenterX, double CenterY)
{
  /// <summary>The file's numbers, or null with the reason.</summary>
  public static (WorldFile? World, string? Problem) Parse(string text)
  {
    var numbers = new List<double>();
    foreach (var word in text.Split(['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
    {
      if (!double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        return (null, $"'{(word.Length > 30 ? word[..30] + "..." : word)}' isn't a number");
      numbers.Add(number);
      if (numbers.Count > 6) return (null, "it has more than six numbers");
    }

    if (numbers.Count < 6) return (null, $"it has {numbers.Count} number(s), not six");
    var world = new WorldFile(numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5]);
    return Math.Abs(world.PixelX * world.PixelY - world.TurnX * world.TurnY) < 1e-18 ? (null, "its pixels have no size") : (world, null);
  }

  /// <summary>Where a picture of this many pixels goes, every coordinate times <paramref name="factor"/> (1 when the file
  /// is already in the drawing's units).</summary>
  public ImagePlace Place(double pixelsWide, double pixelsHigh, double factor = 1)
  {
    // The file gives the middle of the upper left pixel; its outer corner is half a pixel back each way.
    var cornerX = CenterX - PixelX / 2 - TurnX / 2;
    var cornerY = CenterY - TurnY / 2 - PixelY / 2;
    return new ImagePlace(
      (cornerX + TurnX * pixelsHigh) * factor, (cornerY + PixelY * pixelsHigh) * factor,
      PixelX * pixelsWide * factor, TurnY * pixelsWide * factor,
      -TurnX * pixelsHigh * factor, -PixelY * pixelsHigh * factor);
  }

  /// <summary>The world files a picture can have, most usual first: photo.tfw, photo.tifw and photo.wld for photo.tif.</summary>
  public static IReadOnlyList<string> NamesFor(string imagePath)
  {
    var extension = Path.GetExtension(imagePath).TrimStart('.');
    var bare = Path.ChangeExtension(imagePath, null);
    var names = new List<string>();
    if (extension.Length >= 2) names.Add($"{bare}.{extension[0]}{extension[^1]}w");
    if (extension.Length > 0) names.Add($"{bare}.{extension}w");
    names.Add($"{bare}.wld");
    return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
  }
}
