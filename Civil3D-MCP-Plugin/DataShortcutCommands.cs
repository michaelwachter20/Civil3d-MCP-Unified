// Data shortcuts: list, publish, reference (by published name or by source drawing path), synchronize, promote.
// JSON-RPC methods (CommandDispatcher): listDataShortcuts, createDataShortcut, referenceDataShortcut,
// createDataShortcutReference, syncDataShortcuts, promoteDataShortcut. Called by src/tools/domains/projectDomain.ts
// (civil3d_project) and reused by WorkflowCommands' data shortcut workflows.
// listDataShortcuts is a CivilExecution.ReadAsync; it reloads the current shortcut project to read what is published
// and puts the working folder and project back as they were. Publish and reference are CivilExecution.WriteAsync (one
// undo step); publishing writes Civil 3D's shortcut files into the project folder through DataShortcutManager. Sync
// runs SynchronizeReferences inside the host gate (CivilExecution.ExecuteInCommandContextAsync + Editor.CommandAsync)
// and waits for it. Source drawing paths go through FileBoundary.ResolveReferencePath.
// Reference-state properties that differ between releases are read late-bound through CivilObjectUtils.
using System.Collections;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;
using AcDbObject = Autodesk.AutoCAD.DatabaseServices.DBObject;
using CivilSurface = Autodesk.Civil.DatabaseServices.Surface;
using Shortcuts = Autodesk.Civil.DataShortcuts.DataShortcuts;

namespace Civil3DMcpPlugin;

/// <summary>
/// Plugin methods behind civil3d_project (data shortcuts; src/tools/domains/projectDomain.ts) and the data shortcut
/// workflows. Publishing and referencing go through Civil 3D's DataShortcutManager, so they finish here with no window:
/// a drawing's objects are selected and saved into the current project, and a published item becomes a reference with
/// CreateReference. Sync runs the SynchronizeReferences command and waits for it. Promote runs PromoteReference for one object
/// and checks it ("unsupported" for corridors, which Civil 3D can't promote).
/// </summary>
public static class DataShortcutCommands
{
  /// <summary>Surfaces, alignments and other shortcut-able objects split into incoming references (data shortcuts
  /// already in this drawing) and exportable objects (this drawing's own, which could be published), plus the working
  /// folder, current project and what that project has published. listDataShortcuts; no parameters. Doesn't change
  /// the drawing. Reading the published items loads the current project (the same working folder and project are
  /// set again), and the working folder and project are checked and put back afterwards (RestoreProject), so the
  /// list leaves the Data Shortcuts setup as it was.</summary>
  public static Task<object?> ListDataShortcutsAsync()
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var incoming = new List<Dictionary<string, object?>>();
      var exportable = new List<Dictionary<string, object?>>();

      foreach (ObjectId objectId in civilDoc.GetSurfaceIds())
      {
        var surface = CivilObjectUtils.GetRequiredObject<CivilSurface>(transaction, objectId, OpenMode.ForRead);
        RegisterShortcutCandidate(surface, "surface", incoming, exportable);
      }

      foreach (ObjectId objectId in civilDoc.GetAlignmentIds())
      {
        var alignment = CivilObjectUtils.GetRequiredObject<Alignment>(transaction, objectId, OpenMode.ForRead);
        RegisterShortcutCandidate(alignment, "alignment", incoming, exportable);

        foreach (ObjectId profileId in alignment.GetProfileIds())
        {
          var profile = CivilObjectUtils.GetRequiredObject<Profile>(transaction, profileId, OpenMode.ForRead);
          RegisterShortcutCandidate(profile, "profile", incoming, exportable);
        }
      }

      foreach (var objectId in GetPipeNetworkIds(civilDoc))
      {
        var network = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, objectId, OpenMode.ForRead);
        RegisterShortcutCandidate(network, "pipe_network", incoming, exportable);
      }

      foreach (var objectId in GetPressureNetworkIds(civilDoc))
      {
        var network = CivilObjectUtils.GetRequiredObject<AcDbObject>(transaction, objectId, OpenMode.ForRead);
        RegisterShortcutCandidate(network, "pressure_network", incoming, exportable);
      }

      foreach (ObjectId objectId in civilDoc.CorridorCollection)
      {
        var corridor = CivilObjectUtils.GetRequiredObject<Corridor>(transaction, objectId, OpenMode.ForRead);
        RegisterShortcutCandidate(corridor, "corridor", incoming, exportable);
      }

      var workingFolder = Shortcuts.GetWorkingFolder();
      var (current, _) = Projects();
      List<Dictionary<string, object?>> published;
      try
      {
        published = PublishedItems();
      }
      finally
      {
        RestoreProject(workingFolder, current);
      }

      // Whether each of the drawing's own objects is published: by name and kind in the current project's list (a
      // published surface EG doesn't make a profile EG published). It was read from property names Civil 3D 2027 doesn't have, so always false (ADN
      // review and plugin audit 2026-12-10).
      foreach (var item in exportable)
      {
        item["isExported"] = published.Any(entry =>
          string.Equals((string?)entry["name"], (string?)item["objectName"], StringComparison.OrdinalIgnoreCase)
          && IsType(entry["type"] ?? string.Empty, (string)item["objectType"]!));
      }

      return new Dictionary<string, object?>
      {
        ["incoming"] = incoming,
        ["exportable"] = exportable,
        ["workingFolder"] = workingFolder,
        ["currentProject"] = current,
        ["published"] = published,
      };
    });
  }

  /// <summary>
  /// Puts the shortcut working folder and current project back to <paramref name="workingFolder"/> /
  /// <paramref name="current"/> when they differ now, so a list (or a publish or reference that failed) leaves the user's Data Shortcuts setup as it found it.
  /// (Loading the project to read what it has published sets the same values again; this only acts if Civil 3D moved
  /// them.) Best effort: a failure here is logged, not thrown over the list's answer.
  /// </summary>
  private static void RestoreProject(string workingFolder, string current)
  {
    try
    {
      if (!string.Equals(Shortcuts.GetWorkingFolder(), workingFolder, StringComparison.OrdinalIgnoreCase))
      {
        Shortcuts.SetWorkingFolder(workingFolder);
      }

      if (current.Length > 0 && !string.Equals(Projects().Current, current, StringComparison.OrdinalIgnoreCase))
      {
        Shortcuts.SetCurrentProjectFolder(current);
      }
    }
    catch (Exception exception)
    {
      PluginLog.Warn("DataShortcuts", $"Couldn't put the shortcut working folder/project back: {exception.Message}");
    }
  }

  /// <summary>
  /// Runs <paramref name="action"/> and, when it throws, puts the shortcut working folder and current project back as
  /// they were before it (<see cref="RestoreProject"/>). 2026-12-03 review: a publish or reference that failed after
  /// switching to <c>projectFolder</c> left the user's Data Shortcuts pointing at that project.
  /// </summary>
  private static T WithProjectRestoredOnFailure<T>(Func<T> action)
  {
    var workingFolder = Shortcuts.GetWorkingFolder();
    var (current, _) = Projects();
    try
    {
      return action();
    }
    catch
    {
      RestoreProject(workingFolder, current);
      throw;
    }
  }

  /// <summary>The current shortcut project, and the working folder's other ones.</summary>
  private static (string Current, List<string> Others) Projects()
  {
    string current = string.Empty;
    var others = new List<string>();
    Shortcuts.GetAllProjectFolders(ref current, ref others);
    return (current ?? string.Empty, others ?? new List<string>());
  }

  /// <summary>
  /// Makes a project current: <paramref name="project"/> is a name in the working folder, or a full path, which also
  /// moves the working folder to the project's parent. <paramref name="create"/> makes one that isn't there.
  /// Without <paramref name="create"/>, an unknown project is CIVIL3D.OBJECT_NOT_FOUND listing the ones there are.
  /// A path goes through FileBoundary.ResolveDirectory first (export roots when <paramref name="create"/>, since
  /// publishing writes there; import roots otherwise). Callers put the user's folder and project back with
  /// <see cref="RestoreProject"/> when the request then fails.
  /// </summary>
  private static void UseProject(string? project, bool create)
  {
    if (string.IsNullOrWhiteSpace(project))
    {
      return;
    }

    var name = project.Trim().TrimEnd('\\', '/');
    if (Path.IsPathRooted(name))
    {
      // 2026-12-03 review: the path skipped FileBoundary, so a publish could write shortcut files anywhere.
      var folder = FileBoundary.ResolveDirectory(name, forWriting: create);
      var parent = Path.GetDirectoryName(folder);
      if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(Path.GetFileName(folder)))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{folder}' isn't a project folder inside a working folder; give the project's own folder.");
      }

      // Civil 3D makes the project's folder but not the one it is in, and only says "The specified path does not exists".
      if (!Directory.Exists(parent))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"The working folder '{parent}' doesn't exist: make it first, or give a project in a folder that does.");
      }

      Shortcuts.SetWorkingFolder(parent);
      name = Path.GetFileName(folder);
    }

    var (current, others) = Projects();
    if (string.Equals(current, name, StringComparison.OrdinalIgnoreCase))
    {
      return;
    }

    if (others.Contains(name, StringComparer.OrdinalIgnoreCase))
    {
      Shortcuts.SetCurrentProjectFolder(name);
    }
    else if (create)
    {
      Shortcuts.CreateProjectFolder(name, string.Empty, true);
    }
    else
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
        $"No shortcut project '{name}' in '{Shortcuts.GetWorkingFolder()}'. It has: {string.Join(", ", others.Prepend(current).Where(item => item.Length > 0))}.");
    }
  }

  /// <summary>Refuses when no project is current (CIVIL3D.INVALID_INPUT), otherwise loads it. Civil 3D's own commands
  /// answer a missing project with a window that stops every request.</summary>
  /// <param name="nameOne">How the caller's action takes a project, when it has no <c>projectFolder</c> itself.</param>
  internal static void RequireShortcutFolder(string? nameOne = null)
  {
    var (current, others) = Projects();
    if (current.Length > 0)
    {
      LoadProject(current);
      return;
    }

    throw NoCurrentProject(others, nameOne);
  }

  /// <summary>
  /// The dry-run form of <see cref="RequireShortcutFolder"/>: on the main thread through the host gate (ReadAsync), it
  /// only checks that a shortcut project is current and changes nothing (no project is loaded). Returns workingFolder
  /// and currentProject; CIVIL3D.INVALID_INPUT as RequireShortcutFolder when none is current. With
  /// <paramref name="projectFolder"/> it checks that project instead (a path through FileBoundary.ResolveDirectory, as a
  /// publish would take it) and answers <c>project</c> and <c>projectExists</c> (a missing one would be made).
  /// </summary>
  internal static Task<object?> CheckShortcutFolderAsync(string? projectFolder = null)
  {
    return CivilExecution.ReadAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      var (current, others) = Projects();

      // 2026-12-03 review: a dry run with projectFolder checked the current project instead of the one the publish
      // would use. That one is checked now, as UseProject would take it, without switching to it or making it.
      if (!string.IsNullOrWhiteSpace(projectFolder))
      {
        var name = projectFolder.Trim().TrimEnd('\\', '/');
        var workingFolder = Shortcuts.GetWorkingFolder();
        bool exists;
        if (Path.IsPathRooted(name))
        {
          var folder = FileBoundary.ResolveDirectory(name, forWriting: true);
          workingFolder = Path.GetDirectoryName(folder) ?? workingFolder;
          name = Path.GetFileName(folder);
          exists = Directory.Exists(folder);
        }
        else
        {
          exists = string.Equals(current, name, StringComparison.OrdinalIgnoreCase) || others.Contains(name, StringComparer.OrdinalIgnoreCase);
        }

        return new Dictionary<string, object?>
        {
          ["workingFolder"] = workingFolder,
          ["currentProject"] = current,
          ["project"] = name,
          ["projectExists"] = exists,
          ["note"] = exists ? null : $"Project '{name}' isn't there yet: publishing would make it in '{workingFolder}'.",
        };
      }

      if (current.Length == 0)
      {
        throw NoCurrentProject(others);
      }

      return new Dictionary<string, object?>
      {
        ["workingFolder"] = Shortcuts.GetWorkingFolder(),
        ["currentProject"] = current,
      };
    });
  }

  /// <summary>CIVIL3D.INVALID_INPUT for no current shortcut project, naming the working folder's projects.</summary>
  private static JsonRpcDispatchException NoCurrentProject(List<string> others, string? nameOne = null)
  {
    var choices = others.Count > 0 ? $" Its projects are: {string.Join(", ", others)}." : string.Empty;
    return new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
      $"Nothing was started: no shortcut project is current in '{Shortcuts.GetWorkingFolder()}'.{choices} {nameOne ?? "Name one with projectFolder; publishing makes it if it's new."}");
  }

  /// <summary>
  /// Civil 3D remembers the project across sessions but doesn't load it after a start: the manager then sees nothing,
  /// and publishing fails with "Unknown error". Setting the project doesn't load it; setting the working folder does.
  /// </summary>
  private static void LoadProject(string current)
  {
    Shortcuts.SetWorkingFolder(Shortcuts.GetWorkingFolder());
    Shortcuts.SetCurrentProjectFolder(current);
  }

  /// <summary>What the current project has published. The manager throws when it has nothing yet, rather than giving 0.</summary>
  private static List<Dictionary<string, object?>> PublishedItems()
  {
    var (current, _) = Projects();
    var items = new List<Dictionary<string, object?>>();
    if (current.Length == 0)
    {
      return items;
    }

    LoadProject(current);
    var valid = false;
    var manager = Shortcuts.CreateDataShortcutManager(ref valid);
    try
    {
      for (var index = 0; index < PublishedCount(manager); index++)
      {
        var item = manager.GetPublishedItemAt(index);
        items.Add(new Dictionary<string, object?> { ["name"] = item.Name, ["type"] = item.DSEntityType.ToString(), ["broken"] = item.IsBroken });
      }
    }
    finally
    {
      manager.Dispose();
    }

    return items;
  }

  /// <summary>Associates the active drawing with the current data-shortcut project (as Civil 3D's own reference
  /// command does); a failure is logged, and the publish or reference then reports what Civil 3D says.</summary>
  private static void AssociateWithCurrentProject()
  {
    var project = Projects().Current;
    if (string.IsNullOrWhiteSpace(project)) return;
    try
    {
      Shortcuts.AssociateDSProject(project);
    }
    catch (Exception exception)
    {
      PluginLog.Warn("DataShortcuts", $"Couldn't associate the drawing with project '{project}': {exception.Message}");
    }
  }

  /// <summary>Whether a fresh manager lists <paramref name="objectName"/> of <paramref name="objectType"/> as published.</summary>
  private static bool IsPublished(string objectType, string objectName)
  {
    var valid = false;
    var manager = Shortcuts.CreateDataShortcutManager(ref valid);
    try
    {
      for (var index = 0; index < PublishedCount(manager); index++)
      {
        var item = manager.GetPublishedItemAt(index);
        if (IsType(item.DSEntityType, objectType) && string.Equals(item.Name, objectName, StringComparison.OrdinalIgnoreCase))
        {
          return true;
        }
      }

      return false;
    }
    catch (Exception exception)
    {
      PluginLog.Warn("DataShortcuts", $"Couldn't re-read the published list: {exception.Message}");
      return false;
    }
    finally
    {
      manager.Dispose();
    }
  }

  /// <summary>The manager's published item count, 0 when it throws because the project has none yet.</summary>
  private static int PublishedCount(Shortcuts.DataShortcutManager manager)
  {
    try
    {
      return manager.GetPublishedItemsCount();
    }
    catch (InvalidOperationException)
    {
      return 0;
    }
  }

  /// <summary>Whether Civil 3D's entity type is the tools' <c>pipe_network</c>, <c>surface</c> and so on.</summary>
  private static bool IsType(object entityType, string objectType)
  {
    var entity = entityType.ToString()?.ToLowerInvariant() ?? string.Empty;
    return objectType.ToLowerInvariant() switch
    {
      "pressure_network" => entity.StartsWith("pressure", StringComparison.Ordinal),
      "section_view_group" => entity.Contains("sampleline", StringComparison.Ordinal),
      var other => entity == other.Replace("_", string.Empty),
    };
  }

  /// <summary>
  /// Publishes object <c>objectName</c> to the current project, or to <c>projectFolder</c>, which is made if it's new.
  /// Civil 3D also publishes what the object depends on: an alignment brings its profiles and sample lines.
  /// createDataShortcut; reads <c>objectType</c>, <c>objectName</c> (required) and <c>projectFolder</c> (optional).
  /// Writes shortcut files to the project; status "published" or "already_published". Throws CIVIL3D.INVALID_INPUT
  /// for an unsaved drawing or no current project, CIVIL3D.OBJECT_NOT_FOUND when the drawing has no such exportable
  /// object (message lists what it has).
  /// </summary>
  public static Task<object?> CreateDataShortcutAsync(JsonObject? parameters)
  {
    var objectType = PluginRuntime.GetRequiredString(parameters, "objectType");
    var objectName = PluginRuntime.GetRequiredString(parameters, "objectName");
    var projectFolder = PluginRuntime.GetOptionalString(parameters, "projectFolder");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) => WithProjectRestoredOnFailure(() =>
    {
      if (!Path.IsPathRooted(doc.Name))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Save the drawing first: a data shortcut points at a saved file.");
      }

      // Checked before any project is chosen or made: a misspelled name used to leave a new, empty project folder behind
      // (seen live 2026-12-04). The drawing's exportable items are listed with or without a project.
      RequireExportable(objectType, objectName);

      UseProject(projectFolder, create: true);
      RequireShortcutFolder();

      var valid = false;
      var manager = Shortcuts.CreateDataShortcutManager(ref valid);
      try
      {
        var found = -1;
        var names = new List<string>();
        for (var index = 0; index < manager.GetExportableItemsCount(); index++)
        {
          var item = manager.GetExportableItemAt(index);
          names.Add(item.Name);
          if (found < 0 && IsType(item.DSEntityType, objectType) && string.Equals(item.Name, objectName, StringComparison.OrdinalIgnoreCase))
          {
            found = index;
          }
        }

        if (found < 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
            $"No {objectType} '{objectName}' can be published from this drawing. It has: {string.Join(", ", names.Take(30))}.");
        }

        var already = manager.IsItemAtIndexAlreadyPublished(found);
        if (!already)
        {
          AssociateWithCurrentProject();
          manager.SetSelectItemAtIndex(found, true);
          Shortcuts.SaveDataShortcutManager(ref manager);
        }

        // Checked, not assumed: a fresh manager must list the item as published (it used to answer "published" from
        // the save call alone).
        var confirmed = already || IsPublished(objectType, objectName);
        var answer = new Dictionary<string, object?>
        {
          ["objectType"] = objectType,
          ["objectName"] = objectName,
          ["project"] = Projects().Current,
          ["workingFolder"] = Shortcuts.GetWorkingFolder(),
          ["status"] = already ? "already_published" : confirmed ? "published" : "not_confirmed",
          ["verified"] = VerificationVerdict.ToAnswer(new[]
          {
            VerificationCheck.Fact($"{objectType} '{objectName}' is in the project's published list", confirmed,
              "the save ran, but the project doesn't list it as published"),
          }),
        };
        if (!confirmed)
        {
          answer["verificationWarning"] = "Civil 3D took the publish, but the project doesn't list the item. Check Prospector's Data Shortcuts before relying on it.";
        }

        return answer;
      }
      finally
      {
        manager.Dispose();
      }
    }));
  }

  /// <summary>Throws CIVIL3D.OBJECT_NOT_FOUND (listing what the drawing has) unless the drawing has an exportable
  /// <paramref name="objectType"/> named <paramref name="objectName"/>. Touches no project.</summary>
  private static void RequireExportable(string objectType, string objectName)
  {
    var valid = false;
    var manager = Shortcuts.CreateDataShortcutManager(ref valid);
    try
    {
      var names = new List<string>();
      for (var index = 0; index < manager.GetExportableItemsCount(); index++)
      {
        var item = manager.GetExportableItemAt(index);
        if (IsType(item.DSEntityType, objectType) && string.Equals(item.Name, objectName, StringComparison.OrdinalIgnoreCase)) return;
        names.Add(item.Name);
      }

      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
        $"No {objectType} '{objectName}' can be published from this drawing. It has: {string.Join(", ", names.Take(30))}. No project was made or changed.");
    }
    finally
    {
      manager.Dispose();
    }
  }

  /// <summary>
  /// referenceDataShortcut: makes published item <c>shortcutName</c> of type <c>shortcutType</c> in project
  /// <c>projectFolder</c> (all required) a reference in the active drawing, optionally on <c>layer</c>. Changes the
  /// drawing; returns the new objects' handles. Throws CIVIL3D.OBJECT_NOT_FOUND for an unknown project or item,
  /// CIVIL3D.CONFLICT for a broken shortcut, CIVIL3D.INVALID_INPUT when no project is current.
  /// </summary>
  public static Task<object?> ReferenceDataShortcutAsync(JsonObject? parameters)
  {
    var projectFolder = PluginRuntime.GetRequiredString(parameters, "projectFolder");
    var shortcutName = PluginRuntime.GetRequiredString(parameters, "shortcutName");
    var shortcutType = PluginRuntime.GetRequiredString(parameters, "shortcutType");
    var layer = PluginRuntime.GetOptionalString(parameters, "layer");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) => WithProjectRestoredOnFailure(() =>
    {
      UseProject(projectFolder, create: false);
      RequireShortcutFolder();

      var valid = false;
      var manager = Shortcuts.CreateDataShortcutManager(ref valid);
      try
      {
        var found = -1;
        var names = new List<string>();
        for (var index = 0; index < PublishedCount(manager); index++)
        {
          var item = manager.GetPublishedItemAt(index);
          names.Add(item.Name);
          if (found < 0 && IsType(item.DSEntityType, shortcutType) && string.Equals(item.Name, shortcutName, StringComparison.OrdinalIgnoreCase))
          {
            found = index;
          }
        }

        if (found < 0)
        {
          throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND",
            $"No {shortcutType} '{shortcutName}' is published in this project. It has: {string.Join(", ", names)}.");
        }

        if (manager.GetPublishedItemAt(found).IsBroken)
        {
          throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"Shortcut '{shortcutName}' is broken: its source can't be found, so nothing was referenced.");
        }

        // A reference needs the host drawing associated with the project (CreateReference otherwise threw "Can't get
        // data shortcuts from active project" in HorizunGroup/horizun-civil3d-mcp's live runs).
        AssociateWithCurrentProject();

        var handles = new List<string>();
        var made = new List<string?>();
        var ids = manager.CreateReference(found, database).Cast<ObjectId>().ToList();
        foreach (var id in ids)
        {
          var created = transaction.GetObject(id, OpenMode.ForWrite);
          handles.Add(CivilObjectUtils.GetHandle(created));
          made.Add(CivilObjectUtils.GetName(created));
          if (!string.IsNullOrWhiteSpace(layer) && created is Autodesk.AutoCAD.DatabaseServices.Entity entity)
          {
            entity.Layer = layer;
          }
        }

        return new Dictionary<string, object?>
        {
          ["projectFolder"] = projectFolder,
          ["shortcutName"] = shortcutName,
          ["shortcutType"] = shortcutType,
          ["layer"] = layer,
          ["handles"] = handles,
          ["created"] = made,
          ["warning"] = OtherName(shortcutName, made) ?? SameName(database, transaction, ids),
          ["status"] = "referenced",
        };
      }
      finally
      {
        manager.Dispose();
      }
    }));
  }

  /// <summary>
  /// Lists the references that look out of date and, unless <c>dryRun</c>, runs SynchronizeReferences. The command
  /// runs inside the host gate in command context (Editor.CommandAsync, like acad_command) and this request waits for
  /// it, so its drawing changes are one undo step of this request. The references are then read again: status
  /// "synchronized" when none of those reported is out of date any more, else "not_confirmed" with the ones that still
  /// are in <c>stillOutOfDate</c>. It covers every reference in the drawing: <c>shortcutNames</c> and <c>projectFolder</c> only filter what is reported. Nothing stale answers
  /// "up_to_date" without running anything. CIVIL3D.COMMAND_FAILED when the command fails.
  /// </summary>
  public static async Task<object?> SyncDataShortcutsAsync(JsonObject? parameters)
  {
    var projectFolder = PluginRuntime.GetOptionalString(parameters, "projectFolder");
    var shortcutNames = ParseStringArray(parameters, "shortcutNames");
    var dryRun = PluginRuntime.GetOptionalBool(parameters, "dryRun") ?? false;

    var inventory = await RequireDictionary(ListDataShortcutsAsync(), "listDataShortcuts");
    var incoming = inventory["incoming"] as List<Dictionary<string, object?>> ?? new List<Dictionary<string, object?>>();
    var staleReferences = incoming
      .Where(item => !(item["isSynced"] as bool? ?? false))
      .Where(item => shortcutNames.Count == 0 || shortcutNames.Contains(item["objectName"]?.ToString() ?? string.Empty, StringComparer.OrdinalIgnoreCase))
      .ToList();

    if (dryRun)
    {
      return new Dictionary<string, object?>
      {
        ["projectFolder"] = projectFolder,
        ["shortcutNames"] = shortcutNames,
        ["dryRun"] = true,
        ["staleReferenceCount"] = staleReferences.Count,
        ["wouldSynchronize"] = staleReferences,
      };
    }

    if (incoming.Count == 0 || staleReferences.Count == 0)
    {
      return new Dictionary<string, object?>
      {
        ["projectFolder"] = projectFolder,
        ["shortcutNames"] = shortcutNames,
        ["dryRun"] = false,
        ["staleReferenceCount"] = 0,
        ["status"] = "up_to_date",
      };
    }

    // The command changes the drawing, so it runs inside the host gate, in command context, and this request waits for
    // it (as acad_command does): one undo step, on the verified drawing, with nothing else running at the same time.
    await AiPermissions.RequireDrawingWriteAsync();
    await CivilExecution.ExecuteInCommandContextAsync<object?>(async () =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      var (doc, _) = CivilExecution.GetVerifiedActiveDocuments();
      await RunCommandAsync(doc, "SynchronizeReferences");
      return null;
    });

    var notes = new List<string>
    {
      "Civil 3D's SynchronizeReferences command ran and finished in this request.",
    };

    if (!string.IsNullOrWhiteSpace(projectFolder))
    {
      notes.Add($"The requested project folder was '{projectFolder}'. Civil 3D sync scope still depends on the active Data Shortcuts project.");
    }

    if (shortcutNames.Count > 0)
    {
      notes.Add("Civil 3D's manual synchronize command applies to the active drawing's references; shortcutNames were treated as a filter for reporting, not as a guaranteed command-line scope.");
    }

    // The command says nothing when a source drawing is missing or locked, and "synchronized" was answered whatever it
    // did (audit 2026-12-22). A failure here must not read as a failed sync: the command has already run.
    List<Dictionary<string, object?>>? stillOutOfDate = null;
    try
    {
      var after = await RequireDictionary(ListDataShortcutsAsync(), "listDataShortcuts");
      stillOutOfDate = (after["incoming"] as List<Dictionary<string, object?>> ?? new List<Dictionary<string, object?>>())
        .Where(item => !(item["isSynced"] as bool? ?? false))
        .Where(item => shortcutNames.Count == 0 || shortcutNames.Contains(item["objectName"]?.ToString() ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        .ToList();
    }
    catch (Exception exception)
    {
      PluginLog.Warn("DataShortcuts", $"The references couldn't be read again after synchronizing: {exception.Message}");
      notes.Add("The references couldn't be read again afterwards, so whether they are up to date isn't known: check with data_shortcut_list.");
    }

    if (stillOutOfDate is { Count: > 0 })
    {
      notes.Add($"{stillOutOfDate.Count} reference(s) are still out of date: their source drawing may be missing, moved or open elsewhere.");
    }

    return new Dictionary<string, object?>
    {
      ["projectFolder"] = projectFolder,
      ["shortcutNames"] = shortcutNames,
      ["dryRun"] = false,
      ["staleReferenceCount"] = staleReferences.Count,
      ["targetReferences"] = staleReferences,
      ["stillOutOfDate"] = stillOutOfDate,
      ["status"] = stillOutOfDate is { Count: 0 } ? "synchronized" : "not_confirmed",
      ["dialogRequired"] = false,
      ["command"] = "SynchronizeReferences",
      ["notes"] = notes,
    };
  }

  /// <summary>
  /// References an object of a saved drawing by that file's path. The object must already be published to the current
  /// project, because Civil 3D looks it up there. A second call changes nothing and answers with the same reference.
  /// createDataShortcutReference; reads <c>sourceFilePath</c> (.dwg, through FileBoundary.ResolveReferencePath),
  /// <c>objectName</c> and <c>objectType</c> (all required). Changes the drawing. Throws CIVIL3D.INVALID_INPUT for the
  /// drawing itself, an unknown type, no current project or an unpublished object, and FileBoundary's path errors.
  /// </summary>
  public static Task<object?> CreateDataShortcutReferenceAsync(JsonObject? parameters)
  {
    var sourceFilePath = FileBoundary.ResolveReferencePath(PluginRuntime.GetRequiredString(parameters, "sourceFilePath"), ".dwg");
    var objectName = PluginRuntime.GetRequiredString(parameters, "objectName");
    var objectType = PluginRuntime.GetRequiredString(parameters, "objectType");

    return CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
    {
      if (SheetSetCom.SameFile(doc.Name, sourceFilePath))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "A drawing can't reference itself: open the drawing that needs the reference.");
      }

      var types = Enum.GetValues<Autodesk.Civil.DataShortcuts.DataShortcutEntityType>().Where(type => IsType(type, objectType)).ToList();
      if (types.Count == 0)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{objectType}' isn't a kind of object data shortcuts carry.");
      }

      // This action has no projectFolder (seen live 2026-12-31: the message asked for one).
      RequireShortcutFolder("Use data_shortcut_reference instead: it takes projectFolder and makes that project current.");
      if (!PublishedItems().Any(item => string.Equals((string?)item["name"], objectName, StringComparison.OrdinalIgnoreCase)
            && IsType(item["type"] ?? string.Empty, objectType)))
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"No {objectType} '{objectName}' is published to project '{Projects().Current}': publish it from its drawing with data_shortcut_create first.");
      }

      var ids = Shortcuts.CreateReference(database, sourceFilePath, objectName, types[0]).Cast<ObjectId>().ToList();
      var made = ids.Select(id => CivilObjectUtils.GetName(transaction.GetObject(id, OpenMode.ForRead))).ToList();
      return new Dictionary<string, object?>
      {
        ["status"] = "referenced",
        ["sourceFilePath"] = sourceFilePath,
        ["objectName"] = objectName,
        ["objectType"] = objectType,
        ["created"] = made,
        ["warning"] = OtherName(objectName, made) ?? SameName(database, transaction, ids),
      };
    });
  }

  /// <summary>A warning when none of the references made carries the shortcut's own name: Civil 3D numbers it ("EG (1)")
  /// when the drawing already has an object of that name. Null when one does.</summary>
  private static string? OtherName(string asked, IReadOnlyList<string?> made) =>
    made.Count == 0 || made.Any(name => string.Equals(name?.Trim(), asked.Trim(), StringComparison.OrdinalIgnoreCase))
      ? null
      : $"The reference is named '{string.Join("', '", made)}' here, not '{asked}': the drawing already has something by that name. Use the new name from now on.";

  /// <summary>A warning when a new reference has the very name of an object already in the drawing. Civil 3D numbers a
  /// second alignment but not a second surface (seen live 2026-12-31), and the tools then find the first one of the two.</summary>
  private static string? SameName(Database database, Transaction transaction, IReadOnlyCollection<ObjectId> made)
  {
    static bool IsSurface(ObjectId id) => id.ObjectClass.Name.StartsWith("AeccDbSurface", StringComparison.Ordinal);
    var space = (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead);
    foreach (var id in made)
    {
      var created = transaction.GetObject(id, OpenMode.ForRead);
      var name = CivilObjectUtils.GetName(created);
      if (string.IsNullOrWhiteSpace(name)) continue;
      foreach (ObjectId other in space)
      {
        // By class first: a drawing can hold a great many points, which needn't be opened.
        if (made.Contains(other) || !(other.ObjectClass == id.ObjectClass || (IsSurface(other) && IsSurface(id)))) continue;
        var there = transaction.GetObject(other, OpenMode.ForRead);
        if (!string.Equals(CivilObjectUtils.GetName(there), name, StringComparison.OrdinalIgnoreCase)) continue;
        return $"The drawing now has two objects named '{name}': the one that was there (handle {CivilObjectUtils.GetHandle(there)}) and the new reference " +
          $"(handle {CivilObjectUtils.GetHandle(created)}). A tool given this name uses the first it finds, which may be the wrong one: ask the user to rename the one that was there, or undo this, before using the name.";
      }
    }

    return null;
  }

  /// <summary>
  /// Makes a data reference in this drawing its own object, no longer updated from its source. promoteDataShortcut reads
  /// <c>shortcutName</c>, <c>shortcutType</c> (required) and <c>newName</c> (given once it is promoted). There is no .NET call,
  /// so Civil 3D's PromoteReference command runs with the object as its answer (it opens no window) and the result is read
  /// again. Corridors answer "unsupported": Civil 3D can't promote them. CIVIL3D.OBJECT_NOT_FOUND, CIVIL3D.INVALID_INPUT for an
  /// object that isn't a reference or a taken <c>newName</c>, CIVIL3D.COMMAND_FAILED when it is still a reference afterwards.
  /// </summary>
  public static async Task<object?> PromoteDataShortcutAsync(JsonObject? parameters)
  {
    var shortcutName = PluginRuntime.GetRequiredString(parameters, "shortcutName");
    var shortcutType = PluginRuntime.GetRequiredString(parameters, "shortcutType");
    var newName = PluginRuntime.GetOptionalString(parameters, "newName");

    if (shortcutType.Equals("corridor", StringComparison.OrdinalIgnoreCase))
    {
      return new Dictionary<string, object?>
      {
        ["shortcutName"] = shortcutName,
        ["shortcutType"] = shortcutType,
        ["newName"] = newName,
        ["status"] = "unsupported",
        ["notes"] = new List<string>
        {
          "Corridor references cannot be promoted in Civil 3D.",
        },
      };
    }

    var (reference, ownAlready) = await CivilExecution.ReadAsync((doc, civilDoc, database, transaction) =>
    {
      var found = ShortcutObjects(civilDoc, transaction, shortcutType).ToList();
      var named = found.Where(one => string.Equals(one.Name, shortcutName, StringComparison.OrdinalIgnoreCase)).ToList();
      if (named.Count == 0) throw LookupUtils.NotFound(shortcutType, shortcutName, found.Where(one => one.IsReferenceObject).Select(one => one.Name).ToList());
      var references = named.Where(one => one.IsReferenceObject).ToList();
      if (references.Count == 0) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{shortcutName}' isn't a data reference: it is this drawing's own {shortcutType} already.");
      if (references.Count > 1) throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{references.Count} references are named '{shortcutName}': promote the right one in Toolspace.");
      // A profile's name is its alignment's own; another alignment can have a profile of the same name.
      var alignmentId = (references[0] as Profile)?.AlignmentId;
      if (newName is not null && found.Any(one => one.ObjectId != references[0].ObjectId && (one as Profile)?.AlignmentId == alignmentId && string.Equals(one.Name, newName, StringComparison.OrdinalIgnoreCase)))
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Another {shortcutType} is already named '{newName}'. Nothing was promoted.");
      return (references[0].ObjectId, named.Where(one => !one.IsReferenceObject).Select(one => one.ObjectId).ToHashSet());
    });

    await AiPermissions.RequireDrawingWriteAsync();
    await CivilExecution.ExecuteInCommandContextAsync<object?>(async () =>
    {
      AiPermissions.RequireDrawingWrite(); // again: the user may have lowered the level while this waited
      var (doc, _) = CivilExecution.GetVerifiedActiveDocuments();
      try { await doc.Editor.CommandAsync("_AeccPromoteReference", reference, ""); } // the Enter ends its selection
      catch (Exception exception) { throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"Civil 3D couldn't promote '{shortcutName}': {exception.Message}"); }
      return null;
    });

    // The command says nothing when it does nothing, so the object itself says whether it is the drawing's own now. By name
    // only when it was made anew, and never one that was the drawing's own before (a profile of another alignment).
    var handle = await CivilExecution.ReadAsync((doc, civilDoc, database, transaction) =>
      ShortcutObjects(civilDoc, transaction, shortcutType).Where(one => !one.IsReferenceObject && (one.ObjectId == reference
        || (string.Equals(one.Name, shortcutName, StringComparison.OrdinalIgnoreCase) && !ownAlready.Contains(one.ObjectId))))
        .OrderByDescending(one => one.ObjectId == reference).FirstOrDefault()?.Handle.ToString())
      ?? throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"Civil 3D left '{shortcutName}' a reference. Nothing was changed: promote it in Toolspace (right-click, Promote).");
    if (newName is not null)
    {
      await CivilExecution.WriteAsync<object?>((doc, civilDoc, database, transaction) =>
      {
        var promoted = (Autodesk.Civil.DatabaseServices.Entity)transaction.GetObject(
          ShortcutObjects(civilDoc, transaction, shortcutType).First(one => one.Handle.ToString() == handle).ObjectId, OpenMode.ForWrite);
        promoted.Name = newName;
        return null;
      });
    }

    return new Dictionary<string, object?>
    {
      ["shortcutName"] = shortcutName,
      ["shortcutType"] = shortcutType,
      ["newName"] = newName,
      ["handle"] = handle,
      ["status"] = "promoted",
      ["notes"] = new List<string> { "It is this drawing's own object now: changes in its source drawing no longer reach it." },
    };
  }

  /// <summary>The drawing's objects of one data shortcut type, references and its own alike.</summary>
  private static IEnumerable<Autodesk.Civil.DatabaseServices.Entity> ShortcutObjects(CivilDocument civilDoc, Transaction transaction, string type)
  {
    IEnumerable<ObjectId> ids = type.ToLowerInvariant() switch
    {
      "surface" => civilDoc.GetSurfaceIds().Cast<ObjectId>(),
      "alignment" => civilDoc.GetAlignmentIds().Cast<ObjectId>(),
      "profile" => civilDoc.GetAlignmentIds().Cast<ObjectId>()
        .SelectMany(id => CivilObjectUtils.GetRequiredObject<Alignment>(transaction, id, OpenMode.ForRead).GetProfileIds().Cast<ObjectId>()),
      "pipe_network" => civilDoc.GetPipeNetworkIds().Cast<ObjectId>(),
      "pressure_network" => PressureNetworkCommands.GetPressureNetworkIds(civilDoc),
      _ => throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{type}' references can't be promoted from here."),
    };
    return ids.Select(id => transaction.GetObject(id, OpenMode.ForRead)).OfType<Autodesk.Civil.DatabaseServices.Entity>();
  }

  /// <summary>
  /// Files an object as incoming (a data shortcut reference of a supported type, with source path, sync and validity
  /// state) or exportable (with whether it is already published). Reference state is read late-bound under several
  /// release-dependent property names; an unreadable one counts as synced and valid.
  /// </summary>
  private static void RegisterShortcutCandidate(AcDbObject dbObject, string objectType, List<Dictionary<string, object?>> incoming, List<Dictionary<string, object?>> exportable)
  {
    var isReference = GetAnyBool(dbObject, "IsReferenceObject", "IsReference", "IsDrefObject") ?? false;
    var name = CivilObjectUtils.GetName(dbObject) ?? CivilObjectUtils.GetHandle(dbObject);

    if (isReference && IsIncomingSupportedType(objectType))
    {
      // Civil 3D 2027 gives a reference's source through GetReferenceInfo() (a DataShortcutKey), not a property: the
      // names read before don't exist, so this was always "" (ADN review, checked in the 2027 metadata, 2026-12-10).
      var sourceFilePath = ReferenceSourceDrawing(dbObject) ?? string.Empty;
      var isValid = GetAnyBool(dbObject, "IsReferenceValid", "ReferenceIsValid", "IsValid") ?? true;
      var isStale = GetAnyBool(dbObject, "IsReferenceStale", "ReferenceIsStale", "IsOutOfDate", "IsReferenceOutOfDate") ?? false;

      incoming.Add(new Dictionary<string, object?>
      {
        ["objectName"] = name,
        ["objectType"] = objectType,
        ["sourceFilePath"] = sourceFilePath,
        ["isSynced"] = !isStale,
        ["isValid"] = isValid,
      });
      return;
    }

    // isExported is set by the caller from the project's published list (no entity property says it).
    exportable.Add(new Dictionary<string, object?>
    {
      ["objectName"] = name,
      ["objectType"] = objectType,
      ["isExported"] = null,
    });
  }

  /// <summary>The source drawing of a data shortcut reference (Entity.GetReferenceInfo().SourceDrawing), or null when
  /// it isn't a Civil entity or Civil 3D can't say.</summary>
  internal static string? ReferenceSourceDrawing(AcDbObject dbObject)
  {
    if (dbObject is not Autodesk.Civil.DatabaseServices.Entity civilEntity) return null;
    try
    {
      return civilEntity.GetReferenceInfo()?.SourceDrawing;
    }
    catch (System.Exception exception) when (exception is Autodesk.AutoCAD.Runtime.Exception or InvalidOperationException or ArgumentException)
    {
      return null;
    }
  }

  /// <summary>Whether a reference of this type is listed as incoming. 2026-12-03 review: referenced pressure networks
  /// and corridors weren't, so they were listed as the drawing's own and sync answered "up_to_date" over stale ones.</summary>
  private static bool IsIncomingSupportedType(string objectType)
  {
    return objectType is "surface" or "alignment" or "profile" or "pipe_network" or "pressure_network" or "corridor";
  }

  private static IEnumerable<ObjectId> GetPipeNetworkIds(CivilDocument civilDoc)
  {
    foreach (ObjectId objectId in civilDoc.GetPipeNetworkIds())
    {
      if (objectId != ObjectId.Null)
      {
        yield return objectId;
      }
    }
  }

  private static IEnumerable<ObjectId> GetPressureNetworkIds(CivilDocument civilDoc)
  {
    foreach (ObjectId objectId in civilDoc.GetPressurePipeNetworkIds())
    {
      if (objectId != ObjectId.Null)
      {
        yield return objectId;
      }
    }
  }

  /// <summary>The first of <paramref name="propertyNames"/> that reads as a bool (late-bound), else null.</summary>
  private static bool? GetAnyBool(object value, params string[] propertyNames)
  {
    foreach (var propertyName in propertyNames)
    {
      var propertyValue = CivilObjectUtils.GetBoolProperty(value, propertyName);
      if (propertyValue.HasValue)
      {
        return propertyValue.Value;
      }
    }

    return null;
  }

  private static List<string> ParseStringArray(JsonObject? parameters, string name)
  {
    if (PluginRuntime.GetParameter(parameters, name) is not JsonArray array)
    {
      return new List<string>();
    }

    return array
      .Select(item => item?.GetValue<string>())
      .Where(value => !string.IsNullOrWhiteSpace(value))
      .Cast<string>()
      .ToList();
  }

  /// <summary>
  /// Runs <paramref name="commandName"/> with Editor.CommandAsync and waits for it to finish. Call only inside
  /// CivilExecution.ExecuteInCommandContextAsync (host gate, command context), so the command's changes are part of the
  /// request. CIVIL3D.COMMAND_FAILED when the command fails.
  /// </summary>
  private static async Task RunCommandAsync(Document doc, string commandName)
  {
    try
    {
      await doc.Editor.CommandAsync(commandName);
    }
    catch (Exception ex)
    {
      throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"Failed to run {commandName}: {ex.Message}");
    }
  }

  /// <summary>Awaits a handler's result and requires it to be a dictionary (CIVIL3D.TRANSACTION_FAILED otherwise).</summary>
  private static async Task<Dictionary<string, object?>> RequireDictionary(Task<object?> task, string context)
  {
    var value = await task;
    if (value is Dictionary<string, object?> dictionary)
    {
      return dictionary;
    }

    throw new JsonRpcDispatchException("CIVIL3D.TRANSACTION_FAILED", $"Expected '{context}' to return an object result.");
  }
}
