// SessionPassword.cs - the optional password for the AI connection, set by the user on the Civil 3D MCP ribbon tab
// (McpRibbon: a text box, "Password: ****" with Show/Hide, and Clear). With none set the connection works as before:
// the session key (SessionAccess) is all a client needs. With one set, a client must also unlock the session once:
// plugin method unlockSession (civil3d_session action=unlock password=...), which the user does by giving the
// password to the AI. A right password gets a random grant that the MCP server sends with every later request
// (the envelope's `grant` member, PluginRuntime.HandleRawRequestAsync); five wrong ones lock unlocking for a minute.
// Changing or clearing the password, or turning the connection off, revokes every grant.
// The password is kept so the ribbon can show it again: encrypted with Windows DPAPI for the current Windows user
// (%LOCALAPPDATA%\Civil3DMcpPlugin\connection-password.dat, through FileBoundary), so only that user can read it, and
// it stays set across Civil 3D restarts. Never logged, never sent back to a client.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Civil3DMcpPlugin;

/// <summary>The optional connection password, its unlock check and the grants of unlocked clients.</summary>
internal static class SessionPassword
{
  private const string FileName = "connection-password.dat";
  private const int MaxFailures = 5;
  private static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(1);
  private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Civil3DMcpPlugin connection password v1");

  private static readonly object Sync = new();
  private static string? _password;
  private static bool _loaded;
  private static readonly HashSet<string> Grants = new(StringComparer.Ordinal);
  private static int _failures;
  private static DateTime _lockedUntilUtc = DateTime.MinValue;

  /// <summary>Raised after the password is set or cleared, so the ribbon and the session file can follow.</summary>
  public static event Action? Changed;

  private static string Folder => Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Civil3DMcpPlugin");

  /// <summary>True when a password is set.</summary>
  public static bool IsSet { get { lock (Sync) { Load(); return _password != null; } } }

  /// <summary>The password, for the ribbon's Show button only; null when none is set, a note when the saved one
  /// couldn't be read.</summary>
  public static string? Reveal() { lock (Sync) { Load(); return _unreadable ? "(unreadable: set a new one)" : _password; } }

  /// <summary>True when a password file exists but couldn't be decrypted for this Windows user.</summary>
  private static bool _unreadable;

  /// <summary>
  /// Sets the password (from the ribbon), saves it encrypted for this Windows user, and revokes every grant, so
  /// connected AIs must unlock again. A blank password clears it. Returns a line for the command line.
  /// </summary>
  public static string Set(string? password)
  {
    password = password?.Trim();
    if (string.IsNullOrEmpty(password))
    {
      return Clear();
    }

    if (password.Length < 4 || password.Length > 128)
    {
      return "Civil3D MCP: the password must be 4 to 128 characters. Nothing changed.";
    }

    lock (Sync)
    {
      var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser);
      FileBoundary.WriteFileWithinDirectoryAtomic(Folder, FileName, Convert.ToBase64String(protectedBytes), overwrite: true);
      _password = password;
      _loaded = true;
      _unreadable = false;
      RevokeAll();
    }

    PluginLog.Info("SessionPassword", "Connection password set; existing AI grants revoked.");
    Changed?.Invoke();
    return "Civil3D MCP: password set. An AI must now unlock this session with it (give it the password).";
  }

  /// <summary>Removes the password; the connection works with the session key alone again. Returns a line for the
  /// command line.</summary>
  public static string Clear()
  {
    lock (Sync)
    {
      try
      {
        FileBoundary.DeleteFileWithinDirectory(Folder, FileName);
      }
      catch (JsonRpcDispatchException exception)
      {
        PluginLog.Warn("SessionPassword", $"Could not delete the saved password: {exception.Message}");
      }

      _password = null;
      _loaded = true;
      _unreadable = false;
      RevokeAll();
    }

    PluginLog.Info("SessionPassword", "Connection password cleared.");
    Changed?.Invoke();
    return "Civil3D MCP: password cleared. The AI connection works without one again.";
  }

  /// <summary>Forgets every grant (connection turned off, password changed).</summary>
  public static void RevokeAll()
  {
    lock (Sync)
    {
      Grants.Clear();
      _failures = 0;
      _lockedUntilUtc = DateTime.MinValue;
    }
  }

  /// <summary>True when the request may run: no password is set, or it carries a grant from a successful unlock.</summary>
  public static bool IsUnlocked(JsonObject request)
  {
    lock (Sync)
    {
      Load();
      if (_password == null) return true;
      return request["grant"] is JsonValue value && value.TryGetValue<string>(out var grant) && Grants.Contains(grant);
    }
  }

  /// <summary>
  /// <c>unlockSession</c>: checks <c>password</c> (compared in constant time) and answers a new grant. Throws
  /// CIVIL3D.INVALID_INPUT when no password is set (nothing to unlock), CIVIL3D.PASSWORD_WRONG for a wrong one (saying
  /// how many tries are left), CIVIL3D.PASSWORD_LOCKED for a minute after five wrong ones.
  /// </summary>
  public static Task<object?> UnlockAsync(JsonObject? parameters)
  {
    var presented = PluginRuntime.GetOptionalString(parameters, "password") ?? string.Empty;
    lock (Sync)
    {
      Load();
      if (_password == null)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "This Civil 3D session has no password; nothing to unlock.");
      }

      if (DateTime.UtcNow < _lockedUntilUtc)
      {
        throw new JsonRpcDispatchException("CIVIL3D.PASSWORD_LOCKED",
          $"Too many wrong passwords. Try again in {(int)Math.Ceiling((_lockedUntilUtc - DateTime.UtcNow).TotalSeconds)} s.");
      }

      var right = CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(presented.Trim())), SHA256.HashData(Encoding.UTF8.GetBytes(_password)));
      if (!right)
      {
        _failures++;
        PluginLog.Warn("SessionPassword", $"Wrong connection password ({_failures} of {MaxFailures}).");
        PluginRuntime.Notice($"[AI] A wrong password was tried for the AI connection ({_failures} of {MaxFailures}).");
        if (_failures >= MaxFailures)
        {
          _failures = 0;
          _lockedUntilUtc = DateTime.UtcNow + LockoutTime;
          throw new JsonRpcDispatchException("CIVIL3D.PASSWORD_LOCKED", "Wrong password. Too many wrong passwords: unlocking is blocked for a minute.");
        }

        throw new JsonRpcDispatchException("CIVIL3D.PASSWORD_WRONG",
          $"Wrong password ({MaxFailures - _failures} tries left). Ask the user for the password set on the Civil 3D MCP ribbon tab.");
      }

      _failures = 0;
      var grant = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
      Grants.Add(grant);
      PluginRuntime.Notice("[AI] An AI assistant unlocked this session with the password.");
      return Task.FromResult<object?>(new Dictionary<string, object?> { ["unlocked"] = true, ["grant"] = grant });
    }
  }

  /// <summary>The refusal for a request without a grant while a password is set.</summary>
  public static JsonRpcDispatchException Refusal() => new(
    "CIVIL3D.PASSWORD_REQUIRED",
    "This Civil 3D session has a password (set on its Civil 3D MCP ribbon tab). Ask the user for it, then call " +
    "civil3d_session action=unlock with it. Nothing was run.");

  /// <summary>Reads the saved password once (caller holds Sync). A file this Windows user can't decrypt locks the
  /// connection (no unlock can match) until a new password is set or it is cleared on the ribbon: it used to count as
  /// "no password", so a Windows password reset silently opened the connection (2026-12-03 review).</summary>
  private static void Load()
  {
    if (_loaded) return;
    _loaded = true;
    try
    {
      var path = Path.Combine(Folder, FileName);
      if (!File.Exists(path)) return;
      var bytes = ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(path).Trim()), Entropy, DataProtectionScope.CurrentUser);
      _password = Encoding.UTF8.GetString(bytes);
    }
    catch (Exception exception)
    {
      PluginLog.Warn("SessionPassword", $"The saved connection password couldn't be read; the connection stays locked until a new password is set or it is cleared on the ribbon: {exception.Message}");
      _password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
      _unreadable = true;
    }
  }
}
