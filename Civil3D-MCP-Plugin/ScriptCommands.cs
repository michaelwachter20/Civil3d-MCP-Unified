// ScriptCommands.cs - the JSON-RPC face of the Roslyn code-execution engine and of acad_command.
// Methods (CommandDispatcher.cs): executeCode, queryCode, compileCode, getScriptingStatus, apiLookup, runAcadCommand,
// scriptSave, scriptList, scriptGet, scriptRun, scriptDelete. Caller: src/tools/domains/scriptingDomain.ts
// (civil3d_execute, civil3d_query, acad_command, civil3d_script). PluginEntry calls the MCPRUN / MCPSCRIPTS helpers.
// The work is done by ScriptSandbox + ScriptSymbolCheck (what code may do), ScriptEngine (compile and run inside the
// host gate: write runs in command context with a lock, one transaction and UNDO BEGIN/END; read runs on the main
// thread, transaction always aborted), ScriptContext (the script globals) and ScriptLibrary (saved .csx files,
// written only through FileBoundary). Code that creates COGO points asks the user first (PointCreationGate).
// Approval for write runs is enforced on the Node side before a request gets here.
using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.Civil.ApplicationServices;
using App = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Civil3DMcpPlugin;

/// <summary>
/// JSON-RPC handlers for code execution (civil3d_execute / civil3d_query),
/// raw AutoCAD commands (acad_command), and the saved-script library, plus the
/// MCPRUN / MCPSCRIPTS command-line commands.
/// </summary>
public static class ScriptCommands
{

  // ---------------------------------------------------------------------------
  // Code execution
  // ---------------------------------------------------------------------------

  /// <summary>
  /// <c>executeCode</c> (civil3d_execute): compiles and runs AI-written C# as a drawing change. Reads <c>code</c>
  /// (required), <c>description</c>, <c>args</c> (object, given to the script as <c>Args</c>) and <c>timeoutSeconds</c>
  /// (1-1800, this call's limit; past it nothing is committed, see ScriptEngine.RunInDocumentAsync), and the
  /// WriteSafety switches <c>requireSaved</c> and <c>backup</c> (checked before anything runs). The transaction is
  /// committed and the run is one undo step. Returns the run (see <see cref="Describe"/>). Throws
  /// CIVIL3D.SANDBOX_VIOLATION, CIVIL3D.COMPILATION_ERROR, CIVIL3D.SCRIPT_ERROR, CIVIL3D.TIMEOUT (nothing committed
  /// in those cases), and the PointCreationGate refusal when the user says no to code that creates COGO points.
  /// </summary>
  public static async Task<object?> ExecuteCodeAsync(JsonObject? parameters)
  {
    return await RunCodeAsync(parameters, write: true);
  }

  /// <summary>
  /// <c>queryCode</c> (civil3d_query): runs AI-written C# read-only. Same parameters as <see cref="ExecuteCodeAsync"/>;
  /// the read-only sandbox rules also apply and the transaction is always aborted, so the drawing is not changed and
  /// no undo step is added. Same error codes, minus the point-creation question.
  /// </summary>
  public static async Task<object?> QueryCodeAsync(JsonObject? parameters)
  {
    return await RunCodeAsync(parameters, write: false);
  }

  /// <summary>Shared body of execute/query: point-creation question (writes only), compile off the main thread, run
  /// through the host gate, describe the result.</summary>
  private static async Task<object?> RunCodeAsync(JsonObject? parameters, bool write)
  {
    var code = PluginRuntime.GetRequiredString(parameters, "code");
    var description = PluginRuntime.GetOptionalString(parameters, "description") ?? (write ? "execute" : "query");
    var args = parameters?["args"] as JsonObject;
    var preview = write && (PluginRuntime.GetOptionalBool(parameters, "preview") ?? false);
    if (write && !preview)
    {
      // The user's limit on the ribbon (AiPermissions); a preview keeps nothing, so it is allowed.
      AiPermissions.RequireCodeWrite("C# that changes the drawing (civil3d_execute)");
    }

    var settings = ReadRunSettings(parameters, write, preview);
    // A preview keeps nothing, so it creates no points and needn't ask.
    var pointAction = write && !preview ? PointCreationGate.ScriptPointAction(code) : null;
    if (pointAction != null)
    {
      await PointCreationGate.RequireAsync($"C# run by the AI ({description}) that will {pointAction} COGO points.",
        PointCreationGate.ScriptDetails("Code written by the AI for this request.", description, args, code), pointAction);
    }

    // Compile on the request thread so AutoCAD is not blocked by Roslyn.
    var mode = preview ? ScriptMode.Preview : write ? ScriptMode.Write : ScriptMode.Read;
    var compiled = await Task.Run(() => ScriptEngine.Compile(code, mode));
    // After compiling: the user isn't asked about code that can't run.
    if (write && !preview) await AiPermissions.RequireDrawingWriteAsync();
    var run = await ScriptEngine.RunFromRequestAsync(compiled, args, write, description, settings);
    return Describe(run, preview ? "preview" : write ? "execute" : "query", null);
  }

  /// <summary>
  /// A request's run settings: <c>timeoutSeconds</c>, and for a write the WriteSafety switches (not for a preview,
  /// which keeps nothing), <c>preview</c> and <c>changeItems</c> (0-100, how many changed objects each group of the
  /// change list names). CIVIL3D.INVALID_INPUT for a bad value, before anything runs.
  /// </summary>
  internal static ScriptRunSettings ReadRunSettings(JsonObject? parameters, bool write, bool preview)
  {
    var changeItems = PluginRuntime.GetOptionalInt(parameters, "changeItems") ?? ScriptChangeList.DefaultItems;
    if (changeItems is < 0 or > ScriptChangeList.MaxItems)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"changeItems must be 0 to {ScriptChangeList.MaxItems}. Nothing was run.");
    }

    return new ScriptRunSettings(
      ScriptEngine.ReadTimeLimit(parameters),
      write && !preview ? WriteSafety.Read(parameters) : null,
      preview,
      changeItems);
  }

  /// <summary>
  /// <c>compileCode</c>: compile-only check, used by the AI to validate code before saving or executing. Reads
  /// <c>code</c> (required) and <c>mode</c> ("write" default, or "read"); runs the sandbox and symbol checks for that
  /// mode. Returns success, mode, the source hash and compiler warnings. Doesn't touch the drawing. Throws
  /// CIVIL3D.SANDBOX_VIOLATION / CIVIL3D.COMPILATION_ERROR / CIVIL3D.INVALID_INPUT.
  /// </summary>
  public static async Task<object?> CompileCodeAsync(JsonObject? parameters)
  {
    var code = PluginRuntime.GetRequiredString(parameters, "code");
    var write = ScriptLibrary.NormalizeMode(PluginRuntime.GetOptionalString(parameters, "mode")) == "write";
    var compiled = await Task.Run(() => ScriptEngine.Compile(code, write));
    return new Dictionary<string, object?>
    {
      ["success"] = true,
      ["mode"] = write ? "write" : "read",
      ["hash"] = compiled.Hash,
      ["warnings"] = compiled.Warnings,
    };
  }

  /// <summary><c>getScriptingStatus</c>: no parameters. Returns the scripts folder, saved-script count, whether host
  /// protection is on, the timeout, undo grouping, view following, the script globals and default imports. Doesn't
  /// touch the drawing.</summary>
  public static Task<object?> GetScriptingStatusAsync()
  {
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["roslyn"] = true,
      ["scriptsDirectory"] = ScriptLibrary.Directory,
      ["savedScriptCount"] = ScriptLibrary.List().Count,
      ["sandboxHostProtection"] = ScriptSandbox.HostProtectionEnabled,
      ["timeoutSeconds"] = (int)ScriptEngine.Timeout.TotalSeconds,
      ["maxTimeoutSeconds"] = ScriptEngine.MaxTimeoutSeconds,
      ["undoGrouping"] = ScriptEngine.UndoGroupingEnabled,
      ["followView"] = ViewFollower.Enabled,
      ["globals"] = new[] { "Document", "CivilDoc", "Database", "Transaction", "Editor", "Args", "ModelSpace", "IsWriteMode", "CancellationToken", "Print(obj)", "Get<T>(id, mode)", "AddToModelSpace(entity)", "FromHandle(hex)", "SwitchTab(name)" },
      ["imports"] = ScriptEngine.Imports,
    });
  }

  /// <summary>
  /// <c>apiLookup</c> (civil3d_script action=api): searches the Autodesk types and members a script can use (see
  /// <see cref="ScriptApiLookup.Lookup"/> for the parameters). Uses the symbols of a tiny read script compiled the same
  /// way as every script (cached), off the main thread. Doesn't touch the drawing.
  /// </summary>
  public static async Task<object?> ApiLookupAsync(JsonObject? parameters)
  {
    return await Task.Run(() =>
    {
      var compiled = ScriptEngine.Compile("return 0;", writeMode: false);
      return (object?)ScriptApiLookup.Lookup(compiled.Script.GetCompilation(), parameters);
    });
  }

  // ---------------------------------------------------------------------------
  // Raw AutoCAD commands
  // ---------------------------------------------------------------------------

  /// <summary>
  /// <c>runAcadCommand</c> (acad_command): runs one AutoCAD command with its prompt answers through
  /// <c>Editor.CommandAsync</c>. Reads <c>command</c> (required): a string, or an array whose first item is the command
  /// name and the rest are answers (strings, numbers, booleans as _Yes/_No, {x,y,z?} points, "" for Enter,
  /// {handle} for an object prompt and {handles:[...]} for a "Select objects" prompt; see <see cref="ResolveObjectTokens"/>),
  /// and optionally <c>dialog</c> {title, press, times?}: a dialog the command opens and the button the plugin presses in
  /// it during this command only (<see cref="DialogButtonPresser"/>); the answer's <c>dialog.pressed</c> says how often.
  /// <c>cancelIfWaiting</c> (bool, default false) presses Esc for the command when the answers run out and it still waits
  /// (see <see cref="CancelLeftWaitingAsync"/>). A command that fails at a prompt always gets the Esc.
  /// Runs in command context through the host gate (not WriteAsync: no transaction of its own), so it can change the
  /// drawing. The answer has <c>completed</c>, <c>commands</c> (each command that ran, and whether it ended, was cancelled
  /// or failed) and <c>commandLines</c> (what was printed); when the command is still waiting for input after the answers,
  /// completed is false, with stillRunning (the command names). File and plot dialogs are switched off for the run
  /// (FILEDIA, CMDDIA), so such a command asks on the command line instead of opening a window, unless <c>dialog</c> is
  /// given or the command sets those itself. Throws CIVIL3D.INVALID_INPUT (no command name, a handle that isn't an
  /// object of the active drawing), CIVIL3D.SANDBOX_VIOLATION (AutoLISP or a blocked command while host protection is
  /// on), CIVIL3D.COMMAND_FAILED, and asks the user first for commands that create COGO points or write files
  /// (CIVIL3D.USER_DECLINED when they don't allow it).
  /// </summary>
  public static async Task<object?> RunAcadCommandAsync(JsonObject? parameters)
  {
    AiPermissions.RequireCodeWrite("AutoCAD commands (acad_command)");
    var tokens = ParseCommandTokens(parameters);
    var dialog = ParseDialog(parameters?["dialog"]);
    var cancelIfWaiting = PluginRuntime.GetOptionalBool(parameters, "cancelIfWaiting") ?? false;
    var commandName = tokens[0] as string ?? string.Empty;
    var normalized = commandName.TrimStart('_', '.', '-', '+').ToUpperInvariant();

    // Every word of every token (AcadCommandGuard); acad.pgp's externals and aliases are checked on the main thread.
    if (ScriptSandbox.HostProtectionEnabled)
    {
      AcadCommandGuard.Check(tokens, pgpBlocked: null);
    }

    // Every word of every token, not just the command name: ["_.REGEN", "_.CREATEPOINTS", ...] ran CREATEPOINTS as a
    // follow-on command without asking (2026-12-03 review).
    var pointCommand = tokens.OfType<string>()
      .SelectMany(token => token.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
      .Select(word => word.TrimStart('_', '.', '-', '+', '\'').ToUpperInvariant())
      .FirstOrDefault(PointCreationGate.IsCreateCommand);
    if (pointCommand != null)
    {
      await PointCreationGate.RequireAsync($"the Civil 3D command {pointCommand}, which creates COGO points.");
    }

    // A command that writes a file (SAVEAS, WBLOCK, EXPORT, ...) writes wherever its prompt is told, outside the
    // allowed folders: the user is asked first, seeing the command and the path (FileWriteGate).
    var aliases = await CivilExecution.OnMainThreadAsync(() => Task.FromResult(AcadPgpFile.FileWriters()));
    if (AcadCommandGuard.FileWriteCommand(tokens, aliases) is { } fileCommand)
    {
      await FileWriteGate.RequireAsync(fileCommand, tokens);
    }

    var looksOnly = AcadCommandGuard.OnlyChangesView(tokens);
    if (!looksOnly) await AiPermissions.RequireDrawingWriteAsync();

    var result = await CivilExecution.ExecuteInCommandContextAsync(async () =>
    {
      // Again once it starts: the user may have lowered the level while it waited (for a window, or in the queue).
      AiPermissions.RequireCodeWrite("AutoCAD commands (acad_command)");
      if (!looksOnly) AiPermissions.RequireDrawingWrite();
      var (document, _) = CivilExecution.GetVerifiedActiveDocuments();
      if (ScriptSandbox.HostProtectionEnabled)
      {
        AcadCommandGuard.Check(tokens, AcadPgpFile.Blocked());
      }

      var answers = ResolveObjectTokens(tokens, document.Database);
      if (AcadCommandGuard.SwitchesTab(tokens)) LayoutTabs.LeaveViewport(document);
      var started = DateTime.UtcNow;
      var presser = dialog is { } d ? DialogButtonPresser.Start(d.Title, d.Press, d.Times) : null;
      // What the command changes among the system variables (SystemVariableWatch); the dialog switches go back when it
      // fails or is left waiting (the ed-fos/autocad-mcp review: a SAVEAS that stopped early left FILEDIA at 0).
      var watch = SystemVariableWatch.Take();
      // AutoCAD only prints "Unknown command" and goes on to run each answer as a command, which read as success.
      var unknown = new List<string>();
      var linesBefore = CommandLineMonitor.LastLines(WatchedLines);
      var noWindows = dialog == null && !AcadCommandGuard.SetsDialogSwitch(tokens);
      if (noWindows) SystemVariableWatch.HideFileDialogs();
      void NoteUnknown(object? sender, Autodesk.AutoCAD.ApplicationServices.UnknownCommandEventArgs e) => unknown.Add(e.GlobalCommandName);
      document.UnknownCommand += NoteUnknown;
      Extras.ExtrasCommands.WithoutWindows = true; // the user's own tools don't pop up a window for the AI
      try
      {
        await document.Editor.CommandAsync(answers);
      }
      catch (System.Exception exception)
      {
        var restored = watch.RestoreDialogSwitches();
        // An answer it can't take can leave the command at its prompt (seen live 2026-12-31: CIRCLE with a word as its
        // radius). It has failed, so end it, instead of leaving the user in a command they didn't start.
        var left = StillRunningCommands();
        if (left.Count > 0) document.SendStringToExecute("\x03\x03", true, false, false);
        throw new JsonRpcDispatchException(
          "CIVIL3D.COMMAND_FAILED",
          $"Command '{commandName}' failed: {exception.Message}. Check the prompt sequence (use \"\" for Enter) and prefix with '_.' for language independence." +
          (left.Count > 0 ? $" It was still at a prompt, so Esc was pressed for {string.Join(", ", left)}." : string.Empty) +
          (restored != null ? $" Dialog switches it had changed were put back: {string.Join(", ", restored.Select(pair => $"{pair.Key}={pair.Value ?? "(couldn't)"}"))}." : string.Empty));
      }
      finally
      {
        Extras.ExtrasCommands.WithoutWindows = false;
        document.UnknownCommand -= NoteUnknown;
        presser?.Dispose();
      }

      if (unknown.Any(name => string.Equals(name.TrimStart('_', '.', '-', '+'), normalized, StringComparison.OrdinalIgnoreCase)))
      {
        watch.RestoreDialogSwitches();
        throw new JsonRpcDispatchException("CIVIL3D.COMMAND_FAILED", $"Civil 3D has no command '{commandName}' (Unknown command). " +
          (tokens.Length == 1 ? "Nothing ran." : "AutoCAD may have run the answers after it as commands of their own: check the drawing before going on.") +
          " Look up the command's name with civil3d_help action=search." +
          // Project Explorer's commands only run under their full name here, not the one Autodesk's help gives (live 2026-12-31).
          (normalized.StartsWith("AECC", StringComparison.Ordinal) ? string.Empty
            : $" If the help gives this name, it may be the short one of an Autodesk add-in's command: try 'Aecc{commandName.TrimStart('_', '.', '-', '+')}'."));
      }

      // CommandAsync returns once it has used up the answers, even when the command is still waiting at a prompt
      // ("Select objects:", a pick, a prompt the answers didn't expect). Say so instead of plain success, or the AI
      // builds on a command that never finished and a later call cancels it (LuiccianDev/autocad-mcp review).
      var stillRunning = StillRunningCommands();
      if (noWindows && stillRunning.Count == 0) watch.RestoreFileDialogs();
      var ran = CommandLineMonitor.OutcomesSince(started);
      var stopped = ran.Where(one => one.Outcome is "cancelled" or "failed").ToList();
      var printed = CommandLineText.New(linesBefore, CommandLineMonitor.LastLines(WatchedLines));
      PluginLog.Info("Script", $"acad_command {commandName} tokens={tokens.Length} dialogPressed={presser?.Pressed} stillRunning={string.Join("|", stillRunning)}");
      var answer = new Dictionary<string, object?>
      {
        ["success"] = true,
        ["command"] = commandName,
        ["tokenCount"] = tokens.Length,
        ["elapsedMs"] = (long)(DateTime.UtcNow - started).TotalMilliseconds,
        ["completed"] = stillRunning.Count == 0 && stopped.Count == 0,
        ["commands"] = ran.Select(one => $"{one.Command}: {one.Outcome}").ToList(),
        // The newest line can still be missing right after CommandAsync returns (seen live), so this is not proof.
        ["commandLines"] = printed.TakeLast(40).ToList(),
        ["note"] = stopped.Count > 0
          ? $"{string.Join(", ", stopped.Select(one => $"{one.Command} was {(one.Outcome == "failed" ? "stopped by an error" : "cancelled")}"))}: commandLines may say why. Check the drawing before going on."
          : "commandLines is what the command printed (the newest line can be missing). Verify results with civil3d_query.",
      };
      if (stillRunning.Count > 0)
      {
        // The command line can lag one prompt behind right after CommandAsync returns (live: "Specify first point:"
        // while LINE already waited for the next point), so these are the last lines, not a reliable current prompt.
        answer["stillRunning"] = stillRunning;
        answer["lastCommandLines"] = CommandLineMonitor.LastLines(3);
        if (watch.RestoreDialogSwitches() is { } restoredWhileWaiting) answer["systemVariablesRestored"] = restoredWhileWaiting;
        answer["note"] =
          $"The command didn't finish: {string.Join(", ", stillRunning)} is still waiting for input. lastCommandLines are the last " +
          "command-line lines; they can lag one prompt behind (civil3d_drawing action=command_line shows the current one). " +
          "acad_command can't answer a command that is already running. Tell the user it is waiting: they finish it in Civil 3D " +
          "(for example a pick only they can make) or press Esc; then, if needed, run it again with every answer, ending with \"\" " +
          "for Enter (cancelIfWaiting=true presses Esc for you when the answers run out). Until it ends, other requests wait " +
          "(CIVIL3D.HOST_BUSY).";
        // Queued here, on the main thread with the command's own drawing in front, so Esc can't reach another drawing.
        if (cancelIfWaiting) document.SendStringToExecute("\x03\x03", true, false, false);
      }
      if (unknown.Count > 0) answer["unknownCommands"] = unknown.Distinct().ToList(); // answers left over and run as commands
      if (watch.Changed() is { } changedVariables) answer["systemVariablesChanged"] = changedVariables;
      if (dialog is { } asked && presser != null)
      {
        answer["dialog"] = new Dictionary<string, object?>
        {
          ["title"] = asked.Title,
          ["press"] = asked.Press,
          ["pressed"] = presser.Pressed,
          ["method"] = presser.Method,
          ["note"] = presser.Pressed == 0
            ? "No window with that exact title (or no such button) appeared during the command, so nothing was pressed: the user answered it, or the title/caption differs."
            : null,
        };
      }

      return answer;
    });

    if (cancelIfWaiting && result.ContainsKey("stillRunning")) await CancelLeftWaitingAsync(result);
    return result;
  }

  /// <summary>
  /// After the Esc that <c>cancelIfWaiting</c> queued: waits up to 3 s for the command to end and says so in
  /// <paramref name="answer"/> (<c>cancelledWhileWaiting</c>, and stillRunning goes), or leaves the answer as it was,
  /// with a note, when it is still there. A command that repeats its first prompt (Create Grading asks "Select the
  /// feature:" again) only ends this way, and one left at a prompt holds up every later request (live, 2026-12-31).
  /// </summary>
  private static async Task CancelLeftWaitingAsync(Dictionary<string, object?> answer)
  {
    var waiting = (List<string>)answer["stillRunning"]!;
    for (var tries = 0; tries < 15; tries++)
    {
      await Task.Delay(200);
      List<string> left;
      try
      {
        left = await CivilExecution.OnMainThreadAsync(StillRunningCommands, TimeSpan.FromSeconds(3));
      }
      catch (TimeoutException)
      {
        break;
      }

      if (waiting.Any(left.Contains)) continue;
      answer.Remove("stillRunning");
      answer["cancelledWhileWaiting"] = waiting;
      answer["note"] = $"The answers ran out while {string.Join(", ", waiting)} was still asking (lastCommandLines), so Esc was pressed for it, as " +
        "cancelIfWaiting asks. What it had already made stays; what it was still asking about was not done. Verify with civil3d_query.";
      return;
    }

    answer["note"] = $"Esc was pressed for {string.Join(", ", waiting)} (cancelIfWaiting), but it hasn't ended. Ask the user to press Esc in Civil 3D.";
  }

  /// <summary>How many of the newest command-line lines are compared before and after a command.</summary>
  private const int WatchedLines = 100;

  /// <summary>
  /// The commands still running after acad_command's answers were used up: CMDNAMES of the active drawing plus those
  /// the command events say are running, without EXECUTEFUNCTION (the plugin's own command-context wrapper). Main
  /// thread only. Empty when the command finished.
  /// </summary>
  internal static List<string> StillRunningCommands()
  {
    const string Wrapper = "EXECUTEFUNCTION";
    var names = new List<string>();
    void Add(string? text)
    {
      // CMDNAMES joins nested commands with an apostrophe ("EXECUTEFUNCTION'LINE"), the events list with ", ": split on
      // anything that can't be in a command name. A name still glued to the wrapper (seen live as
      // "EXECUTEFUNCTIONLINE", Civil 3D 2027.1.1) loses the wrapper prefix.
      foreach (var raw in System.Text.RegularExpressions.Regex.Split(text ?? string.Empty, "[^A-Za-z0-9_$]+"))
      {
        var name = raw.Trim('_').ToUpperInvariant();
        if (name.StartsWith(Wrapper, StringComparison.Ordinal)) name = name.Substring(Wrapper.Length).TrimStart('_');
        if (name.Length > 0 && !names.Contains(name)) names.Add(name);
      }
    }

    Add(Convert.ToString(Autodesk.AutoCAD.ApplicationServices.Application.GetSystemVariable("CMDNAMES")));
    Add(CommandLineMonitor.ActiveCommandNames());
    return names;
  }

  /// <summary>Turns <c>command</c> into the object[] CommandAsync takes (strings, invariant-culture numbers, Point3d,
  /// _Yes/_No). CIVIL3D.INVALID_INPUT when it is missing, empty, or the first token isn't a command name.</summary>
  private static object[] ParseCommandTokens(JsonObject? parameters)
  {
    var node = parameters?["command"] ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "command is required.");
    var items = node is JsonArray array ? array.ToList() : new List<JsonNode?> { node };
    if (items.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "command must contain at least the command name.");
    }

    var tokens = new object[items.Count];
    for (var index = 0; index < items.Count; index++)
    {
      tokens[index] = items[index] switch
      {
        null => string.Empty,
        JsonObject one when one["handle"] != null => new ObjectToken(ReadHandle(one["handle"], $"command[{index}].handle")),
        JsonObject many when many["handles"] is JsonArray list => new SelectionToken(ReadHandles(list, $"command[{index}].handles")),
        JsonObject point when point["x"] != null && point["y"] != null => ScriptJson.ToPoint3d(point, $"command[{index}]"),
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonValue value when ScriptJson.TryGetDouble(value, out var number) => number.ToString("R", CultureInfo.InvariantCulture),
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag ? "_Yes" : "_No",
        var other => other.ToJsonString(),
      };
    }

    if (tokens[0] is not string first || string.IsNullOrWhiteSpace(first))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "The first command token must be the command name.");
    }

    return tokens;
  }

  /// <summary>The dialog acad_command may answer: its exact title, the button to press, and how many times.</summary>
  private sealed record DialogAnswer(string Title, string Press, int Times);

  /// <summary>Reads the optional <c>dialog</c> parameter ({title, press, times?}). Null when absent;
  /// CIVIL3D.INVALID_INPUT when title or press is missing or too long, or times is outside 1-20.</summary>
  private static DialogAnswer? ParseDialog(JsonNode? node)
  {
    if (node == null) return null;
    if (node is not JsonObject obj)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "dialog must be {\"title\": \"...\", \"press\": \"OK\"}.");
    }

    static string Text(JsonNode? value, string name, int max)
    {
      var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : string.Empty;
      if (text.Length == 0 || text.Length > max)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"dialog.{name} must be 1-{max} characters.");
      }

      return text;
    }

    var times = 1;
    if (obj["times"] is JsonValue t && (!t.TryGetValue<int>(out times) || times < 1 || times > 20))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "dialog.times must be 1-20.");
    }

    return new DialogAnswer(Text(obj["title"], "title", 200), Text(obj["press"], "press", 60), times);
  }

  /// <summary>An object answer ({"handle": "5687F"}): given to the prompt as the object itself, as a click on it would.</summary>
  private sealed record ObjectToken(long Handle);

  /// <summary>A selection answer ({"handles": [...]}): given to a "Select objects" prompt as one selection set.</summary>
  private sealed record SelectionToken(long[] Handles);

  /// <summary>Reads one handle (hex text, e.g. "5687F"). CIVIL3D.INVALID_INPUT when it isn't one.</summary>
  private static long ReadHandle(JsonNode? node, string where)
  {
    var text = node is JsonValue value && value.TryGetValue<string>(out var s) ? s.Trim() : null;
    if (string.IsNullOrEmpty(text) || text.Length > 16 || !long.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var handle) || handle <= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{where} must be an object handle in hex, e.g. \"5687F\".");
    }

    return handle;
  }

  /// <summary>Reads a non-empty list of handles. CIVIL3D.INVALID_INPUT when it is empty or holds a non-handle.</summary>
  private static long[] ReadHandles(JsonArray list, string where)
  {
    if (list.Count == 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"{where} must list at least one handle.");
    }

    return list.Select((node, index) => ReadHandle(node, $"{where}[{index}]")).ToArray();
  }

  /// <summary>
  /// Turns object and selection answers into what <c>Editor.CommandAsync</c> hands a prompt directly: an ObjectId (an
  /// object prompt such as "Select a section view", where a typed point is refused or misses the object when it isn't on
  /// screen) and a SelectionSet (a "Select objects" prompt; follow it with "" to end the selection). Every handle must be
  /// a live object of <paramref name="database"/> (the active drawing), else CIVIL3D.INVALID_INPUT and nothing runs.
  /// Other answers pass through unchanged. Call on the main thread, inside the host gate.
  /// </summary>
  private static object[] ResolveObjectTokens(object[] tokens, Autodesk.AutoCAD.DatabaseServices.Database database)
  {
    Autodesk.AutoCAD.DatabaseServices.ObjectId Resolve(long handle)
    {
      if (!database.TryGetObjectId(new Autodesk.AutoCAD.DatabaseServices.Handle(handle), out var id) || id.IsNull || id.IsErased)
      {
        throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
          $"Handle {handle:X} is not an object of the active drawing. Read handles from the active drawing with civil3d_query.");
      }

      return id;
    }

    return tokens.Select(token => token switch
    {
      ObjectToken one => (object)Resolve(one.Handle),
      SelectionToken many => SelectionSet.FromObjectIds(many.Handles.Select(Resolve).Distinct().ToArray()),
      _ => token,
    }).ToArray();
  }

  // ---------------------------------------------------------------------------
  // Saved scripts
  // ---------------------------------------------------------------------------

  /// <summary>
  /// <c>scriptSave</c> (civil3d_script action=save): reads <c>name</c>, <c>description</c>, <c>code</c> (all required),
  /// <c>mode</c> (write/read), <c>overwrite</c> (bool) and <c>parameters</c> (array). The code must compile in its mode
  /// first. Writes a .csx file in the scripts folder (ScriptLibrary, via FileBoundary; a replaced version is archived);
  /// doesn't touch the drawing. Throws CIVIL3D.INVALID_INPUT, CIVIL3D.CONFLICT (exists, no overwrite), and the
  /// sandbox/compile errors. The MCP server checks the text for job data before sending it.
  /// </summary>
  public static async Task<object?> ScriptSaveAsync(JsonObject? parameters)
  {
    var name = PluginRuntime.GetRequiredString(parameters, "name");
    var description = PluginRuntime.GetRequiredString(parameters, "description");
    var code = PluginRuntime.GetRequiredString(parameters, "code");
    var mode = ScriptLibrary.NormalizeMode(PluginRuntime.GetOptionalString(parameters, "mode"));
    var overwrite = PluginRuntime.GetOptionalBool(parameters, "overwrite") ?? false;
    var scriptParameters = ScriptLibrary.ParseParameters(parameters?["parameters"]);

    // Refuse to save code that does not compile in its declared mode.
    var compiled = await Task.Run(() => ScriptEngine.Compile(code, mode == "write"));
    var saved = ScriptLibrary.Save(name, description, code, mode, scriptParameters, overwrite);
    PluginLog.Info("Script", $"saved script '{saved.Name}' mode={saved.Mode} path={saved.Path}");

    return new Dictionary<string, object?>
    {
      ["success"] = true,
      ["script"] = ScriptLibrary.Describe(saved, includeCode: false),
      ["warnings"] = compiled.Warnings,
      ["runFromCivil3D"] = $"Type MCPRUN and enter '{saved.Name}'.",
    };
  }

  /// <summary><c>scriptList</c>: saved scripts (without code), optionally filtered by <c>query</c> (case-insensitive,
  /// in name or description). Reads files only.</summary>
  public static Task<object?> ScriptListAsync(JsonObject? parameters)
  {
    var query = PluginRuntime.GetOptionalString(parameters, "query")?.Trim();
    var scripts = ScriptLibrary.List()
      .Where(script => string.IsNullOrEmpty(query) ||
        script.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        script.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
      .Select(script => ScriptLibrary.Describe(script, includeCode: false))
      .ToList();

    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["directory"] = ScriptLibrary.Directory,
      ["count"] = scripts.Count,
      ["scripts"] = scripts,
    });
  }

  /// <summary><c>scriptGet</c>: one saved script with its code, by <c>name</c> (required). CIVIL3D.OBJECT_NOT_FOUND /
  /// CIVIL3D.INVALID_INPUT from ScriptLibrary.Get.</summary>
  public static Task<object?> ScriptGetAsync(JsonObject? parameters)
  {
    var script = ScriptLibrary.Get(PluginRuntime.GetRequiredString(parameters, "name"));
    return Task.FromResult<object?>(ScriptLibrary.Describe(script, includeCode: true));
  }

  /// <summary>
  /// <c>scriptRun</c>: runs a saved script by <c>name</c> (required) with <c>args</c> (merged with its declared
  /// defaults and coerced to their types). A "write" script changes the drawing like executeCode (one undo step); a
  /// "read" script runs like queryCode (rolled back). Throws CIVIL3D.OBJECT_NOT_FOUND, CIVIL3D.INVALID_INPUT (missing
  /// or wrong-typed argument), and the sandbox, compile, script and timeout errors.
  /// </summary>
  public static async Task<object?> ScriptRunAsync(JsonObject? parameters)
  {
    var script = ScriptLibrary.Get(PluginRuntime.GetRequiredString(parameters, "name"));
    if (script.IsWrite)
    {
      AiPermissions.RequireCodeWrite($"running the saved write script '{script.Name}'");
    }

    var args = ScriptLibrary.BuildArguments(script, parameters?["args"] as JsonObject);
    var settings = ReadRunSettings(parameters, script.IsWrite, preview: false);
    var pointAction = script.IsWrite ? PointCreationGate.ScriptPointAction(script.Code) : null;
    if (pointAction != null)
    {
      await PointCreationGate.RequireAsync($"the saved script '{script.Name}', which will {pointAction} COGO points.",
        PointCreationGate.ScriptDetails($"Saved script '{script.Name}':", script.Description, parameters?["args"] as JsonObject, script.Code),
        pointAction);
    }

    var compiled = await Task.Run(() => ScriptEngine.Compile(script.Code, script.IsWrite));
    if (script.IsWrite) await AiPermissions.RequireDrawingWriteAsync();
    var run = await ScriptEngine.RunFromRequestAsync(compiled, args, script.IsWrite, $"script:{script.Name}",
      settings with { Safety = settings.Safety is { } safety ? safety with { Description = $"Running saved script {script.Name}" } : null });
    return Describe(run, script.IsWrite ? "execute" : "query", script.Name);
  }

  /// <summary><c>scriptDelete</c>: retires the saved script <c>name</c> (required): it is copied to <c>_archive</c>
  /// and then removed from the library, never lost. Returns the archive path. CIVIL3D.OBJECT_NOT_FOUND when there is
  /// no such script.</summary>
  public static Task<object?> ScriptDeleteAsync(JsonObject? parameters)
  {
    var name = ScriptLibrary.NormalizeName(PluginRuntime.GetRequiredString(parameters, "name"));
    var archivedTo = ScriptLibrary.Delete(name);
    if (archivedTo == null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Saved script '{name}' was not found.");
    }

    PluginLog.Info("Script", $"retired script '{name}' to the archive");
    return Task.FromResult<object?>(new Dictionary<string, object?>
    {
      ["success"] = true,
      ["deleted"] = name,
      ["archivedTo"] = archivedTo,
    });
  }

  /// <summary>The JSON answer for a run: success, mode ("execute"/"query"), committed, undoGrouped, elapsedMs, the
  /// script's serialized return value (<c>result</c>), its Print lines (<c>output</c>), and warnings / undo note when
  /// they apply.</summary>
  private static Dictionary<string, object?> Describe(ScriptRunResult run, string mode, string? scriptName)
  {
    var result = new Dictionary<string, object?>
    {
      ["success"] = true,
      ["mode"] = mode,
      ["committed"] = run.Committed,
      ["undoGrouped"] = run.UndoGrouped,
      ["elapsedMs"] = run.ElapsedMs,
      ["result"] = run.Result,
      ["output"] = run.Output,
    };

    if (scriptName != null) result["script"] = scriptName;
    if (run.Safety != null) result["safety"] = run.Safety.ToJson();
    if (run.Changes != null) result["changes"] = run.Changes;
    // System variables the run changed (SystemVariableWatch): not undone with the transaction, so the AI says so.
    if (run.SystemVariablesChanged != null) result["systemVariablesChanged"] = run.SystemVariablesChanged;
    if (run.Preview) result["preview"] = "Nothing was kept: the transaction was rolled back. Run the same call without preview (it needs approval) to make the change.";
    if (run.Warnings.Count > 0) result["warnings"] = run.Warnings;
    if (run.Committed && run.UndoGrouped) result["undo"] = "All changes from this run form one undo step (UNDO 1 reverts them).";
    return result;
  }

  // ---------------------------------------------------------------------------
  // Command line: MCPRUN / MCPSCRIPTS (invoked from PluginEntry)
  // ---------------------------------------------------------------------------

  /// <summary>MCPSCRIPTS: prints the saved scripts (name, mode, parameters, description) on the command line.</summary>
  internal static void ListSavedScriptsInteractive()
  {
    var editor = App.DocumentManager.MdiActiveDocument?.Editor;
    if (editor == null) return;

    var scripts = ScriptLibrary.List();
    if (scripts.Count == 0)
    {
      editor.WriteMessage($"\nNo saved scripts in {ScriptLibrary.Directory}.");
      return;
    }

    editor.WriteMessage($"\nSaved scripts ({ScriptLibrary.Directory}):");
    foreach (var script in scripts)
    {
      var parameters = script.Parameters.Count == 0 ? string.Empty : $" ({string.Join(", ", script.Parameters.Select(p => p.Name))})";
      editor.WriteMessage($"\n  {script.Name} [{script.Mode}]{parameters} - {script.Description}");
    }
  }

  /// <summary>
  /// MCPRUN: the user runs a saved script by hand. Prompts for the name ("?" lists them) and each declared parameter,
  /// compiles, and runs it synchronously inside the user's own command (which already holds the document lock and
  /// makes the undo step), not through the host gate or the AI connection. A write script commits; a read script
  /// rolls back. Errors are written to the command line, never thrown.
  /// </summary>
  internal static void RunSavedScriptInteractive()
  {
    var document = App.DocumentManager.MdiActiveDocument;
    if (document == null) return;
    var editor = document.Editor;

    try
    {
      var nameOptions = new PromptStringOptions("\nSaved script name (? to list): ") { AllowSpaces = false };
      var nameResult = editor.GetString(nameOptions);
      if (nameResult.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(nameResult.StringResult)) return;
      if (nameResult.StringResult.Trim() == "?")
      {
        ListSavedScriptsInteractive();
        return;
      }

      var script = ScriptLibrary.Get(nameResult.StringResult);
      var provided = new JsonObject();
      foreach (var parameter in script.Parameters)
      {
        var value = PromptForParameter(editor, parameter);
        if (value == null)
        {
          if (parameter.Default == null && parameter.Required)
          {
            editor.WriteMessage("\n*Cancel*");
            return;
          }

          continue;
        }

        provided[parameter.Name] = value;
      }

      var args = ScriptLibrary.BuildArguments(script, provided);
      editor.WriteMessage($"\nCompiling '{script.Name}'...");
      var compiled = ScriptEngine.Compile(script.Code, script.IsWrite);
      var civilDocument = CivilApplication.ActiveDocument;

      // Inside a document command AutoCAD already holds the lock and groups undo.
      var run = ScriptEngine
        .RunInDocumentAsync(compiled, document, civilDocument, args, script.IsWrite, CancellationToken.None, lockDocument: false)
        .GetAwaiter()
        .GetResult();

      foreach (var line in run.Output)
      {
        editor.WriteMessage($"\n{line}");
      }

      var resultText = run.Result?.ToJsonString() ?? "null";
      if (resultText.Length > 2000) resultText = resultText[..2000] + "...";
      editor.WriteMessage($"\n{script.Name}: {(run.Committed ? "committed" : "read-only")} in {run.ElapsedMs} ms. Result: {resultText}");
    }
    catch (JsonRpcDispatchException exception)
    {
      editor.WriteMessage($"\nMCPRUN: {exception.Message}");
    }
    catch (System.Exception exception)
    {
      PluginLog.Error("Script", "MCPRUN failed", exception);
      editor.WriteMessage($"\nMCPRUN failed: {exception.Message}");
    }
  }

  /// <summary>Asks for one script parameter with the prompt that fits its type (point pick, number, Yes/No keyword,
  /// or text; "string[]"/"json" text is parsed as JSON, else split on commas). Null when the user skips or cancels.</summary>
  private static JsonNode? PromptForParameter(Editor editor, ScriptParameter parameter)
  {
    var label = $"\n{parameter.Name}" + (parameter.Description != null ? $" ({parameter.Description})" : string.Empty);
    switch (parameter.Type)
    {
      case "point":
      {
        var result = editor.GetPoint(new PromptPointOptions(label + ": ") { AllowNone = !parameter.Required || parameter.Default != null });
        if (result.Status != PromptStatus.OK) return null;
        return new JsonObject { ["x"] = result.Value.X, ["y"] = result.Value.Y, ["z"] = result.Value.Z };
      }
      case "number":
      case "integer":
      {
        var options = new PromptDoubleOptions(label + ": ") { AllowNone = !parameter.Required || parameter.Default != null };
        if (ScriptJson.TryGetDouble(parameter.Default, out var defaultNumber))
        {
          options.DefaultValue = defaultNumber;
          options.UseDefaultValue = true;
        }

        var result = editor.GetDouble(options);
        if (result.Status != PromptStatus.OK) return null;
        return parameter.Type == "integer" ? JsonValue.Create((long)Math.Round(result.Value)) : JsonValue.Create(result.Value);
      }
      case "boolean":
      {
        var options = new PromptKeywordOptions(label) { AllowNone = !parameter.Required || parameter.Default != null };
        options.Keywords.Add("Yes");
        options.Keywords.Add("No");
        if (parameter.Default is JsonValue b && b.TryGetValue<bool>(out var defaultFlag))
        {
          options.Keywords.Default = defaultFlag ? "Yes" : "No";
        }

        var result = editor.GetKeywords(options);
        if (result.Status != PromptStatus.OK) return null;
        return JsonValue.Create(result.StringResult == "Yes");
      }
      default:
      {
        var defaultText = parameter.Default is JsonValue s && s.TryGetValue<string>(out var text) ? text : parameter.Default?.ToJsonString();
        var options = new PromptStringOptions(label + (defaultText != null ? $" <{defaultText}>" : string.Empty) + ": ") { AllowSpaces = true };
        var result = editor.GetString(options);
        if (result.Status != PromptStatus.OK) return null;
        if (string.IsNullOrEmpty(result.StringResult)) return null;
        if (parameter.Type is "string[]" or "json")
        {
          try
          {
            return JsonNode.Parse(result.StringResult);
          }
          catch (System.Text.Json.JsonException)
          {
            return parameter.Type == "string[]"
              ? new JsonArray(result.StringResult.Split(',').Select(item => (JsonNode?)JsonValue.Create(item.Trim())).ToArray())
              : JsonValue.Create(result.StringResult);
          }
        }

        return JsonValue.Create(result.StringResult);
      }
    }
  }
}
