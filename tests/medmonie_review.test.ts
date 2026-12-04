// Guards the fixes from the review of medmonie/civil3d-mcp (PolyForm Noncommercial: ideas only, nothing copied), each
// checked on Civil 3D 2027.1.1 on 2026-12-04:
// - a read-only query (and a preview through a profile opened for read) changed a profile's grade points past the
//   rollback, so the script sandbox now refuses Civil 3D changes there (ScriptSymbolCheck.RefuseCivilChange);
// - a sheet viewport's scale was 1/scale whatever the units (1:500 on a metric sheet came out 1000 times too small);
// - "Don't allow" on the point window was asked again at once when the AI retried;
// - an older plugin than the server answered "not implemented yet" instead of "install the new plugin";
// - a viewport added to a never-opened layout became its paper-space viewport, and a scale set on a layout that isn't
//   the current tab was lost the next time it was opened.
// No Civil 3D: the version check and the error advice run here; the plugin changes are checked in its source.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { z } from "zod";
import { pluginVersionWarning } from "../src/tools/domains/pluginDomain.js";
import { adviseOnFailure } from "../src/tools/failureAdvice.js";
import { PLAN_PRODUCTION_DOMAIN_DEFINITION } from "../src/tools/domains/planProductionDomain.js";
import { SCRIPTING_DOMAIN_DEFINITION } from "../src/tools/domains/scriptingDomain.js";
import { APP_VERSION } from "../src/version.js";

const plugin = (file: string) => readFileSync(join(import.meta.dirname, "..", "Civil3D-MCP-Plugin", file), "utf8");

describe("Civil 3D changes that would get past the rollback", () => {
  it("are refused in a query on every Civil 3D type, and in a preview on sub-objects such as grade points", () => {
    const check = plugin("ScriptSymbolCheck.cs");
    expect(check).toContain("RefuseCivilChange(definition, typeName, symbol!, name, mode);");
    expect(check).toContain('if (mode == ScriptMode.Preview && IsDatabaseObject(type)) return;');
    for (const verb of ["\"Add\"", "\"Remove\"", "\"Set\"", "\"Insert\""]) expect(check).toContain(verb);
    expect(check).toContain("IPropertySymbol or IFieldSymbol => IsAssignedTo(name)");
    expect(plugin("ScriptEngine.cs")).toContain("ScriptSymbolCheck.Validate(compiled.Script.GetCompilation(), mode);");
  });

  it("are explained in the execute and query tools", () => {
    const description = (tool: string) => SCRIPTING_DOMAIN_DEFINITION.exposures.find((exposure) => exposure.toolName === tool)!.description;
    expect(description("civil3d_execute")).toMatch(/Open what you change for write.*grade points/);
    expect(description("civil3d_query")).toMatch(/Civil 3D calls or property assignments that change data are blocked/);
  });
});

describe("sheet viewport scale", () => {
  it("is read as people say it: 1\"=40' on an inch sheet of a feet drawing, a ratio otherwise", () => {
    const commands = plugin("PlanProductionCommands.cs");
    expect(commands).toContain('if (drawingUnits is "Feet" or "USSurveyFeet" && paperUnits == PlotPaperUnit.Inches)');
    expect(commands).toContain("return (drawing / paper / scale,");
    expect(commands).not.toContain("viewport.CustomScale = 1.0 / scale");
    expect(commands).toContain("Width = widthGiven ?? (millimetreSheet ? 200.0 : 8.0),");
  });

  it("is described on every sheet tool that takes it, and its meaning comes back", () => {
    const definition = PLAN_PRODUCTION_DOMAIN_DEFINITION;
    for (const exposure of definition.exposures) {
      const scale = (exposure.inputShape as Record<string, z.ZodTypeAny>).scale;
      if (scale) expect(scale.description, exposure.toolName).toMatch(/1:500/);
    }
    for (const action of ["sheet_view_create", "sheet_view_set_scale"]) {
      const args = definition.actions[action]?.inputSchema as z.ZodObject<z.ZodRawShape> | undefined;
      if (args) expect((args.shape.scale as z.ZodTypeAny).description, action).toMatch(/1" = 40'/);
    }
    const setScale = definition.actions.sheet_view_set_scale.responseSchema!;
    expect(setScale.parse({ handle: "1A", scale: 500, scaleMeans: "1:500", updated: true })).toMatchObject({ scaleMeans: "1:500" });
  });
});

describe("viewports on a layout that isn't the current tab", () => {
  it("set up a never-opened layout first, turn the new viewport on last, and change a scale with the layout open", () => {
    const commands = plugin("PlanProductionCommands.cs");
    expect(commands).toContain("EnsureLayoutInitialized(layout, layoutBlock);");
    expect(commands).toContain("layout.Initialize();");
    // Turned on after its scale and view are set, not right after it is appended.
    expect(commands.indexOf("var turnedOn = TurnViewportOn(viewport, layout.LayoutName);"))
      .toBeGreaterThan(commands.indexOf("TryApplyNamedViewToViewport(database, transaction, viewport, viewName!);"));
    expect(commands).toMatch(/WithLayoutCurrent\(layout\.LayoutName, \(\) =>\s*\{\s*viewport\.UpgradeOpen\(\);/);
  });
});

describe("the point window after a no", () => {
  it("refuses at once for a while instead of opening again", () => {
    const gate = plugin("PointCreationGate.cs");
    expect(gate).toContain("public const int DeclinedPauseSeconds = 30;");
    expect(gate).toMatch(/if \(sinceNo < TimeSpan\.FromSeconds\(DeclinedPauseSeconds\)\)/);
    expect(gate).toContain("_lastDeclinedUtc = DateTime.UtcNow;");
  });
});

describe("a plugin older or newer than the server", () => {
  it("is warned about in health, comparing major.minor.patch only", () => {
    expect(pluginVersionWarning("3.1.0.0", "3.1.0")).toBeUndefined();
    expect(pluginVersionWarning("3.1.0+abc", "3.1.0")).toBeUndefined();
    expect(pluginVersionWarning(undefined, "3.1.0")).toBeUndefined();
    expect(pluginVersionWarning("3.0.1.0", "3.1.0")).toMatch(/plugin in Civil 3D is 3\.0\.1 and this MCP server is 3\.1\.0\. Install the plugin/);
    expect(pluginVersionWarning("2.9.9.0", "3.0.0")).toMatch(/Install the plugin/);
    expect(pluginVersionWarning("3.2.0.0", "3.1.5")).toMatch(/Update the MCP server/);
  });

  it("turns the plugin's unknown-request answer into 'install the plugin that came with this server'", async () => {
    const advice = await adviseOnFailure("civil3d_pipe", "check_interference", {}, "CIVIL3D.METHOD_NOT_FOUND",
      "Plugin method 'checkPipeNetworkInterference' isn't in this plugin (version 3.0.1).");
    expect(advice.note).toContain(`This MCP server is ${APP_VERSION}`);
    expect(advice.note).toMatch(/Install the plugin that came with this server/);
    expect(plugin("CommandDispatcher.cs")).toContain("isn't in this plugin (version");
    expect(plugin("CommandDispatcher.cs")).not.toContain("is not implemented yet");
  });
});
