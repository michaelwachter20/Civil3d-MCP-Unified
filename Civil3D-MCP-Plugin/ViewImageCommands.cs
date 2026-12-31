// ViewImageCommands.cs - civil3d_drawing action=view_image (plugin method getViewImage): a PNG picture of what is on
// screen, the drawing's extents or a window of the current tab, so the AI can look at its own work (label overlaps,
// where things landed) instead of reasoning from coordinates alone. Plots through AutoCAD's own raster device
// ("PublishToWeb PNG.pc3") with the same safeguards as PdfPublisher (refused while a plot runs, BACKGROUNDPLOT off and
// restored). Runs as a measurement (CivilExecution.MeasureAsync: command context, document lock, transaction never
// committed; its one blank undo step is counted by UndoGuard and skipped by the AI's undo); changes no drawing object
// and doesn't switch tabs. The PNG is written to the plugin's own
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
  /// device is missing or writes nothing, CIVIL3D.INVALID_INPUT when the picture would be over 4 MB. On the model tab a
  /// window is converted to the view's display coordinates first (target and twist); in a twisted view the picture
  /// covers the box around the window. The extents picture isn't cropped to the extents' shape (their stored size can
  /// be stale).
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

    // MeasureAsync (command context, lock, transaction never committed): the plot under a lock left a blank undo step
    // outside command context that UndoGuard didn't know of, so the AI's next undo stopped one change short (seen live
    // 2026-12-10). There the step is counted and skipped.
    return CivilExecution.MeasureAsync<object?>((document, civilDocument, database, transaction) =>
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

      // The model tab's plot reads the window in the current view's display coordinates (DCS), not the drawing's: they
      // differ by the view's target point as well as its twist. Only the twist used to be checked, so in a drawing whose
      // view target sat far from 0,0 every window pictured empty ground and came back blank (seen live 2026-12-18, target
      // about 745607,772970). The window is converted here; a twisted view gets the display box around it.
      var plotWindow = window is Extents2d requested && layout.ModelType ? ToDisplayBox(document, requested) : window;

      var (pageAspect, aspectExact) = AreaAspect(document, database, area, plotWindow);
      var (media, width, height) = ChooseMedia(validator.GetCanonicalMediaNameList(settings).Cast<string>(), maxPixels, pageAspect);
      // Cropped only to a shape known exactly (a window, the view on screen): the drawing's stored extents can be stale
      // (EXTMIN/EXTMAX change only on a regen) or in the wrong space, and a crop to a wrong shape cut part of the
      // picture away (2026-12-03 review). A null aspect leaves the picture uncropped.
      var aspect = aspectExact ? pageAspect : null;
      validator.SetPlotConfigurationName(settings, Device, media);
      if (plotWindow is Extents2d box)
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

        var bytes = CropToArea(File.ReadAllBytes(path), aspect);
        var (pixelWidth, pixelHeight) = PngSize(bytes) ?? (width, height);
        var (pictured, corners, about) = PicturedWindow(document, database, area, window, plotWindow, layout.ModelType);
        return new Dictionary<string, object?>
        {
          ["mcpImages"] = new[] { new Dictionary<string, object?> { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(bytes) } },
          ["image"] = new Dictionary<string, object?>
          {
            ["layout"] = layoutName,
            ["area"] = area,
            ["window"] = pictured,
            ["windowIn"] = layout.ModelType ? "drawing coordinates" : "sheet units",
            ["corners"] = corners,
            ["windowNote"] = about,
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

  /// <summary>
  /// The part of the drawing the picture shows, so a place in it can be read back as coordinates: the window asked for, the
  /// view on screen, or the drawing's stored extents, which can be a little old. In a turned view (a view twist) the
  /// picture is turned with it, so its four corners are given instead of a window. Null when it can't be told.
  /// </summary>
  private static (object? Window, object? Corners, string? Note) PicturedWindow(Autodesk.AutoCAD.ApplicationServices.Document document, Database database, string area,
    Extents2d? asked, Extents2d? plotted, bool model)
  {
    static object Box(Extents2d box) => new { minX = Math.Round(box.MinPoint.X, 4), minY = Math.Round(box.MinPoint.Y, 4), maxX = Math.Round(box.MaxPoint.X, 4), maxY = Math.Round(box.MaxPoint.Y, 4) };
    try
    {
      using var view = document.Editor.GetCurrentView();
      var turned = model && Math.Abs(Math.IEEERemainder(view.ViewTwist, 2 * Math.PI)) > 1e-6;
      if (area == "extents")
      {
        if (turned) return (null, null, "The view is turned, and so is the picture: no window can be given for it. Ask for area=window or area=display to get corners.");
        var (min, max) = model ? (database.Extmin, database.Extmax) : (database.Pextmin, database.Pextmax);
        return (max.X > min.X && max.Y > min.Y ? Box(new Extents2d(min.X, min.Y, max.X, max.Y)) : null, null, null);
      }

      if (asked is { } given && !turned) return (Box(given), null, null);
      var shown = plotted ?? new Extents2d(view.CenterPoint.X - view.Width / 2, view.CenterPoint.Y - view.Height / 2, view.CenterPoint.X + view.Width / 2, view.CenterPoint.Y + view.Height / 2);
      if (!model) return (Box(shown), null, null);
      var toWorld = DisplayToWorld(view.ViewTwist, view.ViewDirection, view.Target);
      if (!turned) return (Box(DisplayBox(toWorld, shown)), null, null);
      object Corner(double x, double y)
      {
        var place = new Point3d(x, y, 0).TransformBy(toWorld);
        return new { x = Math.Round(place.X, 4), y = Math.Round(place.Y, 4) };
      }

      return (null, new
      {
        topLeft = Corner(shown.MinPoint.X, shown.MaxPoint.Y),
        topRight = Corner(shown.MaxPoint.X, shown.MaxPoint.Y),
        bottomLeft = Corner(shown.MinPoint.X, shown.MinPoint.Y),
        bottomRight = Corner(shown.MaxPoint.X, shown.MinPoint.Y),
      }, "The view is turned, and so is the picture: corners gives the drawing coordinates of its four corners.");
    }
    catch (Exception)
    {
      return (null, null, null);
    }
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

  /// <summary>The width-to-height ratio of the area to picture: the window, the drawing's extents, or the current view;
  /// null when it can't be told (then no crop, and a landscape size). <c>Exact</c> is false for the extents, which come
  /// from the stored EXTMIN/EXTMAX (model space, possibly stale, and in world coordinates while the plot works in the
  /// view's): good enough to choose a page shape, not to crop by.</summary>
  private static (double? Aspect, bool Exact) AreaAspect(Autodesk.AutoCAD.ApplicationServices.Document document, Database database, string area, Extents2d? window)
  {
    try
    {
      double? Ratio(double width, double height) => width > 0 && height > 0 ? width / height : null;
      if (window is Extents2d box) return (Ratio(box.MaxPoint.X - box.MinPoint.X, box.MaxPoint.Y - box.MinPoint.Y), true);
      if (area == "extents")
      {
        return database.Extmax.X > database.Extmin.X
          ? (Ratio(database.Extmax.X - database.Extmin.X, database.Extmax.Y - database.Extmin.Y), false)
          : (null, false);
      }

      using var view = document.Editor.GetCurrentView();
      return (Ratio(view.Width, view.Height), true);
    }
    catch (Exception)
    {
      return (null, false);
    }
  }

  /// <summary>
  /// The window (drawing coordinates) as a box in the current view's display coordinates, which is what a model tab's
  /// plot window is read in: the four corners go through world-to-display (view target, direction and twist, as in
  /// ViewFollower) and the box around them is returned. With no twist that is the same window, only moved; with a twist
  /// it is a little larger than asked for.
  /// </summary>
  private static Extents2d ToDisplayBox(Autodesk.AutoCAD.ApplicationServices.Document document, Extents2d window)
  {
    using var view = document.Editor.GetCurrentView();
    var worldToDisplay = DisplayToWorld(view.ViewTwist, view.ViewDirection, view.Target).Inverse();
    return DisplayBox(worldToDisplay, window);
  }

  /// <summary>The display-to-world matrix of a view with this twist (radians), direction and target.</summary>
  internal static Matrix3d DisplayToWorld(double twist, Vector3d direction, Point3d target) =>
    Matrix3d.Rotation(-twist, direction, target) *
    Matrix3d.Displacement(target - Point3d.Origin) *
    Matrix3d.PlaneToWorld(direction);

  /// <summary>The 2D box around the window's four corners (at elevation 0) after <paramref name="worldToDisplay"/>.</summary>
  internal static Extents2d DisplayBox(Matrix3d worldToDisplay, Extents2d window)
  {
    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
    foreach (var x in new[] { window.MinPoint.X, window.MaxPoint.X })
    foreach (var y in new[] { window.MinPoint.Y, window.MaxPoint.Y })
    {
      var point = new Point3d(x, y, 0).TransformBy(worldToDisplay);
      minX = Math.Min(minX, point.X);
      minY = Math.Min(minY, point.Y);
      maxX = Math.Max(maxX, point.X);
      maxY = Math.Max(maxY, point.Y);
    }

    return new Extents2d(new Point2d(minX, minY), new Point2d(maxX, maxY));
  }

  /// <summary>
  /// The device's pixel size (longer side at most <paramref name="maxPixels"/>) that gives the area the most pixels:
  /// the area is scaled to fit and centred, so a size whose shape is far from the area's (a 3:1 window on a 1.3:1 page,
  /// seen live) wastes most of the picture. Ties go to the smaller page (less margin). With no aspect known, the
  /// largest landscape size. The smallest size when none is that small. CIVIL3D.API_ERROR when the device lists none.
  /// </summary>
  internal static (string Media, int Width, int Height) ChooseMedia(IEnumerable<string> mediaNames, int maxPixels, double? aspect)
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
    var ratio = aspect is > 0 and < double.PositiveInfinity ? aspect.Value : 4.0 / 3.0;
    var chosen = fitting.Count > 0
      ? fitting.OrderByDescending(size => Math.Round(UsedPixels(size.Width, size.Height, ratio)))
          .ThenBy(size => size.Width * (long)size.Height).First()
      : sizes.OrderBy(size => size.Width * (long)size.Height).First();
    return (chosen.Name, chosen.Width, chosen.Height);
  }

  /// <summary>How many pixels of a <paramref name="width"/> x <paramref name="height"/> page an area of shape
  /// <paramref name="aspect"/> (width / height) covers when scaled to fit.</summary>
  internal static double UsedPixels(int width, int height, double aspect)
  {
    var usedWidth = Math.Min(width, height * aspect);
    return usedWidth * (usedWidth / aspect);
  }

  /// <summary>
  /// The rectangle an area of shape <paramref name="aspect"/> covers on a <paramref name="width"/> x
  /// <paramref name="height"/> picture when scaled to fit and centred (how the picture is plotted), widened by
  /// <paramref name="pad"/> pixels each way and kept inside the picture; null when it is (nearly) the whole picture.
  /// </summary>
  internal static (int X, int Y, int Width, int Height)? AreaRectangle(int width, int height, double aspect, int pad = 2)
  {
    var usedWidth = Math.Min(width, height * aspect);
    var usedHeight = usedWidth / aspect;
    var cropWidth = Math.Min(width, (int)Math.Ceiling(usedWidth) + 2 * pad);
    var cropHeight = Math.Min(height, (int)Math.Ceiling(usedHeight) + 2 * pad);
    if (cropWidth >= width * 0.98 && cropHeight >= height * 0.98) return null;
    return ((width - cropWidth) / 2, (height - cropHeight) / 2, cropWidth, cropHeight);
  }

  /// <summary>
  /// The picture cut down to the area it shows (the plot is centred and scaled to fit, so the rest is blank page): a
  /// wide window no longer comes back as a mostly empty page. The PNG unchanged when the aspect is unknown, the
  /// picture already fits, or it can't be decoded.
  /// </summary>
  private static byte[] CropToArea(byte[] png, double? aspect)
  {
    try
    {
      if (aspect is not (> 0 and < double.PositiveInfinity) || PngSize(png) is not { } size) return png;
      if (AreaRectangle(size.Width, size.Height, aspect.Value) is not { } rect) return png;

      using var input = new MemoryStream(png);
      var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(input,
        System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
      var cropped = new System.Windows.Media.Imaging.CroppedBitmap(decoder.Frames[0],
        new System.Windows.Int32Rect(rect.X, rect.Y, rect.Width, rect.Height));
      var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
      encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(cropped));
      using var output = new MemoryStream();
      encoder.Save(output);
      return output.ToArray();
    }
    catch (Exception exception)
    {
      PluginLog.Warn("ViewImage", $"Could not crop the picture to its area: {exception.Message}");
      return png;
    }
  }

  /// <summary>Width and height from a PNG's header, or null when the bytes aren't a PNG.</summary>
  internal static (int Width, int Height)? PngSize(byte[] data)
  {
    ReadOnlySpan<byte> signature = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    if (data.Length < 24 || !data.AsSpan(0, 8).SequenceEqual(signature)) return null;
    return (BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4)));
  }
}
