// Guards the fix and ideas from the reviews of DaniGhosy/civil3d-mcp and xuantinhnbs-rgb/civil3d-mcp (2026-12-10;
// ideas taken, nothing copied):
// - a pressure pipe's cover is read from MinimumCover / MaximumCover (Civil 3D 2027's names; it was always null);
// - build_pressure_network makes a network and all its pipes in one transaction (checked rows, nothing on failure);
// - deviation_check compares two surfaces on a grid over where both are (gridSpacing, inset, boundary);
// - civil3d_profile compare checks an as-built profile against the design, station by station.
// Plugin changes are checked in its source; the grid arithmetic is in the .NET harness (ScriptToolChecks).

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { PIPE_DOMAIN_DEFINITION } from "../src/tools/domains/pipeDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "../src/tools/domains/surfaceDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "../src/tools/domains/profileDomain.js";

const read = (...parts: string[]) => readFileSync(join(import.meta.dirname, "..", ...parts), "utf8");
const pipe = { startPoint: { x: 0, y: 0, z: 90 }, endPoint: { x: 100, y: 0, z: 89 }, partName: "8 inch PVC" };

describe("pressure pipe cover", () => {
  it("reads Civil 3D 2027's MinimumCover and MaximumCover", () => {
    const commands = read("Civil3D-MCP-Plugin", "PressureNetworkCommands.cs");
    expect(commands).toContain('["coverDepth"] = GetAnyDouble(pipe, "MinimumCover", "CoverDepth", "Cover", "MinCover"),');
    expect(commands).toContain('["maximumCover"] = GetAnyDouble(pipe, "MaximumCover"),');
  });
});

describe("build_pressure_network", () => {
  const action = PIPE_DOMAIN_DEFINITION.actions.build_pressure_network;

  it("is a create that needs approval and takes 1 to 500 pipes", () => {
    expect(action.capabilities).toContain("create");
    expect(action.safeForRetry).toBe(false);
    const schema = action.inputSchema;
    expect(schema.safeParse({ action: "build_pressure_network", name: "W-1", partsList: "PVC", pipes: [pipe] }).success).toBe(true);
    expect(schema.safeParse({ action: "build_pressure_network", name: "W-1", partsList: "PVC", pipes: [] }).success).toBe(false);
    expect(schema.safeParse({ action: "build_pressure_network", name: "W-1", partsList: "PVC", pipes: Array(501).fill(pipe) }).success).toBe(false);
  });

  it("checks every row before creating anything, and adds everything in one transaction", () => {
    const commands = read("Civil3D-MCP-Plugin", "PressureNetworkCommands.cs");
    const method = commands.slice(commands.indexOf("public static Task<object?> BuildPressureNetworkAsync"));
    expect(method.indexOf("startPoint and endPoint are the same")).toBeLessThan(method.indexOf("CivilExecution.WriteAsync"));
    expect(method).toContain("pipeId = AddPressurePipeToNetwork(network, transaction, part, start, end, diameter);");
    expect(method).toContain("Nothing was created.");
  });

  it("joins pipe ends that meet unless connectEnds is false (2026-12-11)", () => {
    const schema = action.inputSchema;
    expect(schema.safeParse({ action: "build_pressure_network", name: "W-1", partsList: "PVC", pipes: [pipe], connectEnds: false }).success).toBe(true);
    const commands = read("Civil3D-MCP-Plugin", "PressureNetworkCommands.cs");
    expect(commands).toContain('var connectEnds = PluginRuntime.GetOptionalBool(parameters, "connectEnds") ?? true;');
    expect(commands).toContain("if (connectEnds) JoinMeetingEnds(transaction, pipeIds, connections, notConnected);");
    // Port 0 is a pipe's start and 1 its end (checked live); three or more ends at one point are listed, not joined.
    expect(commands).toContain("pipeA.ConnectToPipe(a.Port, b.Pipe, b.Port);");
    expect(commands).toContain("pipe ends meet here: that needs a tee or cross fitting");
    expect(read("src", "tools", "domains", "pipeDomain.ts")).toContain("connectEnds: args.connectEnds ?? true,");
  });
});

describe("catchments use the typed API (2026-12-11)", () => {
  it("reaches groups, catchments and their properties without reflection", () => {
    const commands = read("Civil3D-MCP-Plugin", "CatchmentCommands.cs");
    expect(commands).not.toContain("Civil3DCompatibility.");
    expect(commands).toContain("foreach (ObjectId id in civilDoc.GetCatchmentGroups())");
    expect(commands).toContain("foreach (ObjectId id in group.GetAllCatchmentIds())");
    expect(commands).toContain("TrySet(() => catchment.ManningsCoefficient = value, () => catchment.ManningsCoefficient, value)");
  });

  it("reads and sets the curve number of the catchment's runoff method, never the obsolete one runoff ignores", () => {
    const commands = read("Civil3D-MCP-Plugin", "CatchmentCommands.cs");
    expect(commands).toContain("RunoffMethod.SoilConservationService => catchment.SCSRunoffData?.CompositeCurveNumber,");
    expect(commands).toContain("return TrySet(() => scs.CompositeCurveNumber = (int)value, () => scs.CompositeCurveNumber, value);");
    expect(commands).toContain("has no curve number (it uses the runoff coefficient)");
    expect(commands).not.toMatch(/catchment\.CurveNumber\b/);
  });
});

describe("deviation_check on a grid", () => {
  const schema = SURFACE_DOMAIN_DEFINITION.actions.deviation_check.inputSchema;

  it("takes gridSpacing with builtSurface instead of points", () => {
    expect(schema.safeParse({ action: "deviation_check", designSurface: "FG", builtSurface: "AB", gridSpacing: 5, tolerance: 0.1 }).success).toBe(true);
    expect(schema.safeParse({ action: "deviation_check", designSurface: "FG", builtSurface: "AB", tolerance: 0.1 }).success).toBe(false);
    expect(schema.safeParse({ action: "deviation_check", designSurface: "FG", pointGroup: "SHOTS", gridSpacing: 5, tolerance: 0.1 }).success).toBe(false);
  });

  it("leaves grid points off either surface out instead of reporting them missing", () => {
    const commands = read("Civil3D-MCP-Plugin", "SurfaceDeviationCommands.cs");
    expect(commands).toContain('grid["offSurface"] = samples.RemoveAll(sample => !sample.Deviation.HasValue);');
    expect(read("tests", "FileBoundaryHarness", "ScriptToolChecks.cs")).toContain("DeviationGridIsRight();");
  });
});

describe("civil3d_profile compare", () => {
  it("is a read with an interval and a tolerance", () => {
    const action = PROFILE_DOMAIN_DEFINITION.actions.compare;
    expect(action.capabilities).toContain("query");
    expect(action.safeForRetry).toBe(true);
    expect(action.inputSchema.safeParse({ action: "compare", alignmentName: "A", designProfile: "FG", asBuiltProfile: "AB", interval: 25, tolerance: 0.1 }).success).toBe(true);
    expect(action.inputSchema.safeParse({ action: "compare", alignmentName: "A", designProfile: "FG", asBuiltProfile: "AB", interval: 0, tolerance: 0.1 }).success).toBe(false);
    expect(read("Civil3D-MCP-Plugin", "ProfileCommands.cs")).toContain("var summary = DeviationMath.Summarize(samples, tolerance, Math.Clamp(worstCount, 0, 200));");
  });
});
