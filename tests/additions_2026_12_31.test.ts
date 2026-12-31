// Guards the actions added 2026-12-31 (docs/OTHER-MCP-SERVERS.md, N6 to N12) on the Node side: what each sends to the
// plugin, which calls need the user's approval, and the argument mistakes refused before the plugin is reached.
// ConnectionManager is mocked; no plugin or Civil 3D. The math on the plugin side is tests/FileBoundaryHarness/AdditionsChecks.cs.

import { beforeEach, describe, expect, it, vi } from "vitest";

const { sendCommandMock } = vi.hoisted(() => ({ sendCommandMock: vi.fn() }));

vi.mock("../src/utils/ConnectionManager.js", () => ({
  withApplicationConnection: async <T>(
    operation: (client: { sendCommand: typeof sendCommandMock }) => Promise<T>,
  ) => await operation({ sendCommand: sendCommandMock }),
}));

import type { DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { ASSEMBLY_DOMAIN_DEFINITION } from "../src/tools/domains/assemblyDomain.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { DRAWING_RUNTIME_DOMAIN_DEFINITION } from "../src/tools/domains/drawingRuntimeDomain.js";
import { PIPE_DOMAIN_DEFINITION } from "../src/tools/domains/pipeDomain.js";
import { QC_DOMAIN_DEFINITION } from "../src/tools/domains/qcDomain.js";
import { STANDARDS_DOMAIN_DEFINITION } from "../src/tools/domains/standardsDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";

/** Validates the arguments and runs the action, as a tool call does. */
async function run(domain: DomainToolDefinition, action: string, args: Record<string, unknown>) {
  const definition = domain.actions[action]!;
  return await definition.execute(definition.inputSchema.parse({ action, ...args }) as never) as Record<string, unknown>;
}

const sent = () => sendCommandMock.mock.calls.at(-1) as [string, Record<string, unknown>];

beforeEach(() => {
  sendCommandMock.mockReset();
  sendCommandMock.mockResolvedValue({ ok: true });
});

describe("what the new actions send", () => {
  it.each([
    [PIPE_DOMAIN_DEFINITION, "set_pipe_inverts", { networkName: "Storm", pipeName: "P-1", slopePercent: 1.5, hold: "end" }, "setPipeInverts", { networkName: "Storm", pipeName: "P-1", slopePercent: 1.5, hold: "end" }],
    [QC_DOMAIN_DEFINITION, "check_pipe_network", { name: "Storm", maxCover: 12 }, "qcCheckPipeNetwork", { name: "Storm", minCover: null, maxCover: 12 }],
    [CORRIDOR_DOMAIN_DEFINITION, "regions_add", { name: "Elm Corridor", regions: [{ assemblyName: "Lane", startStation: 0, endStation: 100 }] }, "addCorridorRegions", { corridorName: "Elm Corridor", baselineIndex: 0, regions: [{ assemblyName: "Lane", startStation: 0, endStation: 100 }] }],
    [CORRIDOR_DOMAIN_DEFINITION, "transitions_get", { name: "Elm Corridor" }, "getCorridorTransitions", { corridorName: "Elm Corridor", baselineIndex: 0 }],
    [CORRIDOR_DOMAIN_DEFINITION, "transitions_set", { name: "Elm Corridor", subassemblyName: "BasicLane - Right", transitions: [{ parameter: "Width", startStation: 100, endStation: 200, startValue: 12, endValue: 16 }] }, "setCorridorTransitions", { corridorName: "Elm Corridor", subassemblyName: "BasicLane - Right", transitions: [{ parameter: "Width", startStation: 100, endStation: 200, startValue: 12, endValue: 16 }] }],
    [CORRIDOR_DOMAIN_DEFINITION, "stakeout_list", { name: "Elm Corridor", codes: ["ETW"], interval: 50 }, "getCorridorStakeout", { corridorName: "Elm Corridor", codes: ["ETW"], interval: 50, overwrite: false }],
    [CORRIDOR_DOMAIN_DEFINITION, "edge_check", { name: "Elm Corridor", code: "ETW", pointGroup: "EP", tolerance: 0.05 }, "checkCorridorEdge", { corridorName: "Elm Corridor", code: "ETW", pointGroup: "EP", tolerance: 0.05 }],
    [SURFACE_DOMAIN_DEFINITION, "build_options_get", { name: "EG" }, "getSurfaceBuildOptions", { name: "EG" }],
    [SURFACE_DOMAIN_DEFINITION, "build_options_set", { name: "EG", maximumTriangleLength: 50, turnOff: ["maximumAngle"] }, "setSurfaceBuildOptions", { name: "EG", maximumTriangleLength: 50, turnOff: ["maximumAngle"] }],
    [SURFACE_DOMAIN_DEFINITION, "breaklines_from_points", { name: "EG", codes: ["EP"], maxGap: 100 }, "surfaceBreaklinesFromPoints", { name: "EG", codes: ["EP"], maxGap: 100, dryRun: false }],
    [ASSEMBLY_DOMAIN_DEFINITION, "import_subassembly", { filePath: "C:\\Parts\\Curb.pkt", assemblyName: "Lane", side: "Right" }, "importSubassembly", { filePath: "C:\\Parts\\Curb.pkt", assemblyName: "Lane", side: "Right", parameters: {} }],
    [ASSEMBLY_DOMAIN_DEFINITION, "import_assembly", { filePath: "C:\\Parts\\Library.dwg", insertionPoint: { x: 5, y: 6 } }, "importAssembly", { filePath: "C:\\Parts\\Library.dwg", insertX: 5, insertY: 6 }],
    [STANDARDS_DOMAIN_DEFINITION, "label_add", { objectType: "surface", objectName: "EG", labelType: "contour", points: [{ x: 0, y: 0 }, { x: 10, y: 0 }] }, "addLabel", { objectType: "surface", labelType: "contour", points: [{ x: 0, y: 0 }, { x: 10, y: 0 }] }],
    [STANDARDS_DOMAIN_DEFINITION, "label_add", { objectType: "note", labelType: "note", point: { x: 1, y: 2 } }, "addLabel", { objectType: "note", point: { x: 1, y: 2 } }],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "find_text", { find: "ELM", replace: "OAK", wholeWord: true }, "findDrawingText", { find: "ELM", replace: "OAK", wholeWord: true }],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "replace_text", { find: "ELM", replace: "" }, "replaceDrawingText", { find: "ELM", replace: "" }],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "check_fonts", {}, "checkFonts", {}],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "block_attributes", { blockName: "TITLE*" }, "listBlockAttributes", { blockName: "TITLE*" }],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "set_block_attributes", { blockName: "TITLE", values: { DATE: "1/2/2027" } }, "setBlockAttributes", { blockName: "TITLE", values: { DATE: "1/2/2027" } }],
  ] as [DomainToolDefinition, string, Record<string, unknown>, string, Record<string, unknown>][])("%# %s", async (domain, action, args, method, expected) => {
    await run(domain, action, args);
    expect(sent()[0]).toBe(method);
    expect(sent()[1]).toMatchObject(expected);
  });
});

describe("what is refused before the plugin", () => {
  it.each([
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "replace_text", { find: "ELM" }],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "find_text", { find: "" }],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "set_block_attributes", { values: { DATE: "x" } }],
    [DRAWING_RUNTIME_DOMAIN_DEFINITION, "set_block_attributes", { values: { DATE: "x" }, blockName: "TITLE", handles: ["1A2"] }],
    [CORRIDOR_DOMAIN_DEFINITION, "regions_add", { name: "Elm Corridor", regions: [] }],
    [CORRIDOR_DOMAIN_DEFINITION, "stakeout_list", { name: "Elm Corridor", codes: [] }],
    [SURFACE_DOMAIN_DEFINITION, "build_options_set", { name: "EG", maximumTriangleLength: 0 }],
    [SURFACE_DOMAIN_DEFINITION, "build_options_set", { name: "EG", turnOff: ["everything"] }],
    [PIPE_DOMAIN_DEFINITION, "set_pipe_inverts", { networkName: "Storm", pipeName: "P-1", slopePercent: 1, hold: "middle" }],
  ] as [DomainToolDefinition, string, Record<string, unknown>][])("%# %s", async (domain, action, args) => {
    await expect(run(domain, action, args)).rejects.toThrow();
    expect(sendCommandMock).not.toHaveBeenCalled();
  });
});

describe("which calls only read", () => {
  it("a stakeout list writes only with a file, and breaklines only without dryRun", () => {
    const stakeout = CORRIDOR_DOMAIN_DEFINITION.actions.stakeout_list!;
    expect(stakeout.readOnlyWhen!({ name: "Elm Corridor", codes: ["ETW"] })).toBe(true);
    expect(stakeout.readOnlyWhen!({ name: "Elm Corridor", codes: ["ETW"], outputPath: "C:\\a.csv" })).toBe(false);
    const breaklines = SURFACE_DOMAIN_DEFINITION.actions.breaklines_from_points!;
    expect(breaklines.readOnlyWhen!({ name: "EG", codes: ["EP"], dryRun: true })).toBe(true);
    expect(breaklines.readOnlyWhen!({ name: "EG", codes: ["EP"] })).toBe(false);
  });
});
