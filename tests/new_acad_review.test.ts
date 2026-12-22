// Guards what the review of Jjo37/new-acad (MIT) led to, written for this repo: bugs in our code (label sets, parcel
// perimeters, time of concentration, the pipe slope check, open/new with no drawing, the property reader, unanchored
// router labels) and the features worth having (surface contours from objects, batch PVIs, corridor surfaces from
// link codes, the drawing summary, paging of kept answers, advice on failed calls). Plugin parts are checked as
// source text (no Civil 3D); the TypeScript parts run.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { z } from "zod";
import { routeIntent } from "../src/orchestration/IntentRouter.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { DRAWING_RUNTIME_DOMAIN_DEFINITION } from "../src/tools/domains/drawingRuntimeDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "../src/tools/domains/profileDomain.js";
import { atPointer, pageReport, REPORT_DOMAIN_DEFINITION } from "../src/tools/domains/reportDomain.js";
import { STANDARDS_DOMAIN_DEFINITION } from "../src/tools/domains/standardsDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";
import { adviseOnFailure, clearFailuresForTesting, countFailure } from "../src/tools/failureAdvice.js";
import { clearReportResourcesForTesting, maybeStoreReportResource } from "../src/tools/reportResourceStore.js";
import { SEARCH_MODE_CORE_TOOLS } from "../src/tools/toolSearch.js";

const PLUGIN_FOLDER = join(import.meta.dirname, "..", "Civil3D-MCP-Plugin");
const plugin = (file: string) => readFileSync(join(PLUGIN_FOLDER, file), "utf8");
const schemaOf = (definition: { actions: Record<string, { inputSchema: unknown }> }, action: string) =>
  definition.actions[action]!.inputSchema as z.ZodTypeAny;

afterEach(() => {
  clearFailuresForTesting();
  clearReportResourcesForTesting();
});

describe("bugs the review found in our code", () => {
  it("applies label sets the way Civil 3D 2027 allows (no LabelSetId) and adds station label groups", () => {
    const labels = plugin("LabelCommands.cs");
    expect(labels).not.toContain("\"LabelSetId\"");
    expect(labels).toContain("alignment.ImportLabelSet(labelSetId);");
    expect(labels).toContain("ProfileStationLabelGroup.CreateMajor(viewId, profile.ObjectId, style, increment)");
    expect(plugin("QcCommands.cs")).toContain("alignment.GetAlignmentLabelGroupIds().Count == 0");
    const schema = schemaOf(STANDARDS_DOMAIN_DEFINITION, "label_add");
    expect(schema.parse({ action: "label_add", objectType: "alignment", objectName: "CL", labelType: "station_labels", increment: 100, minorIncrement: 20 }))
      .toMatchObject({ increment: 100, minorIncrement: 20 });
  });

  it("measures parcels as the curves they are", () => {
    const parcels = plugin("ParcelEditingCommands.cs");
    expect(parcels).toContain("parcel.GetDistanceAtParameter(parcel.EndParam) - parcel.GetDistanceAtParameter(parcel.StartParam)");
    expect(parcels).not.toContain("\"BaseCurve\"");
  });

  it("reports TR-55 sheet flow and the NRCS lag in hours, and checks pipe slope by size", () => {
    const toc = plugin("TimeOfConcentrationCommands.cs");
    expect(toc).toContain("[\"travelTime_hr\"] = Math.Round(hours, 4)");
    expect(toc).toContain("[\"timeOfConcentration_hr\"] = Math.Round(tcHours, 4)");
    expect(plugin("PipeHydraulicsCommands.cs")).toContain("Math.Abs(pipe.Slope) < minSlope");
  });

  it("opens or creates a drawing with none open, and fails fast elsewhere", () => {
    const execution = plugin("CivilExecution.cs");
    expect(execution).toContain("public static async Task<T> ExecuteDocumentOperationAsync<T>");
    expect(execution).toContain("await RequireOpenDrawingAsync();");
    expect(plugin("DrawingCommands.cs").match(/CivilExecution\.ExecuteDocumentOperationAsync/g)?.length).toBe(2);
  });

  it("never reflects IsEditable, which crashes Civil 3D on a profile", () => {
    const compatibility = plugin("Civil3DCompatibility.cs");
    expect(compatibility).toContain("\"IsEditable\",");
    expect(compatibility).toContain("!NeverReflected.Contains(property.Name)");
    expect(compatibility).not.toContain("TryInvokeStaticOverloads");
  });

  it("doesn't read a field label inside another word", () => {
    const labelled = routeIntent("info alignmentName: CL-1").extractedParams;
    expect(labelled.alignmentName).toBe("CL-1");
    expect(labelled.name).not.toBe("CL-1");
    expect(routeIntent("detention stop 2").extractedParams.topElevation).toBeUndefined();
    const pair = routeIntent("compare base surface: EG, comparison surface: FG").extractedParams;
    expect(pair.surfaceName).toBeUndefined();
  });
});

describe("features worth having", () => {
  it("adds surface contours from drawing objects, refusing a weeding distance the supplement can't exceed", () => {
    const action = SURFACE_DOMAIN_DEFINITION.actions.add_contours_from_objects!;
    expect(action.pluginMethods).toEqual(["surfaceAddContoursFromObjects"]);
    expect(action.capabilities).toEqual(["edit"]);
    const schema = schemaOf(SURFACE_DOMAIN_DEFINITION, "add_contours_from_objects");
    expect(schema.parse({ action: "add_contours_from_objects", name: "EG", handles: ["2A3"] })).toBeTruthy();
    expect(() => schema.parse({ action: "add_contours_from_objects", name: "EG", handles: ["2A3"], maxDistance: 5, weedingDistance: 10 })).toThrow();
    expect(plugin("SurfaceDataCommands.cs")).toContain("surface.ContoursDefinition.AddContours(");
  });

  it("adds several PVIs and curves in one checked step", () => {
    const action = PROFILE_DOMAIN_DEFINITION.actions.add_pvis!;
    expect(action.pluginMethods).toEqual(["profileAddPvis"]);
    const schema = schemaOf(PROFILE_DOMAIN_DEFINITION, "add_pvis");
    expect(schema.parse({ action: "add_pvis", alignmentName: "CL", profileName: "FG", pvis: [{ station: 0, elevation: 100 }, { station: 200, elevation: 104, curveLength: 80 }, { station: 400, elevation: 101 }] }))
      .toBeTruthy();
    expect(plugin("ProfileEditCommands.cs")).toContain("StationMath.PviBatchProblems(");
  });

  it("adds a corridor surface from chosen link codes", () => {
    const action = CORRIDOR_DOMAIN_DEFINITION.actions.surface_add!;
    expect(action.pluginMethods).toEqual(["corridorAddSurface"]);
    const schema = schemaOf(CORRIDOR_DOMAIN_DEFINITION, "surface_add");
    expect(schema.parse({ action: "surface_add", name: "C-1", surfaceName: "C-1 Top", linkCodes: ["Top"] })).toBeTruthy();
    expect(() => schema.parse({ action: "surface_add", name: "C-1", surfaceName: "C-1 Top", linkCodes: [] })).toThrow();
    expect(plugin("CorridorEditingCommands.cs")).toContain("corridor.GetLinkCodes()");
  });

  it("summarizes a drawing within a byte budget", () => {
    const action = DRAWING_RUNTIME_DOMAIN_DEFINITION.actions.summary!;
    expect(action.pluginMethods).toEqual(["summarizeDrawing"]);
    expect(action.capabilities).toEqual(["query", "inspect"]);
    expect(plugin("DrawingCommands.cs")).toContain("[\"withinBudget\"] = Size(result) <= budget;");
  });

  it("pages through a kept answer by JSON pointer", () => {
    const answer = { name: "Elm Street", networks: [{ pipes: Array.from({ length: 250 }, (_, index) => ({ name: `P-${index}` })) }] };
    const kept = maybeStoreReportResource("network_report", JSON.stringify(answer))!;
    expect(atPointer(answer, "/networks/0/pipes/3")).toEqual({ name: "P-3" });

    const first = pageReport(kept.uri, "/networks/0/pipes", 0, 100);
    expect(first).toMatchObject({ total: 250, returned: 100, nextOffset: 100 });
    const last = pageReport(kept.id, "/networks/0/pipes", 200, 100);
    expect(last).toMatchObject({ returned: 50, nextOffset: null });
    expect(pageReport(kept.uri)).toMatchObject({ kind: "object", keys: [{ key: "name", kind: "string" }, { key: "networks", kind: "list", length: 1 }] });
    expect(() => pageReport("civil3d://reports/nope")).toThrow(/kept for an hour/);
    expect(REPORT_DOMAIN_DEFINITION.actions.page!.capabilities).toEqual(["query"]);
    expect(SEARCH_MODE_CORE_TOOLS.has("civil3d_report")).toBe(true);
  });

  it("advises on failures: says when the same call keeps failing, not for approvals or busy hosts", async () => {
    expect(countFailure("civil3d_surface", "paste", { name: "EG" }, "CIVIL3D.CONFLICT")).toBe(1);
    expect(countFailure("civil3d_surface", "paste", { name: "EG", approvalToken: "x" }, "CIVIL3D.CONFLICT")).toBe(2);
    expect(countFailure("civil3d_surface", "paste", { name: "FG" }, "CIVIL3D.CONFLICT")).toBe(1);

    expect(await adviseOnFailure("civil3d_surface", "paste", {}, "CIVIL3D.APPROVAL_REQUIRED", "needs approval")).toEqual({});
    expect((await adviseOnFailure("civil3d_surface", "paste", {}, "CIVIL3D.HOST_BUSY", "busy")).note).toMatch(/trying again/);
    await adviseOnFailure("civil3d_alignment", "create", { name: "A" }, "CIVIL3D.INVALID_INPUT", "The curves don't fit");
    const second = await adviseOnFailure("civil3d_alignment", "create", { name: "A" }, "CIVIL3D.INVALID_INPUT", "The curves don't fit");
    expect(second.repeatCount).toBe(2);
    expect(second.note).toMatch(/failed 2 times/);
  });
});
