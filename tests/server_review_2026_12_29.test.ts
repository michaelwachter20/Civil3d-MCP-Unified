// Guards the changes from the second look at other Civil 3D servers (docs/OTHER-MCP-SERVERS.md, 2026-12-29) that live in
// Node: pipe sizing by capacity with the real part-full velocity, the pipe run drawn in a profile view, PVI edits in
// place, the bands' profiles, region edits, the undo of surface edits and the point filters. ConnectionManager is
// mocked; no plugin or Civil 3D. The math on the plugin side is checked in tests/FileBoundaryHarness.

import { beforeEach, describe, expect, it, vi } from "vitest";

const { sendCommandMock } = vi.hoisted(() => ({ sendCommandMock: vi.fn() }));

vi.mock("../src/utils/ConnectionManager.js", () => ({
  withApplicationConnection: async <T>(
    operation: (client: { sendCommand: typeof sendCommandMock }) => Promise<T>,
  ) => await operation({ sendCommand: sendCommandMock }),
}));

import type { DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { undoAndCheck } from "../src/tools/domains/drawingRuntimeDomain.js";
import { PIPE_DOMAIN_DEFINITION, fullFlowCapacity, partFullFlow, sizePipe } from "../src/tools/domains/pipeDomain.js";
import { POINT_DOMAIN_DEFINITION } from "../src/tools/domains/pointDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "../src/tools/domains/profileDomain.js";

/** Validates the arguments and runs the action, as a tool call does. */
async function run(domain: DomainToolDefinition, action: string, args: Record<string, unknown>) {
  const definition = domain.actions[action]!;
  return await definition.execute(definition.inputSchema.parse({ action, ...args }) as never) as Record<string, unknown>;
}

const methodsSent = () => sendCommandMock.mock.calls.map(([method]) => method as string);
const sentTo = (method: string) => sendCommandMock.mock.calls.find(([name]) => name === method)?.[1] as Record<string, unknown>;

beforeEach(() => {
  sendCommandMock.mockReset();
  sendCommandMock.mockResolvedValue({ ok: true });
});

describe("size_network picks by capacity", () => {
  const PARTS = ["18 inch Concrete Pipe", "21 inch Concrete Pipe", "24 inch Concrete Pipe"];
  const pipe = (slopePercent: number) => ({ name: "P-1", diameter: 1.5, slope: slopePercent / 100, slopePercent, partSizeName: "18 inch Concrete Pipe", length: 100 }) as never;
  const options = { manningsN: 0.013, velocityMin: 2, velocityMax: 10, applyChanges: false, drawingUnits: "feet" };

  it("gives the depth and velocity of a part-full pipe", () => {
    const capacity = fullFlowCapacity(1.5, 1, 0.013, "feet");
    const area = Math.PI * 1.5 * 1.5 / 4;
    // Half full: half the flow, half the area, so the full pipe's velocity.
    const half = partFullFlow(capacity / 2, capacity, 1.5);
    expect(half.depthRatio).toBeCloseTo(0.5, 6);
    expect(half.velocity).toBeCloseTo(capacity / area, 6);
    expect(partFullFlow(capacity * 1.2, capacity, 1.5)).toEqual({ depthRatio: 1, velocity: capacity * 1.2 / area });
  });

  it("doesn't upsize a steep pipe for its velocity, and warns instead", () => {
    // 20 cfs at 10 %: 19.7 ft/s in the 18" and in the 21"; flow / full area said 11.3 and 8.3 and picked the 21".
    const { recommendation } = sizePipe(pipe(10), PARTS, 20, options);
    expect(recommendation).toMatchObject({ selectedPart: "18 inch Concrete Pipe", changeNeeded: false, status: "ok" });
    expect(recommendation.selectedVelocity).toBeCloseTo(19.7, 1);
    expect(recommendation.velocityWarning).toMatch(/faster than 10\.00.*flatten the slope/);
    expect(partFullFlow(20, fullFlowCapacity(1.75, 10, 0.013, "feet"), 1.75).velocity).toBeCloseTo(19.7, 1);
  });

  it("warns about a slow pipe and says nothing inside the window", () => {
    expect(sizePipe(pipe(0.05), PARTS, 0.5, options).recommendation.velocityWarning).toMatch(/slower than 2\.00.*steepen the slope/);
    expect(sizePipe(pipe(1), PARTS, 6, options).recommendation).not.toHaveProperty("velocityWarning");
  });

  it("sizes for the deepest flow allowed", () => {
    // An 18" at 1 % carries 10.5 cfs full; half full it carries half of that.
    expect(sizePipe(pipe(1), PARTS, 9, options).recommendation.selectedPart).toBe("18 inch Concrete Pipe");
    const held = sizePipe(pipe(1), PARTS, 9, { ...options, maxDepthRatio: 0.5 }).recommendation;
    expect(held).toMatchObject({ selectedPart: "24 inch Concrete Pipe", status: "ok" });
    expect(held.depthRatio as number).toBeLessThanOrEqual(0.5);
    expect(sizePipe(pipe(1), PARTS, 9, { ...options, maxDepthRatio: 0.95 }).recommendation.selectedPart).toBe("18 inch Concrete Pipe");
    expect(sizePipe(pipe(1), PARTS, 20, { ...options, maxDepthRatio: 0.5, applyChanges: true })).toMatchObject({ swapTo: null, recommendation: { status: "undersized" } });
  });

  it("doesn't call a pipe that is too small merely fast", () => {
    const { recommendation } = sizePipe(pipe(1), PARTS, 100, options);
    expect(recommendation).toMatchObject({ status: "undersized", depthRatio: 1 });
    expect(recommendation).not.toHaveProperty("velocityWarning");
  });
});

describe("pipes drawn in a profile view", () => {
  it("sends the run, and refuses no parts, half a run or two ways before anything is sent", async () => {
    await run(PIPE_DOMAIN_DEFINITION, "add_to_profile_view", { networkName: "Storm", profileViewName: "PV-1", startStructure: "MH-1", endStructure: "MH-3" });
    expect(sentTo("profileViewAddPipeParts")).toMatchObject({ networkName: "Storm", profileViewName: "PV-1", startStructure: "MH-1", endStructure: "MH-3" });

    sendCommandMock.mockClear();
    const view = { networkName: "Storm", profileViewName: "PV-1" };
    await expect(run(PIPE_DOMAIN_DEFINITION, "add_to_profile_view", view)).rejects.toThrow(/which parts to draw/);
    await expect(run(PIPE_DOMAIN_DEFINITION, "add_to_profile_view", { ...view, startStructure: "MH-1" })).rejects.toThrow(/one way only/);
    await expect(run(PIPE_DOMAIN_DEFINITION, "automate_profile_view", { ...view, insertX: 0, insertY: 0, partNames: ["P-1"], allParts: true })).rejects.toThrow(/one way only/);
    expect(sendCommandMock).not.toHaveBeenCalled();
  });

  it("automate_profile_view gives the bands their ground profile and draws parts only when asked", async () => {
    sendCommandMock.mockImplementation(async (method: string) => method === "getPipeNetwork"
      ? { name: "Storm", units: "feet", pipes: [], structures: [{ name: "MH-1" }], referenceAlignment: "CL", referenceSurface: "EG" }
      : method === "listProfiles" ? { profiles: [{ name: "EG_CL", type: "surface" }, { name: "FG", type: "layout" }] } : { ok: true });
    const view = { networkName: "Storm", profileViewName: "PV-1", insertX: 0, insertY: 0 };
    await run(PIPE_DOMAIN_DEFINITION, "automate_profile_view", { ...view, designProfileName: "FG" });
    expect(sentTo("profileViewCreate")).toMatchObject({ bandGroundProfile: "EG_CL", bandDesignProfile: "FG" });
    expect(methodsSent()).not.toContain("profileViewAddPipeParts");

    sendCommandMock.mockClear();
    await run(PIPE_DOMAIN_DEFINITION, "automate_profile_view", { ...view, existingProfileName: "FG", allParts: true });
    expect(sentTo("profileViewCreate").bandGroundProfile).toBeUndefined(); // a design profile isn't the ground
    expect(methodsSent().at(-1)).toBe("profileViewAddPipeParts");

    // A name the network doesn't have, or a blank one, fails before the profile and the view are made.
    sendCommandMock.mockClear();
    await expect(run(PIPE_DOMAIN_DEFINITION, "automate_profile_view", { ...view, startStructure: "MH-1", endStructure: "MH-9" })).rejects.toThrow(/no structure named 'MH-9'/);
    await expect(run(PIPE_DOMAIN_DEFINITION, "automate_profile_view", { ...view, startStructure: "", endStructure: "MH-1" })).rejects.toThrow(/one way only/);
    expect(methodsSent()).toEqual(["getPipeNetwork"]);
  });
});

describe("a ground profile that comes out empty", () => {
  it("is passed on by automate_profile_view", async () => {
    const warning = "Surface 'EG' has no elevations along this line, so profile 'EG_CL' is empty.";
    sendCommandMock.mockImplementation(async (method: string) => method === "getPipeNetwork"
      ? { name: "Storm", units: "feet", pipes: [], structures: [], referenceAlignment: "CL", referenceSurface: "EG" }
      : method === "listProfiles" ? { profiles: [] } : method === "createProfileFromSurface" ? { created: true, warning } : { ok: true });
    const view = { networkName: "Storm", profileViewName: "PV-1", insertX: 0, insertY: 0 };
    expect(await run(PIPE_DOMAIN_DEFINITION, "automate_profile_view", view)).toMatchObject({ profileName: "EG_CL", profileWarning: warning });
  });
});

describe("arguments that reach the plugin", () => {
  it("edit_pvis, the band profiles, region_edit and the point filters", async () => {
    await run(PROFILE_DOMAIN_DEFINITION, "edit_pvis", { alignmentName: "CL", profileName: "FG", edits: [{ station: 200, raiseBy: 0.5 }] });
    expect(sentTo("profileEditPvis")).toMatchObject({ edits: [{ station: 200, raiseBy: 0.5 }] });
    await run(PROFILE_DOMAIN_DEFINITION, "view_band_set", { profileViewName: "PV-1", bandSetName: "Standard", bandGroundProfile: "EG", bandDesignProfile: "FG" });
    expect(sentTo("profileViewBandSet")).toMatchObject({ bandGroundProfile: "EG", bandDesignProfile: "FG" });
    await run(CORRIDOR_DOMAIN_DEFINITION, "region_edit", { name: "Elm Corridor", regionIndex: 1, frequency: 10, addStations: [1250] });
    expect(sentTo("editCorridorRegion")).toMatchObject({ corridorName: "Elm Corridor", baselineIndex: 0, regionIndex: 1, frequency: 10, addStations: [1250] });
    sendCommandMock.mockResolvedValue({ totalCount: 0, returnedCount: 0, points: [], units: "feet" });
    const area = { minX: 0, minY: 0, maxX: 100, maxY: 100 };
    await run(POINT_DOMAIN_DEFINITION, "list", { rawDescriptionMatch: "EP*", minElevation: 90, area });
    expect(sentTo("listCogoPoints")).toMatchObject({ rawDescriptionMatch: "EP*", minElevation: 90, area, limit: 500 });
  });

  it("list_groups keeps the rules, and still takes an older plugin's answer", () => {
    const schema = POINT_DOMAIN_DEFINITION.actions.list_groups!.responseSchema;
    const old = { name: "EP", description: null, pointCount: 4, includePattern: "", excludePattern: null };
    const group = { ...old, rules: { type: "standard", includeRawDescriptions: "EP*" }, isOutOfDate: true };
    expect(schema.parse({ groups: [group, old] })).toEqual({ groups: [group, old] });
  });

  it("an undo leaves surface edits alone unless told", async () => {
    await undoAndCheck(1, false);
    expect(sentTo("undoDrawing")).toEqual({ steps: 1, force: false, undoSurfaceEdits: false });
    sendCommandMock.mockClear();
    await undoAndCheck(1, false, true);
    expect(sentTo("undoDrawing")).toMatchObject({ undoSurfaceEdits: true });
  });
});
