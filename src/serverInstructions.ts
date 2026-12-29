// The instructions every MCP client receives when it connects (InitializeResult.instructions), built once by
// src/index.ts at startup: the core rules for the AI (read the safety skill first, permissions, COGO points, the three
// kinds of knowledge, the job database is reference only, no job data in know-how) and one line counting the user's
// preferences, practices and own skills. Those come in full with the working_safely_in_civil3d skill
// (knowledgeBriefing.ts), because Claude Code keeps only the first 4,096 characters of a server's instructions: the
// old text was 5,060 characters before the preferences and 13,000 with them, so everything after "Engineering practi"
// never reached the AI (seen 2026-12-04, from the review of bimwright/dwg-mcp). MAX_INSTRUCTIONS_CHARS keeps the whole
// below that, search mode included (tests/server_instructions.test.ts). CLAUDE.md rule 8: keep this text, the tool
// descriptions and the working_safely_in_civil3d skill saying the same. Change wording on purpose only.
import { BRIEFING_SKILL, knowledgeCounts } from "./tools/knowledgeBriefing.js";
import { toolMode } from "./tools/toolSearch.js";

/** What the instructions may be at most: below Claude Code's 4,096-character cut, with room to spare. */
export const MAX_INSTRUCTIONS_CHARS = 3_900;

/**
 * Instructions sent to MCP clients when they connect (InitializeResult.instructions).
 * Clients typically add these to the model's context, so they apply to every session.
 */
export const SERVER_INSTRUCTIONS = [
  "Civil 3D MCP drives a live Autodesk Civil 3D drawing.",
  `FIRST in every chat, read the skill '${BRIEFING_SKILL}' (civil3d_skills action=read): it has the full rules and, with it, the user's standing preferences, the suite's good practices and the user's own skills. Follow them.`,
  "Each Civil 3D window with the AI connection on is a numbered session; when calls say several are on, ask the user which session number to work in and call civil3d_session action=use.",
  "The user sets what you may do on the ribbon (AI Permissions). A refusal coded CIVIL3D.PERMISSION_DENIED or CIVIL3D.PAUSED is their decision: don't work around it; say what you would do and ask them. When a write's answer has verificationWarning, tell the user what differs before building on it; tell them what civil3dWarnings lists too.",
  "Before writing new C#, look for an existing solution: civil3d_script action=list (saved scripts) and civil3d_skills action=search (proven templates). Prefer a dedicated civil3d_* tool when one fits.",
  "Never move, explode or edit COGO points or other survey data unless the user explicitly asks; point labels can be moved.",
  "Points from a file come in only through civil3d_point action=import_file. Make points any other way only when the user asks for them; Civil 3D then asks the user in a window first, and a no means nothing is created.",
  "Check read-only or with a dryRun before changing a drawing; each change is one undo step.",
  "Knowledge comes in three kinds; ask the user before saving or changing any of it. (1) How to drive Civil 3D: preferences, lessons (civil3d_memory), skills and saved scripts. (2) This job: civil3d_project_notes, the suite's project database (start with civil3d_project_notes action=overview); the job's User Knowledge folder holds the user's own documents for it, and its Job Lessons folder the lessons for this job only. (3) Practice true on every job: civil3d_practices.",
  "REFERENCE ONLY: the job database is a snapshot for finding and understanding things. Never use its coordinates, elevations, points, stations, dimensions, quantities or text as data to edit a drawing or import into one; take them from the current source file the user names, and if they haven't named one, ask which file is current. Never import from the suite's shared knowledge folder.",
  "Keep lessons, skills, scripts and practices GENERAL: no job names, drawing or file names, folders, point numbers, coordinates, dates, layer names or site features; those belong in civil3d_project_notes.",
].join("\n");

/**
 * The base instructions, the search-mode note when tools are found through civil3d_tools, and one line saying how
 * many preferences, practices and own skills come with the safety skill.
 */
export function buildServerInstructions(): string {
  const parts = [SERVER_INSTRUCTIONS];
  if (toolMode() === "search") {
    parts.push("Search mode: only the everyday tools are listed. Find a dedicated tool (pipes, corridors, parcels, hydrology, " +
      "plan production, ...) with civil3d_tools action=search, read its inputs with action=describe, then run it with " +
      "civil3d_tools action=read (read-only actions) or civil3d_tools_call.");
  }
  const counts = knowledgeCounts();
  if (counts.preferences + counts.practices + counts.skills > 0) {
    parts.push(`This user's standing preferences (${counts.preferences}), shared practices (${counts.practices}) and own ` +
      `skills (${counts.skills}) come with '${BRIEFING_SKILL}'.`);
  }
  return parts.join("\n");
}
