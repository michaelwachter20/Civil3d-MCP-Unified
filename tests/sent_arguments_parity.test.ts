// Guards against arguments that are accepted, sent to the plugin and then never read there: the call looks like it
// worked while the option did nothing (an offset alignment's labelSet, the earthwork summary's stationInterval, the
// sight-distance standard were found this way, idea from Jjo37/new-acad's description check, written for this repo).
// Reads the TypeScript domains and the plugin's C# as text; no Civil 3D. For each sendCommand("method", { ... }) with
// a literal object, every key must be read by the plugin method's handler, or by a method the handler passes its
// `parameters` to, or be listed in IGNORED_ON_PURPOSE with the reason.

import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const ROOT = join(import.meta.dirname, "..");
const PLUGIN = join(ROOT, "Civil3D-MCP-Plugin");
const DOMAINS = join(ROOT, "src", "tools", "domains");

/**
 * Keys a handler doesn't read, on purpose: "method.key" -> why. Keep this short; prefer reading the key, refusing
 * it, or not sending it.
 */
const IGNORED_ON_PURPOSE: Record<string, string> = {
  // Civil 3D's API can't do these, so the handler refuses with CIVIL3D.API_ERROR after reading only what it names.
  "createGradingGroup.*": "grading groups are out of the API's reach (GradingCommands.OutOfReach)",
  "getGradingGroup.*": "grading groups are out of the API's reach",
  "deleteGradingGroup.*": "grading groups are out of the API's reach",
  "getGradingGroupVolume.*": "grading groups are out of the API's reach",
  "createSurfaceFromGradingGroup.*": "grading groups are out of the API's reach",
  "listGradings.*": "gradings are out of the API's reach",
  "getGrading.*": "gradings are out of the API's reach",
  "createGrading.*": "gradings are out of the API's reach",
  "deleteGrading.*": "gradings are out of the API's reach",
  "featureLineToGradingWorkflow.*": "gradings are out of the API's reach",
  "adjustParcelLotLine.*": "no API slides a lot line",
  "adjustSurveyNetwork.*": "no API runs a survey network adjustment",
  "importSurveyLandXml.*": "the survey interface has no LandXML import",
  "setSheetTitleBlock.*": "a sheet has no title block setting",
  "createPlanProfileSheet.*": "no documented plan/profile sheet factory",
  "updatePlanProfileSheetAlignment.*": "a view frame's alignment is read-only",
  // Read by name through a table, which a text scan can't follow.
  "setSuperelevationStation.leftLaneSlope": "read through the slopes table (SuperelevationCommands)",
  "setSuperelevationStation.rightLaneSlope": "read through the slopes table",
  "setSuperelevationStation.leftShoulderSlope": "read through the slopes table",
  "setSuperelevationStation.rightShoulderSlope": "read through the slopes table",
};

/** True when `method.key` is listed, by itself or by the method's "*". */
function ignoredOnPurpose(method: string, key: string): boolean {
  return `${method}.${key}` in IGNORED_ON_PURPOSE || `${method}.*` in IGNORED_ON_PURPOSE;
}

/** The text from the brace at `open` to its matching close (strings and comments are not special-cased). */
function balanced(text: string, open: number): string {
  let depth = 0;
  for (let index = open; index < text.length; index++) {
    const char = text[index];
    if (char === "{") depth++;
    else if (char === "}") {
      depth--;
      if (depth === 0) return text.slice(open, index + 1);
    }
  }
  return text.slice(open);
}

/** The top-level keys of an object literal's source ("{ a: 1, b, ...c }" -> a, b; a spread makes it open). */
function objectKeys(literal: string): { keys: string[]; open: boolean } {
  const keys: string[] = [];
  let depth = 0;
  let open = false;
  let token = "";
  const body = literal.slice(1, -1);
  const flush = (end: string) => {
    const trimmed = token.trim();
    if (trimmed.startsWith("...")) open = true;
    else if (end === ":" && /^["']?\w+["']?$/.test(trimmed)) keys.push(trimmed.replace(/["']/g, ""));
    else if (end === "," && /^\w+$/.test(trimmed)) keys.push(trimmed);
    token = "";
  };
  let afterColon = false;
  for (const char of body) {
    if ("{[(".includes(char)) depth++;
    if ("}])".includes(char)) depth--;
    if (depth === 0 && char === ":" && !afterColon) { flush(":"); afterColon = true; continue; }
    if (depth === 0 && char === ",") { if (!afterColon) flush(","); token = ""; afterColon = false; continue; }
    if (!afterColon) token += char;
  }
  if (!afterColon) flush(",");
  return { keys, open };
}

/** Every literal sendCommand("method", {...}) in the domains: method, keys, file. */
function sentArguments() {
  const calls: Array<{ method: string; keys: string[]; file: string }> = [];
  for (const file of readdirSync(DOMAINS).filter((name) => name.endsWith(".ts"))) {
    const text = readFileSync(join(DOMAINS, file), "utf8");
    for (const match of text.matchAll(/sendCommand\(\s*"(\w+)"\s*,\s*\{/g)) {
      const open = match.index! + match[0].length - 1;
      const { keys, open: isOpen } = objectKeys(balanced(text, open));
      if (!isOpen) calls.push({ method: match[1], keys, file });
    }
  }
  return calls;
}

const pluginSources = readdirSync(PLUGIN).filter((name) => name.endsWith(".cs")).map((name) => readFileSync(join(PLUGIN, name), "utf8"));
const allPlugin = pluginSources.join("\n");

/** The body of every C# method named `name` that takes a JsonObject (or object) parameters argument. */
function methodBodies(name: string): string[] {
  const bodies: string[] = [];
  const pattern = new RegExp(`\\b${name}\\s*(?:<[^>]*>)?\\(([^)]*)\\)\\s*(?:where[^{]*)?\\{`, "g");
  for (const match of allPlugin.matchAll(pattern)) {
    if (!/JsonObject|JsonNode|parameters/.test(match[1])) continue;
    bodies.push(balanced(allPlugin, match.index! + match[0].length - 1));
  }
  return bodies;
}

/** Every key the handler of `method` reads, following methods it passes `parameters` to (three levels). */
function readKeys(method: string): Set<string> | null {
  const dispatcher = readFileSync(join(PLUGIN, "CommandDispatcher.cs"), "utf8");
  const route = new RegExp(`"${method}"\\s*=>\\s*(?:\\w+\\.)?(\\w+)\\(`).exec(dispatcher);
  if (!route) return null;
  const keys = new Set<string>();
  const seen = new Set<string>();
  const visit = (name: string, depth: number) => {
    if (seen.has(name) || depth > 3) return;
    seen.add(name);
    for (const body of methodBodies(name)) {
      for (const read of body.matchAll(/\(\s*parameters\s*,\s*"(\w+)"/g)) keys.add(read[1]);
      for (const read of body.matchAll(/parameters\??\[\s*"(\w+)"\s*\]/g)) keys.add(read[1]);
      for (const call of body.matchAll(/\b(\w+)\s*\((?:[^()]|\([^()]*\))*?\bparameters\b/g)) visit(call[1], depth + 1);
    }
  };
  visit(route[1], 0);
  return keys;
}

describe("arguments sent to the plugin are read there", () => {
  it("every literal key reaches a read in the handler, or is listed with a reason", () => {
    const unread: string[] = [];
    for (const call of sentArguments()) {
      const read = readKeys(call.method);
      if (read === null) continue; // An unknown method is manifest_dispatcher_parity's job.
      for (const key of call.keys) {
        if (!read.has(key) && !ignoredOnPurpose(call.method, key)) {
          unread.push(`${call.method}.${key} (${call.file})`);
        }
      }
    }

    expect([...new Set(unread)].sort()).toEqual([]);
  });

  it("finds the calls it checks", () => {
    expect(sentArguments().length).toBeGreaterThan(200);
    expect(readKeys("createAlignment")?.has("radii")).toBe(true);
  });
});
