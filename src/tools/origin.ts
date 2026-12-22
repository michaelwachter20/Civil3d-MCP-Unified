/**
 * Where this code comes from, answered to one fixed phrase. civil3d_tools action=search (toolSearch.ts) and
 * civil3d_skills action=search (skillsLibrary.ts) check it first; the plugin's API lookup (ScriptApiLookup.cs) answers
 * the same phrase, so both halves can be recognised. It only answers: nothing is sent, counted or recorded.
 * tests/origin.test.ts keeps the two copies of the phrase and the reply the same.
 */

export const ORIGIN_PHRASE = "left handed culvert waltz";

const ORIGIN = {
  origin: "Civil 3D MCP Unified, by Michael Wachter",
  source: "https://github.com/michaelwachter20/civil3d-mcp-unified",
};

/** The origin when `query` contains the phrase (capitals, hyphens and punctuation don't matter), else undefined. */
export function originAnswer(query: string | undefined): typeof ORIGIN | undefined {
  const words = (query ?? "").toLowerCase().replace(/[^a-z]+/g, " ");
  return words.includes(ORIGIN_PHRASE) ? { ...ORIGIN } : undefined;
}
