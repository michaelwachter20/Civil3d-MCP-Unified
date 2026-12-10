// Guards the fixes from the audit of the TypeScript MCP server (2026-12-10): outcomes that travel through the
// orchestrator and through composite pipe actions, response schemas that dropped or refused what the plugin sends,
// the orchestrator's routing and selection fill, the approval hash of one alias, the connect timeout, and the
// knowledge files (job-data check, preferences.json, skill and job lesson names, lesson size). No Civil 3D: the plugin
// connection is replaced by a fake here, and the knowledge files live in temporary folders.

import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { z } from "zod";

// Every plugin call in this file goes to `fake.send` instead of Civil 3D.
const fake = vi.hoisted(() => ({
  send: async (_method: string, _params: unknown): Promise<unknown> => ({}),
}));
vi.mock("../src/utils/ConnectionManager.js", () => ({
  withApplicationConnection: async (operation: (client: { sendCommand: (method: string, params?: unknown) => Promise<unknown> }) => Promise<unknown>) =>
    await operation({ sendCommand: async (method, params = {}) => await fake.send(method, params) }),
}));

import { markStepsMayHaveRun, outcomeOf, outcomeOfExecuteError, withOutcome } from "../src/utils/callOutcome.js";
import { markRequestSent, runWithRequestId } from "../src/utils/requestContext.js";
import { Civil3DRpcError } from "../src/utils/SocketClient.js";
import { approvalArguments, captureDomainToolHandlers, type DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { captureToolHandler, executeRegisteredTool, getToolHandler } from "../src/tools/toolHandlerRegistry.js";
import { PIPE_DOMAIN_DEFINITION } from "../src/tools/domains/pipeDomain.js";
import { ALIGNMENT_DOMAIN_DEFINITION } from "../src/tools/domains/alignmentDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "../src/tools/domains/profileDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";
import { PROJECT_DOMAIN_DEFINITION } from "../src/tools/domains/projectDomain.js";
import { GRADING_DOMAIN_DEFINITION } from "../src/tools/domains/gradingDomain.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { routeIntent } from "../src/orchestration/IntentRouter.js";
import { resolveParamsFromSelection } from "../src/orchestration/SelectionResolver.js";
import { findToolCatalogEntry } from "../src/orchestration/ToolCatalog.js";
import type { ProjectContext } from "../src/orchestration/ProjectContextService.js";
import { directToolArguments } from "../src/tools/civil3d_orchestrate.js";
import { MIGRATED_DOMAIN_DEFINITIONS } from "../src/tools/toolManifest.js";
import { jobDataProblems } from "../src/tools/generalKnowledge.js";
import { addPreference, preferencesFile, removePreference, setReleaseForTesting } from "../src/tools/knowledgeBase.js";
import { writeSkill } from "../src/tools/skillsLibrary.js";
import { lessonFile, MAX_LESSON_CHARS, readJobLesson } from "../src/tools/jobLessons.js";
import { isWindowsDeviceName } from "../src/utils/atomicFiles.js";

const parse = (definition: DomainToolDefinition, action: string, value: unknown) =>
  (definition.actions[action].responseSchema as z.ZodTypeAny).parse(value) as Record<string, unknown>;

afterEach(() => {
  fake.send = async () => ({});
});

describe("1. civil3d_orchestrate keeps the outcome of the tool it ran", () => {
  const unique = () => Math.random().toString(36).slice(2);

  it("a timed-out inner write stays unknown, not failed with 'rolled back'", async () => {
    const inner: DomainToolDefinition = {
      domain: "surface",
      actions: {
        create: {
          action: "create", inputSchema: z.object({ action: z.literal("create") }), capabilities: ["query"],
          requiresActiveDrawing: false, safeForRetry: true,
          execute: async () => { throw withOutcome(new Civil3DRpcError("Civil 3D command timed out", "CIVIL3D.TIMEOUT", -32008), "unknown"); },
        },
      },
      exposures: [{
        toolName: `audit_inner_${unique()}`, displayName: "inner", description: "inner", inputShape: {},
        supportedActions: ["create"], resolveAction: () => ({ action: "create", args: { action: "create" } }),
      }],
    };
    captureDomainToolHandlers(inner);
    // Like civil3d_orchestrate: an action declared "generate" that runs another tool through executeRegisteredTool.
    const outer: DomainToolDefinition = {
      domain: "docs",
      actions: {
        orchestrate: {
          action: "orchestrate", inputSchema: z.object({ action: z.literal("orchestrate") }), capabilities: ["query", "generate"],
          requiresActiveDrawing: true, safeForRetry: true,
          execute: async () => await executeRegisteredTool(inner.exposures[0].toolName, {}),
        },
      },
      exposures: [{
        toolName: `audit_outer_${unique()}`, displayName: "outer", description: "outer", inputShape: {},
        supportedActions: ["orchestrate"], resolveAction: () => ({ action: "orchestrate", args: { action: "orchestrate" } }),
      }],
    };
    captureDomainToolHandlers(outer);
    const result = await getToolHandler(outer.exposures[0].toolName)!({}) as { outcome?: string; content: { text: string }[] };
    expect(result.outcome).toBe("unknown");
    const text = result.content.map((part) => part.text).join("\n");
    expect(text).toMatch(/Outcome unknown/);
    expect(text).not.toMatch(/rolled back/);
    expect(text).not.toMatch(/trying again once Civil 3D is free/);
  });

  it("an error result without a code keeps its outcome too", async () => {
    const name = `audit_plain_${unique()}`;
    captureToolHandler(name, async () => ({ content: [{ type: "text", text: "connection closed" }], isError: true, outcome: "unknown" }));
    const error = await executeRegisteredTool(name, {}).catch((caught: unknown) => caught);
    expect(outcomeOf(error)).toBe("unknown");
  });
});

describe("2. composite pipe actions don't say not_started after an earlier write", () => {
  const busy = () => new Civil3DRpcError("Civil 3D is busy", "CIVIL3D.HOST_BUSY", -32000);

  it("size_network: the second resize refused after the first was applied is failed", async () => {
    let resizes = 0;
    fake.send = async (method) => {
      markRequestSent();
      if (method === "getPipeNetwork") {
        const pipe = (name: string) => ({ name, diameter: 1, slope: 0.01, slopePercent: 1, partSizeName: "12 inch Concrete Pipe", length: 100 });
        return { name: "Storm", partsList: "Standard", units: "feet", pipes: [pipe("P-1"), pipe("P-2")] };
      }
      if (method === "listPipePartsCatalog") return { partsLists: [{ name: "Standard", parts: ["12 inch Concrete Pipe", "36 inch Concrete Pipe"] }] };
      if (method === "resizePipeInNetwork") {
        resizes += 1;
        if (resizes === 2) throw busy();
        return { resized: true };
      }
      return {};
    };
    const action = PIPE_DOMAIN_DEFINITION.actions.size_network;
    const args = action.inputSchema.parse({ action: "size_network", networkName: "Storm", defaultDesignFlow: 20, applyChanges: true });
    const error = await runWithRequestId("audit-size", () => action.execute(args)).catch((caught: unknown) => caught);
    expect(resizes).toBe(2);
    expect(outcomeOf(error)).toBe("failed");
  });

  it("automate_profile_view: the view refused after the EG profile was made is failed", async () => {
    const calls: string[] = [];
    fake.send = async (method) => {
      markRequestSent();
      calls.push(method);
      if (method === "getPipeNetwork") return { name: "Storm", referenceAlignment: "CL-9", referenceSurface: "EG", pipes: [] };
      if (method === "listProfiles") return { profiles: [] };
      if (method === "profileViewCreate") throw busy();
      return {};
    };
    const action = PIPE_DOMAIN_DEFINITION.actions.automate_profile_view;
    const args = action.inputSchema.parse({ action: "automate_profile_view", networkName: "Storm", profileViewName: "PV-1", insertX: 0, insertY: 0 });
    const error = await runWithRequestId("audit-view", () => action.execute(args)).catch((caught: unknown) => caught);
    expect(calls).toContain("createProfileFromSurface");
    expect(outcomeOf(error)).toBe("failed");
  });

  it("a later step that couldn't connect (marked not_started) becomes failed once something was sent; a cancel doesn't", () => {
    expect(outcomeOf(markStepsMayHaveRun(withOutcome(new Error("Failed to connect to Civil 3D plugin"), "not_started"), true))).toBe("failed");
    expect(outcomeOf(markStepsMayHaveRun(withOutcome(new Error("Failed to connect to Civil 3D plugin"), "not_started"), false))).toBe("not_started");
    const cancelled = withOutcome(new Civil3DRpcError("cancelled", "CIVIL3D.CANCELLED", -32010), "not_started");
    expect(outcomeOf(markStepsMayHaveRun(cancelled, true))).toBe("not_started");
  });
});

describe("3. the station-equation warning reaches the AI", () => {
  const note = "Stations here are raw stations, not the ones the labels show.";

  it("is kept by the alignment answers", () => {
    expect(parse(ALIGNMENT_DOMAIN_DEFINITION, "station_to_point", { x: 1, y: 2, station: 1100, offset: 0, units: "feet", stationNote: note }).stationNote).toBe(note);
    for (const action of ["point_to_station", "get_station_offset"]) {
      expect(parse(ALIGNMENT_DOMAIN_DEFINITION, action, { station: 1100, offset: 0, distanceFromAlignment: 0, units: "feet", stationNote: note }).stationNote).toBe(note);
    }
    const detail = {
      name: "CL-9", handle: "1A", type: "centerline", style: "Standard", layer: "C-ROAD", length: 100, startStation: 0, endStation: 100,
      entityCount: 0, entities: [], dependentProfiles: [], dependentCorridors: [], isReference: false, stationNote: note,
    };
    expect(parse(ALIGNMENT_DOMAIN_DEFINITION, "get", detail).stationNote).toBe(note);
    expect(parse(ALIGNMENT_DOMAIN_DEFINITION, "get", { ...detail, stationNote: null }).stationNote).toBeNull();
  });

  it("is kept by the profile answers (report carries it inside samples)", () => {
    expect(parse(PROFILE_DOMAIN_DEFINITION, "get_elevation", { station: 1100, elevation: 10, grade: 0.01, units: "feet", stationNote: note }).stationNote).toBe(note);
    expect(parse(PROFILE_DOMAIN_DEFINITION, "sample_elevations", {
      alignmentName: "CL-9", profileName: "FG", startStation: 0, endStation: 100, interval: 50, samples: [], units: "feet", stationNote: note,
    }).stationNote).toBe(note);
  });
});

describe("4, 5, 6, 7, 9. response schemas take what the plugin sends", () => {
  it("statistics_get accepts null areas (volume surface) and a null triangle count (grid surface)", () => {
    const stats = parse(SURFACE_DOMAIN_DEFINITION, "statistics_get", {
      surfaceName: "VOL", minimumElevation: 0, maximumElevation: 1, meanElevation: 0.5, area2d: null, area3d: null, numberOfPoints: 4,
      numberOfTriangles: null, units: { horizontal: "feet", vertical: "feet", area: "sq ft" },
    });
    expect(stats.area2d).toBeNull();
    expect(stats.numberOfTriangles).toBeNull();
  });

  it("data_shortcut_list accepts corridor and pressure network references", () => {
    const list = parse(PROJECT_DOMAIN_DEFINITION, "data_shortcut_list", {
      incoming: ["corridor", "pressure_network"].map((objectType) => ({ objectName: "X", objectType, sourceFilePath: "C-104.dwg", isSynced: true, isValid: true })),
      exportable: [],
    });
    expect((list.incoming as unknown[]).length).toBe(2);
  });

  it("feature_line_list accepts a feature line without a style", () => {
    const list = parse(GRADING_DOMAIN_DEFINITION, "feature_line_list", { featureLines: [{ name: "FL-1", handle: "2B", layer: "0", style: null }] });
    expect((list.featureLines as Array<{ style: unknown }>)[0].style).toBeNull();
  });

  it("surface get keeps the empty surface's note", () => {
    const empty = parse(SURFACE_DOMAIN_DEFINITION, "get", {
      name: "EG", handle: "3C", type: "TIN", style: "Standard", layer: "C-TOPO",
      statistics: { minimumElevation: 0, maximumElevation: 0, meanElevation: 0, area2d: 0, area3d: 0, numberOfPoints: 0, numberOfTriangles: 0 },
      boundingBox: { minX: 0, minY: 0, maxX: 0, maxY: 0 }, units: "feet", isReference: false, dependentAlignments: [], dependentCorridors: [],
      note: "This surface has no points yet.",
    });
    expect(empty.note).toBe("This surface has no points yet.");
  });

  it("corridor surfaces keep surfaceId", () => {
    const surfaces = parse(CORRIDOR_DOMAIN_DEFINITION, "get_surfaces", { surfaces: [{ name: "Top", surfaceId: "4D", boundaries: [] }, { name: "Datum", surfaceId: null, boundaries: [] }] });
    expect((surfaces.surfaces as Array<{ surfaceId: unknown }>).map((surface) => surface.surfaceId)).toEqual(["4D", null]);
  });
});

describe("8, 14, 15. orchestrator routing and selection fill", () => {
  const context = (selected: Array<{ objectType: string; name: string }>): ProjectContext =>
    ({ drawingInfo: null, objectTypes: [], selectedObjects: selected }) as ProjectContext;
  const selection = context([{ objectType: "TinSurface", name: "FG" }, { objectType: "Alignment", name: "CL-9" }]);

  it("fills name only from a selected object of the routed tool's type", () => {
    expect(resolveParamsFromSelection({}, selection, "alignment").resolvedParams.name).toBe("CL-9");
    expect(resolveParamsFromSelection({}, selection, "surface").resolvedParams.name).toBe("FG");
    expect(resolveParamsFromSelection({}, selection, "qc").resolvedParams.name).toBeUndefined();
    const routed = routeIntent("alignment details");
    expect(routed.match.domain).toBe("alignment");
    expect(resolveParamsFromSelection(routed.extractedParams, selection, routed.match.domain).resolvedParams.name).toBe("CL-9");
  });

  it("takes the named object from 'delete surface EG' and 'surface statistics for EG'", () => {
    expect(routeIntent("delete surface EG").extractedParams.name).toBe("EG");
    expect(routeIntent("surface statistics for EG").extractedParams.name).toBe("EG");
    expect(resolveParamsFromSelection(routeIntent("surface statistics for EG").extractedParams, selection, "surface").resolvedParams.name).toBe("EG");
  });

  it("doesn't take a trailing word for a name", () => {
    expect(routeIntent("show surface details").extractedParams.name).toBeUndefined();
    expect(routeIntent("get corridor info").extractedParams.corridorName).toBeUndefined();
    expect(routeIntent("show surfaces").extractedParams.surfaceName).not.toBe("s");
    expect(routeIntent("show surface EG").extractedParams.name).toBe("EG");
  });

  it("doesn't count the explicit-route bonus as confidence", () => {
    expect(routeIntent("hi").confidence).toBeLessThan(1);
  });
});

describe("10. an approval for civil3d_pipe_network_edit covers the new object's name", () => {
  it("hashes pipeName and structureName", () => {
    const exposure = PIPE_DOMAIN_DEFINITION.exposures.find((candidate) => candidate.toolName === "civil3d_pipe_network_edit")!;
    const base = { action: "add_structure", networkName: "Storm", x: 0, y: 0, partName: "Manhole" };
    expect(approvalArguments(exposure, { ...base, structureName: "MH-3" }).structureName).toBe("MH-3");
    expect(approvalArguments(exposure, { ...base, action: "add_pipe", pipeName: "P-1" }).pipeName).toBe("P-1");
  });
});

describe("11. an input problem found after a read is not 'outcome unknown'", () => {
  it("alignment report with too many samples is coded INVALID_INPUT", async () => {
    fake.send = async (method) => {
      markRequestSent();
      if (method === "getAlignment") {
        return {
          name: "CL-9", handle: "1A", type: "centerline", style: "Standard", layer: "C-ROAD", length: 5000, startStation: 0, endStation: 5000,
          entityCount: 0, entities: [], dependentProfiles: [], dependentCorridors: [], isReference: false,
        };
      }
      return { samples: [] };
    };
    const action = ALIGNMENT_DOMAIN_DEFINITION.actions.report;
    const error = await runWithRequestId("audit-report", () => action.execute(action.inputSchema.parse({ action: "report", name: "CL-9", interval: 10 })))
      .catch((caught: unknown) => caught) as { code?: string };
    expect(error.code).toBe("CIVIL3D.INVALID_INPUT");
    expect(outcomeOfExecuteError(error, true)).not.toBe("unknown");
  });

  it("the composite pipe actions' own checks are coded too", async () => {
    fake.send = async () => { markRequestSent(); return { name: "Storm", pipes: [] }; };
    const action = PIPE_DOMAIN_DEFINITION.actions.size_network;
    const error = await runWithRequestId("audit-parts", () => action.execute(action.inputSchema.parse({ action: "size_network", networkName: "Storm" })))
      .catch((caught: unknown) => caught) as { code?: string };
    expect(error.code).toBe("CIVIL3D.INVALID_INPUT");
  });
});

describe("12. CIVIL3D_CONNECT_TIMEOUT is checked", () => {
  it("is read with positiveIntFromEnv, as SocketClient's timeouts are", () => {
    const source = readFileSync(join(import.meta.dirname, "..", "src", "utils", "ConnectionManager.ts"), "utf8");
    expect(source).toContain('positiveIntFromEnv("CIVIL3D_CONNECT_TIMEOUT", 5000)');
    expect(source).not.toMatch(/parseInt\(process\.env\.CIVIL3D_CONNECT_TIMEOUT/);
  });
});

describe("13. the orchestrator can run the tools whose actions are prefixed inside", () => {
  it("finds and sends the public action names", () => {
    for (const [toolName, toolAction] of [
      ["civil3d_skills", "list"], ["civil3d_preferences", "list"], ["civil3d_memory", "search"], ["civil3d_project_notes", "overview"],
      ["civil3d_practices", "list"], ["civil3d_script", "run"], ["civil3d_session", "use"], ["civil3d_slope_analysis", "geometry_calculate"],
    ]) {
      expect(findToolCatalogEntry(toolName, toolAction), `${toolName} ${toolAction}`).toBeDefined();
      const sent = directToolArguments({ toolName, toolAction });
      expect(sent.action, toolName).toBe(toolAction);
      const exposure = MIGRATED_DOMAIN_DEFINITIONS.flatMap((definition) => definition.exposures).find((candidate) => candidate.toolName === toolName)!;
      expect(exposure.supportedActions, toolName).toContain(exposure.resolveAction(sent).action);
    }
  });
});

describe("16. a network path after any punctuation is job data", () => {
  it("is found after a colon, asterisks or an angle bracket", () => {
    for (const text of ["Folder:\\\\fileserver\\Projects\\2231", "**\\\\fileserver\\Projects**", "<\\\\fileserver\\Projects>", "\"\\\\\\\\fileserver\\\\share\""]) {
      expect(jobDataProblems(text, []), text).toContain("a network path (\\\\server\\share)");
    }
    expect(jobDataProblems("Path.Combine(folder, name) keeps a\\\\b as it is", [])).not.toContain("a network path (\\\\server\\share)");
  });
});

describe("17-20. knowledge files", () => {
  let root: string;
  const previous = { shared: process.env.PROJECT_KNOWLEDGE_DIR, own: process.env.CIVIL3D_MCP_KNOWLEDGE_DIR, skills: process.env.CIVIL3D_USER_SKILLS_DIR };

  beforeEach(() => {
    root = mkdtempSync(join(tmpdir(), "civil3d-audit-"));
    process.env.PROJECT_KNOWLEDGE_DIR = root;
    delete process.env.CIVIL3D_MCP_KNOWLEDGE_DIR;
    process.env.CIVIL3D_USER_SKILLS_DIR = join(root, "skills");
    setReleaseForTesting("2027");
  });

  afterEach(() => {
    setReleaseForTesting(undefined);
    for (const [variable, value] of [["PROJECT_KNOWLEDGE_DIR", previous.shared], ["CIVIL3D_MCP_KNOWLEDGE_DIR", previous.own], ["CIVIL3D_USER_SKILLS_DIR", previous.skills]] as const) {
      if (value === undefined) delete process.env[variable]; else process.env[variable] = value;
    }
    rmSync(root, { recursive: true, force: true });
  });

  it("17. keeps preferences.json entries and keys it doesn't recognise", async () => {
    const file = preferencesFile();
    mkdirSync(join(file, ".."), { recursive: true });
    const odd = { id: 7, text: "Written by hand." };
    writeFileSync(file, JSON.stringify({ version: 2, preferences: [{ id: "pref-1", rule: "Rule A.", added: "2026-01-01" }, odd] }));
    await addPreference("Plot at 1\" = 30'.");
    await removePreference("pref-1");
    const saved = JSON.parse(readFileSync(file, "utf8")) as { version: number; preferences: Array<Record<string, unknown>> };
    expect(saved.version).toBe(2);
    expect(saved.preferences[0]).toEqual(odd);
    expect(saved.preferences.map((entry) => entry.rule ?? entry.text)).toEqual(["Written by hand.", "Plot at 1\" = 30'."]);
  });

  it("18. refuses Windows device names for skills, categories and job lessons", async () => {
    expect(isWindowsDeviceName("aux")).toBe(true);
    expect(isWindowsDeviceName("CON.md")).toBe(true);
    expect(isWindowsDeviceName("com1")).toBe(true);
    expect(isWindowsDeviceName("console")).toBe(false);
    const skill = { description: "How to do a thing.", content: "Steps." };
    await expect(writeSkill({ name: "label-cleanup", category: "aux", ...skill }, "2027")).rejects.toThrow(/reserves it for a device/);
    await expect(writeSkill({ name: "nul", ...skill }, "2027")).rejects.toThrow(/reserves it for a device/);
    for (const name of ["con", "CON.txt", "lpt1.md"]) expect(() => lessonFile(root, name), name).toThrow(/reserved by Windows/);
  });

  it("19. refuses job lesson names that would be hidden from the list", () => {
    for (const name of [".notes.md", "~$draft.md"]) expect(() => lessonFile(root, name), name).toThrow(/starts with "\." or "~\$"/);
    expect(lessonFile(root, "Daily field import")).toBe(join(root, "Daily field import.md"));
  });

  it("20. doesn't read a job lesson larger than the listing reads", () => {
    writeFileSync(join(root, "big.txt"), "x".repeat(MAX_LESSON_CHARS * 4 + 1));
    expect(() => readJobLesson(root, "big.txt")).toThrow(/more than a job lesson can be/);
    writeFileSync(join(root, "small.md"), "# Small\nText.");
    expect(readJobLesson(root, "small.md").title).toBe("Small");
  });
});
