// Guards the fixes and ideas from the reviews of Lisson87/Civil3D-mcp, KevinGriffin-new/civil3d-mcp,
// hmertkaramann/aec-pilot-mcp, lianzheduohuanxi/acad-mcp-loop and antonhofstader/Civil3D-mcp-python-COM (2026-12-10;
// ideas taken, nothing copied):
// - a sheet viewport made without a centre goes in the middle of the sheet (paper 0,0 is the printable area's corner)
//   and says when it runs off the sheet; sheet viewports are locked after their scale is set;
// - a survey setup takes the instrument height and the backsight circle reading;
// - contour_interval_set says it changed the style, and which other surfaces use it;
// - a call that can't reach Civil 3D tells the AI to ask the user to turn the AI connection on, not to retry;
// - health names the plugin build (the loaded DLL's SHA-256), and the live tests stop on another build;
// - surfaces: volume against a flat elevation (no temporary surface) and the list of what a surface is built from.
// Plugin changes are checked in its source (no Civil 3D here); the off-sheet arithmetic is in the .NET harness.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { isNotListening, NOT_LISTENING_NOTE, adviseOnFailure } from "../src/tools/failureAdvice.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";
import { SURVEY_DOMAIN_DEFINITION } from "../src/tools/domains/surveyDomain.js";

const read = (...parts: string[]) => readFileSync(join(import.meta.dirname, "..", ...parts), "utf8");

describe("sheet viewports", () => {
  const commands = read("Civil3D-MCP-Plugin", "PlanProductionCommands.cs");

  it("go in the middle of the sheet without a given centre, and say when they run off it", () => {
    expect(commands).toContain('var centerX = PluginRuntime.GetOptionalDouble(parameters, "centerX");');
    expect(commands).not.toContain('GetOptionalDouble(parameters, "centerX") ?? 0.0');
    expect(commands).toContain("centerX ?? (sheet.MinPoint.X + sheet.MaxPoint.X) / 2,");
    expect(commands).toContain("var offSheet = sheetKnown && PaperMath.RunsOff(");
    expect(read("tests", "FileBoundaryHarness", "PaperMathChecks.cs")).toContain("CheckOffSheet();");
  });

  it("are locked when made and after their scale is set", () => {
    expect(commands).toContain("viewport.Locked = true;\n".replace("\n", ""));
    expect(commands).toMatch(/viewport\.Locked = false;\s*\/\/ Setting this makes the scale custom/);
    expect(commands).toContain('["locked"] = viewport.Locked,');
  });
});

describe("survey setups", () => {
  it("take the instrument height and backsight reading, set before the shots", () => {
    const survey = read("Civil3D-MCP-Plugin", "SurveyCommands.cs");
    const height = survey.indexOf("setup.InstrumentHeight = units.ToMetres(instrumentHeight.Value);");
    expect(height).toBeGreaterThan(0);
    expect(height).toBeLessThan(survey.indexOf("setup.Observations.Create(shot.Point"));
    expect(survey).toContain("setup.BacksightFace1 = backsightCircle.Value * Math.PI / 180.0;");
    const schema = SURVEY_DOMAIN_DEFINITION.actions.setup_add.inputSchema;
    expect(schema.safeParse({ action: "setup_add", databaseName: "D", networkName: "N", stationPoint: 1, backsightPoint: 2, instrumentHeight: 5.25, backsightCircleDegrees: 0 }).success).toBe(true);
    expect(schema.safeParse({ action: "setup_add", databaseName: "D", networkName: "N", stationPoint: 1, backsightPoint: 2, instrumentHeight: -1 }).success).toBe(false);
  });
});

describe("contour_interval_set", () => {
  it("names the style and the other surfaces that changed with it", () => {
    const surface = read("Civil3D-MCP-Plugin", "SurfaceCommands.cs");
    expect(surface).toContain('["alsoChanged"] = alsoChanged,');
    expect(surface).toContain("if (other.StyleId == styleId) alsoChanged.Add(other.Name);");
    const descriptions = SURFACE_DOMAIN_DEFINITION.exposures.map((exposure) => exposure.description).join(" ");
    expect(descriptions).toMatch(/style, so every surface with that style changes too/);
  });
});

describe("a call that can't reach Civil 3D", () => {
  it("tells the AI to ask the user to turn the AI connection on, not to retry", async () => {
    expect(isNotListening("CIVIL3D.UNKNOWN", "Failed to connect to Civil 3D plugin at localhost:8080.")).toBe(true);
    expect(isNotListening("CIVIL3D.HOST_BUSY", "Civil 3D is busy")).toBe(false);
    const advice = await adviseOnFailure("civil3d_drawing", "info", { action: "info" }, "CIVIL3D.UNKNOWN", "Failed to connect to Civil 3D plugin at localhost:8080.", [], "not_started");
    expect(advice.note).toBe(NOT_LISTENING_NOTE);
    expect(NOT_LISTENING_NOTE).toMatch(/turn the AI connection on/);
    const busy = await adviseOnFailure("civil3d_drawing", "info", { action: "info" }, "CIVIL3D.HOST_BUSY", "busy", [], "not_started");
    expect(busy.note).toMatch(/trying again once Civil 3D is free can work/);
  });
});

describe("which plugin build is running", () => {
  it("is in health, and every live test checks it first", () => {
    expect(read("Civil3D-MCP-Plugin", "DrawingCommands.cs")).toContain('["pluginFile"] = PluginFileInfo.Value,');
    for (const script of ["verify-live-plugin.mjs", "live-host-smoke.mjs", "live-mcp-client-smoke.mjs", "live-fixture-check.mjs"]) {
      expect(read("scripts", script), script).toContain("await requireCurrentPlugin(");
    }
  });
});

describe("new surface reads", () => {
  it("volume_to_elevation and definition_get are read-only and need a name", () => {
    for (const name of ["volume_to_elevation", "definition_get"]) {
      const action = SURFACE_DOMAIN_DEFINITION.actions[name];
      expect(action, name).toBeDefined();
      expect(action.capabilities).toContain("query");
      expect(action.safeForRetry).toBe(true);
    }
    const volume = SURFACE_DOMAIN_DEFINITION.actions.volume_to_elevation.inputSchema;
    expect(volume.safeParse({ action: "volume_to_elevation", name: "EG", elevation: 100 }).success).toBe(true);
    expect(volume.safeParse({ action: "volume_to_elevation", name: "EG" }).success).toBe(false);
    expect(volume.safeParse({ action: "volume_to_elevation", name: "EG", elevation: 100, boundary: [{ x: 0, y: 0 }, { x: 1, y: 0 }] }).success).toBe(false);
    // Civil 3D's bounded volumes with a datum: no temporary flat surface is made.
    expect(read("Civil3D-MCP-Plugin", "SurfaceCommands.cs")).toContain("surface.GetBoundedVolumes(polygon, elevation)");
  });
});
