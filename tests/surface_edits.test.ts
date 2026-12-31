// Surface edits Civil 3D has no direct call for (civil3d_surface swap_edges, edit_boundary, update_boundaries; plugin
// SurfaceEditCommands.cs), swinging a lot line, LandXML of surfaces and pipe networks, and what only Civil 3D's own commands
// do (merging pressure networks, promoting a reference, the Storm Sewers export). The plugin side is read as text;
// its arithmetic runs in the .NET harness (EdgeSwapMathChecks, LotLineMathChecks, AlignmentPiChecks).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { ALIGNMENT_DOMAIN_DEFINITION } from "../src/tools/domains/alignmentDomain.js";
import { PARCEL_DOMAIN_DEFINITION } from "../src/tools/domains/parcelDomain.js";
import { PIPE_DOMAIN_DEFINITION } from "../src/tools/domains/pipeDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");
const surface = SURFACE_DOMAIN_DEFINITION.actions;

describe("surface edits", () => {
  it("are writes that need approval, offered on the surface tool", () => {
    const supported = SURFACE_DOMAIN_DEFINITION.exposures[0]!.supportedActions;
    for (const name of ["swap_edges", "edit_boundary", "update_boundaries"]) {
      expect(surface[name]!.capabilities, name).toEqual(["edit"]);
      expect(surface[name]!.safeForRetry, name).toBe(false);
      expect(supported, name).toContain(name);
    }
  });

  it("swap_edges takes spots, not nothing", () => {
    const schema = surface.swap_edges!.inputSchema;
    expect(schema.safeParse({ action: "swap_edges", name: "EG", points: [{ x: 1, y: 2 }] }).success).toBe(true);
    expect(schema.safeParse({ action: "swap_edges", name: "EG", points: [] }).success).toBe(false);
  });

  it("check_edge_swaps is a read, run as a trial that is rolled back", () => {
    expect(surface.check_edge_swaps!.capabilities).toEqual(["query", "analyze"]);
    expect(surface.check_edge_swaps!.safeForRetry).toBe(true);
    expect(SURFACE_DOMAIN_DEFINITION.exposures[0]!.supportedActions).toContain("check_edge_swaps");
    const source = plugin("SurfaceEditCommands.cs");
    const start = source.indexOf("SurfaceCheckEdgeSwapsAsync(");
    expect(source.slice(start, start + 300)).toContain("CivilExecution.MeasureAsync");
  });

  it("edit_boundary needs something to change", () => {
    const schema = surface.edit_boundary!.inputSchema;
    expect(schema.safeParse({ action: "edit_boundary", name: "EG" }).success).toBe(false);
    expect(schema.safeParse({ action: "edit_boundary", name: "EG", boundaryType: "hide" }).success).toBe(true);
    expect(schema.safeParse({ action: "edit_boundary", name: "EG", position: "middle" }).success).toBe(false);
  });

  it("plans every swap before making one, and never walks a surface without triangles", () => {
    const source = plugin("SurfaceEditCommands.cs");
    expect(source.indexOf("if (problems.Count > 0) throw")).toBeGreaterThan(0);
    expect(source.indexOf("if (problems.Count > 0) throw")).toBeLessThan(source.indexOf("surface.SwapEdge(found);"));
    expect(source).toMatch(/var triangles = surface\.GetTriangles\(hidden\);\s*return new EdgeSwapMath\(triangles\.Count == 0 \?/);
    expect(plugin("LandXmlCommands.cs")).toMatch(/var triangles = surface\.GetTriangles\(false\);\s*if \(triangles\.Count == 0\)/);
  });

  it("leaves a boundary alone when its outline can't be used, and keeps one tied to its outline when its type changes", () => {
    const source = plugin("Extras/SurfaceBoundaries.cs");
    expect(source).toMatch(/catch \(OutlineRefusedException\)\s*\{\s*problems\.Add/);
    expect(source).toContain("? known : OutlineOf(surface, transaction, old);");
    expect(source).toContain("ShapeOf(curve) == link.Shape && boundary.Operation.Count == 1 && Fits(Vertices(boundary.Operation), curve)");
  });
});

describe("swinging a lot line", () => {
  it("takes the end that stays put", () => {
    const schema = PARCEL_DOMAIN_DEFINITION.actions.lot_line_adjust!.inputSchema;
    const base = { action: "lot_line_adjust", siteName: "Lots", parcelName: "Lot 1", targetAreaSqFt: 9000 };
    expect(schema.safeParse(base).success).toBe(true);
    expect(schema.safeParse({ ...base, pivot: { x: 100, y: 0 } }).success).toBe(true);
    expect(schema.safeParse({ ...base, pivot: { x: 100 } }).success).toBe(false);
  });
});

describe("LandXML", () => {
  it("writes surfaces and pipe networks too, and checks them after reading the file back", () => {
    const schema = ALIGNMENT_DOMAIN_DEFINITION.actions.export_landxml!.inputSchema;
    expect(schema.parse({ action: "export_landxml", outputPath: "C:\\Jobs\\eg.xml", surfaceNames: ["*"], pipeNetworkNames: ["STM"] })).toMatchObject({ surfaceNames: ["*"], pipeNetworkNames: ["STM"] });
    expect(plugin("LandXmlCommands.cs")).toContain("counts = LandXml.ReadCounts(File.ReadAllText(written, Encoding.UTF8));");
  });
});
describe("work Civil 3D only does through its own commands", () => {
  it("offers merging pressure networks and the Storm Sewers export as writes that need approval", () => {
    const pipe = PIPE_DOMAIN_DEFINITION.exposures[0]!;
    for (const [name, capability] of [["connect_pressure_networks", "edit"], ["export_storm_sewers", "export"]] as const) {
      expect(PIPE_DOMAIN_DEFINITION.actions[name]!.capabilities, name).toContain(capability);
      expect(PIPE_DOMAIN_DEFINITION.actions[name]!.unsupported, name).toBeUndefined();
      expect(pipe.supportedActions, name).toContain(name);
    }
  });

  it("checks the drawing after the merge and the promotion instead of trusting the command", () => {
    const merge = plugin("PressureNetworkCommands.cs");
    expect(merge).toContain("if (moved != parts.Count || networks.Contains(source))");
    expect(merge.indexOf("if (!picker.Watching) return")).toBeLessThan(merge.indexOf('CommandAsync("_AeccMergePressureNetworks")'));
    const promote = plugin("DataShortcutCommands.cs");
    expect(promote).toMatch(/CommandAsync\("_AeccPromoteReference", reference, ""\)[\s\S]*Where\(one => !one\.IsReferenceObject && \(one\.ObjectId == reference/);
    // Another alignment's own profile of the same name is never taken for the promoted one, nor renamed.
    expect(promote).toContain("!ownAlready.Contains(one.ObjectId)");
  });

  it("never leaves a hidden window waiting: one without the wanted row is cancelled", () => {
    const picker = plugin("DialogRowPicker.cs");
    expect(picker).toMatch(/_wanted\.Count == 0 \|\| DateTime\.UtcNow - since > FillsWithin\)[\s\S]*PostMessage\(window, CloseMessage/);
    expect(picker).toContain("SetCloak(window, false)");
    // One the user had open before the command is left alone.
    expect(picker).toMatch(/if \(IsWindowVisible\(window\) && ClassOf\(window\) == "#32770"\) _answered\.Add\(window\);[\s\S]*SetWindowsHookEx\(CallWindowProcedure/);
  });

  it("says an unknown AutoCAD command is unknown", () => {
    expect(plugin("ScriptCommands.cs")).toMatch(/document\.UnknownCommand \+= NoteUnknown;[\s\S]*document\.UnknownCommand -= NoteUnknown;[\s\S]*Unknown command/);
  });
});