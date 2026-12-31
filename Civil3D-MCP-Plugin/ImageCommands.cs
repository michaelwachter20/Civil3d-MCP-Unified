// ImageCommands.cs - civil3d_drawing attach_image (JSON-RPC attachImage): attaches an aerial or scanned picture in model
// space where its world file says, as AutoCAD's Map > Insert Image does. The picture stays a file on disk that the drawing
// points to; nothing is written to it. The placing is WorldFile.cs. Paths go through FileBoundary (read only).
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace Civil3DMcpPlugin;

/// <summary>Attaches pictures by their world file.</summary>
public static class ImageCommands
{
  private static readonly string[] Pictures = [".tif", ".tiff", ".jpg", ".jpeg", ".png", ".bmp", ".sid", ".ecw", ".jp2"];
  private static readonly string[] Worlds = [".tfw", ".tifw", ".tiffw", ".jgw", ".jpgw", ".jpegw", ".pgw", ".pngw", ".bpw", ".bmpw", ".sdw", ".sidw", ".eww", ".ecww", ".j2w", ".jp2w", ".wld"];

  /// <summary>
  /// attachImage (changes the drawing, one undo step; nothing with <c>dryRun</c>): attaches <c>imagePath</c> (required) in
  /// model space at the place its world file gives: <c>worldFile</c>, or the one beside the picture (photo.tfw, photo.tifw,
  /// photo.wld). <c>coordinateFactor</c> (default 1) multiplies the file's coordinates when they aren't in drawing units
  /// (3.280833333 for metres in a US survey foot drawing). <c>layer</c> (existing; default the current one), <c>fade</c>
  /// 0-100, <c>name</c>. It goes behind everything else. Returns where it went, its pixels and a warning when it lies far
  /// from the rest of the drawing. CIVIL3D.INVALID_INPUT for a missing or unreadable world file or a picture AutoCAD can't
  /// load; CIVIL3D.OBJECT_NOT_FOUND for an unknown layer.
  /// </summary>
  public static Task<object?> AttachAsync(JsonObject? parameters)
  {
    var imagePath = FileBoundary.ResolveReferencePath(PluginRuntime.GetRequiredString(parameters, "imagePath"), Pictures);
    var given = PluginRuntime.GetOptionalString(parameters, "worldFile");
    var worldPath = string.IsNullOrWhiteSpace(given)
      ? WorldFile.NamesFor(imagePath).FirstOrDefault(File.Exists)
        ?? throw Invalid($"There is no world file beside {Path.GetFileName(imagePath)} ({string.Join(", ", WorldFile.NamesFor(imagePath).Select(Path.GetFileName))}), so where it goes isn't known. Give worldFile, or ask the user for one.")
      : given;
    worldPath = FileBoundary.ResolveReferencePath(worldPath, Worlds);
    if (new FileInfo(worldPath).Length > 4096) throw Invalid($"{Path.GetFileName(worldPath)} is too big to be a world file (six numbers).");
    var (read, problem) = WorldFile.Parse(File.ReadAllText(worldPath));
    if (read is not { } world) throw Invalid($"{Path.GetFileName(worldPath)} isn't a world file: {problem}.");
    var factor = PluginRuntime.GetOptionalDouble(parameters, "coordinateFactor") ?? 1;
    if (!(factor > 0) || !double.IsFinite(factor)) throw Invalid("coordinateFactor must be above 0.");
    var fade = PluginRuntime.GetOptionalInt(parameters, "fade");
    if (fade is < 0 or > 100) throw Invalid("fade goes from 0 (none) to 100.");
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");
    var wantedName = PluginRuntime.GetOptionalString(parameters, "name");
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;

    object? Run(Database database, Transaction transaction)
    {
      var layerId = string.IsNullOrWhiteSpace(layer) ? database.Clayer : LookupUtils.GetLayerId(database, transaction, layer);
      var definition = new RasterImageDef { SourceFileName = imagePath };
      ObjectId definitionId;
      Vector2d pixels;
      var handled = false;
      try
      {
        try
        {
          definition.Load();
        }
        catch (Autodesk.AutoCAD.Runtime.Exception exception)
        {
          throw Invalid($"AutoCAD can't load {Path.GetFileName(imagePath)} ({exception.Message}). It may be damaged, too big, or a kind this PC has no reader for.");
        }

        pixels = definition.Size;
        if (dryRun) return Answer(world.Place(pixels.X, pixels.Y, factor), pixels, CivilObjectUtils.ModelExtents(database, transaction), null);

        var dictionaryId = RasterImageDef.GetImageDictionary(database);
        if (dictionaryId.IsNull) dictionaryId = RasterImageDef.CreateImageDictionary(database);
        var dictionary = (DBDictionary)transaction.GetObject(dictionaryId, OpenMode.ForWrite);
        var name = Unused(dictionary, string.IsNullOrWhiteSpace(wantedName) ? Path.GetFileNameWithoutExtension(imagePath) : wantedName.Trim());
        definitionId = dictionary.SetAt(name, definition);
        transaction.AddNewlyCreatedDBObject(definition, true);
        handled = true;

        var place = world.Place(pixels.X, pixels.Y, factor);
        var before = CivilObjectUtils.ModelExtents(database, transaction);
        var modelSpace = (BlockTableRecord)transaction.GetObject(CivilObjectUtils.GetModelSpaceBlockId(database, transaction), OpenMode.ForWrite);
        var image = new RasterImage { ImageDefId = definitionId };
        image.Orientation = new CoordinateSystem3d(new Point3d(place.X, place.Y, 0), new Vector3d(place.AlongX, place.AlongY, 0), new Vector3d(place.UpX, place.UpY, 0));
        image.LayerId = layerId;
        image.ShowImage = true;
        if (fade is { } amount) image.Fade = (byte)amount;
        modelSpace.AppendEntity(image);
        transaction.AddNewlyCreatedDBObject(image, true);
        RasterImage.EnableReactors(true);
        image.AssociateRasterDef(definition);
        var order = (DrawOrderTable)transaction.GetObject(modelSpace.DrawOrderTableId, OpenMode.ForWrite);
        order.MoveToBottom([image.ObjectId]);
        var answer = Answer(place, pixels, before, image.Handle.ToString());
        answer["name"] = name;
        return answer;
      }
      finally
      {
        if (!handled) definition.Dispose();
      }
    }

    Dictionary<string, object?> Answer(ImagePlace place, Vector2d pixels, Extents3d? before, string? handle)
    {
      var box = place.Box();
      // An image a long way off the design is nearly always in another coordinate system or unit.
      var far = before is { } model && (box.MaxX < model.MinPoint.X || box.MinX > model.MaxPoint.X || box.MaxY < model.MinPoint.Y || box.MinY > model.MaxPoint.Y);
      return new Dictionary<string, object?>
      {
        ["attached"] = handle != null,
        ["dryRun"] = dryRun,
        ["handle"] = handle,
        ["image"] = Path.GetFileName(imagePath),
        ["worldFile"] = Path.GetFileName(worldPath),
        ["pixels"] = new[] { pixels.X, pixels.Y },
        ["window"] = new { minX = box.MinX, minY = box.MinY, maxX = box.MaxX, maxY = box.MaxY },
        ["width"] = place.Width,
        ["height"] = place.Height,
        ["rotationDegrees"] = Math.Round(place.RotationDegrees, 6),
        ["warning"] = far ? "The image doesn't touch anything already in model space: its world file may be in another coordinate system or in other units (coordinateFactor)." : null,
        ["note"] = handle == null ? null : "The drawing points to the picture file; it isn't copied into the drawing. The drawing isn't saved.",
      };
    }

    return dryRun
      ? CivilExecution.ReadAsync((_, _, database, transaction) => Run(database, transaction))
      : CivilExecution.WriteAsync((_, _, database, transaction) => Run(database, transaction));
  }

  /// <summary>The name, or the name with a number after it when the drawing already has an image by that name.</summary>
  private static string Unused(DBDictionary dictionary, string name)
  {
    var plain = string.Concat(name.Select(letter => "<>/\\\":;?*|,=`".Contains(letter) ? '-' : letter));
    var unused = plain;
    for (var number = 2; dictionary.Contains(unused); number++) unused = $"{plain} ({number})";
    return unused;
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", $"{message} Nothing was attached.");
}
