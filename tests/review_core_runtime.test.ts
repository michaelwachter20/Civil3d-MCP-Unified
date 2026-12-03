// Review fix in src/tools/domainRuntime.ts: an argument an alias's resolveAction drops (a misnamed optional argument)
// is named in `ignoredArguments` like one the action's schema drops, instead of vanishing silently. Uses a made-up
// read-only domain whose action answers without the plugin.

import { describe, expect, it } from "vitest";
import { z } from "zod";
import { captureDomainToolHandlers, droppedByExposure, type DomainToolDefinition } from "../src/tools/domainRuntime.js";
import { getToolHandler } from "../src/tools/toolHandlerRegistry.js";

const DEFINITION: DomainToolDefinition = {
  domain: "docs",
  actions: {
    review_echo: {
      action: "review_echo",
      inputSchema: z.object({ action: z.literal("review_echo"), name: z.string(), limit: z.number().optional() }),
      execute: async (args) => ({ echoed: args }),
      capabilities: ["query"],
      requiresActiveDrawing: false,
      safeForRetry: true,
    },
  },
  exposures: [
    {
      toolName: "review_core_echo",
      displayName: "Review Echo",
      description: "Echoes its arguments (test only).",
      inputShape: { action: z.literal("review_echo"), name: z.string(), limit: z.number().optional() },
      supportedActions: ["review_echo"],
      resolveAction: (rawArgs) => ({ action: "review_echo", args: rawArgs }),
    },
    {
      // An alias that builds the action's arguments itself and so drops anything it doesn't know.
      toolName: "review_core_echo_alias",
      displayName: "Review Echo Alias",
      description: "Echoes a name (test only).",
      inputShape: { objectName: z.string(), limit: z.number().optional() },
      supportedActions: ["review_echo"],
      resolveAction: (rawArgs) => ({
        action: "review_echo",
        args: { action: "review_echo", name: rawArgs.objectName, limit: rawArgs.limit },
      }),
    },
  ],
};

captureDomainToolHandlers(DEFINITION);

/** Calls a captured handler and returns the parsed JSON text answer. */
async function call(toolName: string, args: Record<string, unknown>) {
  const result = await getToolHandler(toolName)!(args) as { content: Array<{ type: string; text: string }>; isError?: boolean };
  expect(result.isError).not.toBe(true);
  return JSON.parse(result.content[0].text) as { ignoredArguments?: { names: string[] } };
}

describe("ignored arguments on an alias", () => {
  it("names a misnamed optional argument the alias dropped", async () => {
    const answer = await call("review_core_echo_alias", { objectName: "EG", maxCount: 5 });
    expect(answer.ignoredArguments?.names).toEqual(["maxCount"]);
  });

  it("doesn't name arguments the alias renamed or passed on, nor approvalToken / idempotencyKey", async () => {
    const answer = await call("review_core_echo_alias", { objectName: "EG", limit: 5, idempotencyKey: "k-1" });
    expect(answer.ignoredArguments).toBeUndefined();
  });

  it("still names an argument the action's schema dropped on the canonical tool, once", async () => {
    const answer = await call("review_core_echo", { action: "review_echo", name: "EG", structureName: "MH-3" });
    expect(answer.ignoredArguments?.names).toEqual(["structureName"]);
  });

  it("doesn't name a key the exposure doesn't list when it still reached the action", () => {
    const exposure = DEFINITION.exposures[1];
    expect(droppedByExposure(exposure, { objectName: "EG", name: "EG" }, { action: "review_echo", name: "EG" })).toEqual([]);
    expect(droppedByExposure(exposure, { objectName: "EG", approvalToken: "t" }, { name: "EG" })).toEqual([]);
  });
});
