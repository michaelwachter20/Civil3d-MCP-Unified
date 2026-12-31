// ScriptEngine.cs - compiles and runs C# scripts with Roslyn inside Civil 3D. Callers: ScriptCommands (executeCode,
// queryCode, compileCode, scriptSave, scriptRun, MCPRUN). Steps: ScriptSandbox checks the text, ScriptLoopGuard adds
// cancellation checks to loops, Roslyn compiles against every loaded assembly (Civil3DCompatibility lists them;
// ScriptReferenceResolver keeps memory flat), ScriptSymbolCheck checks what the names resolve to, then the script runs
// with ScriptContext as its globals. Write runs: CivilExecution.ExecuteInCommandContextAsync (host gate, command
// context), document lock, one transaction committed, wrapped in UNDO BEGIN/END so it is one undo step, view follows.
// Read runs: CivilExecution.ExecuteReadOnlyAsync (host gate, main thread, no lock), and the transaction is always
// aborted, so nothing the script did is kept. Previews: CivilExecution.ExecuteKeepingNothingAsync (command context,
// lock, transaction aborted; the blank undo step is counted and skipped by the AI's undo). Any error or timeout aborts the transaction (nothing committed).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.Civil.ApplicationServices;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using RoslynDiagnostic = Microsoft.CodeAnalysis.Diagnostic;
using RoslynSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;
using RoslynReference = Microsoft.CodeAnalysis.MetadataReference;
using RoslynOptimization = Microsoft.CodeAnalysis.OptimizationLevel;

namespace Civil3DMcpPlugin;

/// <summary>A compiled script: SHA-256 of its source (the cache key), the Roslyn script and up to 20 compiler warnings.</summary>
internal sealed record CompiledScript(string Hash, Script<object> Script, IReadOnlyList<string> Warnings);

/// <summary>The outcome of one run: the return value as JSON, the Print lines, whether the transaction was committed,
/// time taken, compiler warnings, and whether the run was wrapped in UNDO BEGIN/END.</summary>
internal sealed record ScriptRunResult(
  JsonNode? Result,
  IReadOnlyList<string> Output,
  bool Committed,
  long ElapsedMs,
  IReadOnlyList<string> Warnings,
  bool UndoGrouped,
  WriteSafetyReport? Safety = null,
  Dictionary<string, object?>? Changes = null,
  bool Preview = false,
  Dictionary<string, object?>? SystemVariablesChanged = null);

/// <summary>What a script may do: write (civil3d_execute, committed), read (civil3d_query, rolled back, read-only
/// sandbox rules), or preview (civil3d_execute preview: true: write access, rolled back, the read-only rules except
/// adding entities).</summary>
internal enum ScriptMode { Write, Read, Preview }

/// <summary>
/// Per-call settings of a run from an MCP request: its own time limit (null: <see cref="ScriptEngine.Timeout"/>), the
/// write's safety switches, whether it is a preview, and how many changed objects the change list names per group.
/// </summary>
internal sealed record ScriptRunSettings(
  TimeSpan? TimeLimit = null,
  WriteSafetyOptions? Safety = null,
  bool Preview = false,
  int ChangeItems = ScriptChangeList.DefaultItems);

/// <summary>
/// Compiles and runs C# scripts with Roslyn inside Civil 3D.
/// Compilation happens off the AutoCAD main thread and is cached by SHA-256 of
/// the source; execution happens in one transaction (committed for write runs, aborted for queries). Write runs go
/// through command context under a document lock; read runs go through the read path on the main thread without a
/// lock (see <see cref="RunFromRequestAsync"/>).
/// </summary>
/// <remarks>Based on RoslynExecutor from barbosaihan/civil3d-mcp (MIT).</remarks>
internal static class ScriptEngine
{
  // The file name Roslyn gives the script; runtime stack traces say "script.csx:line N" (see FormatRuntimeError).
  public const string ScriptFileName = "script.csx";
  // A compiled script keeps native memory alive until it leaves this cache, and compiling again takes about a second.
  private const int MaxCacheEntries = 16;

  private static readonly ConcurrentDictionary<string, Lazy<CompiledScript>> Cache = new(StringComparer.Ordinal);
  private static readonly object ReferenceLock = new();
  private static IReadOnlyList<RoslynReference>? _references;
  private static int _referenceFileCount;

  /// <summary>Each assembly file is read once: a null entry is one that can't be a reference (not usable, or unreadable).</summary>
  private static readonly Dictionary<string, RoslynReference?> ReferenceByPath = new(StringComparer.OrdinalIgnoreCase);

  private static readonly ScriptReferenceResolver ReferenceResolver = new(ScriptOptions.Default.MetadataResolver);

  /// <summary>Namespaces every script gets as <c>using</c>s (also reported by getScriptingStatus).</summary>
  internal static readonly string[] Imports =
  {
    "System",
    "System.Collections.Generic",
    "System.Globalization",
    "System.IO",
    "System.Linq",
    "System.Text",
    "System.Text.Json",
    "System.Text.Json.Nodes",
    "Autodesk.AutoCAD.ApplicationServices",
    "Autodesk.AutoCAD.Colors",
    "Autodesk.AutoCAD.DatabaseServices",
    "Autodesk.AutoCAD.EditorInput",
    "Autodesk.AutoCAD.Geometry",
    "Autodesk.Civil",
    "Autodesk.Civil.ApplicationServices",
    "Autodesk.Civil.DatabaseServices",
    "Autodesk.Civil.DatabaseServices.Styles",
    "Autodesk.Civil.Settings",
    // So scripts can name ReferenceDrawing / OpenDrawingInfo (plugin internals stay blocked by the sandbox).
    "Civil3DMcpPlugin",
    // point.GetLabelExtents() and label.GetLabelExtents() (Extras/LabelExtents.cs).
    "Civil3DMcpPlugin.Extras",
  };

  /// <summary>Longest time limit one call may ask for with <c>timeoutSeconds</c> (30 minutes).</summary>
  public const int MaxTimeoutSeconds = 1_800;

  /// <summary>
  /// The per-call <c>timeoutSeconds</c> of a request, or null when it sends none (then <see cref="Timeout"/> applies).
  /// CIVIL3D.INVALID_INPUT when it isn't a whole number from 1 to <see cref="MaxTimeoutSeconds"/>, so nothing runs.
  /// </summary>
  public static TimeSpan? ReadTimeLimit(JsonObject? parameters)
  {
    var node = parameters?["timeoutSeconds"];
    if (node == null) return null;
    if (node is JsonValue value && value.TryGetValue<int>(out var seconds) && seconds >= 1 && seconds <= MaxTimeoutSeconds)
    {
      return TimeSpan.FromSeconds(seconds);
    }

    throw new JsonRpcDispatchException(
      "CIVIL3D.INVALID_INPUT",
      $"timeoutSeconds must be a whole number from 1 to {MaxTimeoutSeconds}. Nothing was run.");
  }

  /// <summary>Script timeout (CIVIL3D_SCRIPT_TIMEOUT_SECONDS, default 110s — just under the Node command timeout).</summary>
  public static TimeSpan Timeout
  {
    get
    {
      var raw = Environment.GetEnvironmentVariable("CIVIL3D_SCRIPT_TIMEOUT_SECONDS");
      return int.TryParse(raw, out var seconds) && seconds > 0
        ? TimeSpan.FromSeconds(seconds)
        : TimeSpan.FromSeconds(110);
    }
  }

  /// <summary>Whether write runs are wrapped in UNDO BEGIN/END (CIVIL3D_SCRIPT_UNDO_GROUP, default on).</summary>
  public static bool UndoGroupingEnabled =>
    !string.Equals(Environment.GetEnvironmentVariable("CIVIL3D_SCRIPT_UNDO_GROUP"), "false", StringComparison.OrdinalIgnoreCase);

  /// <summary>
  /// Validates against the sandbox and compiles (or returns the cached compilation). The cache holds at most 16
  /// scripts and is cleared, with a forced GC, when full. The symbol check runs on every call for the given mode.
  /// Throws CIVIL3D.INVALID_INPUT (empty or over 200,000 characters), CIVIL3D.SANDBOX_VIOLATION and
  /// CIVIL3D.COMPILATION_ERROR (up to 25 errors with line and column). Doesn't touch the drawing.
  /// </summary>
  public static CompiledScript Compile(string code, bool writeMode) => Compile(code, writeMode ? ScriptMode.Write : ScriptMode.Read);

  /// <summary>As <see cref="Compile(string, bool)"/>, for a <see cref="ScriptMode"/>: a preview is checked with the
  /// read-only rules except adding entities, since its transaction is always rolled back.</summary>
  public static CompiledScript Compile(string code, ScriptMode mode)
  {
    var writeMode = mode == ScriptMode.Write;
    ScriptSandbox.Validate(code, mode);
    // A script runs on Civil 3D's main thread; an await there can wait forever for a continuation queued to that same
    // thread, and no loop check can stop it. Refused before compiling (idea from nezolder/civil3d-mcp-roslyn, MIT).
    ScriptLoopGuard.ThrowIfAwait(code);

    var hash = Sha256(code);
    if (Cache.Count >= MaxCacheEntries && !Cache.ContainsKey(hash))
    {
      Cache.Clear();
      // Roslyn's native copies are freed by finalizers, and the GC can't see their size, so it wouldn't run for them.
      GC.Collect();
    }

    var entry = Cache.GetOrAdd(hash, key => new Lazy<CompiledScript>(() => CompileCore(code, key), LazyThreadSafetyMode.ExecutionAndPublication));
    CompiledScript compiled;
    try
    {
      compiled = entry.Value;
    }
    catch
    {
      Cache.TryRemove(hash, out _);
      throw;
    }

    // On every call, cached or not: the same code can be allowed in a write and refused in a read.
    ScriptSymbolCheck.Validate(compiled.Script.GetCompilation(), mode);
    return compiled;
  }

  /// <summary>
  /// Runs a compiled script against the active drawing from an MCP request, through the serialized host gate: a
  /// write run in AutoCAD command context (wrapped in UNDO BEGIN/END when undo grouping is on, so all its changes are
  /// one undo step), a read run on the main thread outside command context (no lock, no undo step, transaction
  /// aborted). Uses the request's cancellation token. Throws CIVIL3D.NO_DRAWING / CIVIL3D.CONFLICT (drawing changed
  /// while queued), CIVIL3D.HOST_BUSY, and the run errors of <see cref="RunInDocumentAsync"/>.
  /// </summary>
  public static Task<ScriptRunResult> RunFromRequestAsync(
    CompiledScript compiled, JsonObject? args, bool write, string description, ScriptRunSettings? settings = null)
  {
    var cancellationToken = PluginRuntime.GetCurrentRequestCancellationToken();
    // A preview writes inside a transaction that is always aborted, under the document lock that writing to objects
    // needs. It runs in command context, marked as keeping nothing: under a lock outside it Civil 3D still left a blank
    // undo step UndoGuard didn't know of, and the AI's next undo stopped one change short (seen live 2026-12-10).
    var preview = write && settings?.Preview == true;
    var commits = write && !preview;
    Func<Func<Task<ScriptRunResult>>, Task<ScriptRunResult>> host = commits
      ? CivilExecution.ExecuteInCommandContextAsync
      : preview ? CivilExecution.ExecuteKeepingNothingAsync : CivilExecution.ExecuteReadOnlyAsync;
    return host(async () =>
    {
      // Again once the run starts: the user may have lowered the level on the ribbon while it waited in the queue.
      if (commits)
      {
        AiPermissions.RequireCodeWrite("C# that changes the drawing (civil3d_execute)");
        AiPermissions.RequireDrawingWrite();
      }

      var (document, civilDocument) = CivilExecution.GetVerifiedActiveDocuments();
      // requireSaved / backup / description echo (WriteSafety): before the undo group, so a refusal changes nothing.
      PluginRuntime.SetOperationStage("checking the drawing before the write");
      var safetyReport = commits && settings?.Safety != null ? WriteSafety.Apply(document, settings.Safety) : null;
      var undoGrouped = commits && UndoGroupingEnabled && await TryRunUndoAsync(document, "_BEGIN");
      // System variables aren't in the transaction: what a write changed is reported, and a failed one gets its dialog
      // switches back (SystemVariableWatch).
      var watch = commits ? SystemVariableWatch.Take() : null;
      try
      {
        var result = await RunInDocumentAsync(compiled, document, civilDocument, args, write, cancellationToken, lockDocument: write, settings);
        PluginLog.Info("Script", $"{(preview ? "preview" : write ? "execute" : "query")} ok hash={compiled.Hash[..12]} ms={result.ElapsedMs} desc={Truncate(description, 120)}");
        return result with { UndoGrouped = undoGrouped, Safety = safetyReport, SystemVariablesChanged = watch?.Changed() };
      }
      // Whatever ended it: a caller who hung up or a commit that failed left the user without file dialogs.
      catch (System.Exception failure) when (watch?.RestoreDialogSwitches() is { } restored)
      {
        if (failure is not JsonRpcDispatchException dispatch)
        {
          PluginLog.Info("Script", $"The run changed dialog switches before it ended ({failure.GetType().Name}); put back: {string.Join(", ", restored.Keys)}.");
          throw;
        }

        throw new JsonRpcDispatchException(dispatch.Code,
          $"{dispatch.Message} The run changed dialog switches before it failed; put back: {string.Join(", ", restored.Select(pair => $"{pair.Key}={pair.Value ?? "(couldn't)"}"))}.");
      }
      finally
      {
        if (undoGrouped)
        {
          await TryRunUndoAsync(document, "_END");
        }
      }
    });
  }

  /// <summary>
  /// Core execution. Caller must be on the AutoCAD main thread. Set
  /// <paramref name="lockDocument"/> false when already inside a document command
  /// (e.g. MCPRUN), where AutoCAD holds the lock.
  /// Opens one transaction, runs the script with a <see cref="ScriptContext"/> under the timeout
  /// (CIVIL3D_SCRIPT_TIMEOUT_SECONDS) linked with <paramref name="externalToken"/>, serializes the return value while
  /// the transaction is still open, then commits (write: the drawing changes, the view follows) or aborts (read: the
  /// rollback that keeps civil3d_query read-only). On any exception the transaction is disposed without a commit, so
  /// nothing is kept. Reference drawings the script opened are always closed. Throws CIVIL3D.TIMEOUT,
  /// CIVIL3D.SCRIPT_ERROR (exception type, message, script line, last output) or cancellation.
  /// <para>
  /// A write run for a caller who waits for the answer (a cancellable <paramref name="externalToken"/>: an MCP request)
  /// is never committed once its time limit has passed or the caller has gone, even when the script itself returned:
  /// one long call into Civil 3D can't be interrupted, and by then the caller has been told the call failed, so a
  /// late commit would make a retry run the change twice. MCPRUN (no caller waiting) keeps what it did.
  /// </para>
  /// </summary>
  public static async Task<ScriptRunResult> RunInDocumentAsync(
    CompiledScript compiled,
    Document document,
    CivilDocument civilDocument,
    JsonObject? args,
    bool write,
    CancellationToken externalToken,
    bool lockDocument,
    ScriptRunSettings? settings = null)
  {
    var limit = settings?.TimeLimit ?? Timeout;
    var preview = write && settings?.Preview == true;
    var changeItems = Math.Clamp(settings?.ChangeItems ?? ScriptChangeList.DefaultItems, 0, ScriptChangeList.MaxItems);
    using var timeout = new CancellationTokenSource(limit);
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalToken, timeout.Token);
    var stopwatch = Stopwatch.StartNew();
    var database = document.Database;

    using DocumentLock? documentLock = lockDocument ? document.LockDocument() : null;
    // A run that keeps nothing (query, preview) must not leave the drawing marked modified (ModifiedMarkGuard).
    var markGuard = write && !preview ? null : ModifiedMarkGuard.Remember(database);
    using var viewChanges = ViewFollower.Track(database);
    // What the write (or preview) did, read from the drawing (ScriptChangeList); started before the transaction.
    using var changeList = write ? ScriptChangeList.Start(database) : null;
    using var transaction = database.TransactionManager.StartTransaction();
    var context = new ScriptContext(document, civilDocument, database, transaction, args, write, linked.Token);
    try
    {
      PluginRuntime.SetOperationStage("running script");
      return RunAndFinish(await RunScriptAsync(compiled, context, timeout, externalToken, linked.Token, limit));
    }
    catch when (markGuard != null)
    {
      // A query or preview that fails keeps nothing either, but rolling it back marks the drawing modified just the same.
      transaction.Dispose();
      markGuard.RestoreIfNothingKept();
      throw;
    }
    finally
    {
      // Reference drawings (go-bys) are read only: their transactions are always aborted.
      context.CloseReferences();
    }

    ScriptRunResult RunAndFinish(object? returnValue)
    {
      // Serialize while the transactions are still open so DBObjects are readable.
      PluginRuntime.SetOperationStage("reading the script's result");
      var json = ScriptResultSerializer.ToJson(returnValue);

      Dictionary<string, object?>? changes = null;
      if (write && !preview)
      {
        // Checked after serializing (a lazy result runs script code too) and right before the commit.
        ThrowIfPastDeadline(timeout, externalToken, limit);
        PluginRuntime.SetOperationStage("committing");
        transaction.Commit();
        transaction.Dispose();
        PluginRuntime.SetOperationStage("reading back what changed");
        changes = changeList?.ReadBack(changeItems);
        PluginRuntime.SetOperationStage("updating the view");
        ViewFollower.Follow(document, viewChanges, context.Focus);
      }
      else
      {
        // A preview's new objects exist only in the open transaction: describe them before it is aborted.
        if (preview) changes = changeList?.DescribeOpenTransaction(transaction, changeItems);
        transaction.Abort();
        markGuard?.RestoreIfNothingKept();
      }

      return new ScriptRunResult(json, context.Output.ToList(), write && !preview, stopwatch.ElapsedMilliseconds, compiled.Warnings, false,
        Changes: changes, Preview: preview);
    }
  }

  /// <summary>
  /// Before a write run commits for a waiting caller: the caller gone throws the cancellation (nobody is left to
  /// answer), the time limit passed throws CIVIL3D.TIMEOUT. Either way the transaction is disposed uncommitted. Does
  /// nothing for a run nobody waits on (MCPRUN, an uncancellable token).
  /// </summary>
  internal static void ThrowIfPastDeadline(CancellationTokenSource timeout, CancellationToken externalToken, TimeSpan limit)
  {
    if (!externalToken.CanBeCanceled) return;
    externalToken.ThrowIfCancellationRequested();
    if (timeout.IsCancellationRequested)
    {
      throw new JsonRpcDispatchException("CIVIL3D.TIMEOUT", TimeoutMessage(limit, ranToEnd: true));
    }
  }

  /// <summary>The CIVIL3D.TIMEOUT text: what was stopped, that nothing was committed, and how to allow more time.</summary>
  internal static string TimeoutMessage(TimeSpan limit, bool ranToEnd)
  {
    var seconds = limit.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
    var what = ranToEnd
      ? $"The script ran past its {seconds}s limit (inside one long call that no loop check could stop), so its drawing changes were rolled back and nothing was committed."
      : $"Script exceeded {seconds}s and was stopped; no changes were committed.";
    return what + " Files or plots it wrote outside the drawing stay. For a known long operation pass a larger " +
      $"timeoutSeconds (up to {MaxTimeoutSeconds}); check CancellationToken in long loops.";
  }

  /// <summary>Runs the script and maps failures: our timeout (not the caller's cancel) becomes CIVIL3D.TIMEOUT, a
  /// caller cancel and JsonRpcDispatchException pass through, anything else becomes CIVIL3D.SCRIPT_ERROR.</summary>
  private static async Task<object?> RunScriptAsync(
    CompiledScript compiled,
    ScriptContext context,
    CancellationTokenSource timeout,
    CancellationToken externalToken,
    CancellationToken linkedToken,
    TimeSpan limit)
  {
    object? returnValue;
    // A script's Console.Write/WriteLine went nowhere (only Print came back), so for this run the console writes into
    // Print. Runs are one at a time (host gate), so no other run's output mixes in; the console is put back after.
    var previousOut = Console.Out;
    var previousError = Console.Error;
    using var consoleWriter = new ConsoleToPrint(context);
    Console.SetOut(consoleWriter);
    Console.SetError(consoleWriter);
    try
    {
      var state = await compiled.Script.RunAsync(context, cancellationToken: linkedToken);
      returnValue = state.ReturnValue;
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested && !externalToken.IsCancellationRequested)
    {
      throw new JsonRpcDispatchException("CIVIL3D.TIMEOUT", TimeoutMessage(limit, ranToEnd: false));
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (JsonRpcDispatchException)
    {
      throw;
    }
    catch (System.Exception exception)
    {
      consoleWriter.Flush();
      throw new JsonRpcDispatchException("CIVIL3D.SCRIPT_ERROR", FormatRuntimeError(exception, context.Output));
    }
    finally
    {
      consoleWriter.Flush();
      Console.SetOut(previousOut);
      Console.SetError(previousError);
    }

    return returnValue;
  }

  /// <summary>Console output of a running script, one Print line per written line (a last partial line on Flush).</summary>
  private sealed class ConsoleToPrint(ScriptContext context) : System.IO.TextWriter
  {
    private readonly System.Text.StringBuilder _line = new();

    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

    public override void Write(char value)
    {
      if (value == '\n')
      {
        context.Print(_line.ToString().TrimEnd('\r'));
        _line.Clear();
      }
      else
      {
        _line.Append(value);
      }
    }

    public override void Flush()
    {
      if (_line.Length == 0) return;
      context.Print(_line.ToString());
      _line.Clear();
    }
  }

  /// <summary>Compiles once (behind the cache's Lazy): with the loop guard, else as written; CIVIL3D.COMPILATION_ERROR
  /// on errors.</summary>
  private static CompiledScript CompileCore(string code, string hash)
  {
    // Every loop checks the token, so the timeout can stop a tight one (ScriptLoopGuard). If that doesn't compile (a
    // variable of the script named CancellationToken), the script runs as written, without the guard.
    var options = BuildOptions();
    var script = CSharpScript.Create<object>(ScriptLoopGuard.AddChecks(code), options, typeof(ScriptContext));
    var diagnostics = script.Compile();
    if (diagnostics.Any(diagnostic => diagnostic.Severity == RoslynSeverity.Error))
    {
      script = CSharpScript.Create<object>(code, options, typeof(ScriptContext));
      diagnostics = script.Compile();
    }

    var errors = diagnostics.Where(diagnostic => diagnostic.Severity == RoslynSeverity.Error).ToList();
    if (errors.Count > 0)
    {
      // Closest member names and missing namespaces, so the next call can be right (ScriptCompileHints).
      var hints = ScriptCompileHints.For(script.GetCompilation(), errors);
      throw new JsonRpcDispatchException(
        "CIVIL3D.COMPILATION_ERROR",
        "C# compilation failed:\n" + string.Join("\n", errors.Take(25).Select(FormatDiagnostic)) +
        (errors.Count > 25 ? $"\n... and {errors.Count - 25} more errors." : string.Empty) +
        (hints.Count > 0 ? "\nHints:\n- " + string.Join("\n- ", hints) : string.Empty));
    }

    var warnings = diagnostics
      .Where(diagnostic => diagnostic.Severity == RoslynSeverity.Warning)
      .Take(20)
      .Select(FormatDiagnostic)
      .ToList();

    PluginLog.Info("Script", $"Compiled {hash[..12]}: {ReferenceResolver.ResolvedCount} assemblies found beyond the loaded ones, private memory {System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 / 1048576} MB.");
    return new CompiledScript(hash, script, warnings);
  }

  /// <summary>Roslyn options: loaded assemblies as references, the default imports, no unsafe code, Release IL with
  /// debug info (for line numbers), UTF-8.</summary>
  private static ScriptOptions BuildOptions()
  {
    return ScriptOptions.Default
      .WithReferences(GetReferences())
      .WithMetadataResolver(ReferenceResolver)
      .WithImports(Imports)
      .WithAllowUnsafe(false)
      // Release: Debug-mode script IL crashed the .NET 10 runtime twice inside Civil 3D 2027
      // (clrjit access violation, then an AV during exception dispatch) on long-running loops.
      // Debug information is still emitted, so runtime errors keep their script line numbers.
      .WithOptimizationLevel(RoslynOptimization.Release)
      .WithEmitDebugInformation(true)
      .WithFilePath(ScriptFileName)
      .WithFileEncoding(Encoding.UTF8);
  }

  /// <summary>One metadata reference per loaded assembly name (from Civil3DCompatibility), rebuilt only when the number
  /// of assembly files changes.</summary>
  private static IReadOnlyList<RoslynReference> GetReferences()
  {
    lock (ReferenceLock)
    {
      // Counted by files on disk, not loaded assemblies: every script loads one more assembly of its own, from memory.
      // Counting those read all of Civil 3D's assemblies again for each new script, about 460 MB that the cached
      // script then kept alive, until a day's scripts had taken 19 GB and the computer ran out of memory.
      var locations = Civil3DCompatibility.GetLoadedAssemblyLocations();
      if (_references != null && locations.Length == _referenceFileCount)
      {
        return _references;
      }

      // One reference per simple assembly name avoids duplicate-type errors
      // when two versions of a dependency are loaded side by side.
      _references = locations
        .GroupBy(location => Path.GetFileNameWithoutExtension(location), StringComparer.OrdinalIgnoreCase)
        .Select(group => ReferenceFor(group.First()))
        .Where(reference => reference != null)
        .Cast<RoslynReference>()
        .ToList();
      _referenceFileCount = locations.Length;
      return _references;
    }
  }

  /// <summary>The reference for one assembly file, read once however many times the list is rebuilt (the caller holds ReferenceLock).</summary>
  private static RoslynReference? ReferenceFor(string location)
  {
    if (ReferenceByPath.TryGetValue(location, out var known))
    {
      return known;
    }

    RoslynReference? reference = null;
    if (Civil3DCompatibility.IsUsableScriptReference(location))
    {
      try
      {
        reference = RoslynReference.CreateFromFile(location);
      }
      catch (System.Exception)
      {
        // Left out of the list, as an unusable assembly is.
      }
    }

    ReferenceByPath[location] = reference;
    return reference;
  }

  /// <summary>Runs <c>UNDO _BEGIN</c> or <c>_END</c>; false (logged) when it fails, and the run is then not grouped.</summary>
  internal static async Task<bool> TryRunUndoAsync(Document document, string option)
  {
    try
    {
      await document.Editor.CommandAsync("_.UNDO", option);
      return true;
    }
    catch (System.Exception exception)
    {
      PluginLog.Warn("Script", $"UNDO {option} failed; {(option == "_END" ? "the undo group may still be open" : "changes will not be grouped")}: {exception.Message}");
      return false;
    }
  }

  private static string FormatDiagnostic(RoslynDiagnostic diagnostic)
  {
    var span = diagnostic.Location.GetLineSpan();
    var position = span.IsValid
      ? $"Line {span.StartLinePosition.Line + 1}, col {span.StartLinePosition.Character + 1}: "
      : string.Empty;
    return $"{position}{diagnostic.Id}: {diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
  }

  private static readonly Regex ScriptLinePattern = new(@"script\.csx:line (\d+)", RegexOptions.Compiled);
  private static readonly Regex ApiFramePattern = new(@"^\s*at (Autodesk\.[\w.`]+?)\.(\.ctor|\w+)\(", RegexOptions.Compiled);

  /// <summary>
  /// The Autodesk API call that threw, read from the stack trace's text: the last Autodesk frame before the first
  /// frame of other code (the script), so the call the script made and not AutoCAD's inner helper that raised it
  /// (Interop.ThrowExceptionForErrorStatus, seen live 2026-12-04): "setting
  /// Viewport.On", "reading Alignment.Length", "calling ProfilePVICollection.AddPVI"; null when the exception wasn't
  /// thrown inside Autodesk code. "eNotInPaperspace at script line 12" said nothing about which of the line's calls
  /// refused (2026-12-04, from the review of ed-fos/autocad-mcp).
  /// </summary>
  internal static string? ThrowingApiCall(string? stackTrace)
  {
    Match? frame = null;
    foreach (var text in (stackTrace ?? string.Empty).Split('\n'))
    {
      if (!text.TrimStart().StartsWith("at ", StringComparison.Ordinal)) continue;
      if (!text.TrimStart().StartsWith("at Autodesk.", StringComparison.Ordinal))
      {
        if (frame != null) break;
        continue;
      }

      var match = ApiFramePattern.Match(text);
      if (match.Success) frame = match;
    }

    if (frame == null) return null;
    var type = frame.Groups[1].Value;
    type = type[(type.LastIndexOf('.') + 1)..].Split('`')[0];
    var method = frame.Groups[2].Value;
    return method.StartsWith("set_", StringComparison.Ordinal) ? $"setting {type}.{method[4..]}"
      : method.StartsWith("get_", StringComparison.Ordinal) ? $"reading {type}.{method[4..]}"
      : method == ".ctor" ? $"creating a {type}"
      : $"calling {type}.{method}";
  }

  /// <summary>The CIVIL3D.SCRIPT_ERROR message: the innermost exception's type and message, the AutoCAD ErrorStatus,
  /// the Autodesk call that threw, the script line from the stack trace, a note that nothing was committed, and the
  /// last 20 output lines.</summary>
  private static string FormatRuntimeError(System.Exception exception, IReadOnlyList<string> output)
  {
    var root = exception;
    while ((root is AggregateException || root.GetType().Name == "TargetInvocationException") && root.InnerException != null)
    {
      root = root.InnerException;
    }

    var builder = new StringBuilder();
    builder.Append(root.GetType().Name).Append(": ").Append(root.Message);

    if (root is Autodesk.AutoCAD.Runtime.Exception autocadException)
    {
      builder.Append(" (ErrorStatus.").Append(autocadException.ErrorStatus).Append(')');
    }

    if (ThrowingApiCall(root.StackTrace) is { } call)
    {
      builder.Append(", thrown by ").Append(call);
    }

    var line = ScriptLinePattern.Match(root.StackTrace ?? string.Empty);
    if (line.Success)
    {
      builder.Append(" at script line ").Append(line.Groups[1].Value);
    }

    builder.Append(". The transaction was rolled back; no changes were committed.");

    if (output.Count > 0)
    {
      builder.Append("\nOutput before failure:\n").Append(string.Join("\n", output.TakeLast(20)));
    }

    return builder.ToString();
  }

  private static string Sha256(string text)
  {
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
  }

  private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "...";
}
