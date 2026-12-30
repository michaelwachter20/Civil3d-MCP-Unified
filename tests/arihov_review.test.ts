// Guards the bugs the review of arihov/civil3d-mcp-bridge (MIT) showed in our code and the design checks built from it:
// percent grades and the new limits in civil3d_qc, the station equation direction, the earthwork actions, the volume
// method that used to be echoed, and the units the AI is told (azimuths, offset sign). ConnectionManager is mocked, so
// no plugin or Civil 3D is involved; plugin parts are checked as source text. The arithmetic itself is tested in
// tests/FileBoundaryHarness/DesignCheckChecks.cs.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { beforeEach, describe, expect, it, vi } from "vitest";

const { sendCommandMock } = vi.hoisted(() => ({ sendCommandMock: vi.fn() }));

vi.mock("../src/utils/ConnectionManager.js", () => ({
  withApplicationConnection: async <T>(operation: (client: { sendCommand: typeof sendCommandMock }) => Promise<T>) =>
    await operation({ sendCommand: sendCommandMock }),
}));

import { ALIGNMENT_DOMAIN_DEFINITION } from "../src/tools/domains/alignmentDomain.js";
import { GEOMETRY_DOMAIN_DEFINITION } from "../src/tools/domains/geometryDomain.js";
import { QC_DOMAIN_DEFINITION } from "../src/tools/domains/qcDomain.js";
import { QUANTITY_TAKEOFF_DOMAIN_DEFINITION } from "../src/tools/domains/quantityTakeoffDomain.js";
import { SUPERELEVATION_DOMAIN_DEFINITION } from "../src/tools/domains/superelevationDomain.js";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");
const lastCall = () => sendCommandMock.mock.calls.at(-1) as [string, Record<string, unknown>];

describe("bugs the arihov review showed, fixed", () => {
  beforeEach(() => {
    sendCommandMock.mockReset();
    sendCommandMock.mockResolvedValue({});
  });

  it("checks profile grades in percent and sends the new limits", async () => {
    const action = QC_DOMAIN_DEFINITION.actions.check_profile;
    const args = action.inputSchema.parse({ action: "check_profile", alignmentName: "CL", profileName: "FG", maxGrade: 6, minGrade: 0.5, designSpeed: 80 });
    await action.execute(args as never);
    const [method, sent] = lastCall();
    expect(method).toBe("qcCheckProfile");
    expect(sent).toMatchObject({ maxGradePercent: 6, minGradePercent: 0.5, maxGradeBreakPercent: null, designSpeed: 80 });
    expect(plugin("QcCommands.cs")).toContain("GetOptionalDouble(parameters, \"maxGradePercent\")");
    expect(() => action.inputSchema.parse({ action: "check_profile", alignmentName: "CL", profileName: "FG", maxGrade: 600 })).toThrow();
  });

  it("checks alignments against AASHTO's radius, broken-back curves and reverse tangents", async () => {
    const action = QC_DOMAIN_DEFINITION.actions.check_alignment;
    await action.execute(action.inputSchema.parse({ action: "check_alignment", name: "CL", designSpeed: 80, maxSuperelevation: 6, minReverseTangent: 30 }) as never);
    expect(lastCall()[1]).toMatchObject({ designSpeed: 80, maxSuperelevation: 6, minReverseTangent: 30, brokenBackSeconds: null });
    const qc = plugin("QcCommands.cs");
    expect(qc).not.toContain("RoughMinimumRadius");
    expect(qc).toContain("for (var sub = 0; sub < entity.SubEntityCount; sub++)");
  });

  it("sets a station equation's direction explicitly, increasing by default", async () => {
    const action = ALIGNMENT_DOMAIN_DEFINITION.actions.set_station_equation;
    await action.execute(action.inputSchema.parse({ action: "set_station_equation", name: "CL", rawStation: 1050, nominalStation: 1000 }) as never);
    expect(lastCall()[1]).toMatchObject({ rawStation: 1050, nominalStation: 1000, direction: "increasing" });
    const edit = plugin("AlignmentEditCommands.cs");
    expect(edit).not.toContain("nominalStation >= rawStation");
    expect(edit).toContain("[\"equations\"]");
    expect(plugin("AlignmentCommands.cs")).toContain("[\"stationEquations\"]");
  });

  it("no longer sends a station interval the earthwork summary refuses", async () => {
    const action = QUANTITY_TAKEOFF_DOMAIN_DEFINITION.actions.earthwork_summary;
    await action.execute(action.inputSchema.parse({ action: "earthwork_summary", baseSurface: "EG", designSurface: "FG" }) as never);
    expect(lastCall()[1].stationInterval).toBeNull();
  });

  it("computes average end area along an alignment, and refuses methods a TIN volume doesn't use", async () => {
    const action = QUANTITY_TAKEOFF_DOMAIN_DEFINITION.actions.earthwork_by_sections;
    await action.execute(action.inputSchema.parse({ action: "earthwork_by_sections", alignmentName: "CL", baseSurface: "EG", designSurface: "FG", interval: 20, leftWidth: 15, rightWidth: 15 }) as never);
    expect(lastCall()).toEqual(["qtyEarthworkBySections", expect.objectContaining({ interval: 20, leftWidth: 15, rightWidth: 15, includeStations: true })]);
    expect(action.capabilities).not.toContain("edit");
    expect(plugin("CommandDispatcher.cs")).toContain("\"qtyEarthworkBySections\" => QuantityCommands.QtyEarthworkBySectionsAsync(parameters)");
    expect(plugin("SurfaceCommands.cs")).toContain("isn't computed by a surface-to-surface volume");
  });

  it("checks superelevation runoff and tangent runout when asked, with a lane width", () => {
    const schema = SUPERELEVATION_DOMAIN_DEFINITION.actions.design_check.inputSchema;
    expect(() => schema.parse({ action: "design_check", alignmentName: "CL", designSpeed: 80, checkRunoffLength: true })).toThrow(/laneWidth/);
    expect(() => schema.parse({ action: "design_check", alignmentName: "CL", designSpeed: 80 })).toThrow(/maxSuperelevation/);
    expect(schema.parse({ action: "design_check", alignmentName: "CL", designSpeed: 80, checkRunoffLength: true, laneWidth: 3.6 })).toBeTruthy();
    const superelevation = plugin("SuperelevationCommands.cs");
    expect(superelevation).toContain("DesignMath.RunoffLength(");
    expect(superelevation).not.toContain("does not expose enough criteria data");
  });

  it("enters entry and exit superelevation stations with their region (found while testing live)", async () => {
    const action = SUPERELEVATION_DOMAIN_DEFINITION.actions.set_station;
    await action.execute(action.inputSchema.parse({ action: "set_station", alignmentName: "CL", station: 140, stationType: "LevelCrown", region: "entry", rightLaneSlope: 0 }) as never);
    expect(lastCall()).toEqual(["setSuperelevationStation", expect.objectContaining({ stationType: "LevelCrown", region: "entry" })]);
    expect(plugin("SuperelevationCommands.cs")).toMatch(/AddStation\(stations, station, stationType, attainment, own\?\.StartStation/);
  });

  it("tells the AI that COGO directions are azimuths and which way an offset goes", () => {
    const geometry = JSON.stringify(GEOMETRY_DOMAIN_DEFINITION.exposures.map((exposure) => exposure.description));
    expect(geometry).toContain("azimuth");
    const canonical = GEOMETRY_DOMAIN_DEFINITION.exposures[0].inputShape as Record<string, { description?: string }>;
    expect(canonical.bearingDegrees.description).toMatch(/clockwise from north/);
    const alignment = ALIGNMENT_DOMAIN_DEFINITION.exposures[0].inputShape as Record<string, { description?: string }>;
    expect(alignment.offset.description).toMatch(/positive to the RIGHT/);
  });

  it("gives new corridor surfaces an outer boundary and checks point numbers before creating points", () => {
    expect(plugin("CorridorEditingCommands.cs").match(/AddExtentsBoundary\(surface\)/g)?.length).toBe(2);
    const points = plugin("PointCommands.cs");
    expect(points).toContain("civilDoc.CogoPoints.Contains(number)");
    expect(points).toContain("CIVIL3D.CONFLICT");
  });
});
