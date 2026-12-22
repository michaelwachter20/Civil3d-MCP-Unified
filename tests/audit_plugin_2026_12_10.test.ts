// Guards the fixes from the audit of the C# plugin (2026-12-10) and the plugin problems the five reviews of that day
// found (ADN-DevTech/acad-api-skill, Ligorote72/civil3d-mcp, civil3dfactory). Checked in the plugin's source (no
// Civil 3D here); the arithmetic ones (points gate, stopping distance, grid overflow) are in the .NET harness.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");
const harness = (file: string) => readFileSync(join(import.meta.dirname, "FileBoundaryHarness", file), "utf8");

describe("plugin audit 2026-12-10", () => {
  it("walks the hydraulic grade line downhill: the start node is upstream when the start invert is higher", () => {
    const hgl = plugin("PipeHydraulicsCommands.cs");
    expect(hgl).toMatch(/startDown \? pipe\.StartNode : pipe\.EndNode,\s*startDown \? pipe\.EndNode : pipe\.StartNode,/);
  });

  it("asks before points made or erased through any alias, and for every CREATEPOINT command", () => {
    const rules = plugin("PointCreationRules.cs");
    expect(rules).toContain(String.raw`\bCogoPoints?\b[\s\S]*\.\s*Erase\s*\(`);
    expect(rules).toContain('name.StartsWith("CREATEPOINT", StringComparison.OrdinalIgnoreCase)');
    expect(harness("Program.cs")).toContain("CREATEPOINTAUTOMATIC");
  });

  it("QC: corridor out of date (not a missing IsValid), velocity said unknown, pipe networks listed not passed", () => {
    const qc = plugin("QcCommands.cs");
    expect(qc).not.toContain('GetBoolProperty(corridor, "IsValid")');
    expect(qc).toContain("if (corridor.IsOutOfDate)");
    expect(qc).toContain('["type"] = "pipe_velocity_unknown",');
    expect(qc).toContain("PIPE NETWORKS (listed, not checked");
  });

  it("opens only the matching surface, profile or corridor for write", () => {
    const utils = plugin("CivilObjectUtils.cs");
    for (const type of ["Profile", "CivilSurface", "Corridor"]) {
      expect(utils).toContain(`openMode == OpenMode.ForWrite ? GetRequiredObject<${type}>(transaction, objectId, OpenMode.ForWrite)`);
    }
  });

  it("keeps a sheet view's asked scale after a named view, and samples a long thin region per axis", () => {
    expect(plugin("PlanProductionCommands.cs")).toContain("if (scaleSet.HasValue) viewport.CustomScale = scaleSet.Value.CustomScale;");
    const surface = plugin("SurfaceCommands.cs");
    expect(surface).toContain("var cellArea = spacingX * spacingY;");
    expect(surface).toContain("for (var y = minY + spacingY / 2; y < maxY; y += spacingY)");
  });

  it("caps the loops a caller's number could make endless, and lets the flow trace be cancelled", () => {
    expect(plugin("SectionCommands.cs")).toContain("/ interval.Value > 5000");
    expect(plugin("DetentionCommands.cs")).toContain("/ elevIncrement > 1000");
    const hydrology = plugin("HydrologyCommands.cs");
    expect(hydrology).toContain("if (maxSteps > 10_000)");
    expect(hydrology).not.toContain("testedPoints");
    expect(plugin("DeviationMath.cs")).toContain("if (columnCount * rowCount > maxPoints)");
  });

  it("sight distance: curves between samples are checked, a misspelt profile fails, metric braking is AASHTO's", () => {
    const sight = plugin("SightDistanceCommands.cs");
    expect(sight).toContain('["note"] = "a curve between two sampled stations",');
    expect(sight).toContain("kValueCompliant\"] = curve is { } c ? SightMath.MeetsK(c.K, c.Sag ? sagLimit : crestLimit) : null;");
    expect(plugin("SightMath.cs")).toContain("? 0.039 * kmh * kmh / 3.4");
    expect(harness("Program.cs")).toContain("(90, 160)");
  });

  it("survey lists and figure searches go on past the database Civil 3D won't open next to the open one", () => {
    const survey = plugin("SurveyCommands.cs");
    expect(survey).toContain('exception is JsonRpcDispatchException { Code: "CIVIL3D.CONFLICT" }');
    expect(survey).toContain('["skippedDatabases"] = skipped.Count > 0 ? skipped : null,');
  });

  it("ribbon buttons and autostart can't throw into Civil 3D", () => {
    expect(plugin("McpRibbon.cs")).toContain("public void Execute(object? parameter) => Guarded(_action);");
    expect(plugin("PluginEntry.cs")).toContain("The AI connection didn't start automatically.");
  });

  it("data shortcuts: the source from GetReferenceInfo, published from the project's list, an honest workflow summary", () => {
    const shortcuts = plugin("DataShortcutCommands.cs");
    expect(shortcuts).toContain("civilEntity.GetReferenceInfo()?.SourceDrawing");
    expect(shortcuts).not.toContain('"IsExportedToDataShortcuts"');
    expect(plugin("SurfaceCommands.cs")).toContain("DataShortcutCommands.ReferenceSourceDrawing(surface)");
    expect(plugin("WorkflowCommands.cs")).toContain("publish {publishStatus ?? \"unknown\"}, sync {syncStatus ?? \"unknown\"}");
  });

  it("refuses DxfOut in read-only scripts, sets yes/no subassembly parameters, draws each major contour once", () => {
    expect(plugin("ScriptSymbolCheck.cs")).toContain('new[] { "Save", "SaveAs", "DxfOut", "Wblock" }');
    const assemblies = plugin("AssemblyCreationCommands.cs");
    expect(assemblies).toContain("subassembly.ParamsBool.FirstOrDefault(");
    expect(assemblies).toContain("foreach (var parameter in subassembly.ParamsBool) values[parameter.Key] = parameter.Value;");
    expect(plugin("SurfaceCommands.cs")).toContain("if (double.IsFinite(elevation) && OnMajor(elevation, majorInterval))");
  });

  it("found live: contours at round elevations, each major once; child label styles found by name and listed", () => {
    const surface = plugin("SurfaceCommands.cs");
    expect(surface).toContain("double First(double interval) => Math.Ceiling(general.MinimumElevation / interval - 1e-9) * interval;");
    expect(surface).toContain("tinSurface.ExtractContours(First(minorInterval), top, minorInterval)");
    const lookup = plugin("LookupUtils.cs");
    expect(lookup).toContain("public static IEnumerable<(ObjectId Id, string? Parent)> WithChildStyles(");
    expect(lookup).toContain("foreach (var (objectId, _) in WithChildStyles(EnumerateObjectIds(collection), transaction))");
    const labels = plugin("LabelCommands.cs");
    expect(labels).toContain('["parent"] = entry.Parent,');
    expect(labels).toContain("var ids = LookupUtils.WithChildStyles(styles, transaction).Select(entry => entry.Id).ToList();");
  });
});