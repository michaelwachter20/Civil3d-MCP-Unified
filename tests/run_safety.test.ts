// Guards the long-run safety of code execution and the outcome of failed calls (batch taken from the survey of other
// Civil 3D MCP servers): a write never commits past its time limit or after the caller has gone, `await` is refused,
// a call can set its own time limit and the server waits for it, every error says whether the call ran, and health
// can say what a running call is doing. Plugin parts are checked as source text (no Civil 3D); the TypeScript parts run.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { z } from "zod";
import { outcomeOfExecuteError, outcomeAdvice, withOutcome } from "../src/utils/callOutcome.js";
import { markRequestSent, runWithRequestId } from "../src/utils/requestContext.js";
import { Civil3DRpcError, commandTimeoutMs, SCRIPT_REPLY_MARGIN_MS } from "../src/utils/SocketClient.js";
import { approvalTargetFor, captureDomainToolHandlers, takeImages, type DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { isApprovalRequired } from "../src/tools/approvalPolicy.js";
import { DRAWING_RUNTIME_DOMAIN_DEFINITION } from "../src/tools/domains/drawingRuntimeDomain.js";
import { getToolHandler } from "../src/tools/toolHandlerRegistry.js";
import { SCRIPTING_DOMAIN_DEFINITION } from "../src/tools/domains/scriptingDomain.js";

const PLUGIN_FOLDER = join(import.meta.dirname, "..", "Civil3D-MCP-Plugin");
const plugin = (file: string) => readFileSync(join(PLUGIN_FOLDER, file), "utf8");

describe("a write never commits past its deadline", () => {
  it("checks the deadline after reading the result and right before the commit", () => {
    const code = plugin("ScriptEngine.cs");
    const finish = code.indexOf("ScriptRunResult RunAndFinish(");
    expect(finish).toBeGreaterThan(0);
    const body = code.slice(finish, code.indexOf("return new ScriptRunResult", finish));
    const check = body.indexOf("ThrowIfPastDeadline(");
    expect(body.indexOf("ScriptResultSerializer.ToJson")).toBeLessThan(check);
    expect(check).toBeGreaterThan(0);
    expect(check).toBeLessThan(body.indexOf("transaction.Commit()"));
  });

  it("applies the deadline only when a caller waits (MCPRUN keeps its work)", () => {
    const code = plugin("ScriptEngine.cs");
    const start = code.indexOf("internal static void ThrowIfPastDeadline(");
    const body = code.slice(start, code.indexOf("internal static string TimeoutMessage", start));
    expect(body).toContain("if (!externalToken.CanBeCanceled) return;");
    expect(body).toContain("externalToken.ThrowIfCancellationRequested();");
    expect(body).toContain("CIVIL3D.TIMEOUT");
  });

  it("uses the call's own limit for the run and accepts 1 to 1800 seconds", () => {
    const engine = plugin("ScriptEngine.cs");
    expect(engine).toContain("public const int MaxTimeoutSeconds = 1_800;");
    expect(engine).toContain("var limit = settings?.TimeLimit ?? Timeout;");
    const commands = plugin("ScriptCommands.cs");
    expect(commands).toContain("ScriptEngine.ReadTimeLimit(parameters)");
    expect(commands.match(/ReadRunSettings\(parameters,/g)?.length).toBe(2);
  });
});

describe("await is refused before compiling", () => {
  it("calls the await check on every compile", () => {
    const code = plugin("ScriptEngine.cs");
    const compile = code.indexOf("public static CompiledScript Compile(");
    const body = code.slice(compile, code.indexOf("var hash = Sha256(code);", compile));
    expect(body).toContain("ScriptLoopGuard.ThrowIfAwait(code);");
  });

  it("looks for the await keyword, not the word", () => {
    const guard = plugin("ScriptLoopGuard.cs");
    expect(guard).toContain("token.IsKind(SyntaxKind.AwaitKeyword)");
    expect(guard).toContain("CIVIL3D.COMPILATION_ERROR");
  });
});

describe("the server waits as long as the call's own limit", () => {
  it("waits the plugin's default script limit plus the margin when no limit is set", () => {
    expect(commandTimeoutMs("executeCode", { code: "return 1;" })).toBe(110_000 + SCRIPT_REPLY_MARGIN_MS);
    expect(commandTimeoutMs("listAlignments")).toBe(120_000);
  });

  it("waits the limit plus a margin for a longer limit", () => {
    expect(commandTimeoutMs("executeCode", { timeoutSeconds: 900 })).toBe(900_000 + SCRIPT_REPLY_MARGIN_MS);
  });

  it("never waits less than the normal wait", () => {
    expect(commandTimeoutMs("queryCode", { timeoutSeconds: 5 })).toBe(commandTimeoutMs("listAlignments"));
  });

  it("offers timeoutSeconds on execute, query and saved-script runs, within 1..1800", () => {
    const actions = SCRIPTING_DOMAIN_DEFINITION.actions;
    for (const [name, base] of [
      ["execute", { action: "execute", code: "return 1;" }],
      ["query", { action: "query", code: "return 1;" }],
      ["script_run", { action: "script_run", name: "demo" }],
    ] as const) {
      const schema = actions[name].inputSchema as z.ZodTypeAny;
      expect(schema.parse({ ...base, timeoutSeconds: 600 })).toMatchObject({ timeoutSeconds: 600 });
      expect(() => schema.parse({ ...base, timeoutSeconds: 1801 })).toThrow();
      expect(() => schema.parse({ ...base, timeoutSeconds: 0 })).toThrow();
    }
  });
});

describe("every failed call says whether it ran", () => {
  it("classifies plugin answers and transport failures", () => {
    expect(outcomeOfExecuteError(new Civil3DRpcError("bad code", "CIVIL3D.COMPILATION_ERROR", -32000))).toBe("not_started");
    expect(outcomeOfExecuteError(new Civil3DRpcError("busy", "CIVIL3D.HOST_BUSY", -32000))).toBe("not_started");
    expect(outcomeOfExecuteError(new Civil3DRpcError("threw", "CIVIL3D.SCRIPT_ERROR", -32000))).toBe("failed");
    expect(outcomeOfExecuteError(new Civil3DRpcError("too long", "CIVIL3D.TIMEOUT", -32008))).toBe("failed");
    expect(outcomeOfExecuteError(new Civil3DRpcError("gone", "CIVIL3D.CANCELLED", -32010))).toBe("unknown");
    expect(outcomeOfExecuteError(new Error("Civil 3D plugin connection closed before the command completed."))).toBe("unknown");
    expect(outcomeOfExecuteError(withOutcome(new Error("Failed to connect"), "not_started"))).toBe("not_started");
    // An uncoded error is unknown only once something was sent: a server-side check refusing first is not_started.
    expect(outcomeOfExecuteError(new Error("minCoverDepth applies only to surfaces"), false)).toBe("not_started");
    expect(outcomeOfExecuteError(new Error("connection closed"), true)).toBe("unknown");
    expect(runWithRequestId("t-1", () => outcomeOfExecuteError(new Error("checked first")))).toBe("not_started");
    expect(runWithRequestId("t-2", () => { markRequestSent(); return runWithRequestId("t-2", () => outcomeOfExecuteError(new Error("after send"))); })).toBe("unknown");
  });

  it("tells the AI not to resend a call whose outcome is unknown", () => {
    expect(outcomeAdvice("unknown")).toMatch(/never simply resend/);
    expect(outcomeAdvice("not_started")).toBeUndefined();
  });

  describe("through the tool runtime", () => {
    afterEach(() => vi.unstubAllEnvs());

    // `sent`: whether execute reached the plugin before throwing (SocketClient marks it; here it is marked by hand).
    const definition = (error: unknown, capabilities: ("create" | "query")[], sent = true): DomainToolDefinition => ({
      domain: "scripting",
      actions: {
        run: {
          action: "run",
          inputSchema: z.object({ action: z.literal("run"), value: z.number().optional() }),
          capabilities,
          requiresActiveDrawing: true,
          safeForRetry: false,
          execute: async () => {
            if (sent) markRequestSent();
            throw error;
          },
        },
      },
      exposures: [{
        toolName: `test_outcome_${capabilities[0]}_${Math.random().toString(36).slice(2)}`,
        displayName: "Outcome test",
        description: "test",
        inputShape: {},
        supportedActions: ["run"],
        resolveAction: (raw) => ({ action: "run", args: { ...raw, action: "run" } }),
      }],
    });

    const call = async (def: DomainToolDefinition, args: Record<string, unknown> = {}) => {
      captureDomainToolHandlers(def);
      const handler = getToolHandler(def.exposures[0].toolName)!;
      return await handler(args) as { isError?: boolean; outcome?: string; content: { text: string }[] };
    };

    it("marks a timeout without an answer as unknown and says so for a drawing change", async () => {
      vi.stubEnv("CIVIL3D_APPROVAL_MODE", "disabled");
      const result = await call(definition(withOutcome(new Error("Command timed out after 120000ms: executeCode."), "unknown"), ["create"]));
      expect(result.isError).toBe(true);
      expect(result.outcome).toBe("unknown");
      expect(result.content[0].text).toMatch(/Outcome unknown/);
    });

    it("marks a plugin failure as failed", async () => {
      vi.stubEnv("CIVIL3D_APPROVAL_MODE", "disabled");
      const result = await call(definition(new Civil3DRpcError("threw", "CIVIL3D.SCRIPT_ERROR", -32000), ["create"]));
      expect(result.outcome).toBe("failed");
      expect(result.content[0].text).toMatch(/rolled back/);
    });

    it("marks a refusal before execute as not started, without advice", async () => {
      const result = await call(definition(new Error("never thrown"), ["create"]), { value: "not a number" });
      expect(result.outcome).toBe("not_started");
      expect(result.content[0].text).not.toMatch(/Outcome unknown|rolled back/);
    });

    it("adds no drawing advice to a read", async () => {
      const result = await call(definition(new Error("connection closed"), ["query"]));
      expect(result.outcome).toBe("unknown");
      expect(result.content[0].text).not.toMatch(/Outcome unknown/);
    });

    it("marks a server-side check that throws before sending as not started (no 'may still have run')", async () => {
      vi.stubEnv("CIVIL3D_APPROVAL_MODE", "disabled");
      const result = await call(definition(new Error("minCoverDepth applies only to targetType 'surface'"), ["create"], false));
      expect(result.outcome).toBe("not_started");
      expect(result.content[0].text).not.toMatch(/may still have run|Outcome unknown|rolled back/);
    });
  });
});

describe("health says what a running call is doing", () => {
  it("records stages around the host gate, the script and the plot", () => {
    expect(plugin("PluginRuntime.cs")).toContain("internal static void SetOperationStage(string stage)");
    expect(plugin("CivilExecution.cs")).toContain('SetOperationStage("waiting for Civil 3D to be idle")');
    expect(plugin("ScriptEngine.cs")).toContain('SetOperationStage("running script")');
    expect(plugin("ScriptEngine.cs")).toContain('SetOperationStage("committing")');
    expect(plugin("PdfPublisher.cs")).toContain('SetOperationStage("waiting for the background batch plot to finish the PDF")');
    const health = plugin("DrawingCommands.cs");
    expect(health).toContain('["currentStage"] = status.CurrentStage');
  });
});

describe("a write can ask for a saved drawing and a backup first", () => {
  it("checks before the undo group, so a refusal changes nothing", () => {
    const code = plugin("ScriptEngine.cs");
    const apply = code.indexOf("WriteSafety.Apply(document, settings.Safety)");
    expect(apply).toBeGreaterThan(0);
    expect(apply).toBeLessThan(code.indexOf('TryRunUndoAsync(document, "_BEGIN")'));
  });

  it("ignores zooming, copies only into the plugin's own local folder through FileBoundary", () => {
    const safety = plugin("WriteSafety.cs");
    // Which bits count is in UnsavedContent.cs, checked by tests/FileBoundaryHarness.
    expect(safety).toContain("UnsavedContent.BeforeWrite(");
    expect(safety).toContain("Environment.SpecialFolder.LocalApplicationData");
    expect(safety).toContain("FileBoundary.CopyFileIntoDirectoryAtomic(");
    expect(safety).toContain("FileBoundary.DeleteFileWithinDirectory(BackupDirectory");
    expect(safety).toContain("CIVIL3D.DRAWING_NOT_SAVED");
  });

  it("offers requireSaved and backup on execute and saved-script runs, and treats the refusal as not started", () => {
    const actions = SCRIPTING_DOMAIN_DEFINITION.actions;
    expect((actions.execute.inputSchema as z.ZodTypeAny).parse({ action: "execute", code: "return 1;", requireSaved: true, backup: true }))
      .toMatchObject({ requireSaved: true, backup: true });
    expect((actions.script_run.inputSchema as z.ZodTypeAny).parse({ action: "script_run", name: "x", backup: true }))
      .toMatchObject({ backup: true });
    expect(outcomeOfExecuteError(new Civil3DRpcError("unsaved", "CIVIL3D.DRAWING_NOT_SAVED", -32000))).toBe("not_started");
  });
});

describe("the API lookup", () => {
  it("is a read-only civil3d_script action backed by apiLookup", () => {
    const api = SCRIPTING_DOMAIN_DEFINITION.actions.api;
    expect(api.capabilities).toEqual(["inspect"]);
    expect(api.pluginMethods).toEqual(["apiLookup"]);
    expect(() => (api.inputSchema as z.ZodTypeAny).parse({ action: "api" })).toThrow();
    expect((api.inputSchema as z.ZodTypeAny).parse({ action: "api", query: "Alignment StationOffset" })).toMatchObject({ query: "Alignment StationOffset" });
    const script = SCRIPTING_DOMAIN_DEFINITION.exposures.find((exposure) => exposure.toolName === "civil3d_script")!;
    expect(script.resolveAction({ action: "api", query: "x" }).action).toBe("api");
  });

  it("uses Roslyn symbols, not reflection", () => {
    expect(plugin("ScriptApiLookup.cs")).not.toMatch(/System\.Reflection|GetAssemblies/);
  });
});

describe("a write reports what it changed", () => {
  it("reads the change list back after the commit, and describes a preview before the abort", () => {
    const code = plugin("ScriptEngine.cs");
    const finish = code.slice(code.indexOf("ScriptRunResult RunAndFinish("));
    expect(finish.indexOf("changeList?.ReadBack(changeItems)")).toBeGreaterThan(finish.indexOf("transaction.Commit()"));
    expect(finish.indexOf("changeList?.DescribeOpenTransaction(transaction, changeItems)")).toBeLessThan(finish.indexOf("transaction.Abort()"));
    expect(code.indexOf("ScriptChangeList.Start(database)")).toBeLessThan(code.indexOf("database.TransactionManager.StartTransaction()"));
  });

  it("finds added objects by handle and keeps containers apart, without reflection", () => {
    const list = plugin("ScriptChangeList.cs");
    expect(list).toContain("_database.Handseed.Value");
    expect(list).toContain("IsBookkeeping(objectClass)");
    expect(list).not.toMatch(/System\.Reflection|GetProperty\(/);
  });

  it("takes changeItems 0..100 on execute and saved-script runs", () => {
    const actions = SCRIPTING_DOMAIN_DEFINITION.actions;
    expect(() => (actions.execute.inputSchema as z.ZodTypeAny).parse({ action: "execute", code: "x", changeItems: 101 })).toThrow();
    expect((actions.script_run.inputSchema as z.ZodTypeAny).parse({ action: "script_run", name: "x", changeItems: 0 })).toMatchObject({ changeItems: 0 });
  });
});

describe("a preview keeps nothing and needs no approval", () => {
  afterEach(() => vi.unstubAllEnvs());

  it("declares a preview call read-only, and a real call still needs approval", () => {
    vi.stubEnv("CIVIL3D_APPROVAL_MODE", "required");
    const execute = SCRIPTING_DOMAIN_DEFINITION.actions.execute;
    const preview = approvalTargetFor("civil3d_execute", execute, { action: "execute", code: "x", preview: true });
    const real = approvalTargetFor("civil3d_execute", execute, { action: "execute", code: "x" });
    expect(isApprovalRequired(preview)).toBe(false);
    expect(isApprovalRequired(real)).toBe(true);
  });

  it("runs a preview rolled back, keeping nothing, under the read-only rules except adding entities", () => {
    const engine = plugin("ScriptEngine.cs");
    expect(engine).toContain("var commits = write && !preview;");
    // In command context, marked as keeping nothing (2026-12-10): under a lock outside it the preview left a blank undo
    // step UndoGuard didn't know of, so the AI's next undo stopped one change short.
    expect(engine).toMatch(/host = commits\s*\?\s*CivilExecution\.ExecuteInCommandContextAsync\s*:\s*preview \? CivilExecution\.ExecuteKeepingNothingAsync : CivilExecution\.ExecuteReadOnlyAsync/);
    const sandbox = plugin("ScriptSandbox.cs");
    expect(sandbox).toContain('ReadOnlyRules.Where(rule => rule.Reason != "adding entities")');
    const commands = plugin("ScriptCommands.cs");
    expect(commands).toContain("var pointAction = write && !preview ? PointCreationGate.ScriptPointAction(code) : null;");
  });
});

describe("the AI can look at the drawing", () => {
  it("offers civil3d_drawing view_image as a read", () => {
    const action = DRAWING_RUNTIME_DOMAIN_DEFINITION.actions.view_image;
    expect(action.capabilities).toEqual(["query", "inspect"]);
    expect(action.pluginMethods).toEqual(["getViewImage"]);
    expect(() => (action.inputSchema as z.ZodTypeAny).parse({ action: "view_image", area: "window" })).toThrow();
    expect((action.inputSchema as z.ZodTypeAny).parse({ action: "view_image" })).toMatchObject({ action: "view_image" });
  });

  it("moves images out of the JSON into image blocks", async () => {
    const taken = takeImages({ ok: 1, mcpImages: [{ mimeType: "image/png", data: "iVBORw0KGgo=" }, { mimeType: "text/html", data: "x" }] });
    expect(taken.images).toEqual([{ mimeType: "image/png", data: "iVBORw0KGgo=" }]);
    expect(taken.result).toEqual({ ok: 1, imageCount: 1 });
    expect(takeImages([1, 2]).result).toEqual([1, 2]);

    const definition: DomainToolDefinition = {
      domain: "drawing",
      actions: {
        look: {
          action: "look", inputSchema: z.object({ action: z.literal("look") }), capabilities: ["query"],
          requiresActiveDrawing: false, safeForRetry: true,
          execute: async () => ({ image: { width: 2 }, mcpImages: [{ mimeType: "image/png", data: "AAAA" }] }),
        },
      },
      exposures: [{
        toolName: "test_view_image_blocks", displayName: "t", description: "t", inputShape: {}, supportedActions: ["look"],
        resolveAction: () => ({ action: "look", args: { action: "look" } }),
      }],
    };
    captureDomainToolHandlers(definition);
    const result = await getToolHandler("test_view_image_blocks")!({}) as { content: { type: string; text?: string; data?: string }[] };
    expect(result.content.map((block) => block.type)).toEqual(["text", "image"]);
    expect(result.content[0].text).not.toContain("AAAA");
    expect(result.content[1].data).toBe("AAAA");
  });

  it("plots with the safeguards and cleans up its temporary file", () => {
    const code = plugin("ViewImageCommands.cs");
    expect(code).toContain("PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting");
    expect(code).toContain('App.SetSystemVariable("BACKGROUNDPLOT", previousBackground);');
    expect(code).toContain("FileBoundary.DeleteTemporaryFile(path);");
    // A measurement (command context, counted blank undo step), not a read under a lock (2026-12-10, see ScriptEngine).
    expect(code).toContain("CivilExecution.MeasureAsync");
  });

  it("picks the picture size that gives the area the most pixels and crops the blank page (a landscape view got a portrait picture, and a 3:1 window a mostly empty page, live)", () => {
    const code = plugin("ViewImageCommands.cs");
    expect(code).toContain("AreaAspect(document, database, area, plotWindow)");
    expect(code).toContain("OrderByDescending(size => Math.Round(UsedPixels(size.Width, size.Height, ratio)))");
    expect(code).toContain("var bytes = CropToArea(File.ReadAllBytes(path), aspect);");
  });

  it("converts a model-tab window to the view's display coordinates (target and twist), so a far-off view target doesn't picture empty ground (a white page every time, live)", () => {
    const code = plugin("ViewImageCommands.cs");
    expect(code).toContain("var plotWindow = window is Extents2d requested && layout.ModelType ? ToDisplayBox(document, requested) : window;");
    expect(code).toContain("validator.SetPlotWindowArea(settings, box);");
    expect(code).toMatch(/if \(plotWindow is Extents2d box\)/);
    expect(code).toContain("Matrix3d.Displacement(target - Point3d.Origin)");
    expect(code).not.toContain("can't be pictured reliably");
  });
});

describe("a request that keeps nothing leaves the drawing unmarked", () => {
  it("puts DBMOD back after a query, a preview and a picture, only when nothing new is left", () => {
    const engine = plugin("ScriptEngine.cs");
    expect(engine).toContain("var markGuard = write && !preview ? null : ModifiedMarkGuard.Remember(database);");
    expect(engine.indexOf("markGuard?.RestoreIfNothingKept();")).toBeGreaterThan(engine.indexOf("transaction.Abort();"));
    expect(plugin("ViewImageCommands.cs")).toContain("markGuard.RestoreIfNothingKept();");
    const guard = plugin("ScriptChangeList.cs");
    expect(guard).toContain("if (!NothingLeft()) return false;");
    expect(guard).toContain("Autodesk.AutoCAD.Internal.Utils.SetDbmod(before, _database);");
    // It counts as put back only when DBMOD reads the old value again.
    expect(guard).toContain("var restored = ReadDbmod() == before;");
  });

  it("uses AutoCAD's managed SetDbmod, not a native export looked up by name", () => {
    for (const file of ["Civil3DCompatibility.cs", "ScriptChangeList.cs", "ScriptEngine.cs", "ViewImageCommands.cs"]) {
      expect(plugin(file)).not.toMatch(/acdbSetDbmod@@|GetDelegateForFunctionPointer/);
    }
  });
});

describe("an open dialog is reported at once", () => {
  it("checks for a modal window in every wait loop after a short grace, and takes the work back", () => {
    const execution = plugin("CivilExecution.cs");
    expect(execution).toContain("private static readonly TimeSpan ModalGrace = TimeSpan.FromSeconds(1.5);");
    expect(execution.match(/ThrowIfModalBlocked\(waited\);/g)?.length).toBe(2);
    expect(execution).toContain("WaitingDialog.ModalBlocker() is { } blocker");
    expect(execution).toContain("Interlocked.CompareExchange(ref state, Abandoned, Pending) == Pending)");
  });

  it("recognises any modal window by the disabled main window", () => {
    const dialog = plugin("WaitingDialog.cs");
    expect(dialog).toContain("IsWindowEnabled(main)");
    expect(dialog).toContain("GetWindow(main, EnabledPopup)");
  });
});

describe("an AI undo never reaches the user's work", () => {
  it("records every AI run in command context as one undo step", () => {
    const execution = plugin("CivilExecution.cs");
    expect(execution).toContain("UndoGuard.RunStarting(document, PluginRuntime.GetCurrentRequestOperation());");
    // A run that keeps nothing (measure, opening drawings, reads) ends as no change, so AI undo skips its blank step.
    expect(execution).toContain("UndoGuard.RunEnded(document, succeeded, keptNothing.Value);");
    // ... and says why it kept nothing: a measurement isn't listed as failed in the undo answer.
    expect(plugin("UndoGuard.cs")).toContain('"a measurement, nothing kept"');
    expect(execution).toContain("MarkRunKeptNothing();");
  });

  it("ends the AI's list on the user's commands and on edits made without a command, not on the AI's own reads", () => {
    const guard = plugin("UndoGuard.cs");
    expect(guard).toContain("database.ObjectModified += (_, e) => { RecordAiEdit(state, e.DBObject); OnDatabaseChange(state, e.DBObject); };");
    expect(guard).toContain("if (changed is not (Entity or SymbolTableRecord)) return;");
    expect(guard).toContain("if (PluginRuntime.AiActiveWithin(TimeSpan.FromSeconds(2))) return;");
    expect(guard).toContain("if (!OwnOrHarmless.Contains(name) && name != \"UNDO\") state.Running.RanCommands = true;");
  });

  it("undoes only as many AI changes as there are, and plans the undo from the guard", () => {
    const drawing = plugin("DrawingCommands.cs");
    expect(drawing).toContain("var plan = UndoGuard.Plan(doc, steps, undoSurfaceEdits);");
    expect(drawing).not.toContain("UserCommandsSinceLastAiChange");
    expect(plugin("UndoGuard.cs")).toContain("can be undone safely here");
  });
});

describe("compile errors come with hints", () => {
  it("adds hints for missing members and namespaces without reflection", () => {
    const hints = plugin("ScriptCompileHints.cs");
    expect(hints).toContain('"CS1061" or "CS0117" => MissingMember');
    expect(hints).toContain('"CS0246" or "CS0103" => MissingType');
    expect(plugin("ScriptEngine.cs")).toContain("ScriptCompileHints.For(script.GetCompilation(), errors)");
  });
});
