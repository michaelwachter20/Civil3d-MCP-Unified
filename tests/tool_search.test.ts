// Guards search mode (src/tools/toolSearch.ts, CIVIL3D_TOOL_MODE=search): only the everyday tools are listed, and
// civil3d_tools / civil3d_tools_call find and run the rest through the same handlers, never letting the read-only
// path run an action that can change the drawing. Uses a fake McpServer that records the registered tools; no Civil 3D.

import { afterEach, describe, expect, it, vi } from "vitest";
import { z } from "zod";
import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { registerToolSearch, SEARCH_MODE_CORE_TOOLS, toolMode } from "../src/tools/toolSearch.js";
import { captureToolHandler } from "../src/tools/toolHandlerRegistry.js";
import { registerManifestTools } from "../src/tools/toolManifest.js";
import type { DomainToolDefinition } from "../src/tools/domainRuntime.js";

type Callback = (input: Record<string, unknown>, extra?: unknown) => Promise<{ content: { text: string }[]; isError?: boolean }>;

function fakeServer() {
  const tools = new Map<string, { config: { annotations?: Record<string, unknown> }; callback: Callback }>();
  const server = {
    registerTool: (name: string, config: { annotations?: Record<string, unknown> }, callback: Callback) => tools.set(name, { config, callback }),
    registerResource: () => undefined,
    registerPrompt: () => undefined,
    resource: () => undefined,
  } as unknown as McpServer;
  return { server, tools };
}

const definition: DomainToolDefinition = {
  domain: "pipe",
  actions: {
    list_networks: {
      action: "list_networks", inputSchema: z.object({ action: z.literal("list_networks") }), capabilities: ["query"],
      requiresActiveDrawing: true, safeForRetry: true, execute: async () => ({ networks: ["Storm"] }),
    },
    resize: {
      action: "resize", inputSchema: z.object({ action: z.literal("resize") }), capabilities: ["edit"],
      requiresActiveDrawing: true, safeForRetry: false, execute: async () => ({ resized: true }),
    },
  },
  exposures: [{
    toolName: "test_pipe_tool", displayName: "Test pipes", description: "Pipe network tools: list networks and resize pipes. Second sentence.",
    inputShape: { action: z.enum(["list_networks", "resize"]) }, supportedActions: ["list_networks", "resize"],
    resolveAction: (raw) => ({ action: String(raw.action), args: raw }),
  }],
};

afterEach(() => vi.unstubAllEnvs());

describe("search mode", () => {
  it("is off unless CIVIL3D_TOOL_MODE=search", () => {
    vi.stubEnv("CIVIL3D_TOOL_MODE", "");
    expect(toolMode()).toBe("full");
    vi.stubEnv("CIVIL3D_TOOL_MODE", "Search");
    expect(toolMode()).toBe("search");
  });

  it("lists only the core tools and hands the rest to civil3d_tools", () => {
    vi.stubEnv("CIVIL3D_TOOL_MODE", "search");
    const { server, tools } = fakeServer();
    const core: Parameters<typeof registerToolSearch>[1] = [];
    const hidden = registerManifestTools(server, core);
    expect([...tools.keys()].every((name) => SEARCH_MODE_CORE_TOOLS.has(name))).toBe(true);
    expect(core.map((entry) => entry.exposure.toolName)).toContain("civil3d_drawing");
    expect(core.map((entry) => entry.exposure.toolName)).not.toContain("civil3d_pipe");
    expect(hidden.map((entry) => entry.exposure.toolName)).toContain("civil3d_pipe");
    expect(hidden.map((entry) => entry.exposure.toolName)).not.toContain("civil3d_execute");
  });

  it("finds tools by everyday words, describes their inputs, and keeps the read path read-only", async () => {
    const { server, tools } = fakeServer();
    const runs: string[] = [];
    captureToolHandler("test_pipe_tool", async (args) => {
      runs.push(String(args.action));
      return { content: [{ type: "text", text: `ran ${String(args.action)}` }] };
    });
    registerToolSearch(server, [{ exposure: definition.exposures[0], definition }]);
    const search = tools.get("civil3d_tools")!;
    const call = tools.get("civil3d_tools_call")!;
    expect(search.config.annotations).toMatchObject({ readOnlyHint: true });
    expect(call.config.annotations).toMatchObject({ destructiveHint: true });

    const found = JSON.parse((await search.callback({ action: "search", query: "storm sewer" })).content[0].text);
    expect(found.tools[0]).toMatchObject({ name: "test_pipe_tool", readOnlyActions: ["list_networks"] });
    expect(found.tools[0].summary).toBe("Pipe network tools: list networks and resize pipes.");

    const described = JSON.parse((await search.callback({ action: "describe", name: "test_pipe_tool" })).content[0].text);
    expect(described.inputSchema.properties).toHaveProperty("action");
    expect(described.inputSchema.properties).toHaveProperty("approvalToken");

    expect((await search.callback({ action: "read", name: "test_pipe_tool", arguments: { action: "list_networks" } })).content[0].text).toBe("ran list_networks");
    const refused = await search.callback({ action: "read", name: "test_pipe_tool", arguments: { action: "resize" } });
    expect(refused.isError).toBe(true);
    expect(refused.content[0].text).toMatch(/civil3d_tools_call/);
    expect(runs).toEqual(["list_networks"]);

    expect((await call.callback({ name: "test_pipe_tool", arguments: { action: "resize" } })).content[0].text).toBe("ran resize");
    expect((await call.callback({ name: "nope" })).isError).toBe(true);
  });

  it("runs and describes the listed core tools too, without searching them (civil3d_tools_call had no civil3d_drawing)", async () => {
    const { server, tools } = fakeServer();
    const coreExposure = { ...definition.exposures[0], toolName: "test_core_tool", description: "Core drawing tool. Storm sewer words." };
    captureToolHandler("test_core_tool", async (args) => ({ content: [{ type: "text", text: `core ${String(args.action)}` }] }));
    registerToolSearch(server, [], [{ exposure: coreExposure, definition }]);
    const search = tools.get("civil3d_tools")!;
    const call = tools.get("civil3d_tools_call")!;
    expect((await call.callback({ name: "mcp__civil3d-mcp__test_core_tool", arguments: { action: "resize" } })).content[0].text).toBe("core resize");
    expect((await search.callback({ action: "read", name: "test_core_tool", arguments: { action: "list_networks" } })).content[0].text).toBe("core list_networks");
    expect((await search.callback({ action: "describe", name: "test_core_tool" })).isError).toBeFalsy();
    const found = JSON.parse((await search.callback({ action: "search", query: "storm sewer" })).content[0].text);
    expect(found.tools.map((tool: { name: string }) => tool.name)).not.toContain("test_core_tool");
  });
});
