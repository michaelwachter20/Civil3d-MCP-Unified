// AiPermissions.cs - what the AI may do in Civil 3D, set by the user on the Civil 3D MCP ribbon tab (McpRibbon) and
// enforced here in the plugin, so no approval token or client setting gets around it:
//   Read only   the AI may read, but no request may change a drawing (CivilExecution's write paths refuse).
//   Edit        the typed tools may change drawings; C# that writes (civil3d_execute, a saved write script) and raw
//               AutoCAD commands (acad_command) are refused. Previews and read-only C# still run.
//   Edit + C#   everything (the default, as before this setting existed).
// The AI Limits panel adds three more: ask the user before each change (ChangeConsent), changes in one drawing only (until
// Civil 3D closes), and hiding the drawing's words and pictures (HiddenText).
// Pause stops everything but health and unlock. Only requests from the AI are limited: the user's own commands
// (MCPRUN, the ribbon) never are. Kept for the Windows user in %LOCALAPPDATA%\Civil3DMcpPlugin\ai-permissions.json
// (through FileBoundary); a file that can't be read or names an unknown level fails closed to Read only, so a damaged
// file never widens access. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, Settings.cs: permission profiles
// and an owner's pause), written for this plugin and its ribbon.
using System.Text.Json;
using System.Text.Json.Nodes;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>How far the AI may go, lowest first.</summary>
internal enum AiPermissionLevel
{
  ReadOnly = 0,
  Edit = 1,
  Full = 2,
}

/// <summary>The user's limits on the AI, and the checks that enforce them.</summary>
internal static class AiPermissions
{
  private const string FileName = "ai-permissions.json";
  private static readonly object Sync = new();
  private static bool _loaded;
  private static AiPermissionLevel _level = AiPermissionLevel.Full;
  private static bool _paused;
  private static bool _askFirst;
  private static bool _hideText;
  private static string _source = "default (no settings file)";

  // The one drawing the AI may change: the database while it is open, its file while it is closed.
  private static IntPtr _onlyDatabase;
  private static string? _onlyFile;
  private static string? _onlyName;
  private static bool _watchingClose;

  /// <summary>Raised after the level or pause changes, so the ribbon can follow.</summary>
  public static event Action? Changed;

  private static string Folder => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Civil3DMcpPlugin");

  public static AiPermissionLevel Level { get { lock (Sync) { Load(); return _level; } } }

  public static bool Paused { get { lock (Sync) { Load(); return _paused; } } }

  /// <summary>Whether each change waits for the user's yes (ChangeConsent).</summary>
  public static bool AskFirst { get { lock (Sync) { Load(); return _askFirst; } } }

  /// <summary>Whether the drawing's words and pictures are kept from the AI (HiddenText).</summary>
  public static bool HideText { get { lock (Sync) { Load(); return _hideText; } } }

  /// <summary>The name of the one drawing the AI may change, or null when it may change any.</summary>
  public static string? OnlyDrawing { get { lock (Sync) return _onlyName; } }

  /// <summary>The level as the ribbon and health say it.</summary>
  public static string LevelName(AiPermissionLevel level) => level switch
  {
    AiPermissionLevel.ReadOnly => "Read only",
    AiPermissionLevel.Edit => "Edit",
    _ => "Edit + C#",
  };

  /// <summary>Sets the level (from the ribbon) and saves it. Returns a line for the command line.</summary>
  public static string SetLevel(AiPermissionLevel level)
  {
    lock (Sync)
    {
      Load();
      _level = level;
      _source = "set on the ribbon";
      Save();
    }

    PluginLog.Info("AiPermissions", $"AI permission level set to {LevelName(level)}.");
    Changed?.Invoke();
    return $"Civil3D MCP: the AI may now {Describe(level)}.";
  }

  /// <summary>Pauses or resumes the AI (from the ribbon) and saves it. Returns a line for the command line.</summary>
  public static string SetPaused(bool paused)
  {
    lock (Sync)
    {
      Load();
      _paused = paused;
      Save();
    }

    PluginLog.Info("AiPermissions", paused ? "AI paused." : "AI resumed.");
    Changed?.Invoke();
    return paused
      ? "Civil3D MCP: AI paused. Only its health check answers until you resume it on the ribbon."
      : $"Civil3D MCP: AI resumed; it may {Describe(Level)}.";
  }

  /// <summary>Turns "Ask me first" on or off and saves it. Returns a line for the command line.</summary>
  public static string SetAskFirst(bool on)
  {
    Set(() => _askFirst = on, $"Ask me first {(on ? "on" : "off")}.");
    return on
      ? "Civil3D MCP: Civil 3D now asks you before each change the AI makes."
      : "Civil3D MCP: the AI's changes no longer ask first (points and files that commands write still do).";
  }

  /// <summary>Turns "Hide text and pictures" on or off and saves it. Returns a line for the command line.</summary>
  public static string SetHideText(bool on)
  {
    Set(() => _hideText = on, $"Hide text and pictures {(on ? "on" : "off")}.");
    return on
      ? "Civil3D MCP: pictures and the words in drawings are now hidden from the AI. Names, layers and numbers still show; C# and AutoCAD commands are off meanwhile."
      : "Civil3D MCP: the AI can read text and take pictures again.";
  }

  private static void Set(Action change, string log)
  {
    lock (Sync)
    {
      Load();
      change();
      Save();
    }

    PluginLog.Info("AiPermissions", log);
    Changed?.Invoke();
  }

  /// <summary>
  /// Limits the AI's changes to the drawing in front, or lifts that limit when it is on (main thread). It follows the
  /// drawing through a Save As, still holds while that drawing is closed, and ends with this Civil 3D session, so it isn't
  /// saved. Returns a line for the command line.
  /// </summary>
  public static string ToggleOnlyDrawing()
  {
    var lifted = OnlyDrawing;
    var document = App.DocumentManager.MdiActiveDocument;
    if (lifted == null && document == null) return "Civil3D MCP: open the drawing first, then choose Only this drawing.";
    if (!_watchingClose)
    {
      _watchingClose = true;
      App.DocumentManager.DocumentToBeDestroyed += (_, e) =>
      {
        lock (Sync)
        {
          if (_onlyDatabase == IntPtr.Zero || e.Document?.Database.UnmanagedObject != _onlyDatabase) return;
          _onlyFile = e.Document.IsNamedDrawing ? PluginRuntime.GetDrawingIdentity(e.Document) : null;
          _onlyDatabase = IntPtr.Zero;
        }
      };
    }

    lock (Sync)
    {
      _onlyDatabase = lifted == null ? document!.Database.UnmanagedObject : IntPtr.Zero;
      _onlyFile = null;
      _onlyName = lifted == null ? Path.GetFileName(document!.Name) : null;
    }

    PluginLog.Info("AiPermissions", lifted == null ? "Changes limited to one drawing." : "Changes no longer limited to one drawing.");
    Changed?.Invoke();
    return lifted == null
      ? $"Civil3D MCP: the AI may now change {OnlyDrawing} only, until you click it again or close Civil 3D. It can still read other drawings."
      : "Civil3D MCP: the AI may change any open drawing again.";
  }

  /// <summary>
  /// The refusal for a request while paused (health and unlock still answer), or null. Called by PluginRuntime before
  /// dispatch.
  /// </summary>
  public static JsonRpcDispatchException? RequestRefusal(string method)
  {
    if (method is "getCivil3DHealth" or "unlockSession") return null;
    if (Paused)
    {
      return new JsonRpcDispatchException("CIVIL3D.PAUSED",
        "The user has paused the AI on the Civil 3D MCP ribbon tab. Nothing ran. Ask the user to resume it when they want you to continue.");
    }

    return HideText && HiddenText.Refusal(method) is { } hidden ? new JsonRpcDispatchException("CIVIL3D.PERMISSION_DENIED", hidden) : null;
  }

  /// <summary>
  /// Before a change asked for by the AI queues for Civil 3D: the level and the one-drawing limit, then the user's yes when
  /// "Ask me first" is on (ChangeConsent). <see cref="RequireDrawingWrite"/> checks again as it starts.
  /// </summary>
  public static async Task RequireDrawingWriteAsync()
  {
    await RequireLimitsAsync();
    if (PluginRuntime.InAiRequest) await ChangeConsent.RequireAsync();
  }

  /// <summary>The level and the one-drawing limit, before any window asks the user: a yes to a change that would be refused
  /// anyway is a question for nothing.</summary>
  public static async Task RequireLimitsAsync()
  {
    if (!PluginRuntime.InAiRequest) return;
    RequireEditLevel();
    if (OnlyDrawing != null) await CivilExecution.OnMainThreadAsync(() => { RequireOnlyDrawing(); return Task.FromResult(true); });
  }

  /// <summary>As a change starts (main thread): every limit again, since the user may have set one while it waited.</summary>
  public static void RequireDrawingWrite()
  {
    if (!PluginRuntime.InAiRequest) return;
    RequireEditLevel();
    RequireOnlyDrawing();
    ChangeConsent.RequireGiven();
  }

  /// <summary>Refuses a change in a drawing other than the one the user limited the AI to (main thread).</summary>
  private static void RequireOnlyDrawing()
  {
    lock (Sync)
    {
      if (_onlyName == null || App.DocumentManager.MdiActiveDocument is not { } document) return;
      var database = document.Database.UnmanagedObject;
      if (_onlyDatabase == database) return;
      if (_onlyDatabase == IntPtr.Zero && _onlyFile != null && string.Equals(_onlyFile, PluginRuntime.GetDrawingIdentity(document), StringComparison.OrdinalIgnoreCase))
      {
        _onlyDatabase = database; // the same file, open again
        return;
      }

      throw new JsonRpcDispatchException("CIVIL3D.PERMISSION_DENIED",
        $"The user lets the AI change {_onlyName} only (AI Limits on the Civil 3D MCP ribbon tab), and {Path.GetFileName(document.Name)} is in front. Nothing was changed. Reading this drawing still works; ask the user before going back to {_onlyName}, or to lift the limit.");
    }
  }

  /// <summary>Refuses anything but reading while the level is Read only. Alone, it is for what changes no drawing that is
  /// there already: opening one to edit, making a new one.</summary>
  public static void RequireEditLevel()
  {
    if (!PluginRuntime.InAiRequest) return;
    if (Level == AiPermissionLevel.ReadOnly)
    {
      throw new JsonRpcDispatchException("CIVIL3D.PERMISSION_DENIED",
        "The user has set the AI to Read only on the Civil 3D MCP ribbon tab, so no drawing or sheet set may be changed. Nothing ran. " +
        "Reading still works; ask the user to raise the level if the change is wanted.");
    }
  }

  /// <summary>Refuses C# that writes or a raw AutoCAD command (<paramref name="what"/>) unless the level is Edit + C#.</summary>
  public static void RequireCodeWrite(string what)
  {
    if (!PluginRuntime.InAiRequest) return;
    var level = Level;
    if (level < AiPermissionLevel.Full)
    {
      throw new JsonRpcDispatchException("CIVIL3D.PERMISSION_DENIED",
        $"The user has set the AI to {LevelName(level)} on the Civil 3D MCP ribbon tab, which doesn't allow {what}. Nothing ran. " +
        (level == AiPermissionLevel.Edit
          ? "Use a dedicated civil3d_* tool for the change, a preview, or civil3d_query to read; or ask the user to choose Edit + C#."
          : "Reading still works; ask the user to raise the level if the change is wanted."));
    }
  }

  /// <summary>The state for health: level, paused, and where it comes from.</summary>
  public static Dictionary<string, object?> ToHealth()
  {
    lock (Sync)
    {
      Load();
      return new Dictionary<string, object?>
      {
        ["level"] = LevelName(_level),
        ["paused"] = _paused,
        ["allows"] = _paused ? "nothing but health" : Describe(_level),
        ["asksUserBeforeEachChange"] = _askFirst ? true : null,
        ["onlyDrawing"] = _onlyName,
        ["hidesTextAndPictures"] = _hideText ? true : null,
        ["source"] = _source,
      };
    }
  }

  private static string Describe(AiPermissionLevel level) => level switch
  {
    AiPermissionLevel.ReadOnly => "read drawings only (no changes)",
    AiPermissionLevel.Edit => "change drawings with the dedicated tools (no C# writes or AutoCAD commands)",
    _ => "change drawings with the tools and with C# and AutoCAD commands",
  };

  // Callers hold Sync.
  private static void Load()
  {
    if (_loaded) return;
    _loaded = true;
    var path = Path.Combine(Folder, FileName);
    if (!File.Exists(path)) return;
    try
    {
      var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
        ?? throw new JsonException("not a JSON object");
      var levelText = json["level"]?.GetValue<string>();
      _level = levelText switch
      {
        "read_only" => AiPermissionLevel.ReadOnly,
        "edit" => AiPermissionLevel.Edit,
        "full" => AiPermissionLevel.Full,
        _ => throw new JsonException($"unknown level '{levelText}'"),
      };
      _paused = json["paused"]?.GetValue<bool>() ?? false;
      _askFirst = json["askFirst"]?.GetValue<bool>() ?? false;
      _hideText = json["hideText"]?.GetValue<bool>() ?? false;
      _source = "saved setting";
    }
    catch (Exception exception)
    {
      // Fail closed: a damaged file must never widen what the AI may do.
      _level = AiPermissionLevel.ReadOnly;
      _paused = false;
      _askFirst = true;
      _hideText = true;
      _source = $"{FileName} couldn't be read ({exception.Message}); Read only, asking first and hiding text until set on the ribbon";
      PluginLog.Warn("AiPermissions", _source);
    }
  }

  // Callers hold Sync.
  private static void Save()
  {
    var json = new JsonObject
    {
      ["level"] = _level switch { AiPermissionLevel.ReadOnly => "read_only", AiPermissionLevel.Edit => "edit", _ => "full" },
      ["paused"] = _paused,
      ["askFirst"] = _askFirst,
      ["hideText"] = _hideText,
    };
    FileBoundary.WriteFileWithinDirectoryAtomic(Folder, FileName, json.ToJsonString(), overwrite: true);
  }
}
