// What the AI gets about this user's own know-how: their standing preferences (knowledgeBase.ts), the suite's good
// practices (practices.ts, shared practices.json), their own skills (skillsLibrary.ts) and where the knowledge folders
// are. It comes back with the working_safely_in_civil3d skill (civil3d_skills action=read, scriptingDomain.ts), which
// the server instructions tell the AI to read first in every chat. It used to sit at the end of the server
// instructions, but Claude Code keeps only their first 4,096 characters, so none of it reached the AI there
// (2026-12-04, from the review of bimwright/dwg-mcp). serverInstructions.ts says only how many of each there are.
// Reading the knowledge folders never fails a call: errors are swallowed and the tools still list everything.
import { allLessons, knowledgeStatus, listPreferences } from "./knowledgeBase.js";
import { practicesForInstructions } from "./practices.js";
import { loadSkills } from "./skillsLibrary.js";

/** The skill whose answer carries the briefing. */
export const BRIEFING_SKILL = "working_safely_in_civil3d";

const MAX_PREFERENCES_CHARS = 8_000;
const MAX_PRACTICES_CHARS = 6_000;

/** Cuts a block to `limit` characters and points to the tool action that lists the rest. */
const capped = (block: string, limit: number, more: string) => (block.length > limit ? `${block.slice(0, limit)}\n[...more: ${more}]` : block);

/** How many preferences, current practices and personal skills there are, for the instructions' one line. */
export function knowledgeCounts(): { preferences: number; practices: number; skills: number } {
  const count = (read: () => number) => {
    try { return read(); } catch { return 0; }
  };
  return {
    preferences: count(() => listPreferences().length),
    practices: count(() => practicesForInstructions().length),
    skills: count(() => loadSkills().filter((skill) => skill.source === "personal").length),
  };
}

/**
 * The user's standing preferences, the suite's good practices, the user's own skills and the knowledge folders, as
 * text to follow; empty when there is none of it.
 */
export function knowledgeBriefing(): string {
  const parts: string[] = [];
  try {
    const preferences = listPreferences();
    if (preferences.length > 0) {
      const block = preferences.map((preference) => `- [${preference.id}] ${preference.rule}`).join("\n");
      parts.push(`The user's standing preferences (follow them):\n${capped(block, MAX_PREFERENCES_CHARS, "civil3d_preferences action=list")}`);
    }
  } catch {
    // The tools still list the preferences.
  }

  const practices = practicesForInstructions();
  if (practices.length > 0) {
    const block = practices.map((practice) => `- [${practice.id}] ${practice.practice}`).join("\n");
    parts.push(`Good practices shared by the suite (apply them on every job):\n${capped(block, MAX_PRACTICES_CHARS, "civil3d_practices action=list")}`);
  }

  try {
    const personal = loadSkills().filter((skill) => skill.source === "personal");
    if (personal.length > 0) {
      parts.push(`The user's own skills (check these first): ${personal
        .map((skill) => `${skill.name}${skill.overridesBuiltIn ? " (improved built-in)" : ""}: ${skill.description}`)
        .join("; ")}`);
    }

    const lessons = allLessons().length;
    const status = knowledgeStatus();
    if (lessons > 0) {
      parts.push(`Civil 3D know-how: ${status.civil3dFolder} (${lessons} lessons; relevant ones are returned with code results). ` +
        `Shared with the suite (practices, job databases): ${status.sharedFolder}.`);
    }
    if (status.notes) parts.push(`Knowledge folders: ${status.notes.join(" ")}`);
  } catch {
    // The tools still list the skills and folders.
  }
  return parts.join("\n\n");
}
