// Guards the input shapes (zod) of the pressure-network tool actions (networks, pipes, fittings, cover, connect).
// The input schemas are the REAL ones from src/tools/domains/pipeDomain.ts, reached through each alias tool as a call
// is validated (tests/helpers/realSchemas.ts). The pressure-network answers are checked by a passthrough schema in src
// (any object), so there is no response shape to test here; set_pressure_cover, add_pressure_run and
// connect_pressure_networks have no alias tool, so their action schemas are used directly.
// Pure schema tests: no Civil 3D, no plugin.

import { describe, it, expect } from "vitest";
import { PIPE_DOMAIN_DEFINITION as PIPE } from "../src/tools/domains/pipeDomain.js";
import { actionInput, toolInput } from "./helpers/realSchemas.js";

const PressureNetworkCreateInputSchema = toolInput("civil3d_pressure_network_create");
const PressurePipeAddInputSchema = toolInput("civil3d_pressure_pipe_add");
const PressurePipeResizeInputSchema = toolInput("civil3d_pressure_pipe_resize");
const PressureNetworkSetCoverInputSchema = actionInput(PIPE, "set_pressure_cover");
const PressureRunAddInputSchema = actionInput(PIPE, "add_pressure_run");
const PressureNetworkConnectInputSchema = actionInput(PIPE, "connect_pressure_networks");
const PressureNetworkValidateInputSchema = toolInput("civil3d_pressure_network_validate");
const PressureFittingAddInputSchema = toolInput("civil3d_pressure_fitting_add");
const PressureAppurtenanceAddInputSchema = toolInput("civil3d_pressure_appurtenance_add");

// ---------------------------------------------------------------------------
// Tool input schemas
// ---------------------------------------------------------------------------

describe("PressureNetworkCreateInputSchema", () => {
  it("requires name and partsList", () => {
    expect(PressureNetworkCreateInputSchema.safeParse({ name: "WM", partsList: "Std" }).success).toBe(true);
    expect(PressureNetworkCreateInputSchema.safeParse({ name: "WM" }).success).toBe(false);
    expect(PressureNetworkCreateInputSchema.safeParse({ partsList: "Std" }).success).toBe(false);
  });

  it("accepts optional layer and reference fields", () => {
    const result = PressureNetworkCreateInputSchema.safeParse({
      name: "WM",
      partsList: "Std",
      layer: "WATER",
      referenceAlignment: "AL-1",
      referenceSurface: "EG",
    });
    expect(result.success).toBe(true);
    expect(result.data!.layer).toBe("WATER");
  });
});

describe("PressurePipeAddInputSchema", () => {
  it("requires networkName, partName, startPoint, endPoint", () => {
    const valid = PressurePipeAddInputSchema.safeParse({
      networkName: "WM",
      partName: "8in PVC",
      startPoint: { x: 0, y: 0, z: 100 },
      endPoint: { x: 100, y: 0, z: 100 },
    });
    expect(valid.success).toBe(true);
  });

  it("rejects missing endPoint", () => {
    const result = PressurePipeAddInputSchema.safeParse({
      networkName: "WM",
      partName: "8in PVC",
      startPoint: { x: 0, y: 0, z: 100 },
    });
    expect(result.success).toBe(false);
  });
});

describe("PressureNetworkSetCoverInputSchema", () => {
  it("takes a cover, for every run or some", () => {
    expect(PressureNetworkSetCoverInputSchema.safeParse({ networkName: "WM", cover: 4 }).success).toBe(true);
    expect(PressureNetworkSetCoverInputSchema.safeParse({ networkName: "WM", cover: 4, runNames: ["RUN-1"], coverAt: "cut_length" }).success).toBe(true);
  });

  it("rejects a missing or zero cover and an unknown place to hold it", () => {
    expect(PressureNetworkSetCoverInputSchema.safeParse({ networkName: "WM" }).success).toBe(false);
    expect(PressureNetworkSetCoverInputSchema.safeParse({ networkName: "WM", cover: 0 }).success).toBe(false);
    expect(PressureNetworkSetCoverInputSchema.safeParse({ networkName: "WM", cover: 4, coverAt: "fittings" }).success).toBe(false);
  });
});

describe("add_pressure_run", () => {
  it("takes points or a polyline, not both or neither", () => {
    const run = { networkName: "WM", runName: "RUN-1", partName: "8 in", cover: 4 };
    const points = [{ x: 0, y: 0 }, { x: 100, y: 0 }];
    expect(PressureRunAddInputSchema.safeParse({ ...run, points }).success).toBe(true);
    expect(PressureRunAddInputSchema.safeParse({ ...run, polylineHandle: "2A" }).success).toBe(true);
    expect(PressureRunAddInputSchema.safeParse(run).success).toBe(false);
    expect(PressureRunAddInputSchema.safeParse({ ...run, points, polylineHandle: "2A" }).success).toBe(false);
    expect(PressureRunAddInputSchema.safeParse({ ...run, points: points.slice(1) }).success).toBe(false);
  });
});

describe("PressureNetworkValidateInputSchema", () => {
  it("needs only the network, and takes cover limits", () => {
    expect(PressureNetworkValidateInputSchema.safeParse({ networkName: "WM" }).success).toBe(true);
    expect(PressureNetworkValidateInputSchema.parse({ networkName: "WM", minCoverDepth: 3, maxCoverDepth: 8 })).toMatchObject({ minCoverDepth: 3, maxCoverDepth: 8 });
    expect(PressureNetworkValidateInputSchema.safeParse({ networkName: "WM", minCoverDepth: -1 }).success).toBe(false);
  });
});

describe("PressureNetworkConnectInputSchema", () => {
  it("requires both targetNetwork and sourceNetwork", () => {
    expect(PressureNetworkConnectInputSchema.safeParse({ targetNetwork: "WM-1", sourceNetwork: "WM-2" }).success).toBe(true);
    expect(PressureNetworkConnectInputSchema.safeParse({ targetNetwork: "WM-1" }).success).toBe(false);
  });
});

describe("PressurePipeResizeInputSchema", () => {
  it("requires networkName, pipeName, newPartName", () => {
    expect(PressurePipeResizeInputSchema.safeParse({ networkName: "WM", pipeName: "PP-1", newPartName: "12in DI" }).success).toBe(true);
    expect(PressurePipeResizeInputSchema.safeParse({ networkName: "WM", pipeName: "PP-1" }).success).toBe(false);
  });
});

describe("PressureFittingAddInputSchema", () => {
  it("requires networkName, partName, position", () => {
    expect(PressureFittingAddInputSchema.safeParse({ networkName: "WM", partName: "Elbow 90", position: { x: 100, y: 0, z: 98 } }).success).toBe(true);
    expect(PressureFittingAddInputSchema.safeParse({ networkName: "WM", partName: "Elbow 90" }).success).toBe(false);
  });
});

describe("PressureAppurtenanceAddInputSchema", () => {
  it("accepts optional onPipeName", () => {
    const result = PressureAppurtenanceAddInputSchema.safeParse({
      networkName: "WM",
      partName: "Gate Valve",
      position: { x: 50, y: 0, z: 99 },
      onPipeName: "PP-1",
    });
    expect(result.success).toBe(true);
    expect(result.data!.onPipeName).toBe("PP-1");
  });

  it("works without onPipeName", () => {
    expect(PressureAppurtenanceAddInputSchema.safeParse({ networkName: "WM", partName: "Hydrant", position: { x: 0, y: 0, z: 100 } }).success).toBe(true);
  });
});

