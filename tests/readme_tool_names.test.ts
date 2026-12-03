// Keeps the README's tool reference honest (idea from Jjo37/new-acad's doc-claims check, written for this repo): every
// tool a README table row names must be in docs/tools.generated.md, the list generated from the manifest, and every
// "(N tools)" section heading must count its own table. Twelve rows once named tools that didn't exist (grading
// aliases, civil3d_pipe_network_hgl for civil3d_pipe_network_hgl_calculate). Text only; no Civil 3D.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const ROOT = join(import.meta.dirname, "..");
const readme = readFileSync(join(ROOT, "README.md"), "utf8").replace(/\r\n/g, "\n");
const generated = readFileSync(join(ROOT, "docs", "tools.generated.md"), "utf8");

describe("README tool reference", () => {
  it("names only tools that exist", () => {
    const known = new Set([...generated.matchAll(/\| `([a-z0-9_]+)` \|/g)].map((match) => match[1]));
    const named = [...readme.matchAll(/^\| `([a-z0-9_]+)` \|/gm)].map((match) => match[1]);
    expect(known.size).toBeGreaterThan(150);
    expect(named.length).toBeGreaterThan(100);
    expect(named.filter((name) => !known.has(name))).toEqual([]);
  });

  it("counts each section's table in its heading", () => {
    const wrong: string[] = [];
    for (const section of readme.matchAll(/<summary><strong>(.+?) \((\d+) tools?\)<\/strong><\/summary>([\s\S]*?)<\/details>/g)) {
      const rows = [...section[3].matchAll(/^\| `[a-z0-9_]+` \|/gm)].length;
      if (rows !== Number(section[2])) wrong.push(`${section[1]}: heading ${section[2]}, table ${rows}`);
    }

    expect(wrong).toEqual([]);
  });
});
