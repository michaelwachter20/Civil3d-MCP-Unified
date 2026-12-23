// Guards the second pass over HorizunGroup/horizun-civil3d-mcp (2026-12-03): the bugs it showed in our own code
// (edits of data-shortcut references and of objects on locked layers or in xrefs, label text that couldn't be set,
// point groups that lost members, sections that never sampled, off-surface samples that failed a whole call, a copy
// save that renamed the drawing), and the features worth having (surface data from drawing objects, paste, analysis
// bands, feature lines draped on a surface, corridor targets on feature lines and polylines, per-PI radii, offset EG
// profiles, alignment-aligned viewports, a georeference report). Plugin parts are checked as source text (no
// Civil 3D); the TypeScript schemas run.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { z } from "zod";
import { ALIGNMENT_DOMAIN_DEFINITION } from "../src/tools/domains/alignmentDomain.js";
import { COORDINATE_SYSTEM_DOMAIN_DEFINITION } from "../src/tools/domains/coordinateSystemDomain.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "../src/tools/domains/corridorDomain.js";
import { GRADING_DOMAIN_DEFINITION } from "../src/tools/domains/gradingDomain.js";
import { PLAN_PRODUCTION_DOMAIN_DEFINITION } from "../src/tools/domains/planProductionDomain.js";
import { PLUGIN_DOMAIN_DEFINITION } from "../src/tools/domains/pluginDomain.js";
import { POINT_DOMAIN_DEFINITION } from "../src/tools/domains/pointDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "../src/tools/domains/profileDomain.js";
import { STANDARDS_DOMAIN_DEFINITION } from "../src/tools/domains/standardsDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";

const PLUGIN_FOLDER = join(import.meta.dirname, "..", "Civil3D-MCP-Plugin");
const plugin = (file: string) => readFileSync(join(PLUGIN_FOLDER, file), "utf8");
const schemaOf = (definition: { actions: Record<string, { inputSchema: unknown }> }, action: string) =>
  definition.actions[action]!.inputSchema as z.ZodTypeAny;

describe("our own bugs the second pass found", () => {
  it("refuses geometry edits of data-shortcut references and writes to locked or xref'd objects", () => {
    const utils = plugin("CivilObjectUtils.cs");
    expect(utils).toContain("public static void RequireOwnGeometry(");
    expect(utils).toContain("public static void RequireEditable(");
    expect(utils).toContain("CIVIL3D.READ_ONLY_OBJECT");
    for (const file of ["SurfaceCommands.cs", "AlignmentEditCommands.cs", "ProfileEditCommands.cs"]) {
      expect(plugin(file), file).toContain("CivilObjectUtils.RequireOwnGeometry(");
    }
  });

  it("sets label text through its text components", () => {
    expect(plugin("LabelCommands.cs")).toContain("label.SetTextComponentOverride(targetComponent, text!);");
    const schema = schemaOf(STANDARDS_DOMAIN_DEFINITION, "label_set_text");
    expect(STANDARDS_DOMAIN_DEFINITION.actions.label_set_text!.pluginMethods).toEqual(["setLabelText"]);
    expect(schema.parse({ action: "label_set_text", handle: "2A3", text: "MH-3" })).toBeTruthy();
  });

  it("adds points to a group without replacing its include list", () => {
    const schema = schemaOf(POINT_DOMAIN_DEFINITION, "group_update");
    expect(schema.parse({ action: "group_update", name: "PG", addNumbers: "120-125" })).toMatchObject({ addNumbers: "120-125" });
    expect(plugin("PointGroupCommands.cs")).toContain("[\"includeNumbersBefore\"]");
  });

  it("samples sections and keeps off-surface samples as rows", () => {
    expect(plugin("SectionCommands.cs")).toContain("SectionUpdateType.Dynamic");
    const surface = plugin("SurfaceCommands.cs");
    expect(surface).toContain("[\"status\"] = \"outside_surface\"");
    expect(surface).toContain("[\"outsideSurface\"]");
  });

  it("civil3d_health passes the plugin's aiPermissions and passwordRequired through", () => {
    const health = PLUGIN_DOMAIN_DEFINITION.actions.health!.responseSchema as z.ZodTypeAny;
    const parsed = health.parse({
      connected: true, drawingLoaded: true, operationInProgress: false, currentOperation: null, queueDepth: 0,
      queueCapacity: 64, currentOperationStartedAtUnixMs: null, currentRequestId: null, currentOperationDurationMs: null,
      memoryUsageMb: 1, logFilePath: "x", fileLoggingHealthy: true, fileLoggingError: null,
      jobs: { total: 0, running: 0, completed: 0, failed: 0, cancelled: 0, capacity: 1, terminalRetentionMinutes: 1 },
      aiPermissions: { level: "edit", paused: false }, passwordRequired: false, somethingNew: 1,
    });
    expect(parsed).toMatchObject({ aiPermissions: { level: "edit", paused: false }, passwordRequired: false, somethingNew: 1 });
  });

  it("a copy save doesn't rename the drawing or clear its unsaved mark", () => {
    expect(plugin("DrawingCommands.cs")).toContain("ModifiedMarkGuard.Remember(database)");
  });
});

describe("features worth having", () => {
  it("surface data from drawing objects, paste and analysis bands", () => {
    const actions = SURFACE_DOMAIN_DEFINITION.actions;
    expect(actions.add_breaklines_from_objects!.pluginMethods).toEqual(["surfaceAddBreaklinesFromObjects"]);
    expect(actions.add_boundary_from_object!.pluginMethods).toEqual(["surfaceAddBoundaryFromObject"]);
    expect(actions.paste!.pluginMethods).toEqual(["surfacePaste"]);
    expect(actions.set_analysis!.pluginMethods).toEqual(["surfaceSetAnalysis"]);
    for (const action of ["add_breaklines_from_objects", "add_boundary_from_object", "paste", "set_analysis"]) {
      expect(actions[action]!.capabilities, action).toEqual(["edit"]);
      expect(actions[action]!.safeForRetry, action).toBe(false);
    }

    const breaklines = schemaOf(SURFACE_DOMAIN_DEFINITION, "add_breaklines_from_objects");
    expect(() => breaklines.parse({ action: "add_breaklines_from_objects", name: "EG", handles: ["not a handle"] })).toThrow();
    const analysis = schemaOf(SURFACE_DOMAIN_DEFINITION, "set_analysis");
    expect(analysis.parse({ action: "set_analysis", name: "EG", kind: "slopes", count: 5 })).toBeTruthy();
    expect(() => analysis.parse({ action: "set_analysis", name: "EG", kind: "slopes" })).toThrow();
    expect(() => analysis.parse({ action: "set_analysis", name: "EG", kind: "slopes", count: 5, ranges: [{ min: 0, max: 2 }] })).toThrow();
    // A paste loop would hang Civil 3D's rebuild; it is refused before anything changes.
    expect(plugin("SurfaceDataCommands.cs")).toContain("PastesIn(");
  });

  it("drapes a feature line on a surface and counts the points off it", () => {
    const action = GRADING_DOMAIN_DEFINITION.actions.feature_line_elevations_from_surface!;
    expect(action.pluginMethods).toEqual(["setFeatureLineElevationsFromSurface"]);
    expect(action.capabilities).toEqual(["edit"]);
    expect(schemaOf(GRADING_DOMAIN_DEFINITION, "feature_line_elevations_from_surface")
      .parse({ action: "feature_line_elevations_from_surface", name: "FL-1", surfaceName: "EG" })).toBeTruthy();
    const code = plugin("GradingCommands.cs");
    expect(code).toContain("featureLine.AssignElevationsFromSurface(surface.ObjectId, includeIntermediate);");
    expect(code).toContain("[\"pointsOffSurface\"]");
  });

  it("targets corridor parameters at feature lines and polylines, by name, subassembly or index", () => {
    const schema = schemaOf(CORRIDOR_DOMAIN_DEFINITION, "target_mapping_set");
    expect(schema.parse({ action: "target_mapping_set", name: "C", targets: [{ targetIndex: 3, targetType: "feature_line", targetName: "FL-EOP" }] })).toBeTruthy();
    expect(schema.parse({ action: "target_mapping_set", name: "C", targets: [{ parameterName: "Width Target", subassemblyName: "Lane (Right)", targetType: "polyline", targetName: "2B4" }] })).toBeTruthy();
    expect(() => schema.parse({ action: "target_mapping_set", name: "C", targets: [{ targetType: "surface", targetName: "EG" }] })).toThrow();
    const code = plugin("CorridorEditingCommands.cs");
    expect(code).toContain("GradingCommands.FindFeatureLineByName(");
    expect(code).toContain("RequireTargetFits(info, targetType!, targetName!);");
  });

  it("takes a radius per interior point and checks the curves fit first", () => {
    const schema = schemaOf(ALIGNMENT_DOMAIN_DEFINITION, "create");
    const points = [{ x: 0, y: 0 }, { x: 100, y: 0 }, { x: 100, y: 100 }, { x: 0, y: 100 }];
    expect(schema.parse({ action: "create", name: "A", points, radii: [40, null] })).toMatchObject({ radii: [40, null] });
    expect(() => schema.parse({ action: "create", name: "A", points, radii: [40] })).toThrow();
    const code = plugin("AlignmentCommands.cs");
    expect(code).toContain("StationMath.CurveFitProblems(vertices, radii)");
    expect(code.indexOf("StationMath.CurveFitProblems(vertices, radii)")).toBeLessThan(code.indexOf("Alignment.Create(civilDoc, polylineOptions"));
  });

  it("makes an EG profile at an offset over a station range", () => {
    const schema = schemaOf(PROFILE_DOMAIN_DEFINITION, "create_from_surface");
    expect(schema.parse({ action: "create_from_surface", alignmentName: "A", profileName: "EG-R", surfaceName: "EG", offset: 12, startStation: 0, endStation: 200 }))
      .toMatchObject({ offset: 12 });
    expect(plugin("ProfileCommands.cs")).toContain("labelSetId, offset ?? 0, from, to)");
  });

  it("aims a sheet viewport along an alignment and turns it on from another tab", () => {
    const schema = schemaOf(PLAN_PRODUCTION_DOMAIN_DEFINITION, "sheet_view_create");
    expect(schema.parse({ action: "sheet_view_create", layoutName: "C-101", alignmentName: "A", station: 150, scale: 40 }))
      .toMatchObject({ alignmentName: "A", station: 150 });
    const code = plugin("PlanProductionCommands.cs");
    expect(code).toContain("TurnViewportOn(viewport, layout.LayoutName)");
    expect(code).not.toContain("viewport.On = true;\n\n      // A new viewport");
    expect(code).toContain("LayoutTabs.SwitchTo(document, previous);");
  });

  it("reports the georeference factors at a point", () => {
    const action = COORDINATE_SYSTEM_DOMAIN_DEFINITION.actions.georeference_report!;
    expect(action.pluginMethods).toEqual(["georeferenceReport"]);
    expect(action.capabilities).toEqual(["query", "analyze"]);
    expect(schemaOf(COORDINATE_SYSTEM_DOMAIN_DEFINITION, "georeference_report").parse({ action: "georeference_report", x: 1, y: 2 })).toBeTruthy();
    expect(plugin("GeoMath.cs")).toContain("public static double GridScaleFactor(");
  });
});
