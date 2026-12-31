// FileWriteGate.cs - asks the user in Civil 3D before acad_command runs a command that writes a file (SAVEAS, WBLOCK,
// EXPORT, DXFOUT, PLOT to a file, ...; AcadCommandGuard.FileWriteCommands). Those write wherever their prompt is told,
// outside FileBoundary's allowed folders and on network shares too, so the user sees the command and its answers (the
// path among them) and says yes or no; the AI can't answer the window (ConsentWindow). Same rules as the points window:
// "Don't allow" is the default, no answer within 50 s is no, and after a no the same question isn't asked again for
// 30 s. CIVIL3D_FILE_WRITE_COMMANDS=ask (default) | off (always refused) | allow (no window; unattended tests only).
// Added 2026-12-10 after the review of queue group 19 found acad_command could write files unchecked.
namespace Civil3DMcpPlugin;

/// <summary>The user's say over files written by AutoCAD commands the AI runs.</summary>
internal static class FileWriteGate
{
  private const int TimeoutSeconds = 50;
  private const int DeclinedPauseSeconds = 30;
  private static DateTime _lastDeclinedUtc = DateTime.MinValue;

  /// <summary>
  /// Asks before <paramref name="command"/> (a file-writing command found in <paramref name="tokens"/>) runs. Returns
  /// when allowed; throws CIVIL3D.USER_DECLINED (no, no answer, or a no within the last 30 s) or
  /// CIVIL3D.FILE_WRITE_COMMANDS_OFF, before anything has run.
  /// </summary>
  public static async Task RequireAsync(string command, object[] tokens)
  {
    var policy = (Environment.GetEnvironmentVariable("CIVIL3D_FILE_WRITE_COMMANDS") ?? "ask").Trim().ToLowerInvariant();
    if (policy == "allow") return;
    if (policy == "off")
    {
      throw new JsonRpcDispatchException("CIVIL3D.FILE_WRITE_COMMANDS_OFF",
        $"Commands that write files are turned off for the AI (CIVIL3D_FILE_WRITE_COMMANDS=off): {command}. Use a dedicated tool (civil3d_drawing save with saveAs, PDF publishing, LandXML export), which writes only inside the allowed folders.");
    }

    await AiPermissions.RequireLimitsAsync(); // a yes to what would be refused anyway couldn't matter
    var sinceNo = DateTime.UtcNow - _lastDeclinedUtc;
    if (sinceNo < TimeSpan.FromSeconds(DeclinedPauseSeconds))
    {
      throw new JsonRpcDispatchException("CIVIL3D.USER_DECLINED",
        $"The user said no to a command that writes a file {sinceNo.TotalSeconds:0} s ago, so Civil 3D didn't ask again ({command}). Nothing ran. Ask the user in the chat; if they want it, try again after {DeclinedPauseSeconds} s from their no.");
    }

    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    var answers = string.Join("\n", tokens.Select(token => "  " + (token as string ?? token?.ToString() ?? "")));
    var details = "The command and its answers, as the AI sends them (a path among them is where the file goes):\n" + answers;
    var what = $"The {command} command, which writes a file wherever its answers say: {Summary(tokens)}";
    var allowed = await CivilExecution.OnMainThreadAsync(() =>
    {
      // The caller may have hung up while Civil 3D was busy: don't ask for nobody.
      cancellation.ThrowIfCancellationRequested();
      var drawing = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument?.Name;
      var yes = ConsentWindow.Ask($"Civil 3D MCP: write a file with {command}?", "The AI (Civil 3D MCP) wants to run a command that writes a file:",
        what, (string.IsNullOrWhiteSpace(drawing) ? "" : $"From drawing: {Path.GetFileName(drawing)}\n\n") + details, TimeoutSeconds, "FileWriteGate");
      if (yes) ChangeConsent.Note();
      return Task.FromResult(yes);
    });
    if (!allowed)
    {
      _lastDeclinedUtc = DateTime.UtcNow;
      throw new JsonRpcDispatchException("CIVIL3D.USER_DECLINED",
        $"The user didn't allow {command} in Civil 3D (said no, or didn't answer within {TimeoutSeconds} s). Nothing ran.");
    }
  }

  /// <summary>The answers that look like paths (a drive, a share or a file extension), else all of them, shortened.</summary>
  private static string Summary(object[] tokens)
  {
    var words = tokens.OfType<string>().Where(token => token.Length > 0).ToList();
    var paths = words.Where(word => word.Contains(":\\") || word.StartsWith("\\\\") || Path.HasExtension(word) && word.Contains('\\')).ToList();
    var text = string.Join("  ", paths.Count > 0 ? paths : words);
    return text.Length > 300 ? text[..300] + "..." : text;
  }
}