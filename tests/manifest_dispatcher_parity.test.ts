// Repo-boundary test (CLAUDE.md rule 5): every pluginMethods name declared in the TypeScript manifest must have a case in
// Civil3D-MCP-Plugin/CommandDispatcher.cs. Reads the .cs file as text; no Civil 3D.

import { readdirSync, readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { GENERATED_TOOL_CATALOG_ENTRIES } from "../src/tools/toolManifest.js";

describe("manifest/dispatcher parity", () => {
  it("maps every manifest plugin method in the native dispatcher", () => {
    const dispatcher = readFileSync(new URL("../Civil3D-MCP-Plugin/CommandDispatcher.cs", import.meta.url), "utf8");
    const dispatched = new Set([...dispatcher.matchAll(/^\s*"([^"]+)"\s*=>/gm)].map((match) => match[1]));
    const declared = new Set(GENERATED_TOOL_CATALOG_ENTRIES.flatMap((entry) => entry.pluginMethods ?? []));
    const missing = [...declared].filter((method) => !dispatched.has(method)).sort();

    expect(dispatched.size).toBeGreaterThan(200);
    expect(missing).toEqual([]);
  });

  it("no async plugin method answers with a Task instead of its result (civil3d_job start did, 3.4.4 to 3.4.7)", () => {
    const folder = new URL("../Civil3D-MCP-Plugin/", import.meta.url);
    const wrapped: string[] = [];
    for (const file of readdirSync(folder).filter((name) => name.endsWith(".cs"))) {
      let inAsync = false;
      readFileSync(new URL(file, folder), "utf8").split(/\r?\n/).forEach((line, index) => {
        if (/^ {2}(public|private|internal|protected)\b.*\(/.test(line)) inAsync = /\basync Task<object\??>/.test(line);
        // Four spaces: the method's own return. Deeper ones are mostly in a lambda that has to give a Task.
        if (inAsync && /^ {4}return (Task\.FromResult|CivilExecution\.\w+Async)\b/.test(line)) wrapped.push(`${file}:${index + 1}`);
      });
    }

    expect(wrapped).toEqual([]);
  });
});
