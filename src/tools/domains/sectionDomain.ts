// Section domain: `civil3d_section` and its `civil3d_section_view_*` aliases, listed in MIGRATED_DOMAIN_DEFINITIONS
// (toolManifest.ts). Each action is one call to SectionCommands.cs. Reads (list_sample_lines, get_section_data,
// view_list) need no approval; the writes (create_sample_lines, view_create, view_update_style, view_group_create) are
// non-retryable and view_export writes a CSV through the plugin's FileBoundary (export), so approvalPolicy asks for an
// approvalToken on all of them. Details are in the comments below.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/**
 * The section domain: `civil3d_section` (sample lines, section data, section views) and its aliases
 * `civil3d_section_view_create`, `_view_list`, `_view_update_style`, `_view_group_create` and `_view_export`. The
 * plugin side is SectionCommands.cs; domainRuntime.ts turns the definition at the bottom into validated,
 * approval-checked MCP tools. Every action forwards to one plugin method; the only work in Node is splitting
 * `insertionPoint` into the plugin's `insertionX` / `insertionY`.
 *
 * Sample line groups are always looked up under an alignment, by name. Stations, offsets and widths are in drawing
 * units. Section view placement (views per row and column, gaps) comes from the section view group's plot style:
 * `plotStyle` names an existing one, and Civil 3D lays the views out by it when the change is committed.
 */

// ─── Shared schemas ───────────────────────────────────────────────────────────

const GenericSectionResponseSchema = z.object({}).passthrough();

const SampleLineGroupSchema = z.object({
  name: z.string(),
  handle: z.string(),
  sampleLineCount: z.number(),
  stations: z.array(z.number()),
  /** With includeSources: what the group can sample, and whether it does. */
  sources: z.array(z.object({
    name: z.string().nullable(),
    type: z.string(),
    sampled: z.boolean(),
    updateMode: z.string().nullish(),
    fromXref: z.boolean().optional(),
  })).optional(),
});

const SectionListSampleLinesResponseSchema = z.object({
  sampleLineGroups: z.array(SampleLineGroupSchema),
});

/**
 * The section at one sample line: per sampled surface, matching lists of offsets and elevations.
 */
const SectionDataResponseSchema = z.object({
  station: z.number(),
  surfaces: z.array(z.object({
    surfaceName: z.string(),
    pointCount: z.number().optional(),
    thinned: z.boolean().optional(),
    offsets: z.array(z.number()),
    elevations: z.array(z.number()),
  })),
  units: z.object({
    horizontal: z.string(),
    vertical: z.string(),
  }),
});

// ─── Per-action input schemas ─────────────────────────────────────────────────

const SectionListSampleLinesArgsSchema = z.object({
  action: z.literal("list_sample_lines"),
  alignmentName: z.string(),
  includeSources: z.boolean().optional(),
});

/** `station` must match an existing sample line's station (to 0.0001); it is not interpolated. */
const SectionGetDataArgsSchema = z.object({
  action: z.literal("get_section_data"),
  alignmentName: z.string(),
  sampleLineGroupName: z.string(),
  station: z.number(),
  maxPoints: z.number().int().positive().optional(),
});

/**
 * A new sample line group `groupName` on the alignment, with one sample line per station: the given `stations`, or
 * every `interval` from the alignment's start station. Each line runs `leftWidth` left and `rightWidth` right of the
 * alignment and is named after the group, "SL-" and its station. `surfaces` names the sources to sample; an empty list samples every source.
 * The plugin always creates a new group; it doesn't add lines to an existing one.
 */
const SectionCreateSampleLinesArgsSchema = z.object({
  action: z.literal("create_sample_lines"),
  alignmentName: z.string(),
  groupName: z.string(),
  stations: z.array(z.number()).optional(),
  interval: z.number().optional(),
  leftWidth: z.number(),
  rightWidth: z.number(),
  surfaces: z.array(z.string()).default([]),
}).superRefine((value, ctx) => {
  if (!value.stations && value.interval === undefined) {
    ctx.addIssue({
      code: z.ZodIssueCode.custom,
      message: "Either stations or interval is required.",
      path: ["stations"],
    });
  }
});

// view_create's offsets are a signed range (Civil 3D's SetOffsetRange(left, right)), unlike create_sample_lines'
// leftWidth, a positive distance: a view 30 left and 40 right is leftOffset -30, rightOffset 40.
const GROUP_PLOT_STYLE_NOTE = "Name of an existing group plot style: it sets how the views are laid out (views per row and column, space between them). Civil 3D applies it when the change is committed. There are no rows or gap parameters.";
const VIEW_LEFT_OFFSET_NOTE ="view_create: left end of the offset range, SIGNED (left of the alignment is negative: -30 for 30 left; unlike leftWidth, which is a positive distance). Give it with rightOffset and less than it.";
const VIEW_RIGHT_OFFSET_NOTE = "view_create: right end of the offset range, signed (right of the alignment is positive). Give it with leftOffset and greater than it.";

// An [x, y] point as an array of exactly two numbers, not z.tuple: a tuple becomes draft-07 "items": [...], which
// clients that check tool schemas against JSON Schema 2020-12 (Claude Desktop) refuse, dropping the whole tool.
const XY_POINT = z.array(z.number()).length(2).describe("[x, y] in drawing units");

/**
 * Section views for every sample line of the group, placed from `insertionPoint` [x, y] in model space. Style and
 * band set are names (the drawing's defaults when left out); the offsets and station range narrow what the views
 * show. Given together, the offsets must have left below right, as the plugin requires: checked here so a range
 * given with unsigned widths (30, 40) is refused with a reason before it reaches the drawing. One offset alone is left
 * to the plugin, which refuses it.
 */
const SectionViewCreateArgsSchema = z.object({
  action: z.literal("view_create"),
  alignmentName: z.string(),
  sampleLineGroupName: z.string(),
  insertionPoint: XY_POINT,
  style: z.string().optional(),
  bandSetStyle: z.string().optional(),
  leftOffset: z.number().optional().describe(VIEW_LEFT_OFFSET_NOTE),
  rightOffset: z.number().nonnegative().optional().describe(VIEW_RIGHT_OFFSET_NOTE),
  stationStart: z.number().optional(),
  stationEnd: z.number().optional(),
  plotStyle: z.string().optional().describe(GROUP_PLOT_STYLE_NOTE),
}).superRefine((value, ctx) => {
  if (value.leftOffset !== undefined && value.rightOffset !== undefined && value.leftOffset >= value.rightOffset) {
    ctx.addIssue({
      code: z.ZodIssueCode.custom,
      message: "leftOffset must be less than rightOffset: the offsets are signed, so 30 left is -30.",
      path: ["leftOffset"],
    });
  }
});

const SectionViewListArgsSchema = z.object({
  action: z.literal("view_list"),
  alignmentName: z.string().optional(),
  sampleLineGroupName: z.string().optional(),
});

/**
 * Needs `style` or `bandSetStyle` (the plugin refuses a call with neither). `applyToAll` is true unless set; false changes only
 * the group's first section view.
 */
const SectionViewUpdateStyleArgsSchema = z.object({
  action: z.literal("view_update_style"),
  alignmentName: z.string(),
  sampleLineGroupName: z.string(),
  style: z.string().optional(),
  bandSetStyle: z.string().optional(),
  applyToAll: z.boolean().optional(),
});

const SectionViewGroupCreateArgsSchema = z.object({
  action: z.literal("view_group_create"),
  alignmentName: z.string(),
  sampleLineGroupName: z.string(),
  insertionPoint: XY_POINT,
  style: z.string().optional(),
  plotStyle: z.string().optional().describe(GROUP_PLOT_STYLE_NOTE),
});

/**
 * Writes the group's section points to a CSV file (Station, Source, Offset and, unless `includeElevations` is false,
 * Elevation), optionally only between two stations. Despite the name it exports data, not views. The path goes
 * through FileBoundary's export roots in the plugin and an existing file is kept unless `overwrite` is true.
 */
const SectionViewExportArgsSchema = z.object({
  action: z.literal("view_export"),
  alignmentName: z.string(),
  sampleLineGroupName: z.string(),
  outputPath: z.string(),
  overwrite: z.boolean().optional(),
  includeElevations: z.boolean().optional(),
  stationStart: z.number().optional(),
  stationEnd: z.number().optional(),
});

// ─── Canonical input shape ────────────────────────────────────────────────────

/**
 * Every argument any `civil3d_section` action takes, all optional except `action`: the one input schema MCP clients
 * see. The per-action `*ArgsSchema` objects above say what each action needs and validate the call.
 */
const canonicalSectionInputShape = {
  action: z.enum([
    "list_sample_lines",
    "get_section_data",
    "create_sample_lines",
    "view_create",
    "view_list",
    "view_update_style",
    "view_group_create",
    "view_export",
  ]),
  alignmentName: z.string().optional(),
  sampleLineGroupName: z.string().optional(),
  includeSources: z.boolean().optional().describe("list_sample_lines: also list what each group can sample (surfaces, corridors, pipe networks) and whether it does; a trial that is taken back"),
  station: z.number().optional(),
  maxPoints: z.number().int().positive().optional(),
  groupName: z.string().optional(),
  stations: z.array(z.number()).optional(),
  interval: z.number().optional(),
  leftWidth: z.number().optional(),
  rightWidth: z.number().optional(),
  surfaces: z.array(z.string()).optional(),
  insertionPoint: XY_POINT.optional(),
  style: z.string().optional(),
  bandSetStyle: z.string().optional(),
  leftOffset: z.number().optional().describe(VIEW_LEFT_OFFSET_NOTE),
  rightOffset: z.number().nonnegative().optional().describe(VIEW_RIGHT_OFFSET_NOTE),
  stationStart: z.number().optional(),
  stationEnd: z.number().optional(),
  applyToAll: z.boolean().optional(),
  plotStyle: z.string().optional(),
  outputPath: z.string().optional(),
  overwrite: z.boolean().optional(),
  includeElevations: z.boolean().optional(),
};

// ─── Domain definition ────────────────────────────────────────────────────────

/**
 * The section domain: `civil3d_section` (sample line groups, sample lines, section data, section views and view
 * groups, view styles, section data export) and its aliases. Every action is one call to SectionCommands.cs.
 * Sample-line sources are better changed with the script helpers SectionSources / SetSectionSources (README);
 * a direct GetSectionSources call on a group opened for read crashes Civil 3D. Listed in toolManifest.ts;
 * exposures[0] is the canonical tool.
 */
export const SECTION_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "section",
  // Action -> plugin method. Read-only: list_sample_lines (listSampleLineGroups), get_section_data (getSectionData),
  // view_list (listSectionViews). Writes needing approval: create_sample_lines (createSampleLines), view_create
  // (createSectionViews), view_update_style (updateSectionViewStyles), view_group_create (createSectionViewGroup),
  // view_export (exportSectionData, writes a file, not the drawing).
  actions: {
    list_sample_lines: {
      action: "list_sample_lines",
      inputSchema: SectionListSampleLinesArgsSchema,
      responseSchema: SectionListSampleLinesResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listSampleLineGroups"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listSampleLineGroups", {
          alignmentName: args.alignmentName,
          includeSources: args.includeSources,
        }),
      ),
    },
    get_section_data: {
      action: "get_section_data",
      inputSchema: SectionGetDataArgsSchema,
      responseSchema: SectionDataResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSectionData"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSectionData", {
          alignmentName: args.alignmentName,
          sampleLineGroupName: args.sampleLineGroupName,
          station: args.station,
          maxPoints: args.maxPoints ?? null,
        }),
      ),
    },
    create_sample_lines: {
      action: "create_sample_lines",
      inputSchema: SectionCreateSampleLinesArgsSchema,
      responseSchema: GenericSectionResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSampleLines"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSampleLines", {
          alignmentName: args.alignmentName,
          groupName: args.groupName,
          stations: args.stations,
          interval: args.interval,
          leftWidth: args.leftWidth,
          rightWidth: args.rightWidth,
          surfaces: args.surfaces,
        }),
      ),
    },
    view_create: {
      action: "view_create",
      inputSchema: SectionViewCreateArgsSchema,
      responseSchema: GenericSectionResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSectionViews"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => {
          const pt = args.insertionPoint as [number, number];
          return await appClient.sendCommand("createSectionViews", {
            alignmentName: args.alignmentName,
            sampleLineGroupName: args.sampleLineGroupName,
            insertionX: pt[0],
            insertionY: pt[1],
            style: args.style ?? null,
            bandSetStyle: args.bandSetStyle ?? null,
            leftOffset: args.leftOffset ?? null,
            rightOffset: args.rightOffset ?? null,
            stationStart: args.stationStart ?? null,
            stationEnd: args.stationEnd ?? null,
            plotStyle: args.plotStyle ?? null,
          });
        },
      ),
    },
    view_list: {
      action: "view_list",
      inputSchema: SectionViewListArgsSchema,
      responseSchema: GenericSectionResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listSectionViews"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listSectionViews", {
          alignmentName: args.alignmentName ?? null,
          sampleLineGroupName: args.sampleLineGroupName ?? null,
        }),
      ),
    },
    view_update_style: {
      action: "view_update_style",
      inputSchema: SectionViewUpdateStyleArgsSchema,
      responseSchema: GenericSectionResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["updateSectionViewStyles"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("updateSectionViewStyles", {
          alignmentName: args.alignmentName,
          sampleLineGroupName: args.sampleLineGroupName,
          style: args.style ?? null,
          bandSetStyle: args.bandSetStyle ?? null,
          applyToAll: args.applyToAll ?? true,
        }),
      ),
    },
    view_group_create: {
      action: "view_group_create",
      inputSchema: SectionViewGroupCreateArgsSchema,
      responseSchema: GenericSectionResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSectionViewGroup"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => {
          const pt = args.insertionPoint as [number, number];
          return await appClient.sendCommand("createSectionViewGroup", {
            alignmentName: args.alignmentName,
            sampleLineGroupName: args.sampleLineGroupName,
            insertionX: pt[0],
            insertionY: pt[1],
            style: args.style ?? null,
            plotStyle: args.plotStyle ?? null,
          });
        },
      ),
    },
    view_export: {
      action: "view_export",
      inputSchema: SectionViewExportArgsSchema,
      responseSchema: GenericSectionResponseSchema,
      capabilities: ["export"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["exportSectionData"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("exportSectionData", {
          alignmentName: args.alignmentName,
          sampleLineGroupName: args.sampleLineGroupName,
          outputPath: args.outputPath,
          overwrite: args.overwrite ?? false,
          includeElevations: args.includeElevations ?? true,
          stationStart: args.stationStart ?? null,
          stationEnd: args.stationEnd ?? null,
        }),
      ),
    },
  },
  // The canonical tool first; the view aliases are listed to MCP clients only with CIVIL3D_ENABLE_TOOL_ALIASES=true.
  exposures: [
    {
      toolName: "civil3d_section",
      displayName: "Civil 3D Section",
      description: "Reads Civil 3D section data, manages sample lines, and controls section view creation and export through a single domain tool.",
      inputShape: canonicalSectionInputShape,
      supportedActions: [
        "list_sample_lines",
        "get_section_data",
        "create_sample_lines",
        "view_create",
        "view_list",
        "view_update_style",
        "view_group_create",
        "view_export",
      ],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_section_view_create",
      displayName: "Civil 3D Section View Create",
      description: "Create Civil 3D section views for a sample line group at the specified insertion point. Optionally applies a style, band set, and constrains to a station range.",
      inputShape: {
        alignmentName: z.string(),
        sampleLineGroupName: z.string(),
        insertionPoint: XY_POINT,
        style: z.string().optional(),
        bandSetStyle: z.string().optional(),
        leftOffset: z.number().optional().describe(VIEW_LEFT_OFFSET_NOTE),
        rightOffset: z.number().nonnegative().optional().describe(VIEW_RIGHT_OFFSET_NOTE),
        stationStart: z.number().optional(),
        stationEnd: z.number().optional(),
        plotStyle: z.string().optional().describe(GROUP_PLOT_STYLE_NOTE),
      },
      supportedActions: ["view_create"],
      resolveAction: (rawArgs) => ({
        action: "view_create",
        args: {
          action: "view_create",
          alignmentName: rawArgs.alignmentName,
          sampleLineGroupName: rawArgs.sampleLineGroupName,
          insertionPoint: rawArgs.insertionPoint,
          style: rawArgs.style,
          bandSetStyle: rawArgs.bandSetStyle,
          leftOffset: rawArgs.leftOffset,
          rightOffset: rawArgs.rightOffset,
          stationStart: rawArgs.stationStart,
          stationEnd: rawArgs.stationEnd,
          plotStyle: rawArgs.plotStyle,
        },
      }),
    },
    {
      toolName: "civil3d_section_view_list",
      displayName: "Civil 3D Section View List",
      description: "List Civil 3D section views in the active drawing, optionally filtered by alignment and sample line group.",
      inputShape: {
        alignmentName: z.string().optional(),
        sampleLineGroupName: z.string().optional(),
      },
      supportedActions: ["view_list"],
      resolveAction: (rawArgs) => ({
        action: "view_list",
        args: {
          action: "view_list",
          alignmentName: rawArgs.alignmentName,
          sampleLineGroupName: rawArgs.sampleLineGroupName,
        },
      }),
    },
    {
      toolName: "civil3d_section_view_update_style",
      displayName: "Civil 3D Section View Update Style",
      description: "Update the display style and/or band set style on existing Civil 3D section views for a sample line group.",
      inputShape: {
        alignmentName: z.string(),
        sampleLineGroupName: z.string(),
        style: z.string().optional(),
        bandSetStyle: z.string().optional(),
        applyToAll: z.boolean().optional(),
      },
      supportedActions: ["view_update_style"],
      resolveAction: (rawArgs) => ({
        action: "view_update_style",
        args: {
          action: "view_update_style",
          alignmentName: rawArgs.alignmentName,
          sampleLineGroupName: rawArgs.sampleLineGroupName,
          style: rawArgs.style,
          bandSetStyle: rawArgs.bandSetStyle,
          applyToAll: rawArgs.applyToAll,
        },
      }),
    },
    {
      toolName: "civil3d_section_view_group_create",
      displayName: "Civil 3D Section View Group Create",
      description: "Creates section views for all stations in a sample line group using the drawing's Civil 3D draft-placement settings.",
      inputShape: {
        alignmentName: z.string(),
        sampleLineGroupName: z.string(),
        insertionPoint: XY_POINT,
        style: z.string().optional(),
        plotStyle: z.string().optional(),
      },
      supportedActions: ["view_group_create"],
      resolveAction: (rawArgs) => ({
        action: "view_group_create",
        args: {
          action: "view_group_create",
          alignmentName: rawArgs.alignmentName,
          sampleLineGroupName: rawArgs.sampleLineGroupName,
          insertionPoint: rawArgs.insertionPoint,
          style: rawArgs.style,
          plotStyle: rawArgs.plotStyle,
        },
      }),
    },
    {
      toolName: "civil3d_section_view_export",
      displayName: "Civil 3D Section View Export",
      description: "Export Civil 3D section data to a .csv file, including station, offset, and surface elevation data per section.",
      inputShape: {
        alignmentName: z.string(),
        sampleLineGroupName: z.string(),
        outputPath: z.string(),
        overwrite: z.boolean().optional(),
        includeElevations: z.boolean().optional(),
        stationStart: z.number().optional(),
        stationEnd: z.number().optional(),
      },
      supportedActions: ["view_export"],
      resolveAction: (rawArgs) => ({
        action: "view_export",
        args: {
          action: "view_export",
          alignmentName: rawArgs.alignmentName,
          sampleLineGroupName: rawArgs.sampleLineGroupName,
          outputPath: rawArgs.outputPath,
          overwrite: rawArgs.overwrite,
          includeElevations: rawArgs.includeElevations,
          stationStart: rawArgs.stationStart,
          stationEnd: rawArgs.stationEnd,
        },
      }),
    },
  ],
};
