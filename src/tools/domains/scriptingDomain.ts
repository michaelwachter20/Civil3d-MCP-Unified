// Scripting and knowledge domain, listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts). Unlike other domains,
// every exposure here is shown to MCP clients in compact mode (selectManifestExposures): civil3d_execute,
// civil3d_query, acad_command, civil3d_script (ScriptCommands.cs: Roslyn code, AutoCAD commands, saved .csx scripts),
// and the knowledge tools civil3d_skills, civil3d_preferences, civil3d_memory, civil3d_project_notes and
// civil3d_practices, which work without the plugin (skillsLibrary.ts, knowledgeBase.ts, projectNotes.ts,
// practices.ts; at most they ask it for the Civil 3D release through currentRelease, falling back when it is off).
// Safety: execute, command, script_save/run/delete need an approvalToken (approvalPolicy.ts); query is read-only (the
// plugin rolls it back). Knowledge writes are checked for job data before saving (generalKnowledge.ts: skills,
// preferences, lessons, scripts; practices via jobDataProblems), and the tool descriptions tell the AI to ask the user
// first. civil3d_project_notes reads the suite's job database as reference only and writes only this tool's own rows
// (tool = 'civil3d'); practices.json entries are changed only when source is "civil3d".
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";
import {
  appendVersionSection, listSkills, readSkill, retireSkill, searchSkills, writeSkill, type SkillParameter,
} from "../skillsLibrary.js";
import { BRIEFING_SKILL, knowledgeBriefing } from "../knowledgeBriefing.js";
import {
  addPreference, currentRelease, lessonsRelevantTo, listPreferences, preferencesFile, recordLesson, removeLesson,
  removePreference, searchLessons, updatePreference,
} from "../knowledgeBase.js";
import {
  addProjectNote, linkProjectFolder, listProjectFiles, listProjectNotes, locatePath, projectChanges, projectChecks, projectEntity, projectFileDetails,
  projectNotesOnce, projectLatest, projectOverview, projectTimeline, readUserKnowledge, removeProjectNote, searchProject, unlinkProjectFolder,
  updateProjectNote, listProjectLessons, readProjectLesson, writeProjectLesson,
} from "../projectNotes.js";
import { checkGeneral } from "../generalKnowledge.js";
import { addPractice, describePractices, removePractice, searchPractices, updatePractice } from "../practices.js";

/**
 * Code execution domain: Roslyn C# scripts with full AutoCAD + Civil 3D .NET
 * API access, raw AutoCAD commands, a skills (template) library, and a saved
 * script library for repetitive tasks.
 *
 * Execution engine and skills originate from barbosaihan/civil3d-mcp (MIT).
 */

const GenericResponseSchema = z.object({}).passthrough();
const ScriptArgsSchema = z.record(z.string(), z.unknown());
const PointTokenSchema = z.object({ x: z.number(), y: z.number(), z: z.number().optional() });
const HandleSchema = z.string().regex(/^[0-9A-Fa-f]{1,16}$/, "an object handle in hex, e.g. \"5687F\"");
/**
 * Object answers (ScriptCommands.ResolveObjectTokens in the plugin): {handle} answers an object prompt ("Select a
 * section view") with that object, as a click would but without the object being on screen; {handles} answers a
 * "Select objects" prompt with those objects as one selection set (follow it with "" to end the selection).
 */
const ObjectTokenSchema = z.object({ handle: HandleSchema }).strict();
const SelectionTokenSchema = z.object({ handles: z.array(HandleSchema).min(1).max(10_000) }).strict();
const CommandTokenSchema = z.union([z.string(), z.number(), z.boolean(), PointTokenSchema, ObjectTokenSchema, SelectionTokenSchema]);
const CommandSchema = z.union([z.string().min(1), z.array(CommandTokenSchema).min(1)]);
const ModeSchema = z.enum(["write", "read"]);
const ScriptNameSchema = z.string().min(1).max(64);
const ScriptParameterSchema = z.object({
  name: z.string().min(1).max(64),
  type: z.enum(["string", "number", "integer", "boolean", "point", "string[]", "json"]).default("string"),
  required: z.boolean().optional(),
  default: z.unknown().optional(),
  description: z.string().max(300).optional(),
});

/**
 * A run's own time limit, sent to the plugin as `timeoutSeconds` (ScriptEngine.ReadTimeLimit). SocketClient.ts waits
 * that long plus a margin, so the caller gets the plugin's definite answer. Past the limit a write is rolled back.
 */
const TimeoutSecondsSchema = z.number().int().min(1).max(1_800).optional().describe(
  "Optional time limit for this run in seconds (1-1800; default 110, or the CIVIL3D_SCRIPT_TIMEOUT_SECONDS of Civil 3D). " +
  "A write still running at the limit is rolled back and nothing is committed, even if one long Civil 3D call kept the " +
  "script from stopping sooner. Raise it for a known long operation (plotting many sheets, rebuilding big corridors) " +
  "instead of repeating the call.");

/**
 * The optional safety switches of a write run (WriteSafety.cs in the plugin), checked inside Civil 3D before anything
 * runs: a refusal (CIVIL3D.DRAWING_NOT_SAVED) leaves the drawing as it was.
 */
const RequireSavedSchema = z.boolean().optional().describe(
  "When true, run only if the drawing has no unsaved changes (a zoom counts on a sheet, not in model space); otherwise nothing runs and the " +
  "answer is CIVIL3D.DRAWING_NOT_SAVED: ask the user to save, then call again. Use it before a long or risky change, so " +
  "a freeze or crash can't cost unsaved work. Defaults to the value of backup.");
const BackupSchema = z.boolean().optional().describe(
  "When true, first copy the saved drawing file to the plugin's backup folder on this computer " +
  "(%LOCALAPPDATA%\\Civil3DMcpPlugin\\backups, newest 5 copies per drawing kept); the answer's safety.backupPath names " +
  "it. An unchanged file isn't copied again. Brings requireSaved along unless requireSaved is set to false.");

/** How many changed objects each group (added, modified, erased) of the answer's `changes` names (ScriptChangeList.cs). */
const ChangeItemsSchema = z.number().int().min(0).max(100).optional().describe(
  "How many objects the answer's changes block names in each of added, modified and erased (default 10; 0 leaves " +
  "only the counts by type).");
const PreviewSchema = z.boolean().optional().describe(
  "When true, run the code with write access but roll everything back: nothing is kept and no approval is needed. " +
  "The answer's changes block lists what the code would add, modify and erase (handles of new objects won't exist " +
  "afterwards). Commands, saves, file writes, opening drawings and system variables are refused, as in civil3d_query. " +
  "Use it before a large or unfamiliar change, then run the same call without preview.");

const ExecuteArgs = z.object({
  action: z.literal("execute"),
  code: z.string().min(1).max(200_000),
  args: ScriptArgsSchema.optional(),
  description: z.string().max(500).optional(),
  timeoutSeconds: TimeoutSecondsSchema,
  requireSaved: RequireSavedSchema,
  backup: BackupSchema,
  preview: PreviewSchema,
  changeItems: ChangeItemsSchema,
});
const QueryArgs = z.object({
  action: z.literal("query"),
  code: z.string().min(1).max(200_000),
  args: ScriptArgsSchema.optional(),
  description: z.string().max(500).optional(),
  timeoutSeconds: TimeoutSecondsSchema,
});
const CompileArgs = z.object({ action: z.literal("compile"), code: z.string().min(1).max(200_000), mode: ModeSchema.optional() });
const StatusArgs = z.object({ action: z.literal("status") });
const ApiLookupArgs = z.object({
  action: z.literal("api"),
  query: z.string().max(200).optional(),
  type: z.string().min(1).max(200).optional(),
  inherited: z.boolean().optional(),
  limit: z.number().int().min(1).max(50).optional(),
}).refine((args) => Boolean(args.query?.trim() || args.type), { message: "Give query or type." });
/**
 * A dialog the command opens and the button to press in it (DialogButtonPresser.cs in the plugin): only a window whose
 * title is exactly `title`, only the button captioned `press`, only while this one command runs, at most `times` times.
 * Part of the approved parameters, so the user sees which button the AI will press.
 */
const DialogAnswerSchema = z.object({
  title: z.string().trim().min(1).max(200),
  press: z.string().trim().min(1).max(60),
  times: z.number().int().min(1).max(20).optional(),
}).strict();
const CommandArgs = z.object({ action: z.literal("command"), command: CommandSchema, dialog: DialogAnswerSchema.optional(), cancelIfWaiting: z.boolean().optional() });
const SkillsListArgs = z.object({ action: z.literal("skills_list"), category: z.string().optional() });
const SkillsSearchArgs = z.object({ action: z.literal("skills_search"), query: z.string().min(1) });
const SkillsReadArgs = z.object({ action: z.literal("skills_read"), skillName: z.string().min(1) });
const SkillParameterSchema = z.object({
  name: z.string().min(1).max(64),
  type: z.string().max(32).default("string"),
  required: z.boolean().default(false),
  description: z.string().max(300).optional(),
});
const SkillsWriteArgs = z.object({
  action: z.literal("skills_write"),
  skillName: z.string().min(1).max(64),
  category: z.string().max(64).optional(),
  description: z.string().min(1).max(500),
  content: z.string().min(1).max(200_000),
  requiresWrite: z.boolean().optional(),
  parameters: z.array(SkillParameterSchema).max(30).optional(),
});
const SkillsAppendArgs = z.object({ action: z.literal("skills_append_version_section"), skillName: z.string().min(1).max(64), content: z.string().min(1).max(100_000) });
const SkillsRetireArgs = z.object({ action: z.literal("skills_retire"), skillName: z.string().min(1).max(64) });
const PreferencesListArgs = z.object({ action: z.literal("preferences_list") });
const PreferencesAddArgs = z.object({ action: z.literal("preferences_add"), rule: z.string().min(1).max(1_000) });
const PreferencesUpdateArgs = z.object({ action: z.literal("preferences_update"), id: z.string().min(1), rule: z.string().min(1).max(1_000) });
const PreferencesRemoveArgs = z.object({ action: z.literal("preferences_remove"), id: z.string().min(1) });
const MemoryRecordArgs = z.object({ action: z.literal("memory_record"), lesson: z.string().min(1).max(2_000), topics: z.array(z.string().min(1).max(120)).min(1).max(12) });
const MemorySearchArgs = z.object({ action: z.literal("memory_search"), query: z.string().optional() });
const MemoryRemoveArgs = z.object({ action: z.literal("memory_remove"), id: z.string().min(1) });
const ProjectNameSchema = z.string().min(1).max(120);
const ProjectListArgs = z.object({ action: z.literal("project_list"), project: ProjectNameSchema.optional() });
const ProjectLinkArgs = z.object({ action: z.literal("project_link"), project: ProjectNameSchema, folder: z.string().min(1).max(260).optional() });
const ProjectUnlinkArgs = z.object({ action: z.literal("project_unlink"), project: ProjectNameSchema, folder: z.string().min(1).max(260) });
const TopicsSchema = z.array(z.string().min(1).max(120)).max(12);
const ProjectAddArgs = z.object({
  action: z.literal("project_add"), note: z.string().min(1).max(2_000), project: ProjectNameSchema.optional(),
  topics: TopicsSchema.optional(), supersedes: z.string().min(1).max(32).optional(), source: z.enum(["drawing", "user"]).optional(),
});
const ProjectUpdateArgs = z.object({ action: z.literal("project_update"), id: z.string().min(1), note: z.string().min(1).max(2_000), project: ProjectNameSchema.optional(), topics: TopicsSchema.optional() });
const ProjectRemoveArgs = z.object({ action: z.literal("project_remove"), id: z.string().min(1), project: ProjectNameSchema.optional() });
const ProjectFilesArgs = z.object({ action: z.literal("project_files"), project: ProjectNameSchema.optional() });
const ProjectReadArgs = z.object({
  action: z.literal("project_read"), file: z.string().min(1).max(1_000), project: ProjectNameSchema.optional(),
  maxChars: z.number().int().min(1).max(200_000).optional(), offset: z.number().int().min(0).optional(),
});
const ProjectLessonsArgs = z.object({ action: z.literal("project_lessons"), project: ProjectNameSchema.optional() });
const ProjectLessonReadArgs = z.object({
  action: z.literal("project_lesson_read"), file: z.string().min(1).max(200), project: ProjectNameSchema.optional(),
  maxChars: z.number().int().min(1).max(200_000).optional(), offset: z.number().int().min(0).optional(),
});
const ProjectLessonWriteArgs = z.object({
  action: z.literal("project_lesson_write"), file: z.string().min(1).max(200), content: z.string().min(1).max(200_000), project: ProjectNameSchema.optional(),
});
const ProjectOverviewArgs = z.object({ action: z.literal("project_overview"), project: ProjectNameSchema.optional() });
const ProjectSearchArgs = z.object({ action: z.literal("project_search"), query: z.string().min(1).max(500), project: ProjectNameSchema.optional(), limit: z.number().int().min(1).max(50).optional() });
const ProjectFileArgs = z.object({ action: z.literal("project_file"), file: z.string().min(1).max(1_000), project: ProjectNameSchema.optional() });
const ProjectEntityArgs = z.object({ action: z.literal("project_entity"), entity: z.string().min(1).max(200), project: ProjectNameSchema.optional() });
const JobDateSchema = z.string().regex(/^\d{4}(-\d{2}(-\d{2})?)?$/, "YYYY, YYYY-MM or YYYY-MM-DD");
const ProjectTimelineArgs = z.object({
  action: z.literal("project_timeline"), project: ProjectNameSchema.optional(), from: JobDateSchema.optional(), to: JobDateSchema.optional(),
  limit: z.number().int().min(1).max(1_000).optional(),
});
const ProjectLocateArgs = z.object({ action: z.literal("project_locate"), path: z.string().min(1).max(1_000), project: ProjectNameSchema.optional() });
const ProjectLatestArgs = z.object({ action: z.literal("project_latest"), file: z.string().min(1).max(1_000), near: z.string().max(200).optional(), project: ProjectNameSchema.optional() });
const ProjectChecksArgs = z.object({
  action: z.literal("project_checks"), project: ProjectNameSchema.optional(), severity: z.string().min(1).max(40).optional(),
  kind: z.string().min(1).max(120).optional(), limit: z.number().int().min(1).max(500).optional(),
});
const ProjectChangesArgs = z.object({
  action: z.literal("project_changes"), project: ProjectNameSchema.optional(), since: JobDateSchema.optional(), file: z.string().min(1).max(1_000).optional(),
  limit: z.number().int().min(1).max(500).optional(),
});
const PracticesListArgs = z.object({ action: z.literal("practices_list"), includeRetired: z.boolean().optional() });
const PracticesSearchArgs = z.object({ action: z.literal("practices_search"), query: z.string().min(1).max(500) });
const PracticesAddArgs = z.object({ action: z.literal("practices_add"), practice: z.string().min(1).max(1_000), topics: TopicsSchema.optional() });
const PracticesUpdateArgs = z.object({ action: z.literal("practices_update"), id: z.string().min(1), practice: z.string().min(1).max(1_000), topics: TopicsSchema.optional() });
const PracticesRemoveArgs = z.object({ action: z.literal("practices_remove"), id: z.string().min(1) });
const ScriptSaveArgs = z.object({
  action: z.literal("script_save"),
  name: ScriptNameSchema,
  description: z.string().min(1).max(500),
  code: z.string().min(1).max(200_000),
  mode: ModeSchema.optional(),
  parameters: z.array(ScriptParameterSchema).max(30).optional(),
  overwrite: z.boolean().optional(),
});
const ScriptListArgs = z.object({ action: z.literal("script_list"), query: z.string().optional() });
const ScriptGetArgs = z.object({ action: z.literal("script_get"), name: ScriptNameSchema });
const ScriptRunArgs = z.object({
  action: z.literal("script_run"), name: ScriptNameSchema, args: ScriptArgsSchema.optional(), timeoutSeconds: TimeoutSecondsSchema,
  requireSaved: RequireSavedSchema, backup: BackupSchema, changeItems: ChangeItemsSchema,
});
const ScriptDeleteArgs = z.object({ action: z.literal("script_delete"), name: ScriptNameSchema });

/**
 * Adds lessons whose topics appear in the code, so known pitfalls surface right where they matter, and
 * (once per session) a short overview of the project the active drawing belongs to.
 */
async function withLessons(code: string, result: unknown) {
  if (!result || typeof result !== "object") return result;
  let enriched = result as Record<string, unknown>;
  try {
    const lessons = lessonsRelevantTo(code, await currentRelease());
    if (lessons.length) enriched = { ...enriched, relatedLessons: lessons };
  } catch {
    // Lessons are advice; never fail the run because of them.
  }
  const project = await projectNotesOnce();
  if (project) enriched = { ...enriched, project };
  return enriched;
}

/** `{ timeoutSeconds }` when the call set its own limit, else nothing (the plugin's default applies). */
const timeLimit = (args: Record<string, unknown>) =>
  typeof args.timeoutSeconds === "number" ? { timeoutSeconds: args.timeoutSeconds } : {};

/** `requireSaved` / `backup` when the call set them, else nothing (the plugin then checks nothing). */
const writeSafety = (args: Record<string, unknown>) => ({
  ...(typeof args.requireSaved === "boolean" ? { requireSaved: args.requireSaved } : {}),
  ...(typeof args.backup === "boolean" ? { backup: args.backup } : {}),
});

/** `{ changeItems }` when the call set it, else nothing (the plugin names 10 per group). */
const changeItems = (args: Record<string, unknown>) =>
  typeof args.changeItems === "number" ? { changeItems: args.changeItems } : {};

/** One plugin call on its own connection (the shorthand every plugin-backed action here uses). */
const sendCommand = (method: string, params: Record<string, unknown>) =>
  withApplicationConnection(async (appClient) => await appClient.sendCommand(method, params));

// Shared text for the civil3d_execute / civil3d_query descriptions. These strings end up in the tool descriptions and
// docs/tools.generated.md: change them only on purpose and regenerate the docs.
const CHECK_EXISTING_FIRST =
  "Before writing new code, check for an existing solution: civil3d_script action=list (ready-to-run saved scripts) " +
  "and civil3d_skills action=search (proven templates); adapt a match instead of starting from scratch.";

const SCRIPT_GLOBALS_HELP =
  "Code is a C# script body (statements, then `return <value>;` — anonymous objects, lists and dictionaries become JSON). " +
  "Globals: Document, CivilDoc (CivilDocument), Database, Transaction (use Transaction.GetObject), Editor, ModelSpace, " +
  "Args (values from `args`: Args.GetString/GetDouble/GetInt/GetBool/GetPoint/GetStringList/Get<T>/Has), Print(obj) for log lines, " +
  "Get<T>(id, mode), AddToModelSpace(entity), FromHandle(hexHandle), IsWriteMode, CancellationToken (check it in long loops). " +
  "Other drawings (e.g. a go-by to learn from): OpenDrawings lists the drawings open in this Civil 3D window (Name, Path, Active); " +
  "Reference(\"Site-GoBy\") or Reference(@\"C:\\path\\goby.dwg\") opens another drawing READ ONLY with .Database, .CivilDoc, .Get<T>(id), " +
  ".ModelSpace, .FromHandle(h) (always rolled back; a path that isn't open is read in the background). Changes always go to the active drawing. " +
  "FocusOn(min, max) / FocusOn(points) / FocusOn(ids) names the area a write is about: afterwards the view zooms to it (otherwise it pans to everything " +
  "the change touched, which for surfaces and point groups can be the whole drawing). Always call it in write scripts. " +
  "Delete point groups with RemovePointGroup(name), never PointGroup.Erase() (that leaves an empty slot in the display order). " +
  "Read a sample line group's sources with SectionSources(groupId) and turn sampling on with SetSectionSources(groupId, names, sectionStyleId), both in civil3d_execute; SampleLineGroup.GetSectionSources() is blocked (it updates the group and crashes Civil 3D on a group opened for read). " +
  "Switch to a sheet or \"Model\" with SwitchTab(name) in civil3d_execute; setting LayoutManager.CurrentLayout, CTAB or TILEMODE is blocked (from inside a sheet viewport it can freeze Civil 3D). " +
  "Delete sheets with acad_command [\"_.-LAYOUT\",\"_Delete\",\"<name>\"]; LayoutManager.DeleteLayout is blocked (a preview or failed run can't take it back whole, and the sheets return when the drawing is reopened). " +
  "Auto-imported: System, System.Linq, System.Collections.Generic, System.IO, System.Text, System.Text.Json(.Nodes), System.Globalization, " +
  "Autodesk.AutoCAD.{ApplicationServices,DatabaseServices,EditorInput,Geometry,Colors}, Autodesk.Civil, Autodesk.Civil.{ApplicationServices,DatabaseServices,DatabaseServices.Styles,Settings}. " +
  "Names that exist in both AutoCAD and Civil (Entity, Surface, Section, DBObject) are ambiguous — fully qualify them or use TinSurface etc. " +
  "`dynamic` is not supported. Setting CogoPoint.LabelLocation on an already-dragged label is applied relative to the old drag: call ResetLabelLocation() first. " +
  "Never move, explode or edit COGO points unless the user explicitly asks; label positions are separate. " +
  "Unsure what a type offers? civil3d_script action=api query=\"Alignment StationOffset\" lists the real members (no reflection needed). " +
  "Any exception rolls back the whole transaction. A run past its time limit (timeoutSeconds) is rolled back too. `await` is refused: " +
  "scripts run on Civil 3D's main thread, where awaiting can freeze it. Prefer a dedicated civil3d_* tool when one exists; check civil3d_skills for working templates.";

/**
 * The scripting domain's actions and exposures. Each exposure maps its short action names to the internal ones by
 * prefix (civil3d_skills `read` -> `skills_read`, civil3d_project_notes `overview` -> `project_overview`, ...);
 * civil3d_script keeps `compile` and `status` unprefixed.
 */
export const SCRIPTING_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "scripting",
  actions: {
    // Code execution (ScriptCommands.cs). execute (executeCode): C# with write access, one transaction and one undo
    // step; create/edit and not retry-safe, so it needs approval. query (queryCode): the same engine, rolled back, no
    // approval. Both add matching lessons and, once per session, a project overview (withLessons). compile
    // (compileCode) and status (getScriptingStatus) only inspect. command (runAcadCommand): an AutoCAD command line;
    // needs approval.
    execute: {
      action: "execute", inputSchema: ExecuteArgs, responseSchema: GenericResponseSchema,
      capabilities: ["create", "edit"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["executeCode"],
      // A preview's transaction is always aborted and it runs under the read-only sandbox rules (except adding
      // entities), so it changes nothing and needs no approval (ScriptEngine.RunFromRequestAsync, ScriptSandbox).
      readOnlyWhen: (args) => args.preview === true,
      execute: async (args) => withLessons(args.code as string, await sendCommand("executeCode", {
        code: args.code, args: args.args ?? {}, description: args.description ?? null, ...timeLimit(args), ...writeSafety(args),
        ...(args.preview === true ? { preview: true } : {}), ...changeItems(args),
      })),
    },
    query: {
      action: "query", inputSchema: QueryArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["queryCode"],
      execute: async (args) => withLessons(args.code as string, await sendCommand("queryCode", {
        code: args.code, args: args.args ?? {}, description: args.description ?? null, ...timeLimit(args),
      })),
    },
    compile: {
      action: "compile", inputSchema: CompileArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["compileCode"],
      execute: async (args) => await sendCommand("compileCode", { code: args.code, mode: args.mode ?? "write" }),
    },
    status: {
      action: "status", inputSchema: StatusArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["getScriptingStatus"],
      execute: async () => await sendCommand("getScriptingStatus", {}),
    },
    // api (apiLookup): which Autodesk types and members a script can call, from the script engine's own symbols
    // (ScriptApiLookup.cs). Reads no drawing; scripts can't use reflection to find this out themselves.
    api: {
      action: "api", inputSchema: ApiLookupArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["apiLookup"],
      execute: async (args) => await sendCommand("apiLookup", {
        query: args.query ?? "", type: args.type, inherited: args.inherited, limit: args.limit,
      }),
    },
    command: {
      action: "command", inputSchema: CommandArgs, responseSchema: GenericResponseSchema,
      capabilities: ["edit"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["runAcadCommand"],
      execute: async (args) => await sendCommand("runAcadCommand", {
        command: args.command,
        ...(args.dialog ? { dialog: args.dialog } : {}),
        ...(args.cancelIfWaiting ? { cancelIfWaiting: true } : {}),
      }),
    },
    skills_list: {
      action: "skills_list", inputSchema: SkillsListArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => listSkills(args.category as string | undefined, await currentRelease()),
    },
    skills_search: {
      action: "skills_search", inputSchema: SkillsSearchArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => searchSkills(args.query as string, await currentRelease()),
    },
    skills_read: {
      action: "skills_read", inputSchema: SkillsReadArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => {
        const release = await currentRelease();
        const skill = readSkill(args.skillName as string, release);
        const lessons = lessonsRelevantTo(`${skill.name} ${skill.content}`, release);
        // The safety skill, read first in every chat, brings the user's preferences, practices and own skills: they
        // were cut off the end of the server instructions (knowledgeBriefing.ts).
        const briefing = skill.name === BRIEFING_SKILL ? knowledgeBriefing() : "";
        return { ...skill, ...(briefing ? { forThisUser: briefing } : {}), ...(lessons.length ? { relatedLessons: lessons } : {}) };
      },
    },
    // Learning actions only change the user's knowledge-base files (never the drawing), so they don't use the
    // drawing approval flow; the tool descriptions tell the assistant to ask the user first. Their capability is
    // "register", which approvalPolicy doesn't count as mutating. Exception: an action whose name contains a word from
    // approvalPolicy's name rule still needs a token, which here means every *_remove (preferences, memory, project,
    // practices). Skills are written by skillsLibrary.ts (user library in the shared folder, built-ins read-only).
    skills_write: {
      action: "skills_write", inputSchema: SkillsWriteArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => writeSkill({
        name: args.skillName as string,
        category: args.category as string | undefined,
        description: args.description as string,
        content: args.content as string,
        requiresWrite: args.requiresWrite as boolean | undefined,
        parameters: args.parameters as SkillParameter[] | undefined,
      }, await currentRelease()),
    },
    skills_append_version_section: {
      action: "skills_append_version_section", inputSchema: SkillsAppendArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: false,
      execute: async (args) => appendVersionSection(args.skillName as string, args.content as string, await currentRelease()),
    },
    skills_retire: {
      action: "skills_retire", inputSchema: SkillsRetireArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => retireSkill(args.skillName as string),
    },
    // Preferences and lessons (knowledgeBase.ts): preferences.json and memory\lessons.jsonl in the shared folder's
    // civil3d\ directory. Lessons are stamped with the running Civil 3D release (currentRelease asks the plugin).
    preferences_list: {
      action: "preferences_list", inputSchema: PreferencesListArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async () => ({ path: preferencesFile(), preferences: listPreferences() }),
    },
    preferences_add: {
      action: "preferences_add", inputSchema: PreferencesAddArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => addPreference(args.rule as string),
    },
    preferences_update: {
      action: "preferences_update", inputSchema: PreferencesUpdateArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => updatePreference(args.id as string, args.rule as string),
    },
    preferences_remove: {
      action: "preferences_remove", inputSchema: PreferencesRemoveArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => removePreference(args.id as string),
    },
    memory_record: {
      action: "memory_record", inputSchema: MemoryRecordArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => recordLesson(args.lesson as string, args.topics as string[], await currentRelease()),
    },
    memory_search: {
      action: "memory_search", inputSchema: MemorySearchArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => searchLessons(args.query as string | undefined, await currentRelease()),
    },
    memory_remove: {
      action: "memory_remove", inputSchema: MemoryRemoveArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => removeLesson(args.id as string, await currentRelease()),
    },
    // civil3d_project_notes (projectNotes.ts over projectDb.ts, userKnowledge.ts): the suite's job database. Reads
    // (overview, search, file, entity, timeline, locate, latest, checks, changes, list, files, read) open it read-only
    // and answer with a reference-only note. Writes (link, unlink, add, update, remove) touch only this tool's own
    // facts/folders rows (tool = 'civil3d'); remove retires a note instead of deleting it. lessons, lesson_read and
    // lesson_write are the job's Job Lessons folder (jobLessons.ts), not the database.
    project_list: {
      action: "project_list", inputSchema: ProjectListArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => listProjectNotes(args.project as string | undefined),
    },
    project_link: {
      action: "project_link", inputSchema: ProjectLinkArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => linkProjectFolder(args.project as string, args.folder as string | undefined),
    },
    project_unlink: {
      action: "project_unlink", inputSchema: ProjectUnlinkArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => unlinkProjectFolder(args.project as string, args.folder as string),
    },
    project_add: {
      action: "project_add", inputSchema: ProjectAddArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => addProjectNote(args.note as string, args.project as string | undefined, {
        topics: args.topics as string[] | undefined,
        supersedes: args.supersedes as string | undefined,
        source: args.source as "drawing" | "user" | undefined,
      }),
    },
    project_update: {
      action: "project_update", inputSchema: ProjectUpdateArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => updateProjectNote(args.id as string, args.note as string, args.project as string | undefined, { topics: args.topics as string[] | undefined }),
    },
    project_remove: {
      action: "project_remove", inputSchema: ProjectRemoveArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => removeProjectNote(args.id as string, args.project as string | undefined),
    },
    project_files: {
      action: "project_files", inputSchema: ProjectFilesArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => listProjectFiles(args.project as string | undefined),
    },
    project_read: {
      action: "project_read", inputSchema: ProjectReadArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => readUserKnowledge(args.file as string, args.project as string | undefined, {
        maxChars: args.maxChars as number | undefined, offset: args.offset as number | undefined,
      }),
    },
    // Job lessons (jobLessons.ts): Markdown documents in <shared folder>\projects\<job>\Job Lessons\, lessons for this
    // job only. lesson_write replaces a whole document (previous version backed up); it is "register" like add.
    project_lessons: {
      action: "project_lessons", inputSchema: ProjectLessonsArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => listProjectLessons(args.project as string | undefined),
    },
    project_lesson_read: {
      action: "project_lesson_read", inputSchema: ProjectLessonReadArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => readProjectLesson(args.file as string, args.project as string | undefined, {
        maxChars: args.maxChars as number | undefined, offset: args.offset as number | undefined,
      }),
    },
    project_lesson_write: {
      action: "project_lesson_write", inputSchema: ProjectLessonWriteArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => writeProjectLesson(args.file as string, args.content as string, args.project as string | undefined),
    },
    project_overview: {
      action: "project_overview", inputSchema: ProjectOverviewArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => projectOverview(args.project as string | undefined),
    },
    project_search: {
      action: "project_search", inputSchema: ProjectSearchArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => searchProject(args.query as string, args.project as string | undefined, (args.limit as number | undefined) ?? 20),
    },
    project_file: {
      action: "project_file", inputSchema: ProjectFileArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => projectFileDetails(args.file as string, args.project as string | undefined),
    },
    project_entity: {
      action: "project_entity", inputSchema: ProjectEntityArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => projectEntity(args.entity as string, args.project as string | undefined),
    },
    project_timeline: {
      action: "project_timeline", inputSchema: ProjectTimelineArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => projectTimeline(args.project as string | undefined, args.from as string | undefined, args.to as string | undefined, (args.limit as number | undefined) ?? 200),
    },
    project_locate: {
      action: "project_locate", inputSchema: ProjectLocateArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => locatePath(args.path as string, args.project as string | undefined),
    },
    project_latest: {
      action: "project_latest", inputSchema: ProjectLatestArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => projectLatest(args.file as string, args.project as string | undefined, args.near as string | undefined),
    },
    project_checks: {
      action: "project_checks", inputSchema: ProjectChecksArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => projectChecks(args.project as string | undefined, {
        severity: args.severity as string | undefined, kind: args.kind as string | undefined, limit: args.limit as number | undefined,
      }),
    },
    project_changes: {
      action: "project_changes", inputSchema: ProjectChangesArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => projectChanges(args.project as string | undefined, {
        since: args.since as string | undefined, file: args.file as string | undefined, limit: args.limit as number | undefined,
      }),
    },
    // civil3d_practices (practices.ts): the suite's shared practices.json. Anyone's entries can be read; update and
    // remove work only on entries with source "civil3d", and remove retires rather than deletes.
    practices_list: {
      action: "practices_list", inputSchema: PracticesListArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => describePractices(args.includeRetired === true),
    },
    practices_search: {
      action: "practices_search", inputSchema: PracticesSearchArgs, responseSchema: GenericResponseSchema,
      capabilities: ["inspect"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => searchPractices(args.query as string),
    },
    practices_add: {
      action: "practices_add", inputSchema: PracticesAddArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => addPractice(args.practice as string, args.topics as string[] | undefined),
    },
    practices_update: {
      action: "practices_update", inputSchema: PracticesUpdateArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => updatePractice(args.id as string, args.practice as string, args.topics as string[] | undefined),
    },
    practices_remove: {
      action: "practices_remove", inputSchema: PracticesRemoveArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: true,
      execute: async (args) => removePractice(args.id as string),
    },
    // Saved scripts (ScriptCommands.cs, .csx files the plugin keeps). script_save checks the script for job data here
    // (checkGeneral) before the plugin writes it, and needs approval ("save"). script_list / script_get read only.
    // script_run (scriptRun) runs a saved script with write access and needs approval; script_delete (scriptDelete)
    // archives it and needs approval.
    script_save: {
      action: "script_save", inputSchema: ScriptSaveArgs, responseSchema: GenericResponseSchema,
      capabilities: ["register"], requiresActiveDrawing: false, safeForRetry: false, pluginMethods: ["scriptSave"],
      execute: async (args) => {
        checkGeneral("script", args.name, args.description, args.code, args.parameters);
        return await sendCommand("scriptSave", {
          name: args.name, description: args.description, code: args.code, mode: args.mode ?? "write",
          parameters: args.parameters ?? [], overwrite: args.overwrite ?? false,
        });
      },
    },
    script_list: {
      action: "script_list", inputSchema: ScriptListArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["scriptList"],
      execute: async (args) => await sendCommand("scriptList", { query: args.query ?? null }),
    },
    script_get: {
      action: "script_get", inputSchema: ScriptGetArgs, responseSchema: GenericResponseSchema,
      capabilities: ["query"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["scriptGet"],
      execute: async (args) => await sendCommand("scriptGet", { name: args.name }),
    },
    script_run: {
      action: "script_run", inputSchema: ScriptRunArgs, responseSchema: GenericResponseSchema,
      capabilities: ["create", "edit"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["scriptRun"],
      execute: async (args) => await sendCommand("scriptRun", { name: args.name, args: args.args ?? {}, ...timeLimit(args), ...writeSafety(args), ...changeItems(args) }),
    },
    script_delete: {
      action: "script_delete", inputSchema: ScriptDeleteArgs, responseSchema: GenericResponseSchema,
      capabilities: ["delete"], requiresActiveDrawing: false, safeForRetry: false, pluginMethods: ["scriptDelete"],
      execute: async (args) => await sendCommand("scriptDelete", { name: args.name }),
    },
  },
  exposures: [
    {
      toolName: "civil3d_execute",
      displayName: "Civil 3D Execute C#",
      description:
        "Runs C# code inside Civil 3D with WRITE access to the full AutoCAD and Civil 3D .NET API (Roslyn). " +
        "Use it for anything the dedicated civil3d_* tools do not cover. " + CHECK_EXISTING_FIRST + " The transaction commits on success and all changes form one undo step. " +
        "Protected action: call civil3d_preview_action, then civil3d_request_approval, then retry with approvalToken " +
        "(not needed with preview: true, which runs the code and rolls it all back). The answer's changes block lists what the " +
        "run added, modified and erased, read back from the drawing, so check it instead of trusting the script's own report. " +
        "Open what you change for write (Get<T>(id, OpenMode.ForWrite)): Civil 3D applies edits to a profile's grade points and segments made through a profile opened for read outside the transaction, so they are missing from the changes block and a preview can't take them back (previews refuse them). " +
        "Inspect first with civil3d_query, and validate tricky code with civil3d_script action=compile. " +
        "If the task will repeat, save it with civil3d_script action=save. " + SCRIPT_GLOBALS_HELP,
      inputShape: {
        code: z.string().min(1).describe("C# script body. End with `return new { ... };` to send results back."),
        args: ScriptArgsSchema.optional().describe("Named inputs readable in code via Args, e.g. {\"layer\":\"C-ROAD\",\"offset\":5}."),
        description: z.string().max(500).optional().describe("One-line summary of the change, written for the person at the computer: it is shown on the Civil 3D command line before the run and kept in the log."),
        timeoutSeconds: TimeoutSecondsSchema,
        requireSaved: RequireSavedSchema,
        backup: BackupSchema,
        preview: PreviewSchema,
        changeItems: ChangeItemsSchema,
      },
      supportedActions: ["execute"],
      resolveAction: (rawArgs) => ({ action: "execute", args: { ...rawArgs, action: "execute" } }),
    },
    {
      toolName: "civil3d_query",
      displayName: "Civil 3D Query C#",
      description:
        "Runs READ-ONLY C# code inside Civil 3D (transaction always rolled back; commands, saves, commits, file writes and Civil 3D calls or property assignments that change data are blocked). " +
        "No approval needed — use it freely to inspect drawings, find objects, and compute values. " + CHECK_EXISTING_FIRST + " " + SCRIPT_GLOBALS_HELP,
      inputShape: {
        code: z.string().min(1).describe("C# script body. End with `return ...;`."),
        args: ScriptArgsSchema.optional().describe("Named inputs readable in code via Args."),
        description: z.string().max(500).optional().describe("One-line summary for the audit log."),
        timeoutSeconds: TimeoutSecondsSchema,
      },
      supportedActions: ["query"],
      resolveAction: (rawArgs) => ({ action: "query", args: { ...rawArgs, action: "query" } }),
    },
    {
      toolName: "acad_command",
      displayName: "AutoCAD Command",
      description:
        "Runs a native AutoCAD/Civil 3D command-line command with its prompt responses, e.g. " +
        "[\"_.-LAYER\",\"_M\",\"C-ROAD\",\"\"] or [\"_.ZOOM\",\"_E\"] or [\"_.LINE\",{\"x\":0,\"y\":0},{\"x\":10,\"y\":5},\"\"]. " +
        "Use \"\" for Enter, '_.' prefixes for language-independent names, and dash-prefixed names (-LAYER, -PURGE) to avoid dialogs. " +
        "A command that writes a file (SAVEAS, WBLOCK, EXPORT, DXFOUT, PLOT to a file, ...) first opens a window in Civil 3D asking the user, showing the path; if they don't allow it, nothing runs (CIVIL3D.USER_DECLINED). " +
        "Answer an object prompt (\"Select a section view\") with {\"handle\":\"5687F\"} and a \"Select objects\" prompt with " +
        "{\"handles\":[\"562E0\",\"562DE\"]} followed by \"\": the objects go in directly, as a click would, without being on screen " +
        "(a typed point at an object prompt is refused or misses). Handles come from the active drawing (civil3d_query). " +
        "E.g. [\"_.PROJECTOBJECTSTOSECT\",{\"handles\":[...points]},\"\",{\"handle\":\"<section view>\"}]. A command that opens a " +
        "dialog waits for it; give dialog {\"title\":\"Project Objects To Section View\",\"press\":\"OK\"} (exact window title and " +
        "button caption) and the plugin presses that button itself, only in that window, only during this command; the " +
        "answer's dialog.pressed says whether it did. Without it, or when nothing matched, the user answers the dialog. " +
        "The answer says how it went: completed, commands (each command that ran: ended, cancelled or failed) and commandLines (what " +
        "it printed; the newest line can be missing). File windows are kept shut, so a command that asks for a file asks on the " +
        "command line instead. Verify results with civil3d_query. When the command is still waiting for input after " +
        "the answers, the answer says completed:false with stillRunning and lastCommandLines: tell the user (they finish it or press " +
        "Esc) instead of building on it; a command that keeps asking for the next one ends with cancelIfWaiting=true. Prefer civil3d_execute for anything the API can do. " +
        "Protected action (approval flow). Shell, NETLOAD, AutoLISP and similar commands are blocked.",
      inputShape: {
        command: CommandSchema.describe("Command name, or an array of command name followed by prompt responses (strings, numbers, booleans, {x,y,z} points, {handle} objects or {handles} selections)."),
        dialog: DialogAnswerSchema.optional().describe("A dialog the command opens and the button to press in it: {title (exact window title), press (button caption, e.g. OK), times? (1-20, default 1)}."),
        cancelIfWaiting: z.boolean().optional().describe("Press Esc for the command when the answers run out and it is still asking, instead of leaving it for the user (default false). What it already made stays."),
      },
      supportedActions: ["command"],
      resolveAction: (rawArgs) => ({ action: "command", args: { ...rawArgs, action: "command" } }),
    },
    {
      toolName: "civil3d_skills",
      displayName: "Civil 3D Skills",
      description:
        "Verified, step-by-step recipes for Civil 3D work: when to use each one, the user's rules, the pitfalls found on real drawings, " +
        "and the C# script. At the start of each chat read basics 'working_safely_in_civil3d'. Search BEFORE writing new code for " +
        "civil3d_execute/civil3d_query. Read: action=list (optional category), search (query), read (skillName). " +
        "Learn (the user's library, survives releases; add, never delete): write (skillName, description, content = markdown with " +
        "when-to-use, rules, pitfalls and a ```csharp block; optional category, requiresWrite, parameters) creates or improves a skill " +
        "verified on the running Civil 3D release (the previous version is archived; writing a built-in skill's name saves the user's version, " +
        "which then replaces it); append_version_section (skillName, content) adds what's different on this release to a skill verified on another " +
        "release (overwriting such a skill is refused); retire (skillName) archives a user skill. " +
        "Ask the user before learning; offer it when a multi-step task worked and the user is happy. Learning never changes the drawing.",
      inputShape: {
        action: z.enum(["list", "search", "read", "write", "append_version_section", "retire"]),
        category: z.string().optional(),
        query: z.string().optional(),
        skillName: z.string().optional(),
        description: z.string().optional(),
        content: z.string().optional(),
        requiresWrite: z.boolean().optional(),
        parameters: z.array(SkillParameterSchema).optional(),
      },
      supportedActions: ["skills_list", "skills_search", "skills_read", "skills_write", "skills_append_version_section", "skills_retire"],
      // The action names a caller sends (resolveAction adds the prefix). 2026-12-10, from the server audit: without
      // them the catalog listed skills_list, which civil3d_orchestrate sent as skills_skills_list. Same on the
      // knowledge tools below, civil3d_script, civil3d_session and civil3d_slope_analysis.
      operations: ["list", "search", "read", "write", "append_version_section", "retire"],
      resolveAction: (rawArgs) => {
        const action = `skills_${String(rawArgs.action ?? "")}`;
        return { action, args: { ...rawArgs, action } };
      },
    },
    {
      toolName: "civil3d_preferences",
      displayName: "Civil 3D Preferences",
      description:
        "The user's standing rules (e.g. 'we plot at 1\" = 30\''; 'never move COGO points'; 'hide group is HIDDEN POINTS'). They come " +
        "with the 'working_safely_in_civil3d' skill, which every chat reads first. action=list; add (rule) when the user states a standing rule or standard for " +
        "working in Civil 3D; update (id, rule); remove (id) when the user retracts one. Ask before adding or changing. Engineering practice " +
        "that holds in any program (minimum slopes, structure naming, the survey datum) goes in civil3d_practices; facts about one job in " +
        "civil3d_project_notes.",
      inputShape: {
        action: z.enum(["list", "add", "update", "remove"]),
        rule: z.string().optional(),
        id: z.string().optional(),
      },
      supportedActions: ["preferences_list", "preferences_add", "preferences_update", "preferences_remove"],
      operations: ["list", "add", "update", "remove"],
      resolveAction: (rawArgs) => {
        const action = `preferences_${String(rawArgs.action ?? "")}`;
        return { action, args: { ...rawArgs, action } };
      },
    },
    {
      toolName: "civil3d_memory",
      displayName: "Civil 3D Lessons",
      description:
        "Lessons: short gotchas and facts learned while working (e.g. 'setting CogoPoint.LabelLocation on a dragged label is applied " +
        "relative to the old drag; call ResetLabelLocation first'). Each is stamped with the Civil 3D release and tagged with topics " +
        "(API names, tools, subjects); matching lessons are returned automatically with civil3d_execute/civil3d_query results and skill " +
        "reads. action=record (lesson, topics) right after you discover something non-obvious; search (query, optional); remove (id) only " +
        "for a wrong lesson from the running release (lessons from other releases and built-in lessons are kept). Lessons must be GENERAL " +
        "(useful on any project): no drawing names, point numbers, coordinates, dates, point group/layer names or site features. " +
        "Put facts about one job in civil3d_project_notes and program-independent engineering practice in civil3d_practices instead.",
      inputShape: {
        action: z.enum(["record", "search", "remove"]),
        lesson: z.string().optional(),
        topics: z.array(z.string()).optional(),
        query: z.string().optional(),
        id: z.string().optional(),
      },
      supportedActions: ["memory_record", "memory_search", "memory_remove"],
      operations: ["record", "search", "remove"],
      resolveAction: (rawArgs) => {
        const action = `memory_${String(rawArgs.action ?? "")}`;
        return { action, args: { ...rawArgs, action } };
      },
    },
    {
      toolName: "civil3d_project_notes",
      displayName: "Civil 3D Project Notes",
      description:
        "What is known about ONE job, from the suite's project database on this computer (<shared folder>\\projects\\<job>.db, shared with " +
        "Project Analyzer, which reads the job folder, and TBC MCP; never in general lessons or skills). A job is matched by folder: the " +
        "active drawing belongs to the job whose folder contains it; a short overview comes back with the first civil3d_execute/civil3d_query " +
        "result of a session. Read: overview (key facts, newest facts, open questions, rules, high checks, people, practices); search (query: " +
        "words or codes like MH-3, 12+50, C-104; searches the text of every file and the facts); file (file: id or path in the job folder; " +
        "details, summary, references, facts citing it, start of its text); entity (entity: a person, organization, structure, sheet or " +
        "document); timeline (optional from, to: YYYY[-MM[-DD]]); locate (path written in a file, e.g. an xref: job folders are usually " +
        "COPIES, so paths in files point at the original location; this says where the file is in the copy, or that it isn't known: then ask " +
        "the user rather than guess); latest (file: a name or path, e.g. C-101; optional near: words about its folder, e.g. 'phase 2 " +
        "area b') = the latest version of a file on the drive (the one modified last), its older versions and full paths; drawings already " +
        "open come first, so check civil3d_drawing list_open before this; checks (what Project Analyzer found worth a look: missing files, " +
        "unanswered RFIs, amounts that don't add up; high first; optional severity high|medium|info, kind, limit default 50); changes " +
        "(requirement changes such as 'going forward' or 'revised spec', and file changes an update found, newest first; optional since " +
        "YYYY[-MM[-DD]], default 30 days back, file, limit); list (this tool's own notes and the job's folders). User " +
        "knowledge, the user's own documents for the job " +
        "(proposal guidelines, building-type requirements, standards, code books) in <shared folder>\\projects\\<job>\\User Knowledge\\: files " +
        "lists them (readByAnalyzer, readableHere); read (file: its path there; optional maxChars, default 20000, and offset) returns its " +
        "text; search and overview cover them too. Follow a document that applies to the task and name it; when it conflicts with a fact, " +
        "a practice or the drawings, tell the user. Job lessons, this job's own lessons (how this job does a deliverable, the user's " +
        "method and decisions for it), are Markdown documents in <shared folder>\\projects\\<job>\\Job Lessons\\: lessons lists them; " +
        "lesson_read (file: its name; optional maxChars, offset) returns one; lesson_write (file: a plain name such as 'Daily field " +
        "import.md'; content: the whole document in Markdown) creates or replaces one (the old version is kept). Read the lessons that " +
        "apply before working on the job. When the user wants a lesson or method kept for this job only, write a job lesson (one " +
        "document per topic, updated rather than added to in pieces), not database notes and not the User Knowledge folder, and don't " +
        "also make a general lesson or skill unless the user asks. Write (only this tool's own notes and folders): link (project, optional folder; default the " +
        "active drawing's folder) creates the job or adds a folder; unlink (project, folder); add (note: one line, one statement; optional " +
        "topics, source drawing|user, supersedes = the id of another tool's fact it corrects); update (id, note, optional topics); remove (id) " +
        "retires a note (kept, hidden). All take an optional project (default: the active drawing's job). Ask the user before adding or " +
        "changing. Write references as 2026-10-03, 12+50, MH-3, C-104, RFI 12. REFERENCE ONLY: the database is a snapshot of the job's " +
        "files as of the last Project Analyzer run, for finding and understanding things; never use its coordinates, elevations, points, " +
        "stations, quantities or text as data for editing or importing: take those from the current source file the user names, or ask " +
        "which file is current (every read answer repeats this as referenceOnly). Paths: a job can have more than one folder; a path " +
        "starting with <job folder: NAME>\\ is in that other folder of the job (file gives onDisk, locate the path on this computer), one " +
        "starting with <outlook>\\ is an email read from Outlook (no file on disk), <user knowledge>\\ the user's own documents. A latest or locate answer points at a file: open " +
        "and read that file, and confirm with the user that it is the current one.",
      inputShape: {
        action: z.enum([
          "overview", "search", "file", "entity", "timeline", "locate", "latest", "checks", "changes", "list", "link", "unlink", "add", "update", "remove",
          "files", "read", "lessons", "lesson_read", "lesson_write",
        ]),
        content: z.string().optional(),
        near: z.string().optional(),
        severity: z.string().optional(),
        kind: z.string().optional(),
        since: z.string().optional(),
        project: z.string().optional(),
        folder: z.string().optional(),
        note: z.string().optional(),
        id: z.string().optional(),
        topics: z.array(z.string()).optional(),
        supersedes: z.string().optional(),
        source: z.enum(["drawing", "user"]).optional(),
        query: z.string().optional(),
        file: z.string().optional(),
        entity: z.string().optional(),
        from: z.string().optional(),
        to: z.string().optional(),
        path: z.string().optional(),
        limit: z.number().int().optional(),
        maxChars: z.number().int().optional(),
        offset: z.number().int().optional(),
      },
      supportedActions: [
        "project_overview", "project_search", "project_file", "project_entity", "project_timeline", "project_locate", "project_latest",
        "project_checks", "project_changes", "project_list", "project_link", "project_unlink", "project_add", "project_update", "project_remove", "project_files",
        "project_read", "project_lessons", "project_lesson_read", "project_lesson_write",
      ],
      operations: [
        "overview", "search", "file", "entity", "timeline", "locate", "latest", "checks", "changes", "list", "link", "unlink", "add", "update", "remove",
        "files", "read", "lessons", "lesson_read", "lesson_write",
      ],
      resolveAction: (rawArgs) => {
        const action = `project_${String(rawArgs.action ?? "")}`;
        return { action, args: { ...rawArgs, action } };
      },
    },
    {
      toolName: "civil3d_practices",
      displayName: "Good Practices",
      description:
        "Good practices: engineering and company practice that holds on every job and in every program (e.g. 'storm pipe minimum slope is " +
        "0.5%', 'label structures MH-n, CB-n', 'survey in NAD83 Illinois East'), shared with Project Analyzer and TBC MCP in " +
        "<shared folder>\\practices.json and given with the 'working_safely_in_civil3d' skill, which every chat reads first. action=list (optional includeRetired); search " +
        "(query); add (practice: one line; optional topics) when the user states one; update (id, practice, optional topics) and remove (id; " +
        "retires it, kept) only for practices Civil 3D MCP added (source civil3d); the other tools' entries are read-only. Ask the user " +
        "before adding or changing. Not for facts about one job (civil3d_project_notes) or how to drive Civil 3D (civil3d_preferences, " +
        "civil3d_memory, civil3d_skills); a practice that names a job, its folders or files is refused.",
      inputShape: {
        action: z.enum(["list", "search", "add", "update", "remove"]),
        practice: z.string().optional(),
        topics: z.array(z.string()).optional(),
        query: z.string().optional(),
        id: z.string().optional(),
        includeRetired: z.boolean().optional(),
      },
      supportedActions: ["practices_list", "practices_search", "practices_add", "practices_update", "practices_remove"],
      operations: ["list", "search", "add", "update", "remove"],
      resolveAction: (rawArgs) => {
        const action = `practices_${String(rawArgs.action ?? "")}`;
        return { action, args: { ...rawArgs, action } };
      },
    },
    {
      toolName: "civil3d_script",
      displayName: "Civil 3D Saved Scripts",
      description:
        "Manages reusable C# scripts for repetitive tasks, stored as editable .csx files on the user's machine. " +
        "action=save (name, description, code, mode write|read, typed parameters [{name,type,required,default,description}] read via Args), " +
        "list (optional query), get (name, returns code), run (name, args), delete (name), compile (code, mode — check code without running), " +
        "status (scripts folder, sandbox, timeout), api (query words: look up the Autodesk types and members a script can call; a word " +
        "that is a type's name lists its members, e.g. query=\"Alignment StationOffset\"; type, inherited, limit). Save a script once a civil3d_execute/civil3d_query snippet works and the task is likely to recur; " +
        "search with action=list before writing new code. Users can also run saved scripts in Civil 3D by typing MCPRUN. " +
        "Nothing is lost: save with overwrite=true archives the previous version (scripts/_archive) and bumps its version, and delete " +
        "retires the script to the archive. save, run and delete are protected actions (approval flow).",
      inputShape: {
        action: z.enum(["save", "list", "get", "run", "delete", "compile", "status", "api"]),
        name: z.string().optional(),
        description: z.string().optional(),
        code: z.string().optional(),
        mode: ModeSchema.optional(),
        parameters: z.array(ScriptParameterSchema).optional(),
        overwrite: z.boolean().optional(),
        args: ScriptArgsSchema.optional(),
        query: z.string().optional(),
        type: z.string().optional().describe("action=api: a type (simple or full name) whose members to list."),
        inherited: z.boolean().optional().describe("action=api: include members of base types."),
        limit: z.number().int().min(1).max(50).optional().describe("action=api: most results (default 20)."),
        timeoutSeconds: TimeoutSecondsSchema,
        requireSaved: RequireSavedSchema,
        backup: BackupSchema,
        changeItems: ChangeItemsSchema,
      },
      supportedActions: ["script_save", "script_list", "script_get", "script_run", "script_delete", "compile", "status", "api"],
      operations: ["save", "list", "get", "run", "delete", "compile", "status", "api"],
      resolveAction: (rawArgs) => {
        const raw = String(rawArgs.action ?? "");
        const action = raw === "compile" || raw === "status" || raw === "api" ? raw : `script_${raw}`;
        return { action, args: { ...rawArgs, action } };
      },
    },
  ],
};
