// Guards the 2026-12-03 review fix in domainRuntime.ts buildExposureOutputSchema: an answer over the inline budget comes
// back shortened ({ truncated: true, ... }, largeAnswer.ts), and a tool whose response schema has required fields must
// still accept that shape, or the client gets a protocol error after the action has run.

import { describe, expect, it } from "vitest";
import { z } from "zod";
import { buildExposureOutputSchema, type DomainToolDefinition } from "../src/tools/domainRuntime.js";

const strict: DomainToolDefinition = {
  domain: "drawing",
  actions: {
    list: {
      action: "list",
      inputSchema: z.object({ action: z.literal("list") }),
      responseSchema: z.object({ names: z.array(z.string()), count: z.number() }),
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: [],
      execute: async () => ({ names: [], count: 0 }),
    },
  },
  exposures: [{
    toolName: "civil3d_example_list",
    displayName: "Example",
    description: "A tool with a strict answer.",
    inputShape: {},
    supportedActions: ["list"],
    resolveAction: () => ({ action: "list", args: { action: "list" } }),
  }],
} as unknown as DomainToolDefinition;

describe("output schema of a tool with a strict answer", () => {
  const schema = buildExposureOutputSchema(strict, strict.exposures[0]);

  it("accepts the normal answer", () => {
    expect(schema.safeParse({ action: "list", result: { names: ["EG"], count: 1 } }).success).toBe(true);
  });

  it("accepts a shortened answer instead of failing after the action ran", () => {
    const shortened = { truncated: true, answerBytes: 900000, cutLists: [{ path: "names", kept: 10, total: 5000 }], note: "cut", answer: {} };
    expect(schema.safeParse({ action: "list", result: shortened }).success).toBe(true);
  });

  it("still refuses an answer that is neither", () => {
    expect(schema.safeParse({ action: "list", result: { names: "EG" } }).success).toBe(false);
  });
});
