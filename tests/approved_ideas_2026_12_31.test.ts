// Guards what was built from the leftover ideas of the server reviews on 2026-12-31: the new actions (what reads must not
// ask for approval, what writes must; arguments that only make sense together), "did you mean" for argument names, progress
// while a long call runs, and the note on a kept answer that is older than a change. Also that the plugin's own limits
// ("Ask me first", "Only this drawing", "Hide text and pictures") stand where every write and every answer passes.
// Pure unit test: no Civil 3D.
import { INTERSECTION_DOMAIN_DEFINITION } from "../src/tools/domains/intersectionDomain.js";
import { readdirSync, readFileSync } from "node:fs";
import { afterEach, describe, expect, it } from "vitest";
import { hasApprovalRisk } from "../src/tools/approvalPolicy.js";
import { argumentNames, closestArgument, suggestArguments } from "../src/tools/argumentHints.js";
import type { DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { CORRIDOR_DOMAIN_DEFINITION as CORRIDOR } from "../src/tools/domains/corridorDomain.js";
import { DRAWING_RUNTIME_DOMAIN_DEFINITION as DRAWING } from "../src/tools/domains/drawingRuntimeDomain.js";
import { PLAN_PRODUCTION_DOMAIN_DEFINITION as PLAN } from "../src/tools/domains/planProductionDomain.js";
import { QUANTITY_TAKEOFF_DOMAIN_DEFINITION as QUANTITY } from "../src/tools/domains/quantityTakeoffDomain.js";
import { SURFACE_DOMAIN_DEFINITION as SURFACE } from "../src/tools/domains/surfaceDomain.js";
import { runningProgress, withHeartbeat } from "../src/tools/progressHeartbeat.js";
import { clearReportResourcesForTesting, maybeStoreReportResource, noteDrawingChange, reportAge } from "../src/tools/reportResourceStore.js";

const plugin = (file: string) => readFileSync(new URL(`../Civil3D-MCP-Plugin/${file}`, import.meta.url), "utf8").replaceAll("\r\n", "\n");
const asks = (definition: DomainToolDefinition, action: string) => {
  const { capabilities, safeForRetry } = definition.actions[action]!;
  return hasApprovalRisk({ toolName: definition.exposures[0]!.toolName, action, capabilities, safeForRetry });
};
const takes = (definition: DomainToolDefinition, action: string, args: object) =>
  definition.actions[action]!.inputSchema.safeParse({ action, ...args }).success;

describe("actions built from the leftover ideas", () => {
  const cases: Array<[string, DomainToolDefinition, boolean]> = [
    ["attach_image", DRAWING, true],
    ["show_findings", DRAWING, false],
    ["layout_create", PLAN, true],
    ["page_setup_edit", PLAN, true],
    ["section_sheets_create", PLAN, true],
    ["earthwork_by_code", CORRIDOR, false],
    ["overrides_get", CORRIDOR, false],
    ["overrides_set", CORRIDOR, true],
  ];
  it.each(cases)("%s is offered, and asks for approval only when it writes", (action, definition, writes) => {
    expect(definition.exposures[0]!.supportedActions).toContain(action);
    expect(asks(definition, action)).toBe(writes);
  });

  it("asks nothing for a dry run", () => {
    expect(DRAWING.actions.attach_image!.readOnlyWhen!({ dryRun: true })).toBe(true);
    expect(DRAWING.actions.attach_image!.readOnlyWhen!({})).toBe(false);
    expect(PLAN.actions.section_sheets_create!.readOnlyWhen!({ dryRun: true })).toBe(true);
  });

  it("wants a paper or something to copy for a layout, and something to change for a page setup", () => {
    expect(takes(PLAN, "layout_create", { layoutName: "C-101" })).toBe(false);
    expect(takes(PLAN, "layout_create", { layoutName: "C-101", paperSize: "ARCH D" })).toBe(true);
    expect(takes(PLAN, "page_setup_edit", { layoutName: "C-101", orientation: "portrait" })).toBe(false);
  });

  it("takes a value or clear for an override, never both or neither", () => {
    const at = { station: 100, subassembly: "Lane", parameter: "Width" };
    expect(takes(CORRIDOR, "overrides_set", { name: "COR", overrides: [{ ...at, value: 14 }] })).toBe(true);
    expect(takes(CORRIDOR, "overrides_set", { name: "COR", overrides: [{ ...at, clear: true }] })).toBe(true);
    expect(takes(CORRIDOR, "overrides_set", { name: "COR", overrides: [{ ...at, value: 14, regionIndex: 1, nextToJoint: true }] })).toBe(true);
    expect(takes(CORRIDOR, "overrides_set", { name: "COR", overrides: [at] })).toBe(false);
    expect(takes(CORRIDOR, "overrides_set", { name: "COR", overrides: [{ ...at, value: 14, clear: true }] })).toBe(false);
    expect(takes(CORRIDOR, "overrides_set", { name: "COR" })).toBe(false);
  });

  it("refuses half a station range before the drawing is asked", () => {
    const pair = { baseSurface: "EG", comparisonSurface: "FG" };
    expect(takes(QUANTITY, "surface_volume", pair)).toBe(true);
    expect(takes(QUANTITY, "surface_volume", { ...pair, startStation: 100, endStation: 200 })).toBe(false);
    const strip = { alignmentName: "CL", leftWidth: 20, rightWidth: 20 };
    expect(takes(QUANTITY, "surface_volume", { ...pair, ...strip })).toBe(true);
    expect(takes(QUANTITY, "surface_volume", { ...pair, ...strip, region: [{ x: 0, y: 0 }, { x: 1, y: 0 }, { x: 0, y: 1 }] })).toBe(false);
    const volumes = { name: "COR", corridorSurface: "Top", referenceSurface: "EG" };
    expect(takes(CORRIDOR, "compute_volumes", volumes)).toBe(true);
    expect(takes(CORRIDOR, "compute_volumes", { ...volumes, startStation: 100 })).toBe(false);
    expect(takes(CORRIDOR, "compute_volumes", { ...volumes, leftWidth: 20, rightWidth: 20 })).toBe(true);
  });

  it("wants the column order with a file of shots, and one way to give the built side", () => {
    const check = { designSurface: "FG", tolerance: 0.1 };
    expect(takes(SURFACE, "deviation_check", { ...check, pointsFile: "C:\\shots.txt" })).toBe(false);
    expect(takes(SURFACE, "deviation_check", { ...check, pointsFile: "C:\\shots.txt", pointsFormat: "pnezd", tolerances: [0.05, 0.2] })).toBe(true);
    expect(takes(SURFACE, "deviation_check", { ...check, pointsFile: "C:\\shots.txt", pointsFormat: "pnezd", pointGroup: "ASB" })).toBe(false);
    expect(takes(SURFACE, "deviation_check", { ...check, builtSurface: "ASB", points: [{ x: 1, y: 2 }] })).toBe(true);
  });
});

describe("did you mean, for argument names", () => {
  const known = argumentNames(CORRIDOR.actions.section_at!.inputSchema);

  it("finds the usual slips and leaves strangers alone", () => {
    expect(known).toContain("exactStation");
    expect(closestArgument("exact_station", known)).toBe("exactStation");
    expect(closestArgument("sation", known)).toBe("station");
    expect(closestArgument("corridorName", ["name", "station"])).toBe("name");
    expect(closestArgument("colour", ["station", "name"])).toBeUndefined();
  });

  it("doesn't suggest a name that was sent too", () => {
    expect(suggestArguments(["corridorName"], ["name", "station"], ["name", "corridorName"])).toBeUndefined();
    expect(suggestArguments(["sation"], ["name", "station"], ["sation"])).toEqual({ sation: "station" });
  });
});

describe("progress while a long call runs", () => {
  it("only goes up and stays below the end", () => {
    const steps = [0, 5, 30, 60, 300, 3600].map(runningProgress);
    expect([...steps].sort((a, b) => a - b)).toEqual(steps);
    expect(steps[0]).toBe(50);
    expect(steps.at(-1)).toBeLessThanOrEqual(95);
  });

  it("reports the plugin's stage, stops with the call, and never breaks it", async () => {
    const said: string[] = [];
    const work = () => new Promise<string>((resolve) => setTimeout(() => resolve("built"), 70));
    await expect(withHeartbeat(work, async (_progress, message) => { said.push(message); }, { everyMs: 10, stage: async () => "rebuilding" })).resolves.toBe("built");
    expect(said.length).toBeGreaterThan(0);
    expect(said[0]).toContain("(rebuilding)");
    const count = said.length;
    await new Promise((resolve) => setTimeout(resolve, 40));
    expect(said).toHaveLength(count);

    await expect(withHeartbeat(work, async () => { throw new Error("client gone"); }, { everyMs: 10, stage: async () => undefined })).resolves.toBe("built");
    await expect(withHeartbeat(async () => { throw new Error("refused"); }, async () => {}, { everyMs: 10 })).rejects.toThrow("refused");
  });
});

describe("a kept answer that is older than a change", () => {
  afterEach(clearReportResourcesForTesting);

  it("says so once the drawing was changed after it", () => {
    const kept = maybeStoreReportResource("quantity_summary", "{}")!;
    expect(reportAge(kept, kept.createdAt + 180_000)).toEqual({ madeAt: new Date(kept.createdAt).toISOString(), minutesOld: 3 });
    noteDrawingChange(kept.createdAt - 1);
    expect(reportAge(kept).outOfDate).toBeUndefined();
    noteDrawingChange(kept.createdAt + 1);
    expect(reportAge(kept).outOfDate).toContain("run the call again");
  });
});

describe("the user's limits in the plugin", () => {
  it("asks and checks the drawing where every write passes", () => {
    const gate = plugin("CivilExecution.cs");
    expect(gate).toMatch(/AiPermissions\.RequireDrawingWrite/);
    // Every place that writes outside CivilExecution's own transaction checks for itself.
    for (const file of ["DrawingCommands.cs", "DataShortcutCommands.cs", "GradingCreator.cs", "PointCreationGate.cs", "FileWriteGate.cs", "CorridorCommands.cs", "ScriptCommands.cs"]) {
      expect(plugin(file), file).toMatch(/AiPermissions\.Require/);
    }
  });

  it("hides words only in answers whose method exists", () => {
    const dispatcher = plugin("CommandDispatcher.cs");
    const hidden = plugin("HiddenText.cs");
    const named = [...hidden.matchAll(/"((?:get|find|execute|query|script|run|replace|list|set)[A-Z]\w+)"/g)].map((match) => match[1]!);
    expect(named.length).toBeGreaterThan(10);
    for (const method of named) expect(dispatcher, method).toContain(`"${method}"`);
  });

  it("calls the 2027.1 update's members only from methods of their own", () => {
    const catchments = plugin("CatchmentCommands.cs");
    for (const member of ["GetFlowSegments()", "SCSRunoffData?."]) {
      const at = catchments.indexOf(member);
      expect(catchments.slice(0, at).lastIndexOf("NoInlining"), member).toBeGreaterThan(catchments.slice(0, at).lastIndexOf("/// <summary>"));
    }
  });

  it("keeps Autodesk's files out of the repository", () => {
    expect(readdirSync(new URL("./PluginCompile/", import.meta.url)).every((name) => name.endsWith(".cs"))).toBe(true);
  });
});

describe("what the first live runs found", () => {
  it("marks a corridor region for the rebuild after an override: Civil 3D doesn't count one as a change", () => {
    const source = plugin("CorridorOverrideCommands.cs");
    const marked = source.indexOf("region.NeedsProcessing = true;");
    expect(source.indexOf("region.NeedsProcessing = false;")).toBeLessThan(marked);
    expect(source.indexOf("corridor.Rebuild();")).toBeGreaterThan(marked);
    expect(source).toContain('["shapeChanged"]');
  });

  it("sizes section sheets with titles and labels, which a dry run can only read in command context", () => {
    const source = plugin("SectionSheetCommands.cs");
    expect(source).toContain("SectionSheetMath.Labelled(");
    expect(source).toContain("dryRun ? CivilExecution.MeasureAsync(Run)");
  });

  it("answers a dialog command only once it has ended, not when it stops at a command-line prompt", () => {
    const source = plugin("StmCommands.cs");
    expect(source).toContain("while (Running()) await doc.Editor.CommandAsync(Autodesk.AutoCAD.EditorInput.Editor.PauseToken);");
    expect(source.match(/enterOpensList: true/g)).toHaveLength(1);
    expect(source.slice(source.indexOf("RunDialogCommandAsync(AnalyzeCommand"))).toContain("enterOpensList: true");
  });

  it("doesn't let a click meant for one question allow the next, and says which thing it is about", () => {
    const window = plugin("ConsentWindow.cs");
    expect(window).toMatch(/Content = "Allow"[^}]*IsEnabled = false/);
    expect(window.indexOf("allow.IsEnabled = true;")).toBeGreaterThan(window.indexOf("timer.Tick +="));
    expect(plugin("ChangeConsent.cs")).toContain("Words(request.Method) + Named(request.Parameters)");
  });

  it("clears the unsaved mark after a save under a new name only once the file is there", () => {
    expect(plugin("DrawingCommands.cs")).toMatch(/checks\.All\(check => check\.Verified\)[^;]*SameFile\(database\.Filename, targetPath\)\)\s*Autodesk\.AutoCAD\.Internal\.Utils\.SetDbmod\(0, database\);/);
  });
});

describe("what the first live runs of the ways around limits found", () => {
  it("lists a grading on a straight line: only the plain area inside a closed line has no style", () => {
    expect(plugin("GradingCreator.cs")).toContain("=> !grading.StyleId.IsNull;");
  });

  it("takes a station's overrides off and makes them again, so an undo doesn't move one to the other lane", () => {
    const source = plugin("CorridorOverrideCommands.cs");
    expect(source.indexOf("StartAgain(transaction, baseline, changes);")).toBeLessThan(source.indexOf("if (!change.Clear) SetValue(parameter, change);"));
    expect(source).toMatch(/Any\(item => item\.IsGeometryOverridden\)\) continue;/);
  });

  it("counts a grading and the step that closes its undo group as one undo step, as Civil 3D does", () => {
    expect(plugin("UndoGuard.cs")).toContain("if (step == null || step.OnlyClosed) return;");
    expect(plugin("GradingCreator.cs")).toContain("UndoGuard.MadeOneStep(document);");
  });

  it("gives no design value for an overridden one: Civil 3D gives the override there", () => {
    expect(plugin("CorridorOverrideCommands.cs")).toContain("parameter.IsOverriden ? null : Plain(parameter.DesignValueAsObject)");
  });

  it("never casts a DBDictionary's entries: they come out as another type", () => {
    for (const name of readdirSync(new URL("../Civil3D-MCP-Plugin/", import.meta.url)).filter((file) => file.endsWith(".cs"))) {
      expect(plugin(name), name).not.toMatch(/Cast<DBDictionaryEntry>/);
    }
  });
});

describe("Civil 3D's own wizards, driven out of sight", () => {
  it("makes an intersection or view frames as one undo step, taken back when it goes wrong", () => {
    const driver = plugin("WizardDriver.cs");
    expect(driver).toContain('else if (changed) takenBack = await ScriptEngine.TryRunUndoAsync(document, "1");');
    expect(driver).toMatch(/StillRunningCommands\(\)\.Count > 0\) document\.SendStringToExecute[^;]*;\s*else await CloseGroupAsync\(\);/);
    expect(driver.indexOf("RequireDrawingWriteAsync")).toBeLessThan(driver.indexOf('"_BEGIN"'));
    for (const file of ["IntersectionCreator.cs", "ViewFrameCreator.cs"]) expect(plugin(file)).toContain("WizardCommand.RunAsync(");
  });

  it("never leaves a hidden window waiting: it is cancelled, or shown when it won't close", () => {
    const driver = plugin("WizardDriver.cs");
    expect(driver.indexOf("Post(CancelButton);")).toBeGreaterThan(driver.indexOf("Post(FinishButton);"));
    expect(driver.lastIndexOf("ShowAll();", driver.indexOf("private string Answer"))).toBeGreaterThan(driver.indexOf("Post(CancelButton);"));
  });

  it("puts the command settings back whether or not it worked", () => {
    expect(plugin("IntersectionCreator.cs")).toMatch(/finally\s*\{\s*try \{ WizardCommand\.Change\(database, _ => kept\(\)\); \}/);
    expect(plugin("ViewFrameCreator.cs")).toMatch(/finally\s*\{\s*try \{ WizardCommand\.Change\(database, _ => \(settings\.SheetType\.Value/);
  });

  it("asks for approval and both roads", () => {
    const { create, list } = INTERSECTION_DOMAIN_DEFINITION.actions;
    expect(create.capabilities).toEqual(["create"]);
    expect(list.capabilities).toContain("query");
    expect(create.inputSchema.safeParse({ action: "create", mainRoadAlignment: "Main" }).success).toBe(false);
    expect(create.inputSchema.safeParse({ action: "create", mainRoadAlignment: "Main", intersectingRoadAlignment: "Side", curbRadius: 0 }).success).toBe(false);
    expect(create.inputSchema.safeParse({ action: "create", mainRoadAlignment: "Main", intersectingRoadAlignment: "Side", curbRadius: 25 }).success).toBe(true);
  });
});