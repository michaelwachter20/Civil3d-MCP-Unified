// The rule that COGO points are made only when the user asks, and the window that lets the user say so.
// Points from a file come in through Civil 3D's own importer (importPointFile) with no question. Every other way the
// AI can make points first calls RequireAsync, which opens a modal "Allow / Don't allow" window in Civil 3D:
// PointCommands.createCogoPoints and the typed-in importCogoPoints (civil3d_point create / import, pointDomain.ts),
// ScriptCommands for civil3d_execute and saved scripts whose code adds or deletes points (PointCreationRules decides)
// and for acad_command with a point-making command (CREATEPOINTS ...). "Don't allow" is the default button, and no
// answer within 50 s counts as no; then the call fails with CIVIL3D.USER_DECLINED and nothing is changed.
// This is on top of the TS approval token: the AI can request a token itself, but only the user can click Allow.
// CIVIL3D_POINT_CREATION=ask (default) | off (always refuse) | allow (no window; unattended tests only).
// The window is shown on the main thread (CivilExecution.OnMainThreadAsync); no drawing access here.
using System.Text.Json.Nodes;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// The user's say over points made by the AI. Points from a file go through Civil 3D's own importer
/// (<c>importPointFile</c>, CogoPoints.ImportPoints), which needs no question. Any other way of making COGO points
/// (the <c>createCogoPoints</c> and text <c>importCogoPoints</c> actions, a script that calls CogoPoints.Add, the
/// CREATEPOINTS commands) first opens a window in Civil 3D asking the user, which the AI can't answer for them (unlike
/// the approval token, which it requests itself). Unanswered for <see cref="TimeoutSeconds"/>, it counts as no, so
/// the refusal gets back before an MCP client gives up on the call (60 s is a common limit, and a race with it ends
/// in a bare "Request timed out") and nothing is made later behind its back.
/// <para>
/// CIVIL3D_POINT_CREATION sets the policy: <c>ask</c> (the default), <c>off</c> (always refused, no window) or
/// <c>allow</c> (no window: for unattended test setups only).
/// </para>
/// </summary>
public static class PointCreationGate
{
  /// <summary>Seconds the window waits before counting as "Don't allow"; below the common 60 s client limit.</summary>
  public const int TimeoutSeconds = 50;

  /// <summary>
  /// Seconds after a "Don't allow" (or no answer) during which another request is refused without opening the window.
  /// An AI that simply retried reopened it at once, so the user had to say no again (2026-12-04, from
  /// medmonie/civil3d-mcp's notes). Long enough to stop a retry loop, short enough that "yes, try again" in the chat works.
  /// </summary>
  public const int DeclinedPauseSeconds = 30;

  private static DateTime _lastDeclinedUtc = DateTime.MinValue;

  /// <summary>True when <paramref name="code"/> (a script) makes COGO points (PointCreationRules).</summary>
  public static bool ScriptAddsPoints(string code) => PointCreationRules.ScriptAddsPoints(code);

  /// <summary>True when <paramref name="code"/> (a script) deletes COGO points (PointCreationRules).</summary>
  public static bool ScriptRemovesPoints(string code) => PointCreationRules.ScriptRemovesPoints(code);

  /// <summary>What a script does to points, for the window's wording: "create", "delete", "create and delete", or
  /// null when it does neither.</summary>
  public static string? ScriptPointAction(string code)
  {
    var adds = ScriptAddsPoints(code);
    var removes = ScriptRemovesPoints(code);
    return adds && removes ? "create and delete" : adds ? "create" : removes ? "delete" : null;
  }

  /// <summary>True for one of Civil 3D's point-making commands (PointCreationRules).</summary>
  public static bool IsCreateCommand(string commandName) => PointCreationRules.IsCreateCommand(commandName);

  /// <summary>The details for code the AI runs: what it says it does, the values it passes and the code itself.</summary>
  public static string ScriptDetails(string heading, string? description, JsonObject? args, string code)
  {
    var lines = new List<string> { heading };
    if (!string.IsNullOrWhiteSpace(description)) lines.Add(description);
    lines.Add("");
    lines.Add("Run with:");
    if (args == null || args.Count == 0) lines.Add("  (no values)");
    else lines.AddRange(args.Select(pair => $"  {pair.Key} = {pair.Value?.ToJsonString() ?? "null"}"));
    lines.Add("");
    lines.Add("Code:");
    lines.Add(code);
    return string.Join("\n", lines);
  }

  /// <summary>The details for points the AI types in: one line each, the first <paramref name="max"/> of them.</summary>
  public static string PointListDetails(IReadOnlyList<string> pointLines, int max = 25)
  {
    var shown = pointLines.Take(max).ToList();
    if (pointLines.Count > max) shown.Add($"...and {pointLines.Count - max} more");
    return "Points:\n" + string.Join("\n", shown);
  }

  /// <summary>
  /// Asks the user in Civil 3D whether the AI may make points (<paramref name="what"/> says what, e.g. "3 COGO points,
  /// the first at E 2000.50, N 5000.25"). <paramref name="details"/>, when given, goes in a collapsed "Details" section
  /// under it (the values the AI passed, the code it runs, the points it types in), so the user can look before
  /// answering. <paramref name="action"/> ("create", "delete", "create and delete") goes in the window's title and
  /// question. Returns when allowed (or at once when the policy is allow); throws CIVIL3D.USER_DECLINED when the user
  /// says no or doesn't answer in time, and CIVIL3D.POINT_CREATION_OFF when the policy is off. Callers ask before they
  /// queue their write, so nothing has been changed when it throws.
  /// </summary>
  public static async Task RequireAsync(string what, string? details = null, string action = "create")
  {
    var policy = (Environment.GetEnvironmentVariable("CIVIL3D_POINT_CREATION") ?? "ask").Trim().ToLowerInvariant();
    if (policy == "allow")
    {
      return;
    }

    if (policy == "off")
    {
      throw new JsonRpcDispatchException("CIVIL3D.POINT_CREATION_OFF",
        $"Making points this way is turned off (CIVIL3D_POINT_CREATION=off): {what.TrimEnd('.')}. Bring points in from a file with " +
        "civil3d_point action import_file (Civil 3D's own importer).");
    }

    await AiPermissions.RequireLimitsAsync(); // a yes to what would be refused anyway couldn't matter
    var sinceNo = DateTime.UtcNow - _lastDeclinedUtc;
    if (sinceNo < TimeSpan.FromSeconds(DeclinedPauseSeconds))
    {
      throw new JsonRpcDispatchException("CIVIL3D.USER_DECLINED",
        $"The user said no to making points {sinceNo.TotalSeconds:0} s ago, so Civil 3D didn't ask again: {what.TrimEnd('.')}. Nothing " +
        $"was changed. Ask the user in the chat whether they want the points; if they do, try again after {DeclinedPauseSeconds} s from their no.");
    }

    var cancellation = PluginRuntime.GetCurrentRequestCancellationToken();
    var allowed = await CivilExecution.OnMainThreadAsync(() =>
    {
      // The caller may have hung up while Civil 3D was busy: don't ask for nobody.
      cancellation.ThrowIfCancellationRequested();
      var yes = Ask(what, details, action);
      if (yes) ChangeConsent.Note();
      return Task.FromResult(yes);
    });
    if (!allowed)
    {
      _lastDeclinedUtc = DateTime.UtcNow;
      throw new JsonRpcDispatchException("CIVIL3D.USER_DECLINED",
        $"The user didn't allow it in Civil 3D (said no, or didn't answer within {TimeoutSeconds} s): {what.TrimEnd('.')}. Nothing " +
        "was changed. For points from a file use civil3d_point action import_file (Civil 3D's own importer).");
    }
  }

  /// <summary>The question window (ConsentWindow): "Allow" / "Don't allow" (the default), no after TimeoutSeconds.
  /// True only for an explicit "Allow". The drawing the points would go into heads the collapsed details.</summary>
  private static bool Ask(string what, string? details, string action)
  {
    var drawing = App.DocumentManager.MdiActiveDocument?.Name;
    var detailText = (string.IsNullOrWhiteSpace(drawing) ? "" : $"Into drawing: {System.IO.Path.GetFileName(drawing)}\n\n")
      + (string.IsNullOrWhiteSpace(details) ? "No more detail was given." : details);
    return ConsentWindow.Ask($"Civil 3D MCP: {action} points?", $"The AI (Civil 3D MCP) wants to {action} points in this drawing:",
      what, detailText, TimeoutSeconds, "PointCreationGate");
  }}
