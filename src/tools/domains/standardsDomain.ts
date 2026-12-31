// Standards domain: `civil3d_standards` and its aliases (labels, styles, the framework standards lookup, label and
// layer checks, the layer fix), listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts). Drawing actions are one call
// each to LabelCommands.cs, StyleCommands.cs or QcCommands.cs; `lookup` runs in Node only, over the JSON shipped in
// src/standards/data (FrameworkStandardsService.ts), and needs no drawing. Writes: label_add (non-retryable create,
// needs an approvalToken) and fix_drawing_standards (layer renames/colours; its name contains "fix", so approval is
// required, except for a dryRun, which only lists the changes). Everything else is read-only. Details are below.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import { lookupFrameworkStandards } from "../../standards/FrameworkStandardsService.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/**
 * The standards domain file: `civil3d_standards` and its aliases `civil3d_label`, `civil3d_style`,
 * `civil3d_standards_lookup`, `civil3d_qc_check_labels`, `civil3d_qc_check_drawing_standards` and
 * `civil3d_qc_fix_drawing_standards`. Labels are LabelCommands.cs, styles StyleCommands.cs, the label and layer checks
 * and the layer fix QcCommands.cs; domainRuntime.ts turns these definitions into validated, approval-checked MCP
 * tools.
 *
 * Every drawing action forwards to one plugin method. `lookup` is the exception: it never calls the plugin and
 * searches the framework standards data in Node (src/standards/FrameworkStandardsService.ts).
 */

/** A plan point {x, y} in drawing units: where a surface spot label goes. */
const HandleSchema = z.string().regex(/^[0-9A-Fa-f]{1,16}$/, "a handle is hexadecimal");
const OBJECT_HANDLE_NOTE = "label_list / label_add: the object's handle, only when several objects have the name (the refusal lists them with their handles)";

const LabelPointSchema = z.object({
  x: z.number(),
  y: z.number(),
});

/** Object types whose labels `label_list` can read. */
const LabelListObjectTypeSchema = z.enum(["alignment", "profile", "surface", "pipe_network"]);
/** Object types whose style collections `style_list` / `style_get` can read (StyleCommands.cs). */
const StyleObjectTypeSchema = z.enum([
  "surface",
  "alignment",
  "profile",
  "corridor",
  "pipe",
  "structure",
  "point",
  "section",
  "assembly",
]);

const GenericStandardsResponseSchema = z.object({}).passthrough();

// The layer fix renames layers, which the bare argument names don't make obvious: each of these, when it applies, is a
// rename of every layer it matches (never 0, Defpoints or xref layers). Shared by the action schema, the canonical
// tool and the alias so the three say the same.
const FIX_LAYER_PREFIX_NOTE = "fix_drawing_standards: RENAMES every layer whose name doesn't start with this prefix by putting the prefix in front (all layers except 0, Defpoints and xref layers). Run with dryRun first.";
const FIX_SPACES_NOTE = "fix_drawing_standards: RENAMES every layer with a space in its name, spaces to underscores. Default true; pass false to leave spaces alone.";
const FIX_MAX_NAME_LENGTH_NOTE = "fix_drawing_standards: RENAMES every layer whose name is longer than this by cutting it (default 64).";
// The plugin's own default for both switches is off: these ByLayer/ByBlock findings are info, not errors.
const CHECK_LINEWEIGHTS_NOTE = "check_drawing_standards: also report layers whose lineweight is ByLayer (default false)";
const CHECK_COLORS_NOTE = "check_drawing_standards: also report layers whose color is ByLayer or ByBlock (default false)";

const StyleSummarySchema = z.object({
  name: z.string(),
  handle: z.string(),
  isDefault: z.boolean(),
  isUsed: z.boolean().nullish(),
});

/**
 * Every argument any `civil3d_standards` action takes, all optional except `action`: the one input schema MCP
 * clients see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalStandardsInputShape = {
  action: z.enum([
    "label_list",
    "label_add",
    "label_set_text",
    "label_list_styles",
    "style_list",
    "style_get",
    "lookup",
    "check_labels",
    "check_drawing_standards",
    "fix_drawing_standards",
  ]),
  handle: z.string().optional().describe("label_set_text: the label's handle (label_list gives it)"),
  text: z.string().optional().describe("label_set_text: the override text (may hold the style's <[...]> fields)"),
  clear: z.boolean().optional().describe("label_set_text: remove the override, back to the style's text"),
  component: z.string().optional().describe("label_set_text: which text component (needed when the label has several)"),
  objectType: z.string().optional(),
  objectName: z.string().optional(),
  objectHandle: HandleSchema.optional().describe(OBJECT_HANDLE_NOTE),
  labelType: z.string().optional().describe("label_add: label_set (alignment/profile; replaces its label groups), station_labels (alignment/profile, every increment), station (one label), segment (alignment: every tangent, curve and spiral, or the one at station; objectType line: every segment), spot_elevation, slope or contour (surface), note (objectType note), or a pipe/structure label"),
  labelStyle: z.string().optional(),
  increment: z.number().positive().optional().describe("label_add station_labels: distance between major station labels"),
  minorIncrement: z.number().positive().optional().describe("label_add station_labels: distance between minor station labels (smaller than increment)"),
  minorLabelStyle: z.string().optional().describe("label_add station_labels: the minor station label style"),
  station: z.number().optional().describe("label_add: station for alignment or profile station labels (a profile station label needs a profile view of that profile)"),
  point: LabelPointSchema.optional().describe("label_add: where a surface spot or slope label, or a note, goes"),
  point2: LabelPointSchema.optional().describe("label_add surface slope: a second point, for the slope between the two"),
  points: z.array(LabelPointSchema).optional().describe("label_add surface contour: the line to label across (2 or more points); every contour it crosses gets a label"),
  curveLabelStyle: z.string().optional().describe("label_add segment: the style on curves (labelStyle is the one on lines)"),
  spiralLabelStyle: z.string().optional().describe("label_add alignment segment: the style on spirals"),
  styleName: z.string().optional(),
  query: z.string().optional(),
  topic: z.string().optional(),
  tags: z.array(z.string()).optional(),
  maxResults: z.number().optional(),
  checkMissing: z.boolean().optional(),
  checkStyleViolations: z.boolean().optional(),
  layerPrefix: z.string().optional().describe(`check_drawing_standards: report layers whose name doesn't start with this prefix. ${FIX_LAYER_PREFIX_NOTE}`),
  checkLineweights: z.boolean().optional().describe(CHECK_LINEWEIGHTS_NOTE),
  checkColors: z.boolean().optional().describe(CHECK_COLORS_NOTE),
  fixSpaces: z.boolean().optional().describe(FIX_SPACES_NOTE),
  maxNameLength: z.number().optional().describe(FIX_MAX_NAME_LENGTH_NOTE),
  colorIndex: z.number().optional(),
  lineweight: z.number().optional(),
  dryRun: z.boolean().optional(),
  applyToAllLayers: z.boolean().optional(),
};

const LabelListArgsSchema = z.object({
  action: z.literal("label_list"),
  objectType: LabelListObjectTypeSchema,
  objectName: z.string(),
  objectHandle: HandleSchema.optional(),
});

/**
 * `label_add`: which `labelType` works with which object, and whether it needs `station` or `point`, is decided by
 * LabelCommands.AddLabelAsync (alignment/profile station labels, station label groups every increment or a label set, surface spot elevations, pipe and
 * structure plan labels; a profile station label needs a profile view of that profile in the drawing); anything else
 * comes back as CIVIL3D.INVALID_INPUT listing what is supported. With no
 * `labelStyle` the first style is used; a name the drawing doesn't have is refused with the names it does.
 */
const LabelAddArgsSchema = z.object({
  action: z.literal("label_add"),
  objectType: z.string(),
  // Every type but note and line needs it; the plugin says so when it is missing.
  objectName: z.string().optional(),
  objectHandle: HandleSchema.optional(),
  labelType: z.string(),
  labelStyle: z.string().optional(),
  station: z.number().optional(),
  point: LabelPointSchema.optional(),
  point2: LabelPointSchema.optional(),
  points: z.array(LabelPointSchema).max(1000).optional(),
  curveLabelStyle: z.string().optional(),
  spiralLabelStyle: z.string().optional(),
  increment: z.number().positive().optional(),
  minorIncrement: z.number().positive().optional(),
  minorLabelStyle: z.string().optional(),
});

/**
 * `label_set_text`: sets (or with `clear` removes) the text override of one text component of a Civil 3D label, by
 * the label's handle. The labelled object isn't touched, so it works on labels of data-shortcut references.
 */
const LabelSetTextArgsSchema = z.object({
  action: z.literal("label_set_text"),
  handle: z.string().regex(/^[0-9A-Fa-f]{1,16}$/, "handle must be a hexadecimal handle"),
  text: z.string().optional(),
  clear: z.boolean().optional(),
  component: z.string().optional(),
}).refine((value) => value.text !== undefined || value.clear === true, { message: "Give text or clear: true." });

const LabelListStylesArgsSchema = z.object({
  action: z.literal("label_list_styles"),
  objectType: z.string(),
});

const StyleListArgsSchema = z.object({
  action: z.literal("style_list"),
  objectType: StyleObjectTypeSchema,
});

const StyleGetArgsSchema = z.object({
  action: z.literal("style_get"),
  objectType: StyleObjectTypeSchema,
  styleName: z.string(),
});

/** `lookup`: free-text `query`, a `topic` and/or `tags` filter over the framework standards; at most 20 results. */
const StandardsLookupArgsSchema = z.object({
  action: z.literal("lookup"),
  query: z.string().optional(),
  topic: z.string().optional(),
  tags: z.array(z.string()).optional(),
  maxResults: z.number().int().min(1).max(20).optional(),
});

const QcLabelsArgsSchema = z.object({
  action: z.literal("check_labels"),
  // The kinds qcCheckLabels looks at; profile and pipe_network were offered and never checked.
  objectType: z.enum(["alignment", "surface", "corridor", "all"]).optional(),
  checkMissing: z.boolean().optional(),
  checkStyleViolations: z.boolean().optional(),
});

/**
 * `check_drawing_standards`: layer names (prefix, length, spaces), frozen layers and, when asked, ByLayer lineweights
 * and ByLayer/ByBlock colors. Both switches default to off, the plugin's own default, as in the workflows that run
 * the same check (drawing_readiness_audit, qc_fix_and_verify).
 */
const QcDrawingStandardsArgsSchema = z.object({
  action: z.literal("check_drawing_standards"),
  layerPrefix: z.string().optional(),
  checkLineweights: z.boolean().optional().describe(CHECK_LINEWEIGHTS_NOTE),
  checkColors: z.boolean().optional().describe(CHECK_COLORS_NOTE),
});

/**
 * `fix_drawing_standards`: renames and restyles layers (never 0, Defpoints or xref layers). Even with no arguments it
 * renames: spaces become underscores (`fixSpaces`, default on) and names are cut to `maxNameLength` (default 64);
 * `layerPrefix` is put in front of every layer name without it. `colorIndex` (ACI 1-255) and `lineweight` (AutoCAD's
 * LineWeight value, hundredths of a millimetre, e.g. 25 for 0.25 mm) go on the layers that break the matching check,
 * or on all of them with `applyToAllLayers`. `dryRun` only lists the changes.
 */
const QcFixDrawingStandardsArgsSchema = z.object({
  action: z.literal("fix_drawing_standards"),
  layerPrefix: z.string().optional().describe(FIX_LAYER_PREFIX_NOTE),
  fixSpaces: z.boolean().optional().describe(FIX_SPACES_NOTE),
  maxNameLength: z.number().int().positive().optional().describe(FIX_MAX_NAME_LENGTH_NOTE),
  colorIndex: z.number().int().min(1).max(255).optional(),
  lineweight: z.number().int().optional(),
  dryRun: z.boolean().optional(),
  applyToAllLayers: z.boolean().optional(),
});

/**
 * The standards domain: `civil3d_standards` (labels and label styles, styles, the framework standards lookup, label
 * checks, and the layer standards check and fix) and its aliases. The plugin side is LabelCommands.cs,
 * StyleCommands.cs and QcCommands.cs. `lookup` runs in Node only: it searches the framework standards shipped in
 * src/standards/data (FrameworkStandardsService.ts) and needs no drawing. `fix_drawing_standards` renames and
 * recolors layers and is approval-gated (its name contains "fix"). Listed in toolManifest.ts; exposures[0] is the
 * canonical tool.
 */
export const STANDARDS_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "standards",
  // Action -> plugin method. Read-only: label_list (listLabels), label_list_styles (listLabelStyles), style_list
  // (listStyles), style_get (getStyle), check_labels (qcCheckLabels), check_drawing_standards
  // (qcCheckDrawingStandards), lookup (no plugin call). Writes needing approval: label_add (addLabel),
  // fix_drawing_standards (qcFixDrawingStandards).
  actions: {
    label_list: {
      action: "label_list",
      inputSchema: LabelListArgsSchema,
      responseSchema: z.object({ labels: z.array(GenericStandardsResponseSchema) }).passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listLabels"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listLabels", {
          objectType: args.objectType,
          objectName: args.objectName,
          objectHandle: args.objectHandle,
        }),
      ),
    },
    label_add: {
      action: "label_add",
      inputSchema: LabelAddArgsSchema,
      responseSchema: GenericStandardsResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addLabel"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addLabel", {
          objectType: args.objectType,
          objectName: args.objectName,
          objectHandle: args.objectHandle,
          labelType: args.labelType,
          labelStyle: args.labelStyle,
          station: args.station,
          point: args.point,
          increment: args.increment,
          minorIncrement: args.minorIncrement,
          minorLabelStyle: args.minorLabelStyle,
          point2: args.point2,
          points: args.points,
          curveLabelStyle: args.curveLabelStyle,
          spiralLabelStyle: args.spiralLabelStyle,
        }),
      ),
    },
    label_set_text: {
      action: "label_set_text",
      inputSchema: LabelSetTextArgsSchema,
      responseSchema: GenericStandardsResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setLabelText"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setLabelText", {
          handle: args.handle,
          text: args.text,
          clear: args.clear ?? false,
          component: args.component,
        }),
      ),
    },
    label_list_styles: {
      action: "label_list_styles",
      inputSchema: LabelListStylesArgsSchema,
      responseSchema: z.object({
        objectType: z.string().optional(),
        styles: z.array(GenericStandardsResponseSchema),
      }).passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listLabelStyles"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listLabelStyles", {
          objectType: args.objectType,
        }),
      ),
    },
    style_list: {
      action: "style_list",
      inputSchema: StyleListArgsSchema,
      responseSchema: z.object({
        objectType: z.string(),
        styles: z.array(StyleSummarySchema),
        unusedCount: z.number().optional(),
      }),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listStyles"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listStyles", {
          objectType: args.objectType,
        }),
      ),
    },
    style_get: {
      action: "style_get",
      inputSchema: StyleGetArgsSchema,
      responseSchema: z.object({
        name: z.string().optional(),
        objectType: z.string().optional(),
      }).passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getStyle"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getStyle", {
          objectType: args.objectType,
          styleName: args.styleName,
        }),
      ),
    },
    lookup: {
      action: "lookup",
      inputSchema: StandardsLookupArgsSchema,
      responseSchema: GenericStandardsResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: false,
      safeForRetry: true,
      execute: async (args) => {
        const parsedArgs = StandardsLookupArgsSchema.parse(args);
        return await lookupFrameworkStandards({
          query: parsedArgs.query,
          topic: parsedArgs.topic,
          tags: parsedArgs.tags,
          maxResults: parsedArgs.maxResults,
        });
      },
    },
    check_labels: {
      action: "check_labels",
      inputSchema: QcLabelsArgsSchema,
      responseSchema: GenericStandardsResponseSchema,
      capabilities: ["query", "inspect", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcCheckLabels"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcCheckLabels", {
          objectType: args.objectType ?? "all",
          checkMissing: args.checkMissing ?? true,
          checkStyleViolations: args.checkStyleViolations ?? true,
        }),
      ),
    },
    check_drawing_standards: {
      action: "check_drawing_standards",
      inputSchema: QcDrawingStandardsArgsSchema,
      responseSchema: GenericStandardsResponseSchema,
      capabilities: ["query", "inspect", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcCheckDrawingStandards"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcCheckDrawingStandards", {
          layerPrefix: args.layerPrefix ?? null,
          checkLineweights: args.checkLineweights ?? false,
          checkColors: args.checkColors ?? false,
        }),
      ),
    },
    fix_drawing_standards: {
      action: "fix_drawing_standards",
      inputSchema: QcFixDrawingStandardsArgsSchema,
      responseSchema: GenericStandardsResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["qcFixDrawingStandards"],
      // A dryRun opens the layers for read and only lists the changes, so it needs no approval.
      readOnlyWhen: (args) => args.dryRun === true,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcFixDrawingStandards", {
          layerPrefix: args.layerPrefix ?? null,
          fixSpaces: args.fixSpaces ?? true,
          maxNameLength: args.maxNameLength ?? 64,
          colorIndex: args.colorIndex ?? null,
          lineweight: args.lineweight ?? null,
          dryRun: args.dryRun ?? false,
          applyToAllLayers: args.applyToAllLayers ?? false,
        }),
      ),
    },
  },
  exposures: [
    {
      toolName: "civil3d_standards",
      displayName: "Civil 3D Standards",
      description: "Inspects and manages Civil 3D styles, labels, standards guidance, and drawing-standard compliance through a single domain tool. label_add also labels surface slopes and contours, the tangents, curves and spirals of an alignment, any line, arc, polyline, feature line or lot line (objectType line with objectHandle; not a lot outline that is one closed line), and places notes (objectType note; then label_set_text for its words). style_list says which styles nothing in the drawing uses (isUsed).",
      inputShape: canonicalStandardsInputShape,
      supportedActions: [
        "label_list",
        "label_add",
        "label_set_text",
        "label_list_styles",
        "style_list",
        "style_get",
        "lookup",
        "check_labels",
        "check_drawing_standards",
        "fix_drawing_standards",
      ],
      capabilities: ["query", "inspect", "create", "edit", "manage", "analyze"],
      requiresActiveDrawing: false,
      safeForRetry: false,
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_label",
      displayName: "Civil 3D Label",
      description: "Manages labels on Civil 3D objects.",
      inputShape: {
        action: z.enum(["list", "add", "list_styles"]),
        objectType: z.string(),
        objectName: z.string().optional(),
        objectHandle: HandleSchema.optional().describe(OBJECT_HANDLE_NOTE),
        labelType: z.string().optional(),
        labelStyle: z.string().optional(),
        station: z.number().optional().describe("Station for alignment or profile station labels (a profile station label needs a profile view of that profile)"),
        point: LabelPointSchema.optional(),
        point2: LabelPointSchema.optional(),
        points: z.array(LabelPointSchema).optional(),
        curveLabelStyle: z.string().optional(),
        spiralLabelStyle: z.string().optional(),
        increment: z.number().positive().optional(),
        minorIncrement: z.number().positive().optional(),
        minorLabelStyle: z.string().optional(),
      },
      supportedActions: ["label_list", "label_add", "label_list_styles"],
      operations: ["list", "add", "list_styles"],
      resolveAction: (rawArgs) => ({
        action:
          rawArgs.action === "list"
            ? "label_list"
            : rawArgs.action === "add"
              ? "label_add"
              : "label_list_styles",
        args: rawArgs.action === "list"
          ? { action: "label_list", objectType: rawArgs.objectType, objectName: rawArgs.objectName, objectHandle: rawArgs.objectHandle }
          : rawArgs.action === "add"
            ? {
              action: "label_add",
              objectType: rawArgs.objectType,
              objectName: rawArgs.objectName,
              objectHandle: rawArgs.objectHandle,
              labelType: rawArgs.labelType,
              labelStyle: rawArgs.labelStyle,
              station: rawArgs.station,
              point: rawArgs.point,
              point2: rawArgs.point2,
              points: rawArgs.points,
              curveLabelStyle: rawArgs.curveLabelStyle,
              spiralLabelStyle: rawArgs.spiralLabelStyle,
              increment: rawArgs.increment,
              minorIncrement: rawArgs.minorIncrement,
              minorLabelStyle: rawArgs.minorLabelStyle,
            }
            : { action: "label_list_styles", objectType: rawArgs.objectType },
      }),
    },
    {
      toolName: "civil3d_style",
      displayName: "Civil 3D Style",
      description: "Lists and inspects Civil 3D styles for supported object types; the list says which ones nothing in the drawing uses.",
      inputShape: {
        action: z.enum(["list", "get"]),
        objectType: StyleObjectTypeSchema,
        styleName: z.string().optional(),
      },
      supportedActions: ["style_list", "style_get"],
      operations: ["list", "get"],
      resolveAction: (rawArgs) => ({
        action: rawArgs.action === "list" ? "style_list" : "style_get",
        args: rawArgs.action === "list"
          ? { action: "style_list", objectType: rawArgs.objectType }
          : { action: "style_get", objectType: rawArgs.objectType, styleName: rawArgs.styleName },
      }),
    },
    {
      toolName: "civil3d_standards_lookup",
      displayName: "Civil 3D Standards Lookup",
      description: "Looks up Civil 3D standards, template governance, layer/style guidance, and labeling conventions.",
      inputShape: {
        query: z.string().optional(),
        topic: z.string().optional(),
        tags: z.array(z.string()).optional(),
        maxResults: z.number().int().min(1).max(20).optional(),
      },
      supportedActions: ["lookup"],
      resolveAction: (rawArgs) => ({
        action: "lookup",
        args: {
          action: "lookup",
          query: rawArgs.query,
          topic: rawArgs.topic,
          tags: rawArgs.tags,
          maxResults: rawArgs.maxResults,
        },
      }),
    },
    {
      toolName: "civil3d_qc_check_labels",
      displayName: "Civil 3D QC Check Labels",
      description: "Finds alignments with no station or geometry labels, and alignments, surfaces and corridors with no style.",
      inputShape: {
        objectType: z.enum(["alignment", "surface", "corridor", "all"]).optional(),
        checkMissing: z.boolean().optional(),
        checkStyleViolations: z.boolean().optional(),
      },
      supportedActions: ["check_labels"],
      resolveAction: (rawArgs) => ({
        action: "check_labels",
        args: {
          action: "check_labels",
          objectType: rawArgs.objectType,
          checkMissing: rawArgs.checkMissing,
          checkStyleViolations: rawArgs.checkStyleViolations,
        },
      }),
    },
    {
      toolName: "civil3d_qc_check_drawing_standards",
      displayName: "Civil 3D QC Check Drawing Standards",
      description: "Audits the active drawing against CAD standards for layer naming and, when asked, lineweights and colors.",
      inputShape: {
        layerPrefix: z.string().optional().describe("report layers whose name doesn't start with this prefix"),
        checkLineweights: z.boolean().optional().describe("also report layers whose lineweight is ByLayer (default false)"),
        checkColors: z.boolean().optional().describe("also report layers whose color is ByLayer or ByBlock (default false)"),
      },
      supportedActions: ["check_drawing_standards"],
      resolveAction: (rawArgs) => ({
        action: "check_drawing_standards",
        args: {
          action: "check_drawing_standards",
          layerPrefix: rawArgs.layerPrefix,
          checkLineweights: rawArgs.checkLineweights,
          checkColors: rawArgs.checkColors,
        },
      }),
    },
    {
      toolName: "civil3d_qc_fix_drawing_standards",
      displayName: "Civil 3D QC Fix Drawing Standards",
      description: "Fixes drawing-standard layer issues by renaming and restyling layers (never 0, Defpoints or xref layers). Even with no arguments it renames: spaces become underscores and names longer than 64 characters are cut. Run with dryRun first.",
      inputShape: {
        layerPrefix: z.string().optional().describe(FIX_LAYER_PREFIX_NOTE),
        fixSpaces: z.boolean().optional().describe(FIX_SPACES_NOTE),
        maxNameLength: z.number().int().positive().optional().describe(FIX_MAX_NAME_LENGTH_NOTE),
        colorIndex: z.number().int().min(1).max(255).optional(),
        lineweight: z.number().int().optional(),
        dryRun: z.boolean().optional(),
        applyToAllLayers: z.boolean().optional(),
      },
      supportedActions: ["fix_drawing_standards"],
      resolveAction: (rawArgs) => ({
        action: "fix_drawing_standards",
        args: {
          action: "fix_drawing_standards",
          layerPrefix: rawArgs.layerPrefix,
          fixSpaces: rawArgs.fixSpaces,
          maxNameLength: rawArgs.maxNameLength,
          colorIndex: rawArgs.colorIndex,
          lineweight: rawArgs.lineweight,
          dryRun: rawArgs.dryRun,
          applyToAllLayers: rawArgs.applyToAllLayers,
        },
      }),
    },
  ],
};
