// Guards the server instructions' length (src/serverInstructions.ts): Claude Code keeps only the first 4,096
// characters of a server's instructions, and ours were 5,060 before the user's preferences and 13,000 with them, so the
// REFERENCE ONLY and keep-it-general rules, the preferences, practices and skill list never reached the AI (seen
// 2026-12-04, from the review of bimwright/dwg-mcp). The core rules stay in the instructions; the user's own know-how
// comes with the working_safely_in_civil3d skill (knowledgeBriefing.ts). No Civil 3D.

import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MAX_INSTRUCTIONS_CHARS, SERVER_INSTRUCTIONS, buildServerInstructions } from "../src/serverInstructions.js";

afterEach(() => vi.unstubAllEnvs());

describe("server instructions", () => {
  it("stay below Claude Code's 4,096-character cut, in both tool modes", () => {
    expect(MAX_INSTRUCTIONS_CHARS).toBeLessThan(4_096);
    vi.stubEnv("CIVIL3D_TOOL_MODE", "");
    expect(buildServerInstructions().length).toBeLessThanOrEqual(MAX_INSTRUCTIONS_CHARS);
    vi.stubEnv("CIVIL3D_TOOL_MODE", "search");
    expect(buildServerInstructions().length).toBeLessThanOrEqual(MAX_INSTRUCTIONS_CHARS);
  });

  it("keep the rules that were cut off, and send the AI to the safety skill first", () => {
    expect(SERVER_INSTRUCTIONS.split("\n")[1]).toMatch(/^FIRST in every chat, read the skill 'working_safely_in_civil3d'/);
    expect(SERVER_INSTRUCTIONS).toMatch(/REFERENCE ONLY/);
    expect(SERVER_INSTRUCTIONS).toMatch(/Keep lessons, skills, scripts and practices GENERAL/);
    expect(SERVER_INSTRUCTIONS).toMatch(/civil3d_practices/);
  });

  it("leave the user's preferences, practices and skills to the safety skill's answer", () => {
    const domain = readFileSync(join(import.meta.dirname, "..", "src", "tools", "domains", "scriptingDomain.ts"), "utf8");
    expect(domain).toContain("const briefing = skill.name === BRIEFING_SKILL ? knowledgeBriefing() : \"\";");
    expect(domain).toContain("forThisUser: briefing");
  });
});