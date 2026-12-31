/**
 * The plan production domain: `civil3d_plan_production` and one alias per action (`civil3d_sheet_set_list`,
 * `civil3d_sheet_add`, `civil3d_sheet_publish_pdf`, ...). The plugin side is PlanProductionCommands.cs and ViewportCommands.cs; domainRuntime.ts
 * turns these definitions into validated, approval-checked MCP tools. Every action forwards to one plugin method;
 * nothing runs in Node.
 *
 * A sheet set is a .dst file, handled by the plugin's SheetSetCom: `sheet_set_create` makes one, `sheet_set_list` finds
 * the ones beside the drawing, and `sheet_set_get_info`, `sheet_get_properties`, `sheet_add` and `sheet_set_export` take
 * its path as the name. `sheet_set_export` takes sheets from any number of drawings (each plotted from its saved file) and
 * publishes the same way as `sheet_publish_pdf`: AutoCAD's own batch plot
 * (-PUBLISH) in the background, each sheet with its own Page Setup, no viewer opened (PdfPublisher.cs, since 3.4.1:
 * the plugin's own plot engine crashed Civil 3D). It answers once the PDF is finished, or after about 100 s with
 * published false and a note while the job still runs. (The jobs domain's `publish_sheet_pdf` runs the same `publishSheetPdf`.) 
 * `view_frames_create` runs Civil 3D's own Create View Frames wizard out of sight (ViewFrameCreator.cs), as its API
 * can't make view frames. `plan_profile_sheet_create` makes sheets
 * along a road from a template's layout with ordinary layouts, viewports and profile views (PlanSheetCommands.cs), because
 * Civil 3D has no API for its Create Sheets wizard; it saves nothing and writes no file.
 *
 * Approval (approvalPolicy.ts): sheet_set_list, sheet_set_get_info, sheet_get_properties, sheet_points and view_frames_list are reads. Every other
 * supported action (create, add, view, publish, export) needs an approvalToken.
 */
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/** One .dst file: only `path` and `error` when the file couldn't be read. */
const SheetSetSummarySchema = z.object({
  path: z.string(),
  name: z.string().optional(),
  description: z.string().nullable().optional(),
  sheetCount: z.number().optional(),
  error: z.string().optional(),
});

const SheetDetailSchema = z.object({
  name: z.string(),
  number: z.string(),
  title: z.string().nullable(),
  layout: z.string().nullable(),
  drawing: z.string().nullable(),
  doNotPlot: z.boolean(),
});

/**
 * What `scale` means on a sheet (PlanProductionCommands.ViewportScale): as people say it, read with the sheet's paper
 * units and the drawing's units. It used to be 1/scale whatever the units, so 1:500 on a metric sheet was 1000 times
 * too small (from medmonie/civil3d-mcp's notes, 2026-12-04).
 */
const SCALE_NOTE = "The scale as people say it: 40 for 1\" = 40' (a feet drawing on an inch sheet), 500 for 1:500 (any other drawing and sheet, e.g. metres on a millimetre sheet). The answer's scaleMeans says how it was read.";

/** What sheets along a road need; `plan_profile_sheet_create`'s own arguments, and the same ones in the canonical shape. */
const planSheetShape = {
  alignmentName: z.string().describe("The road the sheets follow"),
  templatePath: z.string().describe("plan_profile_sheet_create: the .dwt or .dwg to copy the sheet from: a full path, or just the name of one of Civil 3D's own Plan Production templates (\"Civil 3D (Imperial) Plan and Profile.dwt\", also Plan only, Plan over Plan, Profile only, Profile over Profile, and (Metric))"),
  templateLayout: z.string().optional().describe("plan_profile_sheet_create: the layout in it (\"ARCH D Plan and Profile 40 Scale\"); left out, the answer lists them when there are several"),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  scale: z.number().positive().optional().describe("plan_profile_sheet_create: only to change the template's own scale, as people say it (40 for 1\" = 40', 500 for 1:500)"),
  sheetLength: z.number().positive().optional().describe("plan_profile_sheet_create: how much road each window shows; left out, as much as fits, up to a round station"),
  sheetName: z.string().optional().describe("plan_profile_sheet_create: the layouts are named this, a dash and a number (default the alignment's name)"),
  firstNumber: z.number().int().min(0).optional().describe("plan_profile_sheet_create: the first sheet's number (default 1)"),
  matchLines: z.boolean().optional().describe("plan_profile_sheet_create: draw match lines with the station and the next sheet's name (default true)"),
  profileX: z.number().optional().describe("plan_profile_sheet_create: where the new profile views go in the model, with profileY (default right of everything)"),
  profileY: z.number().optional(),
  profileViewStyle: z.string().optional(),
  bandSet: z.string().optional(),
  bandGroundProfile: z.string().optional().describe("plan_profile_sheet_create: the ground profile for the profile views' bands, when there are several"),
  bandDesignProfile: z.string().optional(),
  dryRun: z.boolean().optional().describe("plan_profile_sheet_create: only say which sheets there would be"),
};

/**
 * Every argument any `civil3d_plan_production` action takes, all optional except `action`: the one input schema MCP
 * clients see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalPlanProductionInputShape = {
  ...planSheetShape,
  action: z.enum([
    "sheet_set_list",
    "sheet_set_get_info",
    "sheet_set_create",
    "sheet_add",
    "sheet_get_properties",
    "sheet_view_create",
    "sheet_view_set_scale",
    "sheet_view_edit",
    "layout_edit",
    "sheet_points",
    "sheet_publish_pdf",
    "sheet_set_export",
    "view_frames_list",
    "view_frames_create",
    "plan_profile_sheet_create",
    "section_sheets_create",
    "layout_create",
    "page_setup_edit",
    "sheet_set_title_block",
  ]),
  sheetType: z.enum(["plan_and_profile", "plan", "profile"]).optional().describe("view_frames_create: default plan_and_profile"),
  rotateToNorth: z.boolean().optional().describe("view_frames_create: frames turned to north rather than along the road"),
  groupName: z.string().optional().describe("view_frames_create: the new view frame group's name"),
  replaceGroup: z.string().optional().describe("view_frames_create: a view frame group to take away first, to move frames to another alignment"),
  oldBlock: z.string().optional().describe("sheet_set_title_block: the block on the layout to swap; needed when it has more than one"),
  newBlock: z.string().optional().describe("sheet_set_title_block: a block of this drawing, or of titleBlockPath"),
  titleBlockPath: z.string().optional().describe("sheet_set_title_block: a .dwg or .dwt with the new title block; without newBlock its model space becomes the block"),
  name: z.string().optional(),
  description: z.string().optional(),
  sheetSetName: z.string().optional(),
  sheetName: z.string().optional(),
  sheetNumber: z.string().optional(),
  layoutName: z.string().optional(),
  alignmentName: z.string().optional(),
  templatePath: planSheetShape.templatePath.optional(),
  viewName: z.string().optional(),
  centerX: z.number().optional(),
  centerY: z.number().optional(),
  width: z.number().optional(),
  height: z.number().optional(),
  scale: z.number().optional().describe(SCALE_NOTE),
  station: z.number().optional().describe("sheet_view_create with alignmentName: the station to centre the viewport on (default the middle)."),
  rotateToAlignment: z.boolean().optional().describe("sheet_view_create with alignmentName: twist the view so the alignment runs left to right (default true)."),
  viewportHandle: z.string().optional(),
  on: z.boolean().optional().describe("sheet_view_edit: turn the viewport on or off"),
  worldX: z.number().optional().describe("sheet_view_edit: the drawing point to show in the middle, with worldY"),
  worldY: z.number().optional(),
  twistDegrees: z.number().optional().describe("sheet_view_edit: the view's twist about its middle, counterclockwise"),
  freezeLayers: z.array(z.string()).optional().describe("sheet_view_edit: layers to freeze in this viewport only"),
  thawLayers: z.array(z.string()).optional(),
  locked: z.boolean().optional(),
  newName: z.string().optional().describe("layout_edit: the layout tab's new name"),
  position: z.number().int().positive().optional().describe("layout_edit: where the tab goes, 1 = first after Model"),
  points: z.array(z.object({ x: z.number(), y: z.number() })).optional().describe("sheet_points: the points to convert"),
  to: z.enum(["paper", "world"]).optional().describe("sheet_points: paper (drawing to sheet, default) or world (sheet to drawing)"),
  layoutNames: z.array(z.string()).optional(),
  outputPath: z.string().optional(),
  overwrite: z.boolean().optional(),
  plotStyleTable: z.string().optional(),
  paperSize: z.string().optional().describe("layout_create, page_setup_edit: \"ARCH D\", \"ANSI B\", \"24x36\" (inches), \"A1\", \"841x594 mm\", or the plotter's own paper name; for the PDF actions, the plotter's own name"),
  orientation: z.enum(["landscape", "portrait"]).optional().describe("layout_create, page_setup_edit: with paperSize (default landscape)"),
  plotter: z.string().optional().describe("layout_create, page_setup_edit: a plotter of this PC (default DWG To PDF for a new layout)"),
  plotStyle: z.string().optional().describe("layout_create, page_setup_edit: a .ctb or .stb file of this PC, or none"),
  pageSetup: z.string().optional().describe("layout_create, page_setup_edit: copy this named Page Setup of the drawing first"),
  copyFrom: z.string().optional().describe("layout_create: copy this layout's Page Setup (not what is on it)"),
  sampleLineGroupName: z.string().optional().describe("section_sheets_create"),
  sectionViewGroupName: z.string().optional().describe("section_sheets_create: needed when the sample line group has several"),
};

const SheetSetListArgsSchema = z.object({
  action: z.literal("sheet_set_list"),
});

const SheetSetGetInfoArgsSchema = z.object({
  action: z.literal("sheet_set_get_info"),
  name: z.string(),
});

const SheetSetCreateArgsSchema = z.object({
  action: z.literal("sheet_set_create"),
  name: z.string(),
  outputPath: z.string(),
  description: z.string().optional(),
  layoutNames: z.array(z.string()).optional(),
  overwrite: z.boolean().optional(),
});

/** `sheetSetName` is the .dst path; `layoutName`, of the active drawing, defaults to `sheetName`. */
const SheetAddArgsSchema = z.object({
  action: z.literal("sheet_add"),
  sheetSetName: z.string(),
  sheetName: z.string(),
  sheetNumber: z.string().optional(),
  layoutName: z.string().optional(),
});

/** The drawing's view frames, their match lines and whether they cover the alignment without gaps (read only). */
const ViewFramesListArgsSchema = z.object({
  action: z.literal("view_frames_list"),
  alignmentName: z.string().optional(),
});

const SheetGetPropertiesArgsSchema = z.object({
  action: z.literal("sheet_get_properties"),
  sheetSetName: z.string(),
  sheetName: z.string(),
});

/** Another block in the place of the title block on layouts of the open drawing, with the same attributes' words. */
const SheetSetTitleBlockArgsSchema = z.object({
  action: z.literal("sheet_set_title_block"),
  layoutNames: z.array(z.string().min(1)).min(1).max(200),
  oldBlock: z.string().optional(),
  newBlock: z.string().min(1).optional(),
  titleBlockPath: z.string().min(1).optional(),
}).refine((value) => value.newBlock !== undefined || value.titleBlockPath !== undefined, { message: "Give newBlock, titleBlockPath or both." });

/** Sheets along an alignment, each a copy of a template's layout. */
const PlanProfileSheetCreateArgsSchema = z.object({
  action: z.literal("plan_profile_sheet_create"),
  ...planSheetShape,
});

/** Civil 3D view frames along an alignment, made by its own wizard out of sight (ViewFrameCreator.cs). */
const ViewFramesCreateArgsSchema = z.object({
  action: z.literal("view_frames_create"),
  alignmentName: z.string().min(1),
  templatePath: z.string().min(1),
  templateLayout: z.string().min(1),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  sheetType: z.enum(["plan_and_profile", "plan", "profile"]).optional(),
  rotateToNorth: z.boolean().optional(),
  matchLines: z.boolean().optional(),
  groupName: z.string().min(1).optional(),
  replaceGroup: z.string().min(1).optional(),
});

/**
 * A new paper-space viewport on a layout. Center, width and height are in paper units (the plugin defaults to a
 * viewport 8 by 6 in the middle of the sheet); `scale` is said as in SCALE_NOTE. `viewName` applies a named model view
 * to the viewport (a warning says when there is none). With `alignmentName` the
 * view is centred on `station` of that alignment (default the middle) and twisted so the alignment runs left to right,
 * unless `rotateToAlignment` is false.
 */
const SheetViewCreateArgsSchema = z.object({
  action: z.literal("sheet_view_create"),
  layoutName: z.string(),
  viewName: z.string().optional(),
  centerX: z.number().optional(),
  centerY: z.number().optional(),
  width: z.number().optional(),
  height: z.number().optional(),
  scale: z.number().optional().describe(SCALE_NOTE),
  alignmentName: z.string().optional(),
  station: z.number().optional(),
  rotateToAlignment: z.boolean().optional(),
});

/**
 * `scale` as in sheet_view_create (40 for 1" = 40'); without `viewportHandle` the plugin takes the layout's only model
 * viewport. It refuses (CIVIL3D.INVALID_INPUT, listing the layout's model viewports) when the layout has none or
 * several and no handle was given, when the handle matches none of them, and for the layout's own paper-space
 * viewport (PlanProductionCommands.FindViewport).
 */
const SheetViewSetScaleArgsSchema = z.object({
  action: z.literal("sheet_view_set_scale"),
  layoutName: z.string(),
  viewportHandle: z.string().optional(),
  scale: z.number().positive().describe(SCALE_NOTE),
});

/** A viewport that is already there: only what is given changes (ViewportCommands.EditSheetViewAsync). */
const SheetViewEditArgsSchema = z.object({
  action: z.literal("sheet_view_edit"),
  layoutName: z.string(),
  viewportHandle: z.string().optional(),
  on: z.boolean().optional(),
  worldX: z.number().optional(),
  worldY: z.number().optional(),
  twistDegrees: z.number().optional(),
  scale: z.number().positive().optional().describe(SCALE_NOTE),
  centerX: z.number().optional(),
  centerY: z.number().optional(),
  width: z.number().positive().optional(),
  height: z.number().positive().optional(),
  freezeLayers: z.array(z.string().min(1)).optional(),
  thawLayers: z.array(z.string().min(1)).optional(),
  locked: z.boolean().optional(),
}).refine((args) => (args.worldX === undefined) === (args.worldY === undefined), { message: "Give worldX and worldY together." });

const LayoutEditArgsSchema = z.object({
  action: z.literal("layout_edit"),
  layoutName: z.string(),
  newName: z.string().min(1).max(255).optional(),
  position: z.number().int().positive().optional(),
}).refine((args) => args.newName !== undefined || args.position !== undefined, { message: "Give newName, position or both." });

/** The Page Setup part of layout_create and page_setup_edit (PageSetupCommands.cs says what each does). */
const pageSetupShape = {
  layoutName: z.string().min(1).max(255),
  paperSize: z.string().min(1).optional(),
  orientation: z.enum(["landscape", "portrait"]).optional(),
  plotter: z.string().min(1).optional(),
  plotStyle: z.string().min(1).optional(),
  pageSetup: z.string().min(1).optional(),
};
const LayoutCreateArgsSchema = z.object({
  action: z.literal("layout_create"),
  ...pageSetupShape,
  copyFrom: z.string().min(1).optional(),
}).refine((args) => args.paperSize !== undefined || args.copyFrom !== undefined || args.pageSetup !== undefined, { message: "Give paperSize, or copyFrom (a layout) or pageSetup (a named Page Setup) to copy." });
const PageSetupEditArgsSchema = z.object({
  action: z.literal("page_setup_edit"),
  ...pageSetupShape,
}).refine((args) => [args.paperSize, args.plotter, args.plotStyle, args.pageSetup].some((value) => value !== undefined), { message: "Give at least one of paperSize, plotter, plotStyle or pageSetup." });

/** Sheets of the section views already in the drawing, each a copy of a template's layout (SectionSheetCommands.cs). */
const SectionSheetsCreateArgsSchema = z.object({
  action: z.literal("section_sheets_create"),
  alignmentName: z.string(),
  sampleLineGroupName: z.string(),
  sectionViewGroupName: z.string().optional(),
  templatePath: z.string(),
  templateLayout: z.string().optional(),
  scale: z.number().positive().optional(),
  sheetName: z.string().optional(),
  firstNumber: z.number().int().min(0).optional(),
  dryRun: z.boolean().optional(),
});

const SheetPointsArgsSchema = z.object({
  action: z.literal("sheet_points"),
  layoutName: z.string(),
  viewportHandle: z.string().optional(),
  points: z.array(z.object({ x: z.number(), y: z.number() })).min(1).max(5000),
  to: z.enum(["paper", "world"]).optional(),
});

/** Each sheet is published with its own Page Setup, so these are refused since 3.4.1 (kept so a caller hears why). */
const PAGE_SETUP_ONLY = "Not supported: each sheet is published with its own Page Setup; giving this is refused.";

/** Published from the drawing as saved on disk (background batch plot): unsaved changes aren't in the PDF. */
const SheetPublishPdfArgsSchema = z.object({
  action: z.literal("sheet_publish_pdf"),
  layoutNames: z.array(z.string()).min(1),
  outputPath: z.string(),
  overwrite: z.boolean().optional(),
  plotStyleTable: z.string().optional().describe(PAGE_SETUP_ONLY),
  paperSize: z.string().optional().describe(PAGE_SETUP_ONLY),
});

/** `sheetSetName` is the .dst path; every sheet to plot must be a layout of the active drawing. */
const SheetSetExportArgsSchema = z.object({
  action: z.literal("sheet_set_export"),
  sheetSetName: z.string(),
  outputPath: z.string(),
  overwrite: z.boolean().optional(),
  plotStyleTable: z.string().optional().describe(PAGE_SETUP_ONLY),
  paperSize: z.string().optional().describe(PAGE_SETUP_ONLY),
});

/**
 * The plan production domain: `civil3d_plan_production` (sheet sets, sheets, title blocks, plan/profile sheets,
 * sheet views and scales, PDF publish and sheet set export) and its aliases. Every action is one call to
 * PlanProductionCommands.cs; publish and export write files, so they are approval-gated and their paths are
 * checked by FileBoundary in the plugin. Listed in toolManifest.ts; exposures[0] is the canonical tool.
 */
export const PLAN_PRODUCTION_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "plan_production",
  actions: {
    sheet_set_list: {
      action: "sheet_set_list",
      inputSchema: SheetSetListArgsSchema,
      responseSchema: z.object({ searched: z.array(z.string()), sheetSets: z.array(SheetSetSummarySchema) }),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listSheetSets"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listSheetSets", {}),
      ),
    },
    sheet_set_get_info: {
      action: "sheet_set_get_info",
      inputSchema: SheetSetGetInfoArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSheetSetInfo"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSheetSetInfo", { name: args.name }),
      ),
    },
    sheet_set_create: {
      action: "sheet_set_create",
      inputSchema: SheetSetCreateArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSheetSet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSheetSet", {
          name: args.name,
          outputPath: args.outputPath,
          description: args.description,
          layoutNames: args.layoutNames,
          overwrite: args.overwrite,
        }),
      ),
    },
    sheet_add: {
      action: "sheet_add",
      inputSchema: SheetAddArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addSheet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addSheet", {
          sheetSetName: args.sheetSetName,
          sheetName: args.sheetName,
          sheetNumber: args.sheetNumber,
          layoutName: args.layoutName,
        }),
      ),
    },
    view_frames_list: {
      action: "view_frames_list",
      inputSchema: ViewFramesListArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listViewFrames"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listViewFrames", { alignmentName: args.alignmentName }),
      ),
    },
    sheet_get_properties: {
      action: "sheet_get_properties",
      inputSchema: SheetGetPropertiesArgsSchema,
      responseSchema: SheetDetailSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSheetProperties"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSheetProperties", {
          sheetSetName: args.sheetSetName,
          sheetName: args.sheetName,
        }),
      ),
    },
    sheet_set_title_block: {
      action: "sheet_set_title_block",
      inputSchema: SheetSetTitleBlockArgsSchema,
      responseSchema: z.object({ titleBlock: z.string(), updated: z.boolean(), layouts: z.array(z.object({ layoutName: z.string() }).passthrough()) }).passthrough(),
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setSheetTitleBlock"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setSheetTitleBlock", {
          layoutNames: args.layoutNames,
          oldBlock: args.oldBlock,
          newBlock: args.newBlock,
          titleBlockPath: args.titleBlockPath,
        }),
      ),
    },
    // A dryRun only says which sheets there would be, so it needs no approval (readOnlyWhen).
    plan_profile_sheet_create: {
      action: "plan_profile_sheet_create",
      inputSchema: PlanProfileSheetCreateArgsSchema,
      responseSchema: z.object({
        alignmentName: z.string(),
        templateLayout: z.string(),
        created: z.boolean(),
        sheetCount: z.number(),
        sheets: z.array(z.object({ layoutName: z.string(), windows: z.array(z.object({ startStation: z.number(), endStation: z.number() }).passthrough()) }).passthrough()),
        warnings: z.array(z.string()).nullish(),
      }).passthrough(),
      capabilities: ["create", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createPlanProfileSheet"],
      readOnlyWhen: (args) => args.dryRun === true,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createPlanProfileSheet", {
          alignmentName: args.alignmentName,
          templatePath: args.templatePath,
          templateLayout: args.templateLayout,
          startStation: args.startStation,
          endStation: args.endStation,
          scale: args.scale,
          sheetLength: args.sheetLength,
          sheetName: args.sheetName,
          firstNumber: args.firstNumber,
          matchLines: args.matchLines,
          profileX: args.profileX,
          profileY: args.profileY,
          profileViewStyle: args.profileViewStyle,
          bandSet: args.bandSet,
          bandGroundProfile: args.bandGroundProfile,
          bandDesignProfile: args.bandDesignProfile,
          dryRun: args.dryRun,
        }),
      ),
    },
    view_frames_create: {
      action: "view_frames_create",
      inputSchema: ViewFramesCreateArgsSchema,
      responseSchema: z.object({
        created: z.boolean(),
        groupName: z.string(),
        alignmentName: z.string(),
        frames: z.array(z.object({ name: z.string(), startStation: z.number(), endStation: z.number() }).passthrough()),
      }).passthrough(),
      capabilities: ["create", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createViewFrames"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createViewFrames", {
          alignmentName: args.alignmentName,
          templatePath: args.templatePath,
          templateLayout: args.templateLayout,
          startStation: args.startStation,
          endStation: args.endStation,
          sheetType: args.sheetType,
          rotateToNorth: args.rotateToNorth,
          matchLines: args.matchLines,
          groupName: args.groupName,
          replaceGroup: args.replaceGroup,
        }),
      ),
    },
    sheet_view_create: {
      action: "sheet_view_create",
      inputSchema: SheetViewCreateArgsSchema,
      responseSchema: z.object({ handle: z.string(), layoutName: z.string(), scale: z.number().nullable(), created: z.boolean() }).passthrough(),
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSheetView"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSheetView", {
          layoutName: args.layoutName,
          viewName: args.viewName,
          centerX: args.centerX,
          centerY: args.centerY,
          width: args.width,
          height: args.height,
          scale: args.scale,
          alignmentName: args.alignmentName,
          station: args.station,
          rotateToAlignment: args.rotateToAlignment,
        }),
      ),
    },
    sheet_view_set_scale: {
      action: "sheet_view_set_scale",
      inputSchema: SheetViewSetScaleArgsSchema,
      responseSchema: z.object({ handle: z.string(), scale: z.number(), scaleMeans: z.string().optional(), annotationScale: z.string().nullable().optional(), locked: z.boolean().optional(), updated: z.boolean() }),
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setSheetViewScale"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setSheetViewScale", {
          layoutName: args.layoutName,
          viewportHandle: args.viewportHandle,
          scale: args.scale,
        }),
      ),
    },
    sheet_view_edit: {
      action: "sheet_view_edit",
      inputSchema: SheetViewEditArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["editSheetView"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("editSheetView", {
          layoutName: args.layoutName,
          viewportHandle: args.viewportHandle,
          on: args.on,
          worldX: args.worldX,
          worldY: args.worldY,
          twistDegrees: args.twistDegrees,
          scale: args.scale,
          centerX: args.centerX,
          centerY: args.centerY,
          width: args.width,
          height: args.height,
          freezeLayers: args.freezeLayers,
          thawLayers: args.thawLayers,
          locked: args.locked,
        }),
      ),
    },
    // New layout tabs and their paper (PageSetupCommands.cs), and sheets of section views (SectionSheetCommands.cs).
    layout_create: {
      action: "layout_create",
      inputSchema: LayoutCreateArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createLayout"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createLayout", {
          layoutName: args.layoutName,
          copyFrom: args.copyFrom,
          pageSetup: args.pageSetup,
          paperSize: args.paperSize,
          orientation: args.orientation,
          plotter: args.plotter,
          plotStyle: args.plotStyle,
        }),
      ),
    },
    page_setup_edit: {
      action: "page_setup_edit",
      inputSchema: PageSetupEditArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["editPageSetup"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("editPageSetup", {
          layoutName: args.layoutName,
          pageSetup: args.pageSetup,
          paperSize: args.paperSize,
          orientation: args.orientation,
          plotter: args.plotter,
          plotStyle: args.plotStyle,
        }),
      ),
    },
    section_sheets_create: {
      action: "section_sheets_create",
      inputSchema: SectionSheetsCreateArgsSchema,
      responseSchema: z.object({ sheetCount: z.number(), sheets: z.array(z.object({ layoutName: z.string() }).passthrough()) }).passthrough(),
      capabilities: ["create", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSectionSheets"],
      readOnlyWhen: (args) => args.dryRun === true,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSectionSheets", {
          alignmentName: args.alignmentName,
          sampleLineGroupName: args.sampleLineGroupName,
          sectionViewGroupName: args.sectionViewGroupName,
          templatePath: args.templatePath,
          templateLayout: args.templateLayout,
          scale: args.scale,
          sheetName: args.sheetName,
          firstNumber: args.firstNumber,
          dryRun: args.dryRun,
        }),
      ),
    },
    layout_edit: {
      action: "layout_edit",
      inputSchema: LayoutEditArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["editLayout"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("editLayout", {
          layoutName: args.layoutName,
          newName: args.newName,
          position: args.position,
        }),
      ),
    },
    sheet_points: {
      action: "sheet_points",
      inputSchema: SheetPointsArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["convertSheetPoints"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("convertSheetPoints", {
          layoutName: args.layoutName,
          viewportHandle: args.viewportHandle,
          points: args.points,
          to: args.to,
        }),
      ),
    },
    // The plugin checks the output path (FileBoundary: export roots, .pdf, no overwrite without `overwrite: true`),
    // then runs AutoCAD's -PUBLISH in the background. sheet_set_export publishes the set's sheets the same way, but
    // from whichever drawings they are in, and refuses (nothing published) when the set has none to plot.
    sheet_publish_pdf: {
      action: "sheet_publish_pdf",
      inputSchema: SheetPublishPdfArgsSchema,
      responseSchema: z.object({ outputPath: z.string(), sheetsPublished: z.number(), published: z.boolean() }).passthrough(),
      capabilities: ["export", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["publishSheetPdf"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("publishSheetPdf", {
          layoutNames: args.layoutNames,
          outputPath: args.outputPath,
          overwrite: args.overwrite ?? false,
          plotStyleTable: args.plotStyleTable,
          paperSize: args.paperSize,
        }),
      ),
    },
    sheet_set_export: {
      action: "sheet_set_export",
      inputSchema: SheetSetExportArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["export", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["exportSheetSet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("exportSheetSet", {
          sheetSetName: args.sheetSetName,
          outputPath: args.outputPath,
          overwrite: args.overwrite ?? false,
          plotStyleTable: args.plotStyleTable,
          paperSize: args.paperSize,
        }),
      ),
    },
  },
  // The canonical tool first; the rest are one-action aliases, listed to MCP clients only with
  // CIVIL3D_ENABLE_TOOL_ALIASES=true.
  exposures: [
    {
      toolName: "civil3d_plan_production",
      displayName: "Civil 3D Plan Production",
      description: "Lists, creates, and publishes Civil 3D sheet sets, sheets, and sheet views through a single domain tool. sheet_set_export makes one PDF of a set whose sheets can be in several drawings; each is plotted from its saved file. PDFs are plotted with DWG To PDF on the paper of each sheet's size; the answer's pages give each sheet's paper, plotScale and its size read back from the PDF (pdfPageInches), and warnings say when a sheet is scaled, not full size, or not on its own size: tell the user every warning before the PDF is used. sheet_view_edit changes a viewport already on a layout (turn on or off, aim it at a drawing point, twist, scale, move, resize, freeze or thaw layers in it only, lock); what isn't given stays. layout_edit renames a layout tab or moves it; layout_create makes a new empty one on the paper asked for; page_setup_edit changes a layout's paper, plotter or plot style (what is on the sheet doesn't move). section_sheets_create puts the section views already in the drawing on sheets, in station order, as many on each as fit (dryRun first). sheet_points converts points between the drawing and the sheet through a viewport. view_frames_list reads the view frames (station ranges, sheets, match lines) and says where they leave gaps; plan_profile_sheet_create makes sheets along an alignment: a copy of a template's layout for each, the plan turned level along the road, a profile view of the same stations, match lines. It says which sheets first with dryRun, never saves, and the title blocks' fields stay as in the template. They are ordinary layouts, not from view frames. view_frames_create makes Civil 3D's own view frames along alignmentName (all of it, or startStation to endStation) for templateLayout of templatePath, and reads them back; a frame's alignment can't be changed, so replaceGroup takes the old group away and makes the new one on the other alignment in one undo step. It makes no sheets: the user does that with Create Sheets. sheet_set_title_block swaps the title block on layoutNames for another block of the drawing or of a .dwg/.dwt, in the same place, all in one undo step: attributes with the same tag keep their words and fields, and the answer lists words that had no place. Look at the sheets afterwards.",
      inputShape: canonicalPlanProductionInputShape,
      supportedActions: [
        "sheet_set_list",
        "sheet_set_get_info",
        "sheet_set_create",
        "sheet_add",
        "sheet_get_properties",
        "sheet_view_create",
        "sheet_view_set_scale",
        "sheet_view_edit",
        "layout_edit",
        "sheet_points",
        "sheet_publish_pdf",
        "sheet_set_export",
        "view_frames_list",
        "view_frames_create",
        "plan_profile_sheet_create",
        "section_sheets_create",
        "layout_create",
        "page_setup_edit",
        "sheet_set_title_block",
      ],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_sheet_set_list",
      displayName: "Civil 3D Sheet Set List",
      description: "Lists the sheet set files (.dst) beside the active drawing and one folder up, with their sheet counts.",
      inputShape: {},
      supportedActions: ["sheet_set_list"],
      resolveAction: () => ({ action: "sheet_set_list", args: { action: "sheet_set_list" } }),
    },
    {
      toolName: "civil3d_sheet_set_get_info",
      displayName: "Civil 3D Sheet Set Get Info",
      description: "Gets detailed information about a Plan Production sheet set including all sheets.",
      inputShape: { name: z.string() },
      supportedActions: ["sheet_set_get_info"],
      resolveAction: (rawArgs) => ({ action: "sheet_set_get_info", args: { action: "sheet_set_get_info", name: rawArgs.name } }),
    },
    {
      toolName: "civil3d_sheet_set_create",
      displayName: "Civil 3D Sheet Set Create",
      description: "Creates a new Plan Production sheet set (.dst file at outputPath) from layouts of the active drawing.",
      inputShape: {
        name: z.string(),
        outputPath: z.string(),
        description: z.string().optional(),
        layoutNames: z.array(z.string()).optional(),
        overwrite: z.boolean().optional(),
      },
      supportedActions: ["sheet_set_create"],
      resolveAction: (rawArgs) => ({
        action: "sheet_set_create",
        args: {
          action: "sheet_set_create",
          name: rawArgs.name,
          outputPath: rawArgs.outputPath,
          description: rawArgs.description,
          layoutNames: rawArgs.layoutNames,
          overwrite: rawArgs.overwrite,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_add",
      displayName: "Civil 3D Sheet Add",
      description: "Adds a new sheet to an existing Plan Production sheet set.",
      inputShape: {
        sheetSetName: z.string(),
        sheetName: z.string(),
        sheetNumber: z.string().optional(),
        layoutName: z.string().optional(),
      },
      supportedActions: ["sheet_add"],
      resolveAction: (rawArgs) => ({
        action: "sheet_add",
        args: {
          action: "sheet_add",
          sheetSetName: rawArgs.sheetSetName,
          sheetName: rawArgs.sheetName,
          sheetNumber: rawArgs.sheetNumber,
          layoutName: rawArgs.layoutName,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_get_properties",
      displayName: "Civil 3D Sheet Get Properties",
      description: "Gets full properties of a specific sheet within a Plan Production sheet set.",
      inputShape: { sheetSetName: z.string(), sheetName: z.string() },
      supportedActions: ["sheet_get_properties"],
      resolveAction: (rawArgs) => ({
        action: "sheet_get_properties",
        args: { action: "sheet_get_properties", sheetSetName: rawArgs.sheetSetName, sheetName: rawArgs.sheetName },
      }),
    },
    {
      toolName: "civil3d_sheet_view_create",
      displayName: "Civil 3D Sheet View Create",
      description: "Creates a viewport or view on a sheet layout.",
      inputShape: {
        layoutName: z.string(),
        viewName: z.string().optional(),
        centerX: z.number().optional(),
        centerY: z.number().optional(),
        width: z.number().optional(),
        height: z.number().optional(),
        scale: z.number().optional().describe(SCALE_NOTE),
      },
      supportedActions: ["sheet_view_create"],
      resolveAction: (rawArgs) => ({
        action: "sheet_view_create",
        args: {
          action: "sheet_view_create",
          layoutName: rawArgs.layoutName,
          viewName: rawArgs.viewName,
          centerX: rawArgs.centerX,
          centerY: rawArgs.centerY,
          width: rawArgs.width,
          height: rawArgs.height,
          scale: rawArgs.scale,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_view_set_scale",
      displayName: "Civil 3D Sheet View Set Scale",
      description: "Updates the scale of a viewport on a sheet layout.",
      inputShape: {
        layoutName: z.string(),
        viewportHandle: z.string().optional(),
        scale: z.number().positive().describe(SCALE_NOTE),
      },
      supportedActions: ["sheet_view_set_scale"],
      resolveAction: (rawArgs) => ({
        action: "sheet_view_set_scale",
        args: {
          action: "sheet_view_set_scale",
          layoutName: rawArgs.layoutName,
          viewportHandle: rawArgs.viewportHandle,
          scale: rawArgs.scale,
        },
      }),
    },
    {
      toolName: "civil3d_plan_profile_sheet_create",
      displayName: "Civil 3D Plan Profile Sheet Create",
      description: "Makes plan, profile, or plan and profile sheets along an alignment from a template's layout. dryRun says which first.",
      inputShape: planSheetShape,
      supportedActions: ["plan_profile_sheet_create"],
      resolveAction: (rawArgs) => ({ action: "plan_profile_sheet_create", args: { ...rawArgs, action: "plan_profile_sheet_create" } }),
    },
    {
      toolName: "civil3d_sheet_publish_pdf",
      displayName: "Civil 3D Sheet Publish PDF",
      description: "Publishes one or more sheet layouts to a PDF file with AutoCAD's batch plot, in the background, from the drawing as saved.",
      inputShape: {
        layoutNames: z.array(z.string()).min(1),
        outputPath: z.string(),
        overwrite: z.boolean().optional(),
        plotStyleTable: z.string().optional(),
        paperSize: z.string().optional(),
      },
      supportedActions: ["sheet_publish_pdf"],
      resolveAction: (rawArgs) => ({
        action: "sheet_publish_pdf",
        args: {
          action: "sheet_publish_pdf",
          layoutNames: rawArgs.layoutNames,
          outputPath: rawArgs.outputPath,
          overwrite: rawArgs.overwrite,
          plotStyleTable: rawArgs.plotStyleTable,
          paperSize: rawArgs.paperSize,
        },
      }),
    },
    {
      toolName: "civil3d_sheet_set_export",
      displayName: "Civil 3D Sheet Set Export",
      description: "Exports all sheets of a sheet set to a single multi-page PDF, also when they are in several drawings (each is plotted from its saved file).",
      inputShape: { sheetSetName: z.string(), outputPath: z.string(), overwrite: z.boolean().optional(), plotStyleTable: z.string().optional(), paperSize: z.string().optional() },
      supportedActions: ["sheet_set_export"],
      resolveAction: (rawArgs) => ({
        action: "sheet_set_export",
        args: {
          action: "sheet_set_export",
          sheetSetName: rawArgs.sheetSetName,
          outputPath: rawArgs.outputPath,
          overwrite: rawArgs.overwrite,
          plotStyleTable: rawArgs.plotStyleTable,
          paperSize: rawArgs.paperSize,
        },
      }),
    },
  ],
};
