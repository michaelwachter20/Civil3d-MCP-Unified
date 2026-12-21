// Every tool definition a client sees must pass the checks Claude applies, or Claude Desktop drops the tool: the
// schema is read as JSON Schema 2020-12 (whatever "$schema" says; the MCP SDK labels every tool draft-07), its top
// level is a plain object, and tool names and property keys fit Claude's patterns. z.tuple broke the first rule (it
// produces draft-07 `"items": [...]` with `additionalItems`) and dropped civil3d_section, civil3d_parcel and three
// aliases (GitHub issue 5). Lists every tool in compact, all-aliases and search mode through a real in-memory MCP
// client. No plugin and no Civil 3D needed.

import { afterEach, describe, expect, it } from "vitest";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { registerTools } from "../src/tools/register.js";
import { getToolHandler } from "../src/tools/toolHandlerRegistry.js";

const TOOL_NAME = /^[a-zA-Z0-9_-]{1,64}$/;
const PROPERTY_KEY = /^[a-zA-Z0-9_.-]{1,64}$/;

/** Paths in a JSON schema that 2020-12 doesn't accept or Claude refuses. Values of enum/const/default are data. */
function schemaProblems(node: unknown, path: string, hits: string[] = []): string[] {
  if (Array.isArray(node)) {
    node.forEach((value, index) => schemaProblems(value, `${path}[${index}]`, hits));
    return hits;
  }
  if (!node || typeof node !== "object") return hits;
  const record = node as Record<string, unknown>;
  if (Array.isArray(record.items)) hits.push(`${path}.items is an array (draft-07 tuple)`);
  if ("additionalItems" in record) hits.push(`${path}.additionalItems (draft-07)`);
  if ("definitions" in record) hits.push(`${path}.definitions (draft-07; 2020-12 uses $defs)`);
  if ("dependencies" in record) hits.push(`${path}.dependencies (draft-07)`);
  if (typeof record.exclusiveMinimum === "boolean" || typeof record.exclusiveMaximum === "boolean") {
    hits.push(`${path}: boolean exclusiveMinimum/Maximum (draft-04)`);
  }
  if ("nullable" in record) hits.push(`${path}.nullable (OpenAPI, not JSON Schema)`);
  if (Array.isArray(record.enum) && record.enum.length === 0) hits.push(`${path}: empty enum`);
  const properties = record.properties as Record<string, unknown> | undefined;
  if (properties && typeof properties === "object") {
    for (const key of Object.keys(properties)) {
      if (!PROPERTY_KEY.test(key)) hits.push(`${path}: property key '${key}'`);
    }
  }
  for (const [key, value] of Object.entries(record)) {
    if (key === "enum" || key === "const" || key === "default" || key === "examples") continue;
    schemaProblems(value, `${path}.${key}`, hits);
  }
  return hits;
}

/** What Claude checks on one listed tool: its name, a plain-object top level, and the schema forms above. */
function toolProblems(tool: { name: string; inputSchema: unknown; outputSchema?: unknown }): string[] {
  const hits: string[] = [];
  if (!TOOL_NAME.test(tool.name)) hits.push(`${tool.name}: tool name`);
  for (const [label, schema] of [["inputSchema", tool.inputSchema], ["outputSchema", tool.outputSchema]] as const) {
    if (schema === undefined) continue;
    const top = schema as Record<string, unknown>;
    if (top.type !== "object") hits.push(`${tool.name}.${label}: top-level type ${JSON.stringify(top.type)}`);
    for (const key of ["anyOf", "oneOf", "allOf", "not", "enum", "if"]) {
      if (key in top) hits.push(`${tool.name}.${label}: top-level ${key}`);
    }
    schemaProblems(schema, `${tool.name}.${label}`, hits);
  }
  return hits;
}

/** Lists the tools a real MCP client gets with the given environment. */
async function listToolsWith(env: Record<string, string>) {
  Object.assign(process.env, env);
  const server = new McpServer({ name: "schema-2020-12", version: "test" });
  const client = new Client({ name: "schema-client", version: "test" });
  await registerTools(server);
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  try {
    await server.connect(serverTransport);
    await client.connect(clientTransport);
    return (await client.listTools()).tools;
  } finally {
    await client.close();
    await server.close();
  }
}

const saved = { aliases: process.env.CIVIL3D_ENABLE_TOOL_ALIASES, mode: process.env.CIVIL3D_TOOL_MODE };
afterEach(() => {
  if (saved.aliases === undefined) delete process.env.CIVIL3D_ENABLE_TOOL_ALIASES;
  else process.env.CIVIL3D_ENABLE_TOOL_ALIASES = saved.aliases;
  if (saved.mode === undefined) delete process.env.CIVIL3D_TOOL_MODE;
  else process.env.CIVIL3D_TOOL_MODE = saved.mode;
});

describe("tool definitions pass Claude's schema checks", () => {
  it("in compact mode", async () => {
    const tools = await listToolsWith({ CIVIL3D_ENABLE_TOOL_ALIASES: "false", CIVIL3D_TOOL_MODE: "full" });
    expect(tools.length).toBeGreaterThan(40);
    expect(tools.flatMap(toolProblems)).toEqual([]);
  });

  it("with every alias listed", async () => {
    const tools = await listToolsWith({ CIVIL3D_ENABLE_TOOL_ALIASES: "true", CIVIL3D_TOOL_MODE: "full" });
    expect(tools.length).toBeGreaterThan(200);
    expect(tools.flatMap(toolProblems)).toEqual([]);
    for (const name of ["civil3d_section", "civil3d_section_view_create", "civil3d_section_view_group_create", "civil3d_parcel", "civil3d_parcel_create"]) {
      expect(tools.map((tool) => tool.name)).toContain(name);
    }
  });

  it("in search mode", async () => {
    const tools = await listToolsWith({ CIVIL3D_ENABLE_TOOL_ALIASES: "false", CIVIL3D_TOOL_MODE: "search" });
    expect(tools.map((tool) => tool.name)).toContain("civil3d_tools");
    expect(tools.flatMap(toolProblems)).toEqual([]);
  });

  it("catches the tuple form that caused issue 5", () => {
    const tuple = { type: "object", properties: { p: { type: "array", items: [{ type: "number" }, { type: "number" }], additionalItems: false } } };
    expect(toolProblems({ name: "t", inputSchema: tuple })).toHaveLength(2);
  });

  it("keeps [x, y] points as exactly two numbers", async () => {
    process.env.CIVIL3D_ENABLE_TOOL_ALIASES = "true";
    process.env.CIVIL3D_TOOL_MODE = "full";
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
