// Guards the ideas from the 2026-12-10 reviews that were built afterwards (ideas taken, nothing copied):
// - get_elevation also gives the slope there and which way the ground falls;
// - the as-built checks (deviation_check, profile compare) give the 95 % accuracy figures;
// - check_corridor finds a corridor that is built but holds nothing;
// - civil3d_corridor section_at reads the design section at a station;
// - civil3d_quantity_takeoff compute_materials makes an earthwork material list, and the QTO readers read totals in a
//   write context (Civil 3D gives none to a read-only run; seen live).
// Plugin changes are checked in its source; the 95 % arithmetic is in the .NET harness (ScriptToolChecks).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { PLAN_PRODUCTION_DOMAIN_DEFINITION } from "../src/tools/domains/planProductionDomain.js";
import { QUANTITY_TAKEOFF_DOMAIN_DEFINITION } from "../src/tools/domains/quantityTakeoffDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");

describe("slope at a point", () => {
  it("keeps the slope fields in get_elevation's answer", () => {
    const schema = SURFACE_DOMAIN_DEFINITION.actions.get_elevation.responseSchema;
    const parsed = schema.parse({ elevation: 101.2, slope: 0.075, slopePercent: 7.5, downhillAzimuth: 155.7, units: "feet", surfaceName: "EG" });
    expect(parsed).toMatchObject({ slope: 0.075, slopePercent: 7.5, downhillAzimuth: 155.7 });
    expect(schema.safeParse({ elevation: 101.2, slope: null, slopePercent: null, downhillAzimuth: null, units: "feet", surfaceName: "EG" }).success).toBe(true);
  });

  it("uses Civil 3D's own slope and measures the downhill direction from the elevations", () => {
    const surface = plugin("SurfaceCommands.cs");
    expect(surface).toContain("slope = surface.FindSlopeAtXY(x, y);");
    expect(surface).toContain("var azimuth = Math.Atan2(-east, -north) * 180 / Math.PI;");
  });
});

describe("95 % accuracy figures", () => {
  it("are in both as-built checks' answers", () => {
    for (const file of ["SurfaceDeviationCommands.cs", "ProfileCommands.cs"]) {
      const source = plugin(file);
      expect(source).toContain('["accuracy95"] = summary.Accuracy95,');
      expect(source).toContain('["percentile95Absolute"] = summary.Percentile95Absolute,');
    }
    expect(plugin("DeviationMath.cs")).toContain("rmse is { } r ? 1.96 * r : null, Percentile95(deviations));");
  });
});

describe("empty corridors", () => {
  it("check_corridor reports a corridor that is built but holds nothing", () => {
    const qc = plugin("QcCommands.cs");
    expect(qc).toContain("findings.AddRange(EmptyCorridorFindings(corridor, transaction));");
    for (const type of ["corridor_empty", "corridor_baseline_no_regions", "corridor_region_empty", "corridor_region_no_geometry", "corridor_surface_empty"]) {
      expect(qc).toContain(`"${type}"`);
    }
  });
});

describe("corridor section_at", () => {
  const action = CORRIDOR_DOMAIN_DEFINITION.actions.section_at;

  it("is a read that sends the corridor's name, the station and the baseline", () => {
    expect(action.capabilities).not.toContain("create");
    expect(action.safeForRetry).toBe(true);
    expect(action.pluginMethods).toEqual(["getCorridorSection"]);
    expect(action.inputSchema.safeParse({ action: "section_at", name: "COR-1", station: 125 }).success).toBe(true);
    expect(action.inputSchema.safeParse({ action: "section_at", name: "COR-1" }).success).toBe(false);
    expect(CORRIDOR_DOMAIN_DEFINITION.exposures[0].supportedActions).toContain("section_at");
  });

  it("uses the nearest processed station and refuses an out-of-date corridor", () => {
    const corridor = plugin("CorridorCommands.cs");
    expect(corridor).toContain("var used = processed.OrderBy(item => Math.Abs(item - station)).First();");
    expect(corridor).toContain("applied = baseline.GetAppliedAssemblyAtStation(used);");
    expect(corridor).toContain("if (corridor.IsOutOfDate)");
  });
});

describe("compute_materials", () => {
  const action = QUANTITY_TAKEOFF_DOMAIN_DEFINITION.actions.compute_materials;

  it("is a create that needs approval", () => {
    expect(action.capabilities).toContain("create");
    expect(action.safeForRetry).toBe(false);
    expect(action.pluginMethods).toEqual(["qtyComputeMaterials"]);
    expect(action.inputSchema.safeParse({ action: "compute_materials", alignmentName: "CL", existingSurface: "EG", designSurface: "FG" }).success).toBe(true);
    expect(action.inputSchema.safeParse({ action: "compute_materials", alignmentName: "CL", existingSurface: "EG" }).success).toBe(false);
    expect(QUANTITY_TAKEOFF_DOMAIN_DEFINITION.exposures[0].supportedActions).toContain("compute_materials");
  });

  it("makes an earthwork list (base and comparison) in one write and reads its totals there", () => {
    const qty = plugin("QuantityCommands.cs");
    expect(qty).toContain("material.QuantityType = MaterialQuantityType.Earthwork;");
    expect(qty).toContain("AddSurface(existingId, existingSurfaceName, MaterialConditionType.Base);");
    expect(qty).toContain("AddSurface(designId, designSurfaceName, MaterialConditionType.Compare);");
  });

  it("reads QTO totals in a write context, and says so when Civil 3D gives none", () => {
    const qty = plugin("QuantityCommands.cs");
    expect(qty).toMatch(/QtyCorridorVolumesAsync[\s\S]{0,200}CivilExecution\.MeasureAsync/);
    expect(qty).toContain("return measureContext ? CivilExecution.MeasureAsync(export) : CivilExecution.ReadAsync(export);");
    expect(qty).toContain('error = "Civil 3D gave no results along the sample lines for this list:');
  });
});

describe("undo after a preview or a view image (found live)", () => {
  it("runs both in command context, marked as keeping nothing, so the AI's undo skips their blank step", () => {
    expect(plugin("CivilExecution.cs")).toMatch(/ExecuteKeepingNothingAsync<T>\(Func<Task<T>> action\)[\s\S]{0,120}MarkRunKeptNothing\(\);/);
    expect(plugin("ScriptEngine.cs")).toContain("preview ? CivilExecution.ExecuteKeepingNothingAsync : CivilExecution.ExecuteReadOnlyAsync;");
    expect(plugin("ViewImageCommands.cs")).toContain("return CivilExecution.MeasureAsync<object?>((document, civilDocument, database, transaction) =>");
  });
});

describe("second batch: shape quantities, view frames, exact region volumes, publish undo, late-bound names", () => {
  it("corridor shape_quantities is a read that sums each shape code by average end area", () => {
    const action = CORRIDOR_DOMAIN_DEFINITION.actions.shape_quantities;
    expect(action.capabilities).not.toContain("create");
    expect(action.pluginMethods).toEqual(["getCorridorShapeQuantities"]);
    expect(action.inputSchema.safeParse({ action: "shape_quantities", name: "COR-1", shapeCodes: ["Pave1"] }).success).toBe(true);
    expect(CORRIDOR_DOMAIN_DEFINITION.exposures[0].supportedActions).toContain("shape_quantities");
    expect(plugin("CorridorCommands.cs")).toContain("var volume = (areas.GetValueOrDefault(code) + previous.GetValueOrDefault(code)) / 2 * length;");
  });

  it("plan production view_frames_list reads view frames and their coverage", () => {
    const action = PLAN_PRODUCTION_DOMAIN_DEFINITION.actions.view_frames_list;
    expect(action.capabilities).toEqual(["query", "inspect"]);
    expect(action.pluginMethods).toEqual(["listViewFrames"]);
    expect(PLAN_PRODUCTION_DOMAIN_DEFINITION.exposures[0].supportedActions).toContain("view_frames_list");
    expect(plugin("PlanProductionCommands.cs")).toContain('["coverage"] = problems.Count == 0 ? "continuous" : "has gaps",');
  });

  it("volume_by_region uses Civil 3D's bounded volume, with the grid kept only for areas", () => {
    const surface = plugin("SurfaceCommands.cs");
    expect(surface).toContain("var bounded = volumeSurface.GetBoundedVolumes(polygon);");
    expect(surface).toContain('["method"] = exact ? "exact (Civil 3D bounded volume)" : "grid estimate",');
  });

  it("publishing a PDF is a run that keeps nothing, so the AI's undo skips it", () => {
    // Since 3.4.1 both publish actions go through PdfPublisher's one command run, which keeps nothing.
    expect(plugin("PdfPublisher.cs")).toContain("CivilExecution.ExecuteKeepingNothingAsync<object?>(async () =>");
  });

  it("drops the two late-bound reads Civil 3D 2027 has no member for", () => {
    expect(plugin("CorridorCommands.cs")).not.toContain('(corridor, "RebuildDate")');
    expect(plugin("PipeHydraulicsCommands.cs")).not.toContain('"BarrelCount"');
    const known = readFileSync(join(import.meta.dirname, "LateBoundNames", "known-fallbacks.txt"), "utf8");
    expect(known).toContain("PipeNetworkStyles #");
  });
});
