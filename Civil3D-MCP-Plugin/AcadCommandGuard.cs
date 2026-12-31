// AcadCommandGuard.cs - what acad_command (ScriptCommands.RunAcadCommandAsync) refuses while host protection is on:
// commands that start programs, load code, run script files, close the session or the AI connection, open dialogs
// that would block the host queue, AutoLISP, and the system variables that decide which code Civil 3D trusts and
// loads, and where it writes autosaves and its command log.
// Every word of every command token is checked, not only the first: once a command ends, the remaining answers are
// read as new commands ("_.LINE", p1, p2, "", "DEL", ...). The external commands of the acad.pgp file Civil 3D
// actually uses (DEL, DIR, EDIT, TYPE, NOTEPAD, ... run Windows programs; DEL deletes files) and aliases that point
// to a blocked command are read from that file, so a command added there later is covered too.
// The idea (acad.pgp externals, every word, code-trust variables) comes from ctrlxbruce/Autocad-Civil3D-MCP (MIT,
// Security.cs); reading acad.pgp itself is ours (AcadPgpFile.cs finds it; this file has no Civil 3D dependency, so the
// .NET harness tests it). A speed bump like ScriptSandbox, not a security boundary. It also lists the commands that
// write files (FileWriteCommands): those aren't refused, the user is asked first (FileWriteGate).
namespace Civil3DMcpPlugin;

/// <summary>The command, alias and system-variable checks for acad_command.</summary>
internal static class AcadCommandGuard
{
  /// <summary>Always refused, whatever acad.pgp says: programs, code loading, scripts, closing, the AI connection,
  /// dialogs that block the queue, and acad.pgp's standard external commands.</summary>
  private static readonly HashSet<string> BlockedCommands = new(StringComparer.OrdinalIgnoreCase)
  {
    "SHELL", "SH", "START", "NETLOAD", "APPLOAD", "ARX", "SECURELOAD", "TRUSTEDPATHS",
    "VBALOAD", "VBARUN", "VBASTMT", "VBAIDE", "VBAMAN", "QUIT", "EXIT", "CLOSE", "CLOSEALL",
    "C3DMCPSTOP", "C3DMCPSTART", "MCPRUN", "SCRIPT", "RSCRIPT", "OPTIONS", "CUI", "PUBLISH",
    // acad.pgp's standard external commands: each runs a Windows program (DEL deletes files).
    "CATALOG", "DEL", "DIR", "EDIT", "TYPE", "EXPLORER", "NOTEPAD", "PBRUSH", "BROWSER",
  };

  /// <summary>
  /// System variables the AI never changes, with what each decides: which code Civil 3D trusts and loads, and where it
  /// writes autosaves and its command log. APPAUTOLOAD, DEMANDLOAD, SAVEFILEPATH and LOGFILEPATH were added 2026-12-04
  /// (idea from LuiccianDev/autocad-mcp, Apache-2.0). The user changes them in Civil 3D.
  /// </summary>
  public static readonly IReadOnlyDictionary<string, string> ProtectedVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
  {
    ["SECURELOAD"] = "decides which code Civil 3D trusts",
    ["TRUSTEDPATHS"] = "decides which code Civil 3D trusts",
    ["TRUSTEDDOMAINS"] = "decides which code Civil 3D trusts",
    ["LEGACYCODESEARCH"] = "decides which code Civil 3D trusts",
    ["ACADLSPASDOC"] = "decides which code Civil 3D loads with every drawing",
    ["SECUREREMOTEACCESS"] = "decides whether Civil 3D loads code from network locations",
    ["APPAUTOLOAD"] = "decides which plug-ins Civil 3D loads at startup",
    ["DEMANDLOAD"] = "decides when add-ins load by themselves",
    ["SAVEFILEPATH"] = "decides where automatic saves go",
    ["LOGFILEPATH"] = "decides where the command-line log is written",
  };

  /// <summary>
  /// Throws CIVIL3D.SANDBOX_VIOLATION when a string token holds AutoLISP, or any word in it is a blocked command, an
  /// external command or alias of a blocked command from acad.pgp (<paramref name="pgpBlocked"/>, from AcadPgpFile;
  /// null before the main thread can read it), or a protected system variable (<see cref="ProtectedVariables"/>). Nothing
  /// has run when it throws.
  /// </summary>
  public static void Check(object[] tokens, ISet<string>? pgpBlocked)
  {
    foreach (var token in tokens.OfType<string>())
    {
      // AutoLISP: AutoCAD takes each space-separated word as its own input and evaluates one that starts with "(" or
      // "!" ("!expr" at a prompt). Only a token starting with "(" was refused, so "!(startapp ...)" or a later word got
      // through (2026-12-03 review).
      if (token.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Any(word => word.StartsWith('(') || word.StartsWith('!')))
      {
        throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION", "AutoLISP expressions are blocked. Use civil3d_execute with C# instead.");
      }

      foreach (var raw in token.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
      {
        if (raw == "~")
        {
          // At a file prompt "~" opens the file window even with FILEDIA off (seen live 2026-12-31: INSERT).
          throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION",
            "'~' as an answer opens AutoCAD's file window in front of the user. Give the file's full path instead.");
        }

        var word = raw.TrimStart('_', '.', '-', '+', '\'').ToUpperInvariant();
        if (word.Length == 0) continue;
        if (ProtectedVariables.TryGetValue(word, out var decides))
        {
          throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION",
            $"'{word}' {decides}; the AI never changes it. The user can, in Civil 3D (OPTIONS or the command line).");
        }

        if (BlockedCommands.Contains(word) || pgpBlocked?.Contains(word) == true)
        {
          throw new JsonRpcDispatchException("CIVIL3D.SANDBOX_VIOLATION",
            $"The '{word}' command is blocked for AI use: it can start programs, load code, close Civil 3D or open a " +
            "dialog that blocks it. If the word is a value, use a dedicated tool or civil3d_execute instead.");
        }
      }
    }
  }

  /// <summary>
  /// Commands that write a file at a path typed at their prompt, outside FileBoundary's allowed folders (network shares
  /// too): saving under another name or a copy, writing blocks or packages out, exporting and plotting to a file. They
  /// aren't refused: acad_command asks the user in Civil 3D first (FileWriteGate), showing the command and its answers,
  /// so the user sees where the file would go (2026-12-10, found by the review of queue group 19; the C# scripts refuse
  /// Database.SaveAs, DxfOut and Wblock outright). QSAVE, which saves the open drawing in place, isn't one.
  /// </summary>
  public static readonly IReadOnlySet<string> FileWriteCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
  {
    "SAVEAS", "SAVE", "SAVEALL", "WBLOCK", "ETRANSMIT", "ARCHIVE", "EXPORTTOAUTOCAD",
    "EXPORT", "DXFOUT", "EXPORTPDF", "EXPORTDWF", "EXPORTDWFX", "EXPORTLAYOUT", "PLOT",
    "PNGOUT", "JPGOUT", "BMPOUT", "TIFOUT", "WMFOUT", "PSOUT", "ACISOUT", "STLOUT", "SAVEIMG",
    "ATTEXT", "DATAEXTRACTION", "LANDXMLOUT", "MAPEXPORT",
  };

  /// <summary>
  /// The first word of any token that is a file-writing command (<see cref="FileWriteCommands"/>), without its _ . -
  /// prefixes, or null. Every word, as for blocked commands: a later answer can start one. With
  /// <paramref name="aliases"/> (acad.pgp's, from <see cref="ParsePgpFileWriters"/>) a short name counts too and comes
  /// back as "W (WBLOCK)": the standard file has W, EXP, PRINT, EPDF and more, which ran without asking (audit
  /// 2026-12-22). After the first word an alias followed by a point is taken as an option (ZOOM's or a selection's W,
  /// for Window), not as a command.
  /// </summary>
  public static string? FileWriteCommand(object[] tokens, IReadOnlyDictionary<string, string>? aliases = null)
  {
    var words = tokens.SelectMany(token => token is string text
      ? text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Cast<object>()
      : new[] { token }).ToList();
    for (var index = 0; index < words.Count; index++)
    {
      if (words[index] is not string raw) continue;
      var word = raw.TrimStart('_', '.', '-', '+', '\'').ToUpperInvariant();
      if (FileWriteCommands.Contains(word)) return word;
      if (aliases == null || !aliases.TryGetValue(word, out var target)) continue;
      var point = index > 0 && index + 1 < words.Count && (words[index + 1] is not string next || LooksLikePoint(next));
      if (!point) return $"{word} ({target})";
    }

    return null;
  }

  /// <summary>
  /// Whether the command switches the current tab: LAYOUT, CTAB or TILEMODE anywhere in it, or MODEL or an acad.pgp short
  /// name (LO, TI, TM) as the command itself. acad_command then steps out of the active sheet viewport first, because
  /// switching from inside one can freeze Civil 3D for good (LayoutTabs). Throws CIVIL3D.INVALID_INPUT when the same call
  /// enters a viewport before the switch: the step out happens before the whole call, so it couldn't help there.
  /// </summary>
  public static bool SwitchesTab(object[] tokens)
  {
    var words = tokens.OfType<string>()
      .SelectMany(token => token.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
      .Select(word => word.TrimStart('_', '.', '-', '+', '\'').ToUpperInvariant())
      .ToList();
    var at = words.FindIndex(word => word is "LAYOUT" or "CTAB" or "TILEMODE");
    if (at < 0) return words.Count > 0 && words[0] is "MODEL" or "LO" or "TI" or "TM";
    if (words.Take(at).Any(word => word is "MSPACE" or "MS" or "CVPORT" or "MVIEW" or "MV"))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
        "This call enters a sheet viewport and then switches tabs, which can freeze Civil 3D. Send the tab switch as its own call. Nothing was run.");
    }

    return true;
  }

  /// <summary>Whether the command itself sets FILEDIA or CMDDIA, so acad_command leaves them alone.</summary>
  public static bool SetsDialogSwitch(object[] tokens) => tokens.OfType<string>()
    .SelectMany(token => token.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
    .Any(word => word.TrimStart('_', '.', '-', '+', '\'').ToUpperInvariant() is "FILEDIA" or "CMDDIA");

  /// <summary>Whether an answer is coordinates ("0,0", "@10,5", "-3.5,2,0", "@10&lt;45").</summary>
  private static readonly HashSet<string> ViewCommands = new(StringComparer.OrdinalIgnoreCase) { "ZOOM", "Z", "REGEN", "REGENALL", "REDRAW", "REDRAWALL" };

  /// <summary>
  /// True for a zoom or redraw and nothing else, which "Ask me first" doesn't ask about. Only the whole shapes below
  /// count: an answer left over when the command ends runs as a command of its own, and the zoom letters are aliases of
  /// others (E is ERASE, C is CIRCLE), so ZOOM, E, E, ALL erased the drawing without asking (review, 2026-12-31).
  /// </summary>
  public static bool OnlyChangesView(object[] tokens)
  {
    static string Bare(string word) => word.TrimStart('_', '.', '-', '\'');
    if (tokens.Length == 0 || tokens[0] is not string command || !ViewCommands.Contains(Bare(command))) return false;
    if (Bare(command).ToUpperInvariant() is not ("ZOOM" or "Z")) return tokens.Length == 1;
    // One letter per answer: an option, # a scale, @ a point, ? anything else.
    var shape = string.Concat(tokens.Skip(1).Select(token => token switch
    {
      double or float or int or long or decimal => "#",
      string text when text.Any(char.IsControl) => "?",
      string text when LooksLikePoint(text) => "@",
      string text when System.Text.RegularExpressions.Regex.IsMatch(text, @"^(\d+\.?\d*|\.\d+)(x|xp)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) => "#",
      string text => Bare(text).ToUpperInvariant() switch
      {
        "E" or "EXTENTS" => "E",
        "A" or "ALL" => "A",
        "P" or "PREVIOUS" => "P",
        "W" or "WINDOW" => "W",
        "C" or "CENTER" => "C",
        "S" or "SCALE" => "S",
        _ => "?",
      },
      { } other when other.GetType().Name is "Point2d" or "Point3d" => "@",
      _ => "?",
    }));
    return shape is "E" or "A" or "P" or "W@@" or "@@" or "C@#" or "S#" or "#";
  }

  private static bool LooksLikePoint(string text) =>
    System.Text.RegularExpressions.Regex.IsMatch(text, @"^[@#*]?[-+]?(\d+\.?\d*|\.\d+)([,<][-+]?(\d+\.?\d*|\.\d+)){1,2}$");

  /// <summary>acad.pgp's aliases of file-writing commands, alias to command (<c>W, *WBLOCK</c>, <c>-W, *-WBLOCK</c>),
  /// without the - prefix, for <see cref="FileWriteCommand"/>.</summary>
  internal static Dictionary<string, string> ParsePgpFileWriters(IEnumerable<string> lines)
  {
    var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var line in lines)
    {
      var text = line.Trim();
      if (text.Length == 0 || text.StartsWith(';')) continue;
      var fields = text.Split(',');
      if (fields.Length < 2 || !fields[1].Trim().StartsWith('*')) continue;
      var target = AliasTarget(fields[1]);
      var name = fields[0].Trim().TrimStart('-');
      if (name.Length > 0 && FileWriteCommands.Contains(target)) aliases[name] = target.ToUpperInvariant();
    }

    return aliases;
  }

  /// <summary>The command an acad.pgp alias field names: "*-WBLOCK" is WBLOCK.</summary>
  private static string AliasTarget(string field) => field.Trim().TrimStart('*').Trim().TrimStart('-');

  /// <summary>
  /// The names acad.pgp lines make dangerous: an external command (<c>DEL, DEL, 8, File to delete: ,</c>: the second
  /// field doesn't start with '*', and a flags field follows), and an alias whose target is a blocked command
  /// (<c>X, *SHELL</c>, <c>X, *-SCRIPT</c>), without the - prefix <see cref="Check"/> takes off. Comments (';') and
  /// blank lines are skipped.
  /// </summary>
  internal static HashSet<string> ParsePgp(IEnumerable<string> lines)
  {
    var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var line in lines)
    {
      var text = line.Trim();
      if (text.Length == 0 || text.StartsWith(';')) continue;
      var fields = text.Split(',');
      if (fields.Length < 2) continue;
      var name = fields[0].Trim().TrimStart('-');
      var second = fields[1].Trim();
      if (name.Length == 0) continue;
      if (second.StartsWith('*'))
      {
        if (BlockedCommands.Contains(AliasTarget(second))) blocked.Add(name);
      }
      else if (fields.Length >= 3 && int.TryParse(fields[2].Trim(), out _))
      {
        blocked.Add(name);
      }
    }

    return blocked;
  }
}
