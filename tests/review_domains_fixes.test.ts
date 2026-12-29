// Guards the fixes from a review of the domain definitions (src/tools/domains/*): units the plugin really reads (pipe
// QC slopes in percent sent as a ratio, the sizing velocity window in the drawing's units), defaults that match the
// plugin (export_to_csv's alignment section, the layer checks' switches, qc_fix_and_verify not renaming spaces unasked),
// and calls refused before they reach the drawing (section view offsets, assembly edits that name no subassembly,
// options the plugin never implemented). ConnectionManager is mocked; no plugin or Civil 3D.

import { beforeEach, describe, expect, it, vi } from "vitest";
import { readFileSync } from "node:fs";
import path from "node:path";
import { z } from "zod";

const { sendCommandMock } = vi.hoisted(() => ({ sendCommandMock: vi.fn() }));

vi.mock("../src/utils/ConnectionManager.js", () => ({
  withApplicationConnection: async <T>(operation: (client: { sendCommand: typeof sendCommandMock }) => Promise<T>) =>
    await operation({ sendCommand: sendCommandMock }),
}));

import type { DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { ASSEMBLY_DOMAIN_DEFINITION } from "../src/tools/domains/assemblyDomain.js";
import { DETENTION_DOMAIN_DEFINITION } from "../src/tools/domains/detentionDomain.js";
import { HYDROLOGY_DOMAIN_DEFINITION } from "../src/tools/domains/hydrologyDomain.js";
import { PIPE_DOMAIN_DEFINITION, defaultVelocityWindow } from "../src/tools/domains/pipeDomain.js";
import { PLAN_PRODUCTION_DOMAIN_DEFINITION } from "../src/tools/domains/planProductionDomain.js";
import { POINT_DOMAIN_DEFINITION } from "../src/tools/domains/pointDomain.js";
import { PROJECT_DOMAIN_DEFINITION } from "../src/tools/domains/projectDomain.js";
import { QC_DOMAIN_DEFINITION } from "../src/tools/domains/qcDomain.js";
import { QUANTITY_TAKEOFF_DOMAIN_DEFINITION } from "../src/tools/domains/quantityTakeoffDomain.js";
import { SECTION_DOMAIN_DEFINITION } from "../src/tools/domains/sectionDomain.js";
import { STANDARDS_DOMAIN_DEFINITION } from "../src/tools/domains/standardsDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";
import { WORKFLOW_DOMAIN_DEFINITION } from "../src/tools/domains/workflowDomain.js";

/** The action's arguments as the runtime validates them (the schema with its defaults and refines). */
function parse(definition: DomainToolDefinition, action: string, args: Record<string, unknown>) {
  return definition.actions[action].inputSchema.parse({ action, ...args }) as Record<string, unknown>;
}

/** Validates through the schema, then runs the action; returns the one plugin call's [method, parameters]. */
async function sent(definition: DomainToolDefinition, action: string, args: Record<string, unknown>) {
  await definition.actions[action].execute(parse(definition, action, args) as never);
  expect(sendCommandMock).toHaveBeenCalledTimes(1);
  return sendCommandMock.mock.calls[0] as [string, Record<string, unknown>];
}

/** An alias exposure's input shape as one zod object, the way an MCP client validates against it. */
function aliasShape(definition: DomainToolDefinition, toolName: string) {
  const exposure = definition.exposures.find((item) => item.toolName === toolName);
  expect(exposure, toolName).toBeDefined();
  return { exposure: exposure!, schema: z.object(exposure!.inputShape as z.ZodRawShape) };
}

beforeEach(() => {
  sendCommandMock.mockReset();
  sendCommandMock.mockResolvedValue({});
});

describe("units the plugin reads", () => {
  it("check_pipe_network takes slopes in percent and sends the ratio Pipe.Slope is compared with", async () => {
    const [method, params] = await sent(QC_DOMAIN_DEFINITION, "check_pipe_network", { name: "Storm 1", minSlope: 0.5, maxSlope: 10 });
    expect(method).toBe("qcCheckPipeNetwork");
    expect(params.minSlope).toBeCloseTo(0.005, 12);
    expect(params.maxSlope).toBeCloseTo(0.1, 12);
  });

  it("check_pipe_network still skips a slope check that isn't asked for", async () => {
    const [, params] = await sent(QC_DOMAIN_DEFINITION, "check_pipe_network", { name: "Storm 1" });
    expect(params).toMatchObject({ minSlope: null, maxSlope: null });
  });

  it("the pipe QC alias forwards percent slopes to the same conversion", () => {
    const { exposure } = aliasShape(QC_DOMAIN_DEFINITION, "civil3d_qc_check_pipe_network");
    expect(exposure.resolveAction({ name: "Storm 1", minSlope: 1 }).args).toMatchObject({ action: "check_pipe_network", minSlope: 1 });
  });

  it("size_network's default velocity window follows the drawing's units", () => {
    expect(defaultVelocityWindow("feet")).toEqual({ min: 2, max: 10 });
    const metric = defaultVelocityWindow("meters");
    expect(metric.min).toBeCloseTo(0.6096, 6);
    expect(metric.max).toBeCloseTo(3.048, 6);
    // The schema leaves the window out, so execute can pick it once the network's units are known.
    const parsed = parse(PIPE_DOMAIN_DEFINITION, "size_network", { networkName: "Storm 1" });
    expect(parsed.targetVelocityMin).toBeUndefined();
    expect(parsed.targetVelocityMax).toBeUndefined();
  });

  it("in a metric drawing a pipe faster than 3.05 m/s gets a warning, as a 2-10 m/s window would not give", async () => {
    // 300 mm at 10 %: capacity about 0.31 m³/s, so 0.25 m³/s fits and runs at about 4.9 m/s; a 450 mm pipe would run
    // about as fast on that slope, so the size stays (until 2026-12-29 it was moved up to 450 mm).
    sendCommandMock.mockImplementation(async (method: string) => method === "getPipeNetwork"
      ? { name: "Storm 1", partsList: "Metric", units: "meters", pipes: [{ name: "P-1", diameter: 0.3, slope: 10, slopePercent: 10, partSizeName: "300 mm PVC", length: 50 }] }
      : { partsLists: [{ name: "Metric", parts: ["300 mm PVC", "450 mm PVC"] }] });
    const result = await PIPE_DOMAIN_DEFINITION.actions.size_network.execute({ action: "size_network", networkName: "Storm 1", defaultDesignFlow: 0.25 } as never) as { recommendations: Array<Record<string, unknown>> };
    expect(result.recommendations[0]).toMatchObject({ status: "ok", selectedPart: "300 mm PVC", changeNeeded: false, applied: false });
    expect(result.recommendations[0]!.velocityWarning).toMatch(/m\/s, faster than 3\.05/);
    expect(sendCommandMock).not.toHaveBeenCalledWith("resizePipeInNetwork", expect.anything());
  });
});

describe("defaults that match the plugin", () => {
  it("export_to_csv with only outputPath keeps the plugin's alignment section on", async () => {
    const [method, params] = await sent(QUANTITY_TAKEOFF_DOMAIN_DEFINITION, "export_to_csv", { outputPath: "C:/exports/qty.csv" });
    expect(method).toBe("qtyExportToCsv");
    expect(params).toMatchObject({
      includeAlignmentLengths: true,
      includeCorridorVolumes: false,
      includeSurfaceVolumes: false,
      includePipeNetworks: false,
      includePressureNetworks: false,
      includeParcelAreas: false,
    });
  });

  it("export_to_csv refuses a call that turns every section off", () => {
    expect(() => parse(QUANTITY_TAKEOFF_DOMAIN_DEFINITION, "export_to_csv", { outputPath: "C:/exports/qty.csv", includeAlignmentLengths: false }))
      .toThrow(/every section is off/i);
    expect(() => parse(QUANTITY_TAKEOFF_DOMAIN_DEFINITION, "export_to_csv", { outputPath: "C:/exports/qty.csv", includeAlignmentLengths: false, includeParcelAreas: true }))
      .not.toThrow();
  });

  it("check_drawing_standards leaves the lineweight and colour findings off, like the plugin and the workflows", async () => {
    const [method, params] = await sent(STANDARDS_DOMAIN_DEFINITION, "check_drawing_standards", {});
    expect(method).toBe("qcCheckDrawingStandards");
    expect(params).toMatchObject({ checkLineweights: false, checkColors: false });
  });

  it("qc_fix_and_verify doesn't rename layers with spaces unless asked", async () => {
    const [, params] = await sent(WORKFLOW_DOMAIN_DEFINITION, "qc_fix_and_verify", { layerPrefix: "C-", dryRun: true });
    expect(params.fixSpaces).toBe(false);
    sendCommandMock.mockClear();
    const [, asked] = await sent(WORKFLOW_DOMAIN_DEFINITION, "qc_fix_and_verify", { fixSpaces: true, dryRun: true });
    expect(asked.fixSpaces).toBe(true);
  });

  it("generate_report includes profiles unless told not to (the plugin alone would leave them out)", async () => {
    const [, params] = await sent(QC_DOMAIN_DEFINITION, "generate_report", { outputPath: "C:/exports/qc.txt" });
    expect(params.includeProfiles).toBe(true);
  });
});

describe("calls refused before they reach the drawing", () => {
  it("view_create's offsets are signed: given together, left must be below right", () => {
    const base = { alignmentName: "CL-1", sampleLineGroupName: "SLG-1", insertionPoint: [0, 0] };
    expect(() => parse(SECTION_DOMAIN_DEFINITION, "view_create", { ...base, leftOffset: -30, rightOffset: 40 })).not.toThrow();
    expect(() => parse(SECTION_DOMAIN_DEFINITION, "view_create", { ...base, leftOffset: 30, rightOffset: 20 })).toThrow(/less than rightOffset/);
    expect(() => parse(SECTION_DOMAIN_DEFINITION, "view_create", { ...base, leftOffset: 30, rightOffset: 30 })).toThrow(/signed/);
    expect(() => parse(SECTION_DOMAIN_DEFINITION, "view_create", base)).not.toThrow();
  });

  it("an assembly edit that asks for a change without naming the subassembly is refused, not turned into a list", async () => {
    for (const args of [{ delete: true }, { parameters: { Width: 12 } }]) {
      const parsed = parse(ASSEMBLY_DOMAIN_DEFINITION, "edit", { assemblyName: "Typical", ...args });
      await expect(ASSEMBLY_DOMAIN_DEFINITION.actions.edit.execute(parsed as never))
        .rejects.toMatchObject({ code: "CIVIL3D.INVALID_INPUT", message: expect.stringMatching(/subassemblyName is required/) });
    }
    expect(sendCommandMock).not.toHaveBeenCalled();

    const [method, params] = await sent(ASSEMBLY_DOMAIN_DEFINITION, "edit", { assemblyName: "Typical", subassemblyName: "Lane - Left", delete: true });
    expect(method).toBe("editAssembly");
    expect(params).toMatchObject({ subassemblyName: "Lane - Left", delete: true });
  });

  it("stage storage only measures, so it is read-only (civil3d_tools read runs it)", () => {
    expect(DETENTION_DOMAIN_DEFINITION.actions.stage_storage.capabilities).toEqual(["query", "analyze"]);
  });

  it("pipe data gives slope and slopePercent with the same sign (both the fall toward the end)", () => {
    const source = readFileSync(path.join(process.cwd(), "Civil3D-MCP-Plugin", "PipeNetworkCommands.cs"), "utf8");
    expect(source).toContain('["slope"] = slopePercent is { } percent ? percent / 100.0 : null,');
    expect(source).not.toContain('["slope"] = pipe.Slope,');
  });

  it("options the plugin never implemented are no longer offered", () => {
    expect(() => parse(DETENTION_DOMAIN_DEFINITION, "basin_size_calculate", { inflow: 10, outflow: 4, method: "scs_curve_number" })).toThrow();
    expect(() => parse(DETENTION_DOMAIN_DEFINITION, "stage_storage", { surfaceName: "Pond", bottomElevation: 100, topElevation: 105, outletType: "riser" })).toThrow();
    expect(() => parse(SURFACE_DOMAIN_DEFINITION, "add_breakline", { name: "EG", breaklineType: "wall", points: [{ x: 0, y: 0, z: 1 }, { x: 1, y: 1, z: 1 }] })).toThrow();
    expect(() => parse(SURFACE_DOMAIN_DEFINITION, "add_breakline", { name: "EG", breaklineType: "standard", points: [{ x: 0, y: 0, z: 1 }, { x: 1, y: 1, z: 1 }] })).not.toThrow();
    const hydrologyOutlet = (HYDROLOGY_DOMAIN_DEFINITION.exposures[0].inputShape as Record<string, z.ZodTypeAny>).outletType;
    expect(hydrologyOutlet.safeParse("riser").success).toBe(false);
  });
});

describe("arguments that did nothing", () => {
  it("earthwork_summary no longer takes stations or an alignment, which the plugin refuses", async () => {
    const parsed = parse(QUANTITY_TAKEOFF_DOMAIN_DEFINITION, "earthwork_summary", { baseSurface: "EG", designSurface: "FG", alignmentName: "CL-1", stationInterval: 25 });
    expect(parsed.alignmentName).toBeUndefined();
    expect(parsed.stationInterval).toBeUndefined();
    const { schema } = aliasShape(QUANTITY_TAKEOFF_DOMAIN_DEFINITION, "civil3d_qty_earthwork_summary");
    expect(Object.keys(schema.shape)).toEqual(["baseSurface", "designSurface"]);
  });

  it("data shortcut publishing sends no description, which createDataShortcut never read", async () => {
    const [, params] = await sent(WORKFLOW_DOMAIN_DEFINITION, "data_shortcut_publish_sync", { objectType: "surface", objectName: "FG", description: "Finished grade", dryRun: true });
    expect(params).not.toHaveProperty("description");
    expect(aliasShape(PROJECT_DOMAIN_DEFINITION, "civil3d_data_shortcut_create").schema.shape).not.toHaveProperty("description");
    expect(aliasShape(WORKFLOW_DOMAIN_DEFINITION, "civil3d_workflow_data_shortcut_publish_sync").schema.shape).not.toHaveProperty("description");
  });

  it("surface analyze_* and get_statistics send no ranges or analysisType the plugin only echoed", async () => {
    const [, slope] = await sent(SURFACE_DOMAIN_DEFINITION, "analyze_slope", { name: "EG", numRanges: 7 });
    expect(slope).toEqual({ name: "EG" });
    sendCommandMock.mockClear();
    const [, stats] = await sent(SURFACE_DOMAIN_DEFINITION, "get_statistics", { name: "EG", analysisType: "slopes" });
    expect(stats).toEqual({ name: "EG" });
  });
});

describe("aliases", () => {
  it("civil3d_sheet_set_export forwards paperSize", () => {
    const { exposure } = aliasShape(PLAN_PRODUCTION_DOMAIN_DEFINITION, "civil3d_sheet_set_export");
    expect(exposure.resolveAction({ sheetSetName: "C:/sets/Elm.dst", outputPath: "C:/exports/set.pdf", paperSize: "ANSI D" }).args)
      .toMatchObject({ action: "sheet_set_export", paperSize: "ANSI D" });
  });

  it("create_cogo_point needs an elevation instead of making the point at 0", () => {
    const { exposure, schema } = aliasShape(POINT_DOMAIN_DEFINITION, "create_cogo_point");
    expect(schema.safeParse({ easting: 1000, northing: 2000 }).success).toBe(false);
    expect(exposure.resolveAction({ easting: 1000, northing: 2000, elevation: 101.5 }).args)
      .toMatchObject({ points: [{ x: 1000, y: 2000, z: 101.5 }] });
  });

  it("the detention basin alias no longer offers a surfaceName it dropped", () => {
    expect(aliasShape(DETENTION_DOMAIN_DEFINITION, "civil3d_detention_basin_size_calculate").schema.shape).not.toHaveProperty("surfaceName");
  });
});
