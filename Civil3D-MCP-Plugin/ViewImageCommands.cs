// ViewImageCommands.cs - civil3d_drawing action=view_image (plugin method getViewImage): a PNG picture of what is on
// screen, the drawing's extents or a window of the current tab, so the AI can look at its own work (label overlaps,
// where things landed) instead of reasoning from coordinates alone. Plots through AutoCAD's own raster device
// ("PublishToWeb PNG.pc3") with the same safeguards as PdfPublisher (refused while a plot runs, BACKGROUNDPLOT off and
// restored). Runs on the read path (CivilExecution.ReadAsync: main thread, no command, no undo step) with the document
// locked for the plot; changes no drawing object and doesn't switch tabs. The PNG is written to the plugin's own
// temporary folder (FileBoundary), read back and deleted; the bytes go back as an image the MCP server hands to the AI.
// Idea from nezolder/civil3d-mcp-roslyn (MIT, plot_view_image skill and ScriptImage.cs); written as a dedicated action.
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.PlottingServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>Plots the current tab to a PNG and returns it as an image for the AI.</summary>
public static class ViewImageCommands
{
  private const string Device = "PublishToWeb PNG.pc3";
  private const int MaxImageBytes = 4 * 1024 * 1024;
  private static readonly Regex PixelMedia = new(@"(\d+(?:\.\d+)?)_x_(\d+(?:\.\d+)?)_Pixels", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

  /// <summary>
  /// <c>getViewImage</c>: reads <c>area</c> ("display", the default: what the view shows now; "extents"; "window" with
  /// <c>window</c> {minX, minY, maxX, maxY} in drawing units of the current tab), <c>maxPixels</c> (320-4000, default
  /// 1600: the image's longer side at most) and <c>plotStyleTable</c> (optional .ctb/.stb). Returns the image (as
  /// <c>mcpImages</c>, which the MCP server turns into an image block) and its size, media and area. Throws
  /// CIVIL3D.HOST_BUSY while another plot runs, CIVIL3D.INVALID_INPUT for bad arguments, CIVIL3D.API_ERROR when the
  /// device is missing or writes nothing, CIVIL3D.INVALID_INPUT when the picture would be over 4 MB.
  /// </summary>
  public static Task<object?> GetViewImageAsync(JsonObject? parameters)
  {
    var area = (PluginRuntime.GetOptionalString(parameters, "area") ?? "display").Trim().ToLowerInvariant();
    if (area is not ("display" or "extents" or "window"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "area must be display, extents or window.");
    }

    var maxPixels = PluginRuntime.GetOptionalInt(parameters, "maxPixels") ?? 1600;
    if (maxPixels is < 320 or > 4000)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "maxPixels must be 320 to 4000.");
    }

    var window = area == "window" ? ReadWindow(parameters?["window"] as JsonObject) : (Extents2d?)null;
    var plotStyleTable = PluginRuntime.GetOptionalString(parameters, "plotStyleTable");

    return CivilExecution.ReadAsync<object?>((document, civilDocument, database, transaction) =>
    {
      if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
      {
        throw new JsonRpcDispatchException("CIVIL3D.HOST_BUSY", "Civil 3D is already plotting. Try again when that finishes.");
      }

      PluginRuntime.SetOperationStage("plotting the view to an image");
      using var documentLock = document.LockDocument();
      var manager = LayoutManager.Current;
      var layoutName = manager.CurrentLayout;
      var layout = (Layout)transaction.GetObject(manager.GetLayoutId(layoutName), OpenMode.ForRead);
      using var settings = new PlotSettings(layout.ModelType);
      settings.CopyFrom(layout);

      var validator = PlotSettingsValidator.Current;
      if (!validator.GetPlotDeviceList().Cast<string>().Any(name => string.Equals(name, Device, StringComparison.OrdinalIgnoreCase)))
      {
        throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"The plot device '{Device}' isn't installed, so no picture can be made.");
      }

      validator.SetPlotConfigurationName(settings, Device, null);
      validator.RefreshLists(settings);
      var (media, width, height) = ChooseMedia(validator.GetCanonicalMediaNameList(settings).Cast<string>(), maxPixels,
        Landscape(document, database, area, window));
      validator.SetPlotConfigurationName(settings, Device, media);
      if (window is Extents2d box)
      {
        validator.SetPlotWindowArea(settings, box);
        validator.SetPlotType(settings, Autodesk.AutoCAD.DatabaseServices.PlotType.Window);
      }
      else
      {
        validator.SetPlotType(settings, area == "extents" ? Autodesk.AutoCAD.DatabaseServices.PlotType.Extents : Autodesk.AutoCAD.DatabaseServices.PlotType.Display);
      }

      validator.SetUseStandardScale(settings, true);
      validator.SetStdScaleType(settings, StdScaleType.ScaleToFit);
      validator.SetPlotCentered(settings, true);
      validator.SetPlotRotation(settings, PlotRotation.Degrees000);
      if (!string.IsNullOrWhiteSpace(plotStyleTable))
      {
        validator.SetCurrentStyleSheet(settings, plotStyleTable);
      }

      var info = new PlotInfo { Layout = layout.ObjectId, OverrideSettings = settings };
      new PlotInfoValidator { MediaMatchingPolicy = MatchingPolicy.MatchEnabled }.Validate(info);

      // A plot raises DBMOD though no object changes (seen live); put it back afterwards (ModifiedMarkGuard).
      var markGuard = ModifiedMarkGuard.Remember(database);
      var path = FileBoundary.NewTemporaryPath(".png");
      var previousBackground = App.GetSystemVariable("BACKGROUNDPLOT");
      try
      {
        // Off, so the engine returns only when the file is written (as for the PDF publisher).
        App.SetSystemVariable("BACKGROUNDPLOT", 0);
        using (var engine = PlotFactory.CreatePublishEngine())
        {
          engine.BeginPlot(null, null);
          engine.BeginDocument(info, document.Name, null, 1, true, path);
          using var page = new PlotPageInfo();
          engine.BeginPage(page, info, true, null);
          engine.BeginGenerateGraphics(null);
          engine.EndGenerateGraphics(null);
          engine.EndPage(null);
          engine.EndDocument(null);
          engine.EndPlot(null);
        }

        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", "Civil 3D finished the plot but wrote no picture.");
        }

        if (file.Length > MaxImageBytes)
        {
          throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
            $"The picture is {file.Length / 1024} KB, over the {MaxImageBytes / 1024 / 1024} MB that can be sent. Ask again with a smaller maxPixels.");
        }

        var bytes = File.ReadAllBytes(path);
        var (pixelWidth, pixelHeight) = PngSize(bytes) ?? (width, height);
        return new Dictionary<string, object?>
        {
          ["mcpImages"] = new[] { new Dictionary<string, object?> { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(bytes) } },
          ["image"] = new Dictionary<string, object?>
          {
            ["layout"] = layoutName,
            ["area"] = area,
            ["window"] = window is Extents2d w ? new { minX = w.MinPoint.X, minY = w.MinPoint.Y, maxX = w.MaxPoint.X, maxY = w.MaxPoint.Y } : null,
            ["width"] = pixelWidth,
            ["height"] = pixelHeight,
            ["bytes"] = bytes.Length,
            ["media"] = media,
          },
          ["note"] = "The picture is plotted with the tab's plot style, so colours and lineweights are as plotted, not as on screen.",
        };
      }
      finally
      {
        App.SetSystemVariable("BACKGROUNDPLOT", previousBackground);
        FileBoundary.DeleteTemporaryFile(path);
        markGuard.RestoreIfNothingKept();
      }
    });
  }

  /// <summary>The window {minX, minY, maxX, maxY}: all four finite, max greater than min. CIVIL3D.INVALID_INPUT otherwise.</summary>
  private static Extents2d ReadWindow(JsonObject? window)
  {
    double Read(string name) =>
      window?[name] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
        ? number
        : throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "area=window needs window {minX, minY, maxX, maxY} as numbers.");

    var (minX, minY, maxX, maxY) = (Read("minX"), Read("minY"), Read("maxX"), Read("maxY"));
    if (maxX <= minX || maxY <= minY)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "The window needs maxX > minX and maxY > minY.");
    }

    return new Extents2d(new Point2d(minX, minY), new Point2d(maxX, maxY));
  }

  /// <summary>Whether the area to picture is wider than tall: the window, the drawing's extents, or the current view
  /// (seen live: without this a landscape view came out on a portrait size, half the picture empty).</summary>
  private static bool Landscape(Autodesk.AutoCAD.ApplicationServices.Document document, Database database, string area, Extents2d? window)
  {
    try
    {
      if (window is Extents2d box) return box.MaxPoint.X - box.MinPoint.X >= box.MaxPoint.Y - box.MinPoint.Y;
      if (area == "extents" && database.Extmax.X > database.Extmin.X)
      {
        return database.Extmax.X - database.Extmin.X >= database.Extmax.Y - database.Extmin.Y;
      }

      using var view = document.Editor.GetCurrentView();
      return view.Width >= view.Height;
    }
    catch (Exception)
    {
      return true;
    }
  }

  /// <summary>
  /// The device's largest pixel size whose longer side is at most <paramref name="maxPixels"/>, in the orientation of
  /// the area (landscape or portrait) when the device has one; the smallest size when none is that small.
  /// CIVIL3D.API_ERROR when the device lists no pixel sizes.
  /// </summary>
  internal static (string Media, int Width, int Height) ChooseMedia(IEnumerable<string> mediaNames, int maxPixels, bool landscape = true)
  {
    var sizes = mediaNames
      .Select(name => (Name: name, Match: PixelMedia.Match(name)))
      .Where(candidate => candidate.Match.Success)
      .Select(candidate => (
        candidate.Name,
        Width: (int)double.Parse(candidate.Match.Groups[1].Value, CultureInfo.InvariantCulture),
        Height: (int)double.Parse(candidate.Match.Groups[2].Value, CultureInfo.InvariantCulture)))
      .Where(size => size.Width > 0 && size.Height > 0)
      .ToList();
    if (sizes.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.API_ERROR", $"'{Device}' lists no pixel sizes.");
    }

    var fitting = sizes.Where(size => Math.Max(size.Width, size.Height) <= maxPixels).ToList();
    var chosen = fitting.Count > 0
      ? fitting.OrderByDescending(size => size.Width >= size.Height == landscape)
          .ThenByDescending(size => size.Width * (long)size.Height).First()
      : sizes.OrderBy(size => size.Width * (long)size.Height).First();
    return (chosen.Name, chosen.Width, chosen.Height);
  }

  /// <summary>Width and height from a PNG's header, or null when the bytes aren't a PNG.</summary>
  internal static (int Width, int Height)? PngSize(byte[] data)
  {
    ReadOnlySpan<byte> signature = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    if (data.Length < 24 || !data.AsSpan(0, 8).SequenceEqual(signature)) return null;
    return (BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4)));
  }
}
