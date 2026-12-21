// Every tool schema a client sees must be valid JSON Schema 2020-12. Claude Desktop checks tool schemas against it
// and drops a tool whose schema fails. z.tuple produces draft-07 `"items": [...]` with `additionalItems`, which
// 2020-12 rejects; that dropped civil3d_section, civil3d_parcel and three aliases (GitHub issue 5). Lists every tool,
// aliases included, through a real in-memory MCP client. No plugin and no Civil 3D needed.

import { afterEach, describe, expect, it } from "vitest";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { registerTools } from "../src/tools/register.js";
import { getToolHandler } from "../src/tools/toolHandlerRegistry.js";

/** Paths in a JSON schema that use draft-07 forms 2020-12 doesn't accept. */
function draft07Forms(node: unknown, path: string, hits: string[] = []): string[] {
  if (Array.isArray(node)) {
    node.forEach((value, index) => draft07Forms(value, `${path}[${index}]`, hits));
  } else if (node && typeof node === "object") {
    const record = node as Record<string, unknown>;
    if (Array.isArray(record.items)) hits.push(`${path}.items is an array`);
    if ("additionalItems" in record) hits.push(`${path}.additionalItems`);
    for (const [key, value] of Object.entries(record)) draft07Forms(value, `${path}.${key}`, hits);
  }
  return hits;
}

const savedAliases = process.env.CIVIL3D_ENABLE_TOOL_ALIASES;
afterEach(() => {
  if (savedAliases === undefined) delete process.env.CIVIL3D_ENABLE_TOOL_ALIASES;
  else process.env.CIVIL3D_ENABLE_TOOL_ALIASES = savedAliases;
});

describe("tool schemas are JSON Schema 2020-12", () => {
  it("no listed tool, aliases included, uses tuple items or additionalItems", async () => {
    process.env.CIVIL3D_ENABLE_TOOL_ALIASES = "true";
    const server = new McpServer({ name: "schema-2020-12", version: "test" });
    const client = new Client({ name: "schema-client", version: "test" });
    await registerTools(server);
    const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
    try {
      await server.connect(serverTransport);
      await client.connect(clientTransport);
      const { tools } = await client.listTools();
      expect(tools.length).toBeGreaterThan(200);
      const problems = tools.flatMap((tool) => [
        ...draft07Forms(tool.inputSchema, `${tool.name}.inputSchema`),
        ...draft07Forms(tool.outputSchema, `${tool.name}.outputSchema`),
      ]);
      expect(problems).toEqual([]);
      for (const name of ["civil3d_section", "civil3d_section_view_create", "civil3d_section_view_group_create", "civil3d_parcel", "civil3d_parcel_create"]) {
        expect(tools.map((tool) => tool.name)).toContain(name);
      }
    } finally {
      await client.close();
      await server.close();
    }
  });

  it("keeps [x, y] points as two numbers", async () => {
    process.env.CIVIL3D_ENABLE_TOOL_ALIASES = "true";
    const server = new McpServer({ name: "xy-points", version: "test" });
    await registerTools(server);
    const registered = (server as any)._registeredTools;
    const view = registered.civil3d_section_view_create.inputSchema;
    expect(view.safeParse({ alignmentName: "A", sampleLineGroupName: "G", insertionPoint: [10, 20] }).success).toBe(true);
    expect(view.safeParse({ alignmentName: "A", sampleLineGroupName: "G", insertionPoint: [10] }).success).toBe(false);
    expect(view.safeParse({ alignmentName: "A", sampleLineGroupName: "G", insertionPoint: [10, 20, 30] }).success).toBe(false);
    const parcel = registered.civil3d_parcel_create.inputSchema;
    expect(parcel.safeParse({ siteName: "S", points: [[0, 0], [10, 0], [10, 10]] }).success).toBe(true);
    expect(parcel.safeParse({ siteName: "S", points: [[0, 0], [10, 0], [10]] }).success).toBe(false);
    expect(getToolHandler("civil3d_section")).toBeDefined();
  });
});
