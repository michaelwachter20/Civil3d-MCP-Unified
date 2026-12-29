// AiPermissions.cs - what the AI may do in Civil 3D, set by the user on the Civil 3D MCP ribbon tab (McpRibbon) and
// enforced here in the plugin, so no approval token or client setting gets around it:
//   Read only   the AI may read, but no request may change a drawing (CivilExecution's write paths refuse).
//   Edit        the typed tools may change drawings; C# that writes (civil3d_execute, a saved write script) and raw
//               AutoCAD commands (acad_command) are refused. Previews and read-only C# still run.
//   Edit + C#   everything (the default, as before this setting existed).
// Pause stops everything but health and unlock. Only requests from the AI are limited: the user's own commands
// (MCPRUN, the ribbon) never are. Kept for the Windows user in %LOCALAPPDATA%\Civil3DMcpPlugin\ai-permissions.json
// (through FileBoundary); a file that can't be read or names an unknown level fails closed to Read only, so a damaged
// file never widens access. Idea from HorizunGroup/horizun-civil3d-mcp (Apache-2.0, Settings.cs: permission profiles
// and an owner's pause), written for this plugin and its ribbon.
using System.Text.Json;
using System.Text.Json.Nodes;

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
  private static string _source = "default (no settings file)";

  /// <summary>Raised after the level or pause changes, so the ribbon can follow.</summary>
  public static event Action? Changed;

  private static string Folder => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Civil3DMcpPlugin");

  public static AiPermissionLevel Level { get { lock (Sync) { Load(); return _level; } } }

  public static bool Paused { get { lock (Sync) { Load(); return _paused; } } }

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

  /// <summary>
  /// The refusal for a request while paused (health and unlock still answer), or null. Called by PluginRuntime before
  /// dispatch.
  /// </summary>
  public static JsonRpcDispatchException? RequestRefusal(string method)
  {
    if (!Paused || method is "getCivil3DHealth" or "unlockSession") return null;
    return new JsonRpcDispatchException("CIVIL3D.PAUSED",
      "The user has paused the AI on the Civil 3D MCP ribbon tab. Nothing ran. Ask the user to resume it when they want you to continue.");
  }

  /// <summary>Refuses a drawing change requested by the AI while the level is Read only (CivilExecution's write paths).</summary>
  public static void RequireDrawingWrite()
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
      _source = "saved setting";
    }
    catch (Exception exception)
    {
      // Fail closed: a damaged file must never widen what the AI may do.
      _level = AiPermissionLevel.ReadOnly;
      _paused = false;
      _source = $"{FileName} couldn't be read ({exception.Message}); Read only until the level is set on the ribbon";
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
    };
    FileBoundary.WriteFileWithinDirectoryAtomic(Folder, FileName, json.ToJsonString(), overwrite: true);
  }
}
