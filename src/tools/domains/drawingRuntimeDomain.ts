// Drawing domain: the `civil3d_drawing` tool plus the aliases `get_drawing_info`, `get_selected_civil_objects_info`
// and `list_civil_object_types`. Listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts).
// Mostly one call each to DrawingCommands.cs (getDrawingInfo, getDrawingSettings, getSelectedCivilObjectsInfo,
// listCivilObjectTypes, listOpenDrawings, activateDrawing, newDrawing, saveDrawing, undoDrawing, redoDrawing) and
// CommandLineMonitor.cs (getCommandLine), and ViewImageCommands.cs (getViewImage: a PNG of the current tab for the AI). `open` runs in Node (openDrawing.ts): it looks the name up among the open
// drawings and in the job's project database, then asks the plugin to switch or open.
// Approval: new, save, undo and redo match the always-approve names in approvalPolicy.ts and need an approvalToken;
// switch, open and select are "manage" but safe to retry, so they don't (they change no drawing data). The rest are reads.
// getDrawingInfo is also what approvalPolicy.ts hashes for the drawing fingerprint bound to every token.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";
import { openDrawingByName } from "../openDrawing.js";

/**
 * Undo, then the check of it (UndoGuard.cs). The plugin queues UNDO and answers before it runs, so the answer is
 * followed by a few short polls of getUndoCheck: once UNDO has ended, `verified` says whether everything the AI's
 * changes added is gone and everything they erased is back (idea from meococ/765T-Forge, MIT, written fresh,
 * 2026-12-10); `ok` is null when they only changed objects that were already there, which can't be checked. A forced
 * undo has no check; a check not done within about 5 s comes back as not confirmed. A change to a surface that was
 * already there is undone only with `undoSurfaceEdits` (Civil 3D's undo of one crashed 2025; UndoGuard.Plan).
 */
export async function undoAndCheck(steps: number, force: boolean, undoSurfaceEdits = false, wait: (ms: number) => Promise<void> = (ms) => new Promise((resolve) => setTimeout(resolve, ms))): Promise<unknown> {
  return await withApplicationConnection(async (appClient) => {
    const answer = await appClient.sendCommand("undoDrawing", { steps, force, undoSurfaceEdits }) as Record<string, unknown> | null;
    const checkId = typeof answer?.checkId === "number" ? answer.checkId : undefined;
    if (!answer || checkId === undefined) return answer;
    let verified: Record<string, unknown> = { done: false, note: "Civil 3D hadn't finished the undo within 5 s, so it isn't confirmed: check the drawing before building on it." };
    for (let attempt = 0; attempt < 20; attempt++) {
      await wait(250);
      try {
        const check = await appClient.sendCommand("getUndoCheck", { checkId }) as Record<string, unknown> | null;
        if (check?.done) {
          verified = check;
          break;
        }
      } catch {
        break;
      }
    }

    return { ...answer, verified };
  });
}

const DrawingInfoResponseSchema = z.object({ fileName: z.string().optional(), filePath: z.string().optional(), coordinateSystem: z.string().nullable().optional(), linearUnits: z.enum(["feet", "meters", "other"]).optional(), angularUnits: z.enum(["degrees", "radians", "grads"]).optional(), unsavedChanges: z.boolean().optional(), readOnly: z.boolean().optional(), objectCounts: z.object({ surfaces: z.number().optional(), alignments: z.number().optional(), profiles: z.number().optional(), corridors: z.number().optional(), pipeNetworks: z.number().optional(), points: z.number().optional(), parcels: z.number().optional() }).optional(), drawingName: z.string().optional(), projectName: z.string().nullable().optional(), units: z.string().optional() });
const DrawingSettingsResponseSchema = z.object({ coordinateSystem: z.string().nullable().optional(), coordinateZone: z.string().nullable().optional(), datum: z.string().nullable().optional(), dimensionScale: z.number().optional(), elevationReference: z.string().nullable().optional(), defaultLayer: z.string().optional(), defaultStyles: z.object({ surface: z.string().nullable().optional(), alignment: z.string().nullable().optional(), profile: z.string().nullable().optional(), corridor: z.string().nullable().optional(), pipeNetwork: z.string().nullable().optional() }).optional() });
// Labels, leaders and other unnamed objects come back with name/description null.
/** The selection: at most `limit` rows, with how many are selected in all (it used to be a bare list cut at 100 without a word). A block reference is named by its block (a dynamic block by its real name). */
const SelectedCivilObjectsResponseSchema = z.object({ objects: z.array(z.object({ handle: z.string(), objectType: z.string(), name: z.string().nullish(), description: z.string().nullish(), layer: z.string().nullish() }).passthrough()), total: z.number(), returned: z.number(), truncated: z.boolean() }).passthrough();
const CivilObjectTypesResponseSchema = z.array(z.string());
const GenericResponseSchema = z.object({}).passthrough();

const DrawingInfoArgs = z.object({ action: z.literal("info") });
const DrawingNewArgs = z.object({ action: z.literal("new"), templatePath: z.string().optional() });
/** `copy: true` (needs saveAs) writes a copy and keeps the user in the original drawing, its unsaved state untouched. */
const DrawingSaveArgs = z.object({ action: z.literal("save"), saveAs: z.string().optional(), overwrite: z.boolean().optional(), copy: z.boolean().optional() });
const DrawingUndoArgs = z.object({ action: z.literal("undo"), steps: z.number().int().min(1).max(10).optional(), force: z.boolean().optional(), undoSurfaceEdits: z.boolean().optional() });
const HistoryArgs = z.object({ action: z.literal("history"), limit: z.number().int().min(1).max(200).optional() });
/** Leaves these objects selected for the user (an empty list clears the selection). */
const SelectArgs = z.object({ action: z.literal("select"), handles: z.array(z.string().regex(/^[0-9A-Fa-f]{1,16}$/)).max(5000) });
const DrawingRedoArgs = z.object({ action: z.literal("redo"), steps: z.number().int().min(1).max(10).optional() });
const DrawingSettingsArgs = z.object({ action: z.literal("settings") });
const SelectedObjectsArgs = z.object({ action: z.literal("selected_objects_info"), limit: z.number().optional() });
const ObjectTypesArgs = z.object({ action: z.literal("list_object_types") });
const ListOpenArgs = z.object({ action: z.literal("list_open") });
const SwitchArgs = z.object({ action: z.literal("switch"), name: z.string().min(1).max(260) });
const OpenArgs = z.object({ action: z.literal("open"), name: z.string().min(1).max(260).optional(), path: z.string().min(1).max(1_000).optional(), near: z.string().max(200).optional(), project: z.string().max(200).optional(), readOnly: z.boolean().optional() })
  .refine((args) => !!(args.name || args.path), { message: "Give name or path." });
/** A whole-drawing picture in about budgetBytes of JSON (SummarizeDrawingAsync): counts by type and layer, Civil 3D objects, xrefs, layouts; what was trimmed is listed. */
const SummaryArgs = z.object({ action: z.literal("summary"), budgetBytes: z.number().int().min(1000).max(50000).optional() });
const CommandLineArgs = z.object({ action: z.literal("command_line"), lines: z.number().int().min(1).max(200).optional() });
const WindowSchema = z.object({ minX: z.number(), minY: z.number(), maxX: z.number(), maxY: z.number() });
const ViewImageArgs = z.object({
  action: z.literal("view_image"),
  area: z.enum(["display", "extents", "window"]).optional(),
  window: WindowSchema.optional(),
  maxPixels: z.number().int().min(320).max(4000).optional(),
  plotStyleTable: z.string().min(1).max(260).optional(),
}).refine((args) => args.area !== "window" || args.window !== undefined, { message: "area=window needs window {minX, minY, maxX, maxY}." });

/** Words across the drawing (TextCommands.cs). `replace` in find_text only shows what replace_text would write. */
const TextSearchShape = {
  find: z.string().min(1).max(1000),
  matchCase: z.boolean().optional(),
  wholeWord: z.boolean().optional(),
  space: z.string().min(1).optional(),
  layers: z.array(z.string().min(1)).max(200).optional(),
  includeBlocks: z.boolean().optional(),
  limit: z.number().int().min(1).max(2000).optional(),
};
const FindTextArgs = z.object({ action: z.literal("find_text"), ...TextSearchShape, replace: z.string().max(5000).optional() });
const ReplaceTextArgs = z.object({ action: z.literal("replace_text"), ...TextSearchShape, replace: z.string().max(5000) });
const CheckFontsArgs = z.object({ action: z.literal("check_fonts") });
const BlockAttributesArgs = z.object({ action: z.literal("block_attributes"), blockName: z.string().min(1).optional(), space: z.string().min(1).optional(), limit: z.number().int().min(1).max(2000).optional() });
const SetBlockAttributesArgs = z.object({
  action: z.literal("set_block_attributes"),
  values: z.record(z.string(), z.string().max(5000)),
  handles: z.array(z.string().regex(/^[0-9A-Fa-f]{1,16}$/)).max(5000).optional(),
  blockName: z.string().min(1).optional(),
  space: z.string().min(1).optional(),
  replaceFields: z.boolean().optional(),
}).refine((args) => !!args.handles?.length !== !!args.blockName, { message: "Give handles (the inserts) or blockName (every insert of it), one of the two." });
/** An aerial or scan where its world file puts it (ImageCommands.cs). */
const AttachImageArgs = z.object({
  action: z.literal("attach_image"),
  imagePath: z.string().min(1).max(1_000),
  worldFile: z.string().min(1).max(1_000).optional(),
  coordinateFactor: z.number().positive().optional(),
  layer: z.string().min(1).optional(),
  fade: z.number().int().min(0).max(100).optional(),
  name: z.string().min(1).max(255).optional(),
  dryRun: z.boolean().optional(),
});
/** A window with a list the user clicks through (FindingsWindow.cs). It opens a window, so only when the user asks. */
const FindingSchema = z.object({ title: z.string().min(1).max(200), note: z.string().max(1000).optional(), handle: z.string().regex(/^[0-9A-Fa-f]{1,16}$/).optional(), x: z.number().optional(), y: z.number().optional() });
const ShowFindingsArgs = z.object({
  action: z.literal("show_findings"),
  title: z.string().min(1).max(100).optional(),
  findings: z.array(FindingSchema).min(1).max(500),
  viewWidth: z.number().positive().optional(),
});

export const DRAWING_RUNTIME_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "drawing",
  actions: {
    // Reads: info, settings, selected_objects_info, list_open, command_line, list_object_types, summary (summarizeDrawing).
    // Writes needing approval: new (newDrawing), save (saveDrawing, saveAs path checked by the plugin's FileBoundary),
    // undo (undoDrawing; undoes only the AI's own changes, UndoGuard.cs; refuses when the user's work or a change that ran
// AutoCAD commands is in the way, unless force=true), redo.
    info: { action: "info", inputSchema: DrawingInfoArgs, responseSchema: DrawingInfoResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["getDrawingInfo"], execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getDrawingInfo", {})) },
    new: { action: "new", inputSchema: DrawingNewArgs, responseSchema: GenericResponseSchema, capabilities: ["create", "manage"], requiresActiveDrawing: false, safeForRetry: false, pluginMethods: ["newDrawing"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("newDrawing", { templatePath: args.templatePath })) },
    save: { action: "save", inputSchema: DrawingSaveArgs, responseSchema: GenericResponseSchema, capabilities: ["edit", "manage"], requiresActiveDrawing: false, safeForRetry: false, pluginMethods: ["saveDrawing"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("saveDrawing", { saveAs: args.saveAs, overwrite: args.overwrite ?? false, copy: args.copy ?? false })) },
    undo: { action: "undo", inputSchema: DrawingUndoArgs, responseSchema: GenericResponseSchema, capabilities: ["edit", "manage"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["undoDrawing", "getUndoCheck"], execute: async (args) => await undoAndCheck(Number(args.steps ?? 1), Boolean(args.force ?? false), args.undoSurfaceEdits === true) },
    redo: { action: "redo", inputSchema: DrawingRedoArgs, responseSchema: GenericResponseSchema, capabilities: ["edit", "manage"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["redoDrawing"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("redoDrawing", { steps: args.steps ?? 1 })) },
    settings: { action: "settings", inputSchema: DrawingSettingsArgs, responseSchema: DrawingSettingsResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["getDrawingSettings"], execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getDrawingSettings", {})) },
    selected_objects_info: { action: "selected_objects_info", inputSchema: SelectedObjectsArgs, responseSchema: SelectedCivilObjectsResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["getSelectedCivilObjectsInfo"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getSelectedCivilObjectsInfo", { limit: args.limit || 100 })) },
    list_open: { action: "list_open", inputSchema: ListOpenArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["listOpenDrawings"], execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listOpenDrawings", {})) },
    // Switching tabs changes no drawing data and is idempotent, so it needs no approval.
    history: { action: "history", inputSchema: HistoryArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["getUndoHistory"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getUndoHistory", { limit: args.limit })) },
    select: { action: "select", inputSchema: SelectArgs, responseSchema: GenericResponseSchema, capabilities: ["manage"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["selectObjects"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("selectObjects", { handles: args.handles })) },
    switch: { action: "switch", inputSchema: SwitchArgs, responseSchema: GenericResponseSchema, capabilities: ["manage"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["activateDrawing"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("activateDrawing", { name: args.name })) },
    // Opening a drawing changes no drawing data (read-only when someone else has it open), so it needs no approval.
    open: { action: "open", inputSchema: OpenArgs, responseSchema: GenericResponseSchema, capabilities: ["manage"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["listOpenDrawings", "activateDrawing", "openDrawing"], execute: async (args) => await openDrawingByName({ name: args.name as string | undefined, path: args.path as string | undefined, near: args.near as string | undefined, project: args.project as string | undefined, readOnly: args.readOnly as boolean | undefined }) },
    // Read outside the request queue, so it also works when a request is stuck behind a command or dialog.
    command_line: { action: "command_line", inputSchema: CommandLineArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["getCommandLine"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getCommandLine", { lines: args.lines ?? 30 })) },
    // A PNG of the current tab (ViewImageCommands.cs): plotted to the plugin's temp folder and deleted after reading,
    // no drawing object changed, no tab switched, read path (no undo step). domainRuntime sends it as an image block.
    view_image: { action: "view_image", inputSchema: ViewImageArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["getViewImage"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getViewImage", { area: args.area ?? "display", window: args.window, maxPixels: args.maxPixels ?? 1600, plotStyleTable: args.plotStyleTable })) },
    // Words, fonts and block attributes (TextCommands.cs): find_text, check_fonts and block_attributes read; the other two write.
    find_text: { action: "find_text", inputSchema: FindTextArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["findDrawingText"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("findDrawingText", { find: args.find, replace: args.replace, matchCase: args.matchCase, wholeWord: args.wholeWord, space: args.space, layers: args.layers, includeBlocks: args.includeBlocks, limit: args.limit })) },
    replace_text: { action: "replace_text", inputSchema: ReplaceTextArgs, responseSchema: GenericResponseSchema, capabilities: ["edit"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["replaceDrawingText"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("replaceDrawingText", { find: args.find, replace: args.replace, matchCase: args.matchCase, wholeWord: args.wholeWord, space: args.space, layers: args.layers, includeBlocks: args.includeBlocks, limit: args.limit })) },
    check_fonts: { action: "check_fonts", inputSchema: CheckFontsArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["checkFonts"], execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("checkFonts", {})) },
    block_attributes: { action: "block_attributes", inputSchema: BlockAttributesArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["listBlockAttributes"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listBlockAttributes", { blockName: args.blockName, space: args.space, limit: args.limit })) },
    set_block_attributes: { action: "set_block_attributes", inputSchema: SetBlockAttributesArgs, responseSchema: GenericResponseSchema, capabilities: ["edit"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["setBlockAttributes"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("setBlockAttributes", { values: args.values, handles: args.handles, blockName: args.blockName, space: args.space, replaceFields: args.replaceFields })) },
    summary: { action: "summary", inputSchema: SummaryArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["summarizeDrawing"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("summarizeDrawing", { budgetBytes: args.budgetBytes })) },
    attach_image: { action: "attach_image", inputSchema: AttachImageArgs, responseSchema: GenericResponseSchema, capabilities: ["create", "import"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["attachImage"], readOnlyWhen: (args) => args.dryRun === true, execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("attachImage", { imagePath: args.imagePath, worldFile: args.worldFile, coordinateFactor: args.coordinateFactor, layer: args.layer, fade: args.fade, name: args.name, dryRun: args.dryRun })) },
    // Opens a window beside the drawing and changes nothing in it, so it needs no approval; the description says when to use it.
    show_findings: { action: "show_findings", inputSchema: ShowFindingsArgs, responseSchema: GenericResponseSchema, capabilities: ["manage"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["showFindings"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("showFindings", { title: args.title, findings: args.findings, viewWidth: args.viewWidth })) },
    list_object_types: { action: "list_object_types", inputSchema: ObjectTypesArgs, responseSchema: CivilObjectTypesResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: false, safeForRetry: true, pluginMethods: ["listCivilObjectTypes"], execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listCivilObjectTypes", {})) },
  },
  exposures: [
    { toolName: "civil3d_drawing", displayName: "Civil 3D Drawing", description: "Reads drawing state, settings, selection context, and document operations through a single domain tool. list_open lists the drawings open in this Civil 3D window; switch (name) makes another one the active tab, so tools act on it. open (name, e.g. C-101, or path; optional near: words about its folder, e.g. 'phase 2 area b'; readOnly) opens a drawing the way the user means it: an open drawing that matches comes first (it becomes the active tab); otherwise the latest version in the job's database (the DWG modified last) is opened, read-only when someone else has it open; the result says which file and why, and the older versions. When the result has choices, ask the user. The file must be inside the allowed folders (CIVIL3D_FILE_ROOTS); if it isn't, tell the user how to allow the job folder. To only read another drawing (e.g. a go-by), use Reference(name) in civil3d_query instead of switching. command_line (lines) shows the last command-line lines, the commands running now and recent command history; use it after running commands, and whenever a request is slow or reports that Civil 3D is busy. redo works right after undo, but a civil3d_query or civil3d_execute in between empties Civil 3D's redo list, so run redo first. undo (steps = how many of the AI's own changes, default 1) takes back only the AI's changes and says which, then checks that what they added is gone and what they erased is back (verified; tell the user when ok is false; ok null means the changes were only to objects already there, which isn't checked, so read them); it refuses when the user worked in the drawing after them (a command, Ctrl+Z, or an edit in the Properties palette or with grips: UNDO would revert the user's work), when the change ran AutoCAD commands (its undo effect isn't known), or when the AI made fewer changes; ask the user, then pass force=true only if they agree (steps are then raw undo steps). A change to a surface that was already there isn't undone at first: Civil 3D's own undo of one can close Civil 3D or leave the change in, so put the surface back by hand, or tell the user and pass undoSurfaceEdits=true. Survey database writes are on disk, not in the drawing: undo uses up their steps but their data stays (keptOnDisk in the answer): tell the user. history (limit) lists the undo and redo steps Civil 3D has now and which are the AI's own; it changes nothing and leaves redo working. select (handles) leaves those objects selected with grips on, so the user can see or use them; an empty list clears the selection. view_image returns a PNG picture of the current tab so you can look at the drawing (label overlaps, where things landed): area display (what the view shows now, default), extents, or window with window {minX, minY, maxX, maxY} in drawing units; maxPixels (default 1600, max 4000); plotStyleTable. It is plotted, so colours are as plotted; it changes nothing. Zoom first (or use window) to see detail. find_text finds words in text, multiline text, multileaders, dimension overrides, tables and block attributes in model space and every layout; with replace it shows what they would become. replace_text writes it in one undo step: show the user the find_text answer first, and use wholeWord for names and numbers. check_fonts lists fonts the drawing uses that this PC lacks. block_attributes lists block inserts with their attribute values and set_block_attributes changes them (by handles, or every insert of blockName). view_image's answer has window: the part of the drawing in the picture. attach_image places an aerial or scan (imagePath) where its world file says, behind everything else; dryRun first shows where it would land. show_findings opens a small window with a list of places (findings) the user can click through: only when the user asks for a list to click, never by yourself.", inputShape: { handles: z.array(z.string()).max(5000).optional().describe("select: object handles; [] clears the selection; set_block_attributes: the inserts to change"), action: z.enum(["info", "new", "save", "undo", "redo", "history", "select", "settings", "selected_objects_info", "list_object_types", "list_open", "switch", "open", "command_line", "view_image", "summary", "find_text", "replace_text", "check_fonts", "block_attributes", "set_block_attributes", "attach_image", "show_findings"]), imagePath: z.string().optional().describe("attach_image: the picture (tif, jpg, png, bmp, sid, ecw, jp2)"), worldFile: z.string().optional().describe("attach_image: its world file, when it isn't beside the picture under the same name"), coordinateFactor: z.number().optional().describe("attach_image: multiply the world file's coordinates by this when they aren't in drawing units"), layer: z.string().optional().describe("attach_image: an existing layer (default the current one)"), fade: z.number().optional().describe("attach_image: 0 to 100"), dryRun: z.boolean().optional().describe("attach_image: only say where it would go"), findings: z.array(FindingSchema).optional().describe("show_findings: each {title, note, handle} or {title, note, x, y}"), title: z.string().optional().describe("show_findings: the window's title"), viewWidth: z.number().optional().describe("show_findings: how wide a view a click on a point shows, in drawing units (default 100)"), find: z.string().optional().describe("find_text, replace_text: the words to look for"), replace: z.string().optional().describe("replace_text: the new words (\"\" takes them out); find_text: show what they would become"), matchCase: z.boolean().optional().describe("find_text, replace_text: default false"), wholeWord: z.boolean().optional().describe("find_text, replace_text: MH-1 isn't found in MH-12 (default false)"), space: z.string().optional().describe("find_text, replace_text, block_attributes, set_block_attributes: Model or a layout name (default everywhere)"), layers: z.array(z.string()).optional().describe("find_text, replace_text: only these layers, * and ? allowed"), includeBlocks: z.boolean().optional().describe("find_text, replace_text: also text drawn inside block definitions, which changes every insert"), blockName: z.string().optional().describe("block_attributes: which block (* and ? allowed); set_block_attributes: every insert of it"), values: z.record(z.string(), z.string()).optional().describe("set_block_attributes: {TAG: new text}"), replaceFields: z.boolean().optional().describe("set_block_attributes: write over an attribute that is a field"), budgetBytes: z.number().int().min(1000).max(50000).optional().describe("summary: about how many bytes the summary may take (default 4000)"), area: z.enum(["display", "extents", "window"]).optional(), window: WindowSchema.optional(), maxPixels: z.number().int().min(320).max(4000).optional(), plotStyleTable: z.string().optional(), name: z.string().optional(), path: z.string().optional(), near: z.string().optional(), project: z.string().optional(), readOnly: z.boolean().optional(), lines: z.number().int().min(1).max(200).optional(), templatePath: z.string().optional(), saveAs: z.string().optional(), overwrite: z.boolean().optional(), copy: z.boolean().optional().describe("save: write a copy to saveAs and stay in the original drawing"), steps: z.number().int().min(1).max(10).optional(), force: z.boolean().optional(), undoSurfaceEdits: z.boolean().optional().describe("undo: also undo a change to a surface that was already there (Civil 3D's undo of one can close Civil 3D: tell the user first)"), limit: z.number().optional() }, supportedActions: ["info", "new", "save", "undo", "redo", "history", "select", "settings", "selected_objects_info", "list_object_types", "list_open", "switch", "open", "command_line", "view_image", "summary", "find_text", "replace_text", "check_fonts", "block_attributes", "set_block_attributes", "attach_image", "show_findings"], resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }) },
    { toolName: "get_drawing_info", displayName: "Get Drawing Info", description: "Retrieves basic information about the active Civil 3D drawing.", inputShape: {}, supportedActions: ["info"], resolveAction: () => ({ action: "info", args: { action: "info" } }) },
    { toolName: "get_selected_civil_objects_info", displayName: "Get Selected Civil Objects Info", description: "Gets basic properties of currently selected Civil 3D objects.", inputShape: { limit: z.number().optional() }, supportedActions: ["selected_objects_info"], resolveAction: (rawArgs) => ({ action: "selected_objects_info", args: { action: "selected_objects_info", ...rawArgs } }) },
    { toolName: "list_civil_object_types", displayName: "List Civil Object Types", description: "Lists major Civil 3D object types available in the current context.", inputShape: {}, supportedActions: ["list_object_types"], resolveAction: () => ({ action: "list_object_types", args: { action: "list_object_types" } }) },
  ],
};
