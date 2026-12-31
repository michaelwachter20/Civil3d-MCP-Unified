// GradingCreator.cs - makes a grading along a feature line, for civil3d_grading action=create (JSON-RPC createGrading).
// The API has no way to make one, so this runs Civil 3D's own Create Grading command with every answer given. Worked out
// live on 2027 (2026-12-31):
//   - the command only accepts a feature while the Grading Creation Tools toolbar is open (closed just before, the command
//     ends at once), and it grades with the criteria that were in the drawing's command settings when the toolbar opened.
//     So the criteria is set, the toolbar opened out of sight (WindowHider) and closed after the grading, and the setting
//     put back;
//   - the feature line can be handed over as the object, so nothing has to be on screen and nothing else can be picked;
//   - after a grading it asks for the next feature until Esc, which CommandAsync reports as eUserBreak: that is the
//     normal end here, and the grading stays. The command is then still at its prompt, though, and really ends with the
//     Esc queued after it;
//   - a side that already has a grading asks for a start point instead, and nothing is made;
//   - grading to a surface uses the toolbar's own target surface, without asking: with one surface that one, with several
//     the one it had before. Only a person can change it ("Set the target surface"; it stays after the toolbar closes). So the slope's end line is checked
//     against the surface asked for (it lies on it exactly), and a grading to another one is taken back.
// Runs in one command context inside an UNDO group, which a second one closes, through CivilExecution's host gate. What was
// made is read back.
using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices.Styles;
using Autodesk.Civil.Settings;
using FeatureLine = Autodesk.Civil.DatabaseServices.FeatureLine;

namespace Civil3DMcpPlugin;

/// <summary>Runs Create Grading for the AI and checks what came of it.</summary>
internal static class GradingCreator
{
  private const string Toolbar = "Grading Creation Tools";
  private const string GroupWindow = "Create Grading Group";

  /// <summary>What to grade to and how: one of the four targets, its value (none for a surface) and the slopes, as
  /// horizontal run to one of rise.</summary>
  private sealed record Request(GradingTargetType Target, double? Value, double Slope, double CutSlope, double FillSlope)
  {
    /// <summary>The answers to the command's prompts, in the order it asks.</summary>
    public IEnumerable<object> Answers()
    {
      static string Text(double number) => number.ToString("0.########", CultureInfo.InvariantCulture);
      if (Value is { } value) yield return Text(value);
      var slopes = Target is GradingTargetType.Distance or GradingTargetType.RelativeElevation ? new[] { Slope } : new[] { CutSlope, FillSlope };
      foreach (var slope in slopes)
      {
        yield return "_Slope";
        yield return Text(slope);
      }
    }
  }

  /// <summary>
  /// createGrading (changes the drawing): grades the whole <c>side</c> (left or right of the line's direction, or inside
  /// or outside a closed one) of feature line <c>featureLineName</c> (name or handle; it must be in a site) to
  /// <c>target</c>: distance, elevation or relative_elevation with its <c>value</c>, or surface. <c>slope</c> is the run
  /// to one of rise (2 = 2:1); for a distance a minus sign grades down. <c>cutSlope</c> and <c>fillSlope</c> replace it
  /// for an elevation or a surface. <c>replaceHandle</c> is a grading to take away first, to change it: Civil 3D has no
  /// call that edits one, and when the new one fails the old one is put back. <c>surfaceName</c> is the surface to grade to. <c>criteriaName</c> picks one of several criteria for that target. Returns the
  /// grading's handle and extents and its outer line with elevations. CIVIL3D.INVALID_INPUT for what can't work,
  /// CIVIL3D.CONFLICT when the user's Grading Creation Tools toolbar is open, CIVIL3D.COMMAND_FAILED when Civil 3D made
  /// nothing.
  /// </summary>
  public static async Task<object?> CreateAsync(JsonObject? parameters)
  {
    var lineName = PluginRuntime.GetRequiredString(parameters, "featureLineName");
    var side = PluginRuntime.GetRequiredString(parameters, "side").Trim().ToLowerInvariant();
    var criteriaName = PluginRuntime.GetOptionalString(parameters, "criteriaName");
    var replaceHandle = PluginRuntime.GetOptionalString(parameters, "replaceHandle");
    var request = Read(
      PluginRuntime.GetRequiredString(parameters, "target"), PluginRuntime.GetOptionalDouble(parameters, "value"),
      PluginRuntime.GetOptionalDouble(parameters, "slope"), PluginRuntime.GetOptionalDouble(parameters, "cutSlope"), PluginRuntime.GetOptionalDouble(parameters, "fillSlope"));
    var surfaceName = PluginRuntime.GetOptionalString(parameters, "surfaceName");
    if (request.Target == GradingTargetType.Surface == string.IsNullOrWhiteSpace(surfaceName))
      throw Invalid("Give surfaceName, the surface to grade to, with target=surface and only then.");

    await AiPermissions.RequireDrawingWriteAsync();
    Document? inGroup = null; // the drawing whose undo group is open
    string? wrongSurface = null; // why the grading is taken back
    var gradingId = ObjectId.Null;
    Dictionary<string, object?>? replaced = null; // the old grading, once it is erased
    JsonRpcDispatchException? notReplaced = null; // why there is no new one in its place, so the old one is put back

    async Task<Dictionary<string, object?>> MakeAsync()
    {
      // Again once it starts: the user may have lowered the level while it waited.
      AiPermissions.RequireDrawingWrite();
      var (document, civilDoc) = CivilExecution.GetVerifiedActiveDocuments();
      var database = document.Database;
      using var documentLock = document.LockDocument();
      if (WindowHider.IsOpen(Toolbar))
        throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"The user's {Toolbar} toolbar is open, and it keeps its own criteria. Ask them to close it, then try again. Nothing was changed.");

      ObjectId lineId;
      Point3d sidePoint;
      (string Set, string Name) criteria;
      HashSet<ObjectId> before;
      var oldId = ObjectId.Null;
      using (var reading = database.TransactionManager.StartOpenCloseTransaction())
      {
        var line = GradingCommands.FindFeatureLineByName(civilDoc, reading, lineName, database) as FeatureLine
          ?? throw GradingCommands.FeatureLineNotFound(reading, lineName, database);
        if (line.SiteId.IsNull)
          throw Invalid($"Feature line '{lineName}' is in no site, and Civil 3D grades only from one in a site. Make it with feature_line_create and a site, or ask the user to move it (Move to Site). Nothing was changed.");
        lineId = line.ObjectId;
        sidePoint = SidePoint(line, lineName, side);
        if (surfaceName != null) CivilObjectUtils.FindSurfaceByName(civilDoc, reading, surfaceName, OpenMode.ForRead); // throws when there is none
        criteria = FindCriteria(civilDoc, reading, request.Target, criteriaName);
        before = GradingObjects(database, reading);
        if (replaceHandle != null) oldId = Find(database, reading, replaceHandle).ObjectId;
      }

      var settings = civilDoc.Settings.GetSettings<SettingsCmdGradingTools>().GradingLayoutTools;
      var (setBefore, criteriaBefore) = (settings.GradingCriteriaSet.Value, settings.Criteria.Value);
      var linesBefore = CommandLineMonitor.LastLines(60);
      if (await ScriptEngine.TryRunUndoAsync(document, "_BEGIN")) inGroup = document;
      else if (!oldId.IsNull) throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", "Undo is turned off in this drawing, so the old grading couldn't be put back if the new one failed. Nothing was changed.");
      if (!oldId.IsNull) replaced = Erase(database, oldId);
      int newGroups;
      string? stopped = null;
      try
      {
        using var presser = DialogButtonPresser.Start(GroupWindow, "OK", 1);
        using var toolbar = new WindowHider(Toolbar);
        Change(database, () => (settings.GradingCriteriaSet.Value, settings.Criteria.Value) = criteria);
        await document.Editor.CommandAsync("AeccGradingTools");

        var toUcs = document.Editor.CurrentUserCoordinateSystem.Inverse();
        var answers = new List<object> { "AeccCreateGrading", lineId, sidePoint.TransformBy(toUcs), "_Yes" };
        answers.AddRange(request.Answers());
        answers.Add("\u001b");
        try
        {
          await document.Editor.CommandAsync(answers.ToArray());
        }
        catch (Autodesk.AutoCAD.Runtime.Exception exception)
        {
          // The Esc that ends the command arrives here too; what was made says whether it worked.
          if (exception.ErrorStatus != Autodesk.AutoCAD.Runtime.ErrorStatus.UserBreak) stopped = exception.Message;
        }
        finally
        {
          toolbar.CloseOpened();
        }

        newGroups = presser.Pressed;
      }
      finally
      {
        try { Change(database, () => (settings.GradingCriteriaSet.Value, settings.Criteria.Value) = (setBefore, criteriaBefore)); }
        catch (System.Exception exception) { PluginLog.Warn("Grading", $"The criteria setting couldn't be put back: {exception.Message}"); }
        // The command is still at its prompt here, and would take the UNDO End as an answer (seen live 2026-12-31: the
        // undo group stayed open, so the user's next Ctrl+Z would have taken back too much). So Esc now, UNDO End after.
        if (ScriptCommands.StillRunningCommands().Count > 0) document.SendStringToExecute("\x03\x03", true, false, false);
      }

      using var transaction = database.TransactionManager.StartOpenCloseTransaction();
      var made = GradingObjects(database, transaction).Except(before)
        .Select(id => transaction.GetObject(id, OpenMode.ForRead)).ToList();
      if (made.Find(one => one is Autodesk.Civil.DatabaseServices.Grading) is not Entity grading)
        throw Nothing(request.Target, side, stopped, CommandLineText.New(linesBefore, CommandLineMonitor.LastLines(60)));

      // The line the slope ends on is the longest of the new ones; an open line's grading also has one at each end.
      var outer = made.OfType<FeatureLine>().OrderByDescending(line => line.Length2D).FirstOrDefault();
      gradingId = grading.ObjectId;
      if (surfaceName != null) wrongSurface = WrongSurface(civilDoc, transaction, outer, surfaceName);
      return new Dictionary<string, object?>
      {
        ["created"] = true,
        ["featureLine"] = lineName,
        ["side"] = side,
        ["criteria"] = criteria.Name,
        ["surface"] = surfaceName,
        ["handle"] = CivilObjectUtils.GetHandle(grading),
        ["layer"] = grading.Layer,
        ["extents"] = Describe(grading)["extents"],
        ["outerLine"] = outer == null ? null : new Dictionary<string, object?>
        {
          ["handle"] = CivilObjectUtils.GetHandle(outer), ["minElevation"] = outer.MinElevation, ["maxElevation"] = outer.MaxElevation, ["length"] = outer.Length2D,
        },
        ["replaced"] = replaced,
        ["newGroup"] = newGroups > 0,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = (newGroups > 0 ? "The site had no grading group, so Civil 3D made one with its own default name and settings. " : string.Empty)
          + "Check outerLine's elevations. A surface from the grading is made in the group's own properties (Grading Group Properties), by the user.",
      };
    }

    var putBack = false;
    var answer = await CivilExecution.ExecuteInCommandContextAsync(async () =>
    {
      try
      {
        return await MakeAsync();
      }
      catch (System.Exception exception) when (replaced != null)
      {
        notReplaced = exception as JsonRpcDispatchException ?? new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"The new grading failed: {exception.Message}");
        return new Dictionary<string, object?>();
      }
    }, async () =>
    {
      if (inGroup is not { } document || !await ScriptEngine.TryRunUndoAsync(document, "_END")) return;
      inGroup = null;
      if (wrongSurface != null || notReplaced != null) putBack = await ScriptEngine.TryRunUndoAsync(document, "1");
    });

    if (notReplaced != null)
    {
      throw new JsonRpcDispatchException(notReplaced.Code, notReplaced.Message
        + (putBack ? " The old grading was put back." : " The old grading is gone and couldn't be put back: ask the user to undo it (Ctrl+Z)."));
    }

    if (wrongSurface != null)
    {
      throw gradingId.IsErased
        ? new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"{wrongSurface} The grading was taken back{(replaced != null ? " and the old one put back" : string.Empty)}.")
        : new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"{wrongSurface} The grading (handle {gradingId.Handle}) couldn't be taken back: ask the user to undo it (Ctrl+Z).");
    }

    if (inGroup != null) answer["undoGroupOpen"] = "The undo group around this grading couldn't be closed: ask the user to type UNDO, then End, or their next Ctrl+Z takes back more than one step.";
    return answer;
  }

  /// <summary>Why the slope's end line shows that Civil 3D graded to another surface than <paramref name="wanted"/>, or null
  /// when it lies on that one.</summary>
  private static string? WrongSurface(CivilDocument civilDoc, Transaction transaction, FeatureLine? outer, string wanted)
  {
    if (outer == null || LiesOn(outer, CivilObjectUtils.FindSurfaceByName(civilDoc, transaction, wanted, OpenMode.ForRead))) return null;
    var reached = civilDoc.GetSurfaceIds().Cast<ObjectId>()
      .Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<Autodesk.Civil.DatabaseServices.Surface>()
      .FirstOrDefault(surface => LiesOn(outer, surface));
    return $"Civil 3D graded to {(reached != null ? $"surface '{reached.Name}'" : "something else")}, not to '{wanted}': its Grading Creation Tools have another target surface, and only a person can change that. " +
      $"Ask the user to open them (Home tab, Grading), press 'Set the target surface', choose '{wanted}', press OK and close the toolbar. Then try again.";
  }

  /// <summary>Whether every point of the line is on the surface; points beside it are left out, unless they all are.</summary>
  private static bool LiesOn(FeatureLine line, Autodesk.Civil.DatabaseServices.Surface surface)
  {
    var checkedPoints = 0;
    foreach (Point3d point in line.GetPoints(FeatureLinePointType.AllPoints))
    {
      double elevation;
      try { elevation = surface.FindElevationAtXY(point.X, point.Y); }
      catch (System.Exception) { continue; } // beside the surface
      if (Math.Abs(elevation - point.Z) > 0.01) return false;
      checkedPoints++;
    }

    return checkedPoints > 0;
  }

  /// <summary>How many gradings the drawing has. Civil 3D also keeps a grading object for the plain area inside every closed
  /// feature line of a site, which has one face outline; a grading along a line has more (seen live 2026-12-31: the count
  /// said 11 with 5 gradings).</summary>
  internal static int Count(Database database, Transaction transaction)
  {
    return GradingObjects(database, transaction).Count(id => transaction.GetObject(id, OpenMode.ForRead) is Autodesk.Civil.DatabaseServices.Grading grading && IsAlongALine(grading));
  }

  private static bool IsAlongALine(Autodesk.Civil.DatabaseServices.Grading grading)
  {
    using var parts = new DBObjectCollection();
    try { grading.Explode(parts); }
    catch (Autodesk.AutoCAD.Runtime.Exception) { return true; } // can't be looked into: counted, as before
    foreach (DBObject part in parts) part.Dispose();
    return parts.Count > 1;
  }

  /// <summary>
  /// listGradings (read only): every grading along a feature line in model space, with its handle, layer and extents
  /// (the plain area inside a closed feature line isn't one). The API gives nothing else about a grading.
  /// </summary>
  public static Task<object?> ListAsync() => CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
  {
    var gradings = GradingObjects(database, transaction).Select(id => transaction.GetObject(id, OpenMode.ForRead))
      .OfType<Autodesk.Civil.DatabaseServices.Grading>().Where(IsAlongALine).Select(Describe).ToList();
    return new Dictionary<string, object?>
    {
      ["count"] = gradings.Count,
      ["gradings"] = gradings,
      ["units"] = CivilObjectUtils.LinearUnits(database),
      ["note"] = "Civil 3D's API gives a grading's place and elevations, not its feature line, slope or target: match it by its extents. To change one, use create on the same feature line and side with replaceHandle.",
    };
  });

  /// <summary>
  /// deleteGrading (one undo step): erases the grading <c>handle</c> (from listGradings) with the lines Civil 3D made for
  /// it. The feature line it was made from stays. CIVIL3D.OBJECT_NOT_FOUND when no grading has that handle.
  /// </summary>
  public static async Task<object?> DeleteAsync(JsonObject? parameters)
  {
    var handle = PluginRuntime.GetRequiredString(parameters, "handle");
    return await CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var grading = Find(database, transaction, handle);
      var before = GradingObjects(database, transaction);
      var was = Describe(grading);
      CivilObjectUtils.RequireEditable((Entity)grading, transaction);
      ((Entity)transaction.GetObject(grading.ObjectId, OpenMode.ForWrite)).Erase();
      return new Dictionary<string, object?>
      {
        ["deleted"] = was,
        ["linesRemoved"] = before.Count(id => id.IsErased) - 1,
        ["units"] = CivilObjectUtils.LinearUnits(database),
        ["note"] = "The feature line the grading was made from is still there. A surface made from its grading group updates by itself only when that is on.",
      };
    });
  }

  /// <summary>Erases a grading in a transaction of its own and says what it was.</summary>
  private static Dictionary<string, object?> Erase(Database database, ObjectId id)
  {
    using var transaction = database.TransactionManager.StartTransaction();
    var grading = (Entity)transaction.GetObject(id, OpenMode.ForWrite);
    CivilObjectUtils.RequireEditable(grading, transaction);
    var was = Describe(grading);
    grading.Erase();
    transaction.Commit();
    return was;
  }

  /// <summary>The grading with a handle, or CIVIL3D.OBJECT_NOT_FOUND.</summary>
  private static Autodesk.Civil.DatabaseServices.Grading Find(Database database, Transaction transaction, string handle)
  {
    var gradings = GradingObjects(database, transaction).Select(id => transaction.GetObject(id, OpenMode.ForRead))
      .OfType<Autodesk.Civil.DatabaseServices.Grading>().Where(IsAlongALine).ToList();
    return gradings.Find(one => string.Equals(CivilObjectUtils.GetHandle(one), handle.Trim(), StringComparison.OrdinalIgnoreCase))
      ?? throw LookupUtils.NotFound("Grading with handle", handle, gradings.Select(one => CivilObjectUtils.GetHandle(one)));
  }

  private static Dictionary<string, object?> Describe(Entity grading) => new()
  {
    ["handle"] = CivilObjectUtils.GetHandle(grading),
    ["layer"] = grading.Layer,
    ["extents"] = grading.Bounds is { } box ? new Dictionary<string, object?>
    {
      ["minX"] = box.MinPoint.X, ["minY"] = box.MinPoint.Y, ["minElevation"] = box.MinPoint.Z,
      ["maxX"] = box.MaxPoint.X, ["maxY"] = box.MaxPoint.Y, ["maxElevation"] = box.MaxPoint.Z,
    } : null,
  };

  /// <summary>Every grading and feature line in model space.</summary>
  private static HashSet<ObjectId> GradingObjects(Database database, Transaction transaction)
  {
    var gradingClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Autodesk.Civil.DatabaseServices.Grading));
    var lineClass = Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(FeatureLine));
    var modelSpace = (BlockTableRecord)transaction.GetObject(CivilObjectUtils.GetModelSpaceBlockId(database, transaction), OpenMode.ForRead);
    return modelSpace.Cast<ObjectId>().Where(id => id.ObjectClass.IsDerivedFrom(gradingClass) || id.ObjectClass.IsDerivedFrom(lineClass)).ToHashSet();
  }

  private static void Change(Database database, Action change)
  {
    using var transaction = database.TransactionManager.StartTransaction();
    change();
    transaction.Commit();
  }

  private static Request Read(string target, double? value, double? slope, double? cutSlope, double? fillSlope)
  {
    foreach (var (number, name) in new[] { (slope, "slope"), (cutSlope, "cutSlope"), (fillSlope, "fillSlope") })
    {
      if (number is { } given && (!double.IsFinite(given) || Math.Abs(given) < 1e-6)) throw Invalid($"{name} is the run to one of rise, like 2 for 2:1; it can't be {given}.");
    }

    double Slope(double? own, string name) => own ?? slope ?? throw Invalid($"Give {name}: the run to one of rise, like 2 for 2:1.");
    double Needed(string what) => value is { } given && double.IsFinite(given) ? given : throw Invalid($"Give value: {what}, in drawing units.");
    double Upright(double given, string name) => given > 0 ? given : throw Invalid($"{name} must be above 0 here: whether it goes up or down follows from the target.");
    switch (target.Trim().ToLowerInvariant())
    {
      case "distance":
        var distance = Needed("how far out to grade");
        if (distance <= 0) throw Invalid("value must be above 0 for a distance; a minus sign on slope grades down.");
        return new Request(GradingTargetType.Distance, distance, Slope(null, "slope"), 0, 0);
      case "relative_elevation":
        var difference = Needed("how far above (or, with a minus sign, below) the line to grade");
        if (Math.Abs(difference) < 1e-6) throw Invalid("value can't be 0 for a relative elevation.");
        return new Request(GradingTargetType.RelativeElevation, difference, Upright(Slope(null, "slope"), "slope"), 0, 0);
      case "elevation":
        return new Request(GradingTargetType.Elevation, Needed("the elevation to grade to"), 0, Upright(Slope(cutSlope, "cutSlope or slope"), "cutSlope"), Upright(Slope(fillSlope, "fillSlope or slope"), "fillSlope"));
      case "surface":
        if (value.HasValue) throw Invalid("A grading to a surface takes no value.");
        return new Request(GradingTargetType.Surface, null, 0, Upright(Slope(cutSlope, "cutSlope or slope"), "cutSlope"), Upright(Slope(fillSlope, "fillSlope or slope"), "fillSlope"));
      default:
        throw Invalid("target must be distance, elevation, relative_elevation or surface.");
    }
  }

  /// <summary>A point just off the middle of the line's longest piece, on the side asked for.</summary>
  private static Point3d SidePoint(FeatureLine line, string name, string side)
  {
    if (side is not ("left" or "right" or "inside" or "outside")) throw Invalid("side must be left, right, inside or outside.");
    var last = (int)Math.Round(line.EndParam);
    var longest = Enumerable.Range(0, last).MaxBy(at => line.GetDistanceAtParameter(at + 1) - line.GetDistanceAtParameter(at));
    var length = line.GetDistanceAtParameter(longest + 1) - line.GetDistanceAtParameter(longest);
    var middle = line.GetPointAtParameter(longest + 0.5);
    var along = line.GetFirstDerivative(longest + 0.5);
    if (Math.Sqrt(along.X * along.X + along.Y * along.Y) < 1e-9) throw Invalid($"Feature line '{name}' has no length to grade from.");
    var left = side == "left";
    if (side is "inside" or "outside")
    {
      if (!line.Closed) throw Invalid($"Feature line '{name}' isn't closed, so it has no {side}: use left or right.");
      // Counterclockwise (a positive area) has its inside on the left.
      double area = 0;
      var points = Enumerable.Range(0, last * 2).Select(at => line.GetPointAtParameter(at / 2.0)).ToList();
      for (var at = 0; at < points.Count; at++)
      {
        var (one, next) = (points[at], points[(at + 1) % points.Count]);
        area += (one.X - middle.X) * (next.Y - middle.Y) - (next.X - middle.X) * (one.Y - middle.Y);
      }

      left = area > 0 == (side == "inside");
    }

    var across = new Vector3d(-along.Y, along.X, 0).GetNormal() * (length * 0.01 * (left ? 1 : -1));
    return new Point3d(middle.X + across.X, middle.Y + across.Y, 0);
  }

  /// <summary>The criteria to grade with: the named one, else the first that asks for everything this grading gives. One
  /// that has a value locked doesn't ask for it, so the answers would go to the wrong prompts.</summary>
  private static (string Set, string Name) FindCriteria(CivilDocument civilDoc, Transaction transaction, GradingTargetType target, string? wanted)
  {
    var all = new List<(string Set, GradingCriteria Criteria)>();
    foreach (ObjectId setId in civilDoc.Styles.GradingCriteriaSets)
    {
      var set = CivilObjectUtils.GetRequiredObject<GradingCriteriaSet>(transaction, setId, OpenMode.ForRead);
      foreach (ObjectId id in set.GradingCriteriaIds()) all.Add((set.Name, CivilObjectUtils.GetRequiredObject<GradingCriteria>(transaction, id, OpenMode.ForRead)));
    }

    if (!string.IsNullOrWhiteSpace(wanted))
    {
      var named = all.Where(one => string.Equals(one.Criteria.Name, wanted.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
      if (named.Count == 0) throw LookupUtils.NotFound("Grading criteria", wanted, all.Select(one => one.Criteria.Name).ToList());
      if (named.Find(one => one.Criteria.Target == target) is not { Criteria: not null } fits) throw Invalid($"Criteria '{wanted}' grades to {named[0].Criteria.Target}, not to {target}.");
      return Asks(fits.Criteria, target) is { } why ? throw Invalid($"Criteria '{wanted}' can't be used here: {why}. Nothing was changed.") : (fits.Set, fits.Criteria.Name);
    }

    if (all.Find(one => one.Criteria.Target == target && Asks(one.Criteria, target) == null) is { Criteria: not null } first) return (first.Set, first.Criteria.Name);
    throw Invalid($"The drawing has no grading criteria that grades to {target} with nothing locked. The user can make one in Toolspace, Settings, Grading, Grading Criteria Sets. Nothing was changed.");
  }

  /// <summary>Why this criteria doesn't ask for the values the tool gives, or null when it does.</summary>
  private static string? Asks(GradingCriteria criteria, GradingTargetType target)
  {
    var (projects, locked) = target switch
    {
      GradingTargetType.Distance => (criteria.DistanceProjectionType == GradingDistanceProjectionType.Slope,
        criteria.Distance.Locked || criteria.SlopeFormatType.Locked || criteria.Slope.Locked),
      GradingTargetType.RelativeElevation => (criteria.RelativeElevationProjectionType == GradingRelativeElevationProjectionType.Slope,
        criteria.RelativeElevation.Locked || criteria.SlopeFormatType.Locked || criteria.Slope.Locked),
      GradingTargetType.Elevation => (criteria.ElevationProjectionType == GradingElevationProjectionType.CutFillSlope,
        criteria.Elevation.Locked || CutFillLocked(criteria)),
      _ => (criteria.SurfaceProjectionType == GradingSurfaceProjectionType.CutFillSlope, CutFillLocked(criteria)),
    };
    return !projects ? "it isn't projected by slope" : locked ? "it has locked values" : null;
  }

  private static bool CutFillLocked(GradingCriteria criteria) =>
    criteria.CutSlopeFormatType.Locked || criteria.CutSlope.Locked || criteria.FillSlopeFormatType.Locked || criteria.FillSlope.Locked;

  /// <summary>The error when Civil 3D made no grading, with the likely reason first.</summary>
  private static JsonRpcDispatchException Nothing(GradingTargetType target, string side, string? stopped, IReadOnlyList<string> printed)
  {
    var why = printed.Any(line => line.Contains("Select the start point", StringComparison.OrdinalIgnoreCase))
      ? $"The {side} side of this line already has a grading. To change it, give its handle (action=list) as replaceHandle."
      : target == GradingTargetType.Surface
        ? "The slope may not reach the surface. Or Civil 3D has no target surface chosen, and only a person can do that: ask the user to open Create Grading Tools (Home tab, Grading), press 'Set the target surface', choose it, press OK and close the toolbar. Then try again."
        : $"Civil 3D made no grading{(stopped != null ? $" ({stopped})" : string.Empty)}. The slopes may not reach the target, or the line crosses another one.";
    return new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED",
      $"No grading was made. {why}{(printed.Count > 0 ? $" Civil 3D said: {string.Join(" | ", printed.TakeLast(6))}" : string.Empty)}");
  }

  private static JsonRpcDispatchException Invalid(string message) => new("CIVIL3D.INVALID_INPUT", message);
}
