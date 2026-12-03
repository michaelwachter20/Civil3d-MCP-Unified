// Review fixes in the orchestrator (src/orchestration/, src/tools/civil3d_orchestrate.ts): a profile name is never a
// linking word ("from"), and every explicit route that targets a single-action alias tool builds arguments the alias
// accepts, both when routed from text and when called directly by toolName. Checked against the exposures'
// resolveAction and the action's inputSchema, so no plugin is needed.

import { describe, expect, it } from "vitest";
import { routeIntent } from "../src/orchestration/IntentRouter.js";
import { TOOL_CATALOG } from "../src/orchestration/ToolCatalog.js";
import { directToolArguments } from "../src/tools/civil3d_orchestrate.js";
import { MIGRATED_DOMAIN_DEFINITIONS } from "../src/tools/toolManifest.js";
import type { DomainToolDefinition } from "../src/tools/domainRuntime.js";

/** Resolves and validates `args` the way domainRuntime's executeExposure does, without executing. */
function validateForTool(toolName: string, args: Record<string, unknown>) {
  for (const definition of MIGRATED_DOMAIN_DEFINITIONS as DomainToolDefinition[]) {
    const exposure = definition.exposures.find((candidate) => candidate.toolName === toolName);
    if (!exposure) continue;
    const resolved = exposure.resolveAction(args);
    expect(exposure.supportedActions).toContain(resolved.action);
    const actionDefinition = definition.actions[resolved.action];
    expect(actionDefinition).toBeDefined();
    return actionDefinition.inputSchema.parse(resolved.args);
  }
  throw new Error(`No exposure named ${toolName}`);
}

describe("profile names from plain language", () => {
  it("doesn't take a linking word as the profile name", () => {
    const routed = routeIntent('create profile from surface "EG" for alignment Mainline');
    expect(routed.extractedParams.profileName).not.toBe("from");
    expect(routed.extractedParams.profileName).toBeUndefined();
    expect(routed.extractedParams.alignmentName).toBe("Mainline");
  });

  it("still reads a real name, including one that starts like a linking word", () => {
    expect(routeIntent("create profile EG_Main for alignment Mainline").extractedParams.profileName).toBe("EG_Main");
    expect(routeIntent("create profile In-Road on alignment Mainline").extractedParams.profileName).toBe("In-Road");
    expect(routeIntent("create layout profile called FG_Main on alignment Mainline").extractedParams.profileName).toBe("FG_Main");
  });
});

/** Parameters each alias route needs, made up. */
const ALIAS_ROUTE_PARAMS: Record<string, Record<string, unknown>> = {
  generate_detention_stage_storage: { surfaceName: "Basin A", bottomElevation: 100, topElevation: 106 },
  check_stopping_distance: { alignmentName: "Mainline", profileName: "FG", designSpeed: 50 },
  calculate_detention_basin_size: { inflow: 25, outflow: 8 },
  calculate_slope_geometry: { alignmentName: "Mainline" },
  export_pay_items: { outputPath: "C:\\Exports\\pay-items.csv" },
  estimate_material_cost: { payItems: [{ code: "101", description: "Excavation", unit: "CY", unitPrice: 12 }] },
  list_tool_capabilities: {},
};

describe("explicit routes to single-action alias tools", () => {
  for (const [intent, params] of Object.entries(ALIAS_ROUTE_PARAMS)) {
    const route = TOOL_CATALOG.find((entry) => entry.intent === intent);

    it(`${intent}: routed arguments are accepted by the alias`, () => {
      expect(route).toBeDefined();
      expect(() => validateForTool(route!.toolName, route!.buildToolArgs(params))).not.toThrow();
    });

    it(`${intent}: a direct toolName call sends arguments the alias accepts`, () => {
      const sent = directToolArguments({ toolName: route!.toolName, ...params } as never);
      expect(sent.action === undefined || typeof sent.action === "string").toBe(true);
      expect(() => validateForTool(route!.toolName, sent)).not.toThrow();
    });
  }

  it("keeps an action the alias really supports and the action of a canonical tool", () => {
    expect(directToolArguments({ toolName: "civil3d_sight_distance_calculate", designSpeed: 50 }).action).toBe("calculate");
    expect(directToolArguments({ toolName: "civil3d_surface", toolAction: "get", name: "EG" }).action).toBe("get");
  });
});
