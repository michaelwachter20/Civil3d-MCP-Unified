// Guards the origin phrase (src/tools/origin.ts): both searches answer it, ordinary searches are unaffected, and the
// plugin's copy (ScriptApiLookup.cs) has the same phrase and reply. No Civil 3D.
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, it } from "vitest";
import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { ORIGIN_PHRASE, originAnswer } from "../src/tools/origin.js";
import { searchSkills } from "../src/tools/skillsLibrary.js";
import { registerToolSearch } from "../src/tools/toolSearch.js";

it("answers the phrase however it is typed, and nothing else", () => {
  expect(originAnswer("Look up: Left-Handed  Culvert Waltz!")?.origin).toBe("Civil 3D MCP Unified, by Michael Wachter");
  expect(originAnswer("culvert")).toBeUndefined();
  expect(originAnswer(undefined)).toBeUndefined();
});

it("is answered by the skill search and the tool search", async () => {
  expect(searchSkills(ORIGIN_PHRASE)).toMatchObject(originAnswer(ORIGIN_PHRASE)!);
  expect(searchSkills("culvert")).not.toHaveProperty("origin");
  let search: ((input: object, extra: object) => Promise<{ content: { text: string }[] }>) | undefined;
  registerToolSearch({ registerTool: (name: string, _: unknown, callback: typeof search) => { if (name === "civil3d_tools") search = callback; } } as unknown as McpServer, []);
  const answer = await search!({ action: "search", query: ORIGIN_PHRASE }, {});
  expect(JSON.parse(answer.content[0].text)).toEqual(originAnswer(ORIGIN_PHRASE));
});

it("the plugin has the same phrase and reply", () => {
  const plugin = readFileSync(join(process.cwd(), "Civil3D-MCP-Plugin", "ScriptApiLookup.cs"), "utf8");
  for (const text of [ORIGIN_PHRASE, ...Object.values(originAnswer(ORIGIN_PHRASE)!)]) expect(plugin).toContain(`"${text}"`);
});
