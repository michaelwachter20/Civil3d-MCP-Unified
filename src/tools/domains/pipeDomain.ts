/**
 * The pipe domain: `civil3d_pipe` for gravity and pressure networks, and its aliases (`civil3d_pipe_network*`,
 * `civil3d_pipe_catalog`, `civil3d_pressure_*`, ...). The plugin side is PipeNetworkCommands.cs,
 * PressureNetworkCommands.cs and PipeHydraulicsCommands.cs; domainRuntime.ts turns these definitions into validated,
 * approval-checked MCP tools.
 *
 * Most actions forward to one plugin method. Two run in Node and call several: `size_network` (picks a catalog part
 * for each pipe with Manning's equation, optionally resizing) and `automate_profile_view` (makes sure a surface
 * profile exists, then creates a profile view and, when asked, draws a pipe run in it). workflowDomain.ts reuses
 * `size_network` and `hydraulic_analysis`. The sizing math (`partDiameter`, `fullFlowCapacity`, `partFullFlow`,
 * `sizePipe`, `defaultVelocityWindow`) is exported so tests can check it offline.
 *
 * Approval (approvalPolicy.ts): reads (list, get*, check_interference, catalog_list, calculate_hgl,
 * hydraulic_analysis) need none. Every create/add/edit/delete action needs an approvalToken, and so do size_network
 * with applyChanges (without it, it only recommends and needs none), automate_profile_view and
 * export_pressure_network (a read that returns data, but "export" in its name triggers the name rule).
 * A pressure network has no cover setting; add_pressure_run and set_pressure_cover work on its pipe runs (PressureRunCommands.cs). The composite actions make one
 * plugin write per step, so each step is its own undo step (the tool descriptions say so).
 */
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import { markStepsMayHaveRun } from "../../utils/callOutcome.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const Point3DSchema = z.object({
  x: z.number(),
  y: z.number(),
  z: z.number(),
});

/**
 * add_structure's sumpDepth is the structure's height from rim to sump (RimToSumpHeight), not Civil 3D's "Sump Depth"
 * (below the lowest pipe): a caller who meant the latter made a 1 ft deep manhole.
 */
const STRUCTURE_DEPTH_NOTE =
  "add_structure: depth from the rim down to the sump (the structure's height, e.g. 8), not Civil 3D's sump depth below the lowest pipe.";

// PressurePipe.ConnectToPipe joins two pipe ends directly (checked live 2026-12-11, straight on and at 90 degrees).
const CONNECT_ENDS_NOTE = "build_pressure_network: join pipe ends that meet (default true). Two ends at one point are joined and the answer gives the angle between them; a sharp angle may need a bend (add_pressure_fitting). Three or more ends at one point need a tee or cross fitting, so they are listed in notConnected instead.";
/** size_network's velocity window is in the drawing's units; its default follows them (defaultVelocityWindow). */
const TARGET_VELOCITY_MIN_NOTE = "slowest velocity wanted at the design flow, in the drawing's velocity units: ft/s in a drawing in feet, m/s in a metric one (default 2 ft/s or 0.61 m/s). A slower pipe gets a velocityWarning; it doesn't change the size picked";
const TARGET_VELOCITY_MAX_NOTE = "fastest velocity wanted at the design flow, in the drawing's velocity units: ft/s in a drawing in feet, m/s in a metric one (default 10 ft/s or 3.05 m/s). A faster pipe gets a velocityWarning; it isn't upsized, because a bigger pipe on the same slope flows about as fast";
const MAX_DEPTH_RATIO_NOTE = "deepest the design flow may run, as a fraction of the pipe's diameter (0.8 = 80 % full); default: the pipe may run full";
/** Which parts add_to_profile_view and automate_profile_view draw: exactly one of these ways. */
const PARTS_TO_DRAW_NOTE = "add_to_profile_view, automate_profile_view: which parts to draw, one way only: startStructure + endStructure (the run between them), partNames, or allParts";

const INVERT_SLOPE_NOTE = "the fall from start to end in PERCENT, positive when the pipe runs downhill toward its end (as pipe data gives it); with one invert, or with hold";

const PipeFlowSchema = z.object({
  pipeName: z.string(),
  designFlow: z.number().positive(),
});

const GenericPipeResponseSchema = z.object({}).passthrough();

/**
 * An argument problem found in Node after the composite actions' first plugin read (no parts list, no reference
 * alignment, ...). 2026-12-10, from the server audit: uncoded, such an error after a read was reported as "Outcome
 * unknown ... the change may or may not be in the drawing" although nothing had been changed.
 */
function invalidInput(message: string): Error {
  return Object.assign(new Error(message), { code: "CIVIL3D.INVALID_INPUT" });
}

/**
 * Every argument any `civil3d_pipe` action takes, all optional except `action`: the one input schema MCP clients
 * see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalPipeInputShape = {
  action: z.enum([
    "list",
    "get",
    "get_pipe",
    "get_structure",
    "check_interference",
    "create",
    "add_pipe",
    "add_structure",
    "catalog_list",
    "calculate_hgl",
    "hydraulic_analysis",
    "get_structure_properties",
    "size_network",
    "automate_profile_view",
    "add_to_profile_view",
    "list_pressure_networks",
    "get_pressure_network",
    "create_pressure_network",
    "build_pressure_network",
    "delete_pressure_network",
    "assign_pressure_parts_list",
    "add_pressure_run",
    "set_pressure_cover",
    "validate_pressure_network",
    "export_pressure_network",
    "add_pressure_pipe",
    "get_pressure_pipe_properties",
    "resize_pressure_pipe",
    "add_pressure_fitting",
    "get_pressure_fitting_properties",
    "add_pressure_appurtenance",
    "connect_pressure_networks",
    "export_storm_sewers",
    "set_pipe_inverts",
  ]),
  name: z.string().optional(),
  networkName: z.string().optional(),
  targetNetwork: z.string().optional().describe("connect_pressure_networks: the network that stays"),
  includeSizes: z.boolean().optional().describe("catalog_list: also each part size's dimensions with the units the catalog keeps them in"),
  sourceNetwork: z.string().optional().describe("connect_pressure_networks: the network whose parts move into it; it is gone afterwards"),
  outputPath: z.string().optional().describe("export_storm_sewers: the .stm file to write"),
  networkNames: z.array(z.string()).optional().describe("export_storm_sewers: gravity networks to write (default all with pipes)"),
  overwrite: z.boolean().optional().describe("export_storm_sewers: replace an existing file (default false)"),
  pipeName: z.string().optional(),
  structureName: z.string().optional(),
  fittingName: z.string().optional(),
  targetType: z.enum(["surface", "pipe_network"]).optional(),
  targetName: z.string().optional(),
  minClearance: z.number().optional(),
  sampleSpacing: z.number().positive().optional(),
  partsList: z.string().optional(),
  referenceSurface: z.string().optional(),
  referenceAlignment: z.string().optional(),
  style: z.string().optional(),
  layer: z.string().optional(),
  startPoint: Point3DSchema.optional(),
  endPoint: Point3DSchema.optional(),
  startStructure: z.string().optional(),
  endStructure: z.string().optional(),
  partName: z.string().optional(),
  diameter: z.number().optional(),
  x: z.number().optional(),
  y: z.number().optional(),
  rimElevation: z.number().optional(),
  sumpDepth: z.number().optional().describe(STRUCTURE_DEPTH_NOTE),
  tailwaterElevation: z.number().optional(),
  designFlow: z.number().optional(),
  manningsN: z.number().positive().optional(),
  minCoverDepth: z.number().nonnegative().optional(),
  minVelocity: z.number().nonnegative().optional(),
  maxVelocity: z.number().positive().optional(),
  minSlope: z.number().nonnegative().optional(),
  defaultDesignFlow: z.number().positive().optional(),
  perPipeDesignFlows: z.array(PipeFlowSchema).optional(),
  targetVelocityMin: z.number().positive().optional().describe(`size_network: ${TARGET_VELOCITY_MIN_NOTE}`),
  targetVelocityMax: z.number().positive().optional().describe(`size_network: ${TARGET_VELOCITY_MAX_NOTE}`),
  maxDepthRatio: z.number().min(0.1).max(1).optional().describe(`size_network: ${MAX_DEPTH_RATIO_NOTE}`),
  applyChanges: z.boolean().optional(),
  partNames: z.array(z.string()).min(1).max(1000).optional().describe(PARTS_TO_DRAW_NOTE),
  allParts: z.boolean().optional().describe("add_to_profile_view, automate_profile_view: true draws the whole network, branches included"),
  labels: z.boolean().optional().describe("add_to_profile_view, automate_profile_view: label the parts drawn (default true)"),
  pipeLabelStyle: z.string().optional().describe("add_to_profile_view, automate_profile_view: default the network's profile label style"),
  structureLabelStyle: z.string().optional().describe("add_to_profile_view, automate_profile_view: default the network's profile label style"),
  designProfileName: z.string().optional().describe("automate_profile_view: the design profile the view's bands show"),
  profileViewName: z.string().optional(),
  insertX: z.number().optional(),
  insertY: z.number().optional(),
  alignmentName: z.string().optional(),
  surfaceName: z.string().optional(),
  existingProfileName: z.string().optional(),
  surfaceProfileName: z.string().optional(),
  createSurfaceProfileIfMissing: z.boolean().optional(),
  bandSet: z.string().optional(),
  maxCoverDepth: z.number().nonnegative().optional().describe("validate_pressure_network: the most cover allowed (drawing units)"),
  cover: z.number().positive().optional().describe("add_pressure_run, set_pressure_cover: from the ground down to the top of the pipe, in drawing units (from the user or engineer)"),
  runName: z.string().optional().describe("add_pressure_run: the new run's name"),
  points: z.array(z.object({ x: z.number(), y: z.number() })).optional().describe("add_pressure_run: the path, in order; or polylineHandle"),
  polylineHandle: z.string().optional().describe("add_pressure_run: an open 2D polyline to lay the run along (it stays)"),
  addBends: z.boolean().optional().describe("add_pressure_run: put bends from the parts list in (default true)"),
  runNames: z.array(z.string()).optional().describe("set_pressure_cover: the runs to move (default every run)"),
  coverAt: z.enum(["bends", "cut_length"]).optional().describe("set_pressure_cover: where the cover is held; cut_length follows uneven ground closest (default bends)"),
  includeCoordinates: z.boolean().optional(),
  newPartName: z.string().optional(),
  newDiameter: z.number().optional(),
  position: Point3DSchema.optional().describe("add_pressure_fitting, add_pressure_appurtenance: where it goes, with its elevation"),
  rotation: z.number().optional(),
  onPipeName: z.string().optional(),
  pipes: z.array(z.object({
    startPoint: Point3DSchema,
    endPoint: Point3DSchema,
    partName: z.string().min(1),
    diameter: z.number().positive().optional(),
  })).optional().describe("build_pressure_network: every pipe of the new network, {startPoint, endPoint, partName, diameter?} (1-500)"),
  connectEnds: z.boolean().optional().describe(CONNECT_ENDS_NOTE),
  startInvert: z.number().optional().describe("set_pipe_inverts: the inside bottom elevation at the pipe's start"),
  endInvert: z.number().optional().describe("set_pipe_inverts: the inside bottom elevation at the pipe's end"),
  slopePercent: z.number().optional().describe(`set_pipe_inverts: ${INVERT_SLOPE_NOTE}`),
  hold: z.enum(["start", "end"]).optional().describe("set_pipe_inverts: with slopePercent alone, the end that keeps its invert"),
};

const PipeListArgsSchema = z.object({ action: z.literal("list") });
const PipeGetArgsSchema = z.object({ action: z.literal("get"), name: z.string() });
const PipeGetPipeArgsSchema = z.object({ action: z.literal("get_pipe"), networkName: z.string(), pipeName: z.string() });
const PipeGetStructureArgsSchema = z.object({ action: z.literal("get_structure"), networkName: z.string(), structureName: z.string() });
const PipeCheckInterferenceArgsSchema = z.object({
  action: z.literal("check_interference"),
  networkName: z.string(),
  targetType: z.enum(["surface", "pipe_network"]),
  targetName: z.string(),
  minClearance: z.number().optional().describe("Surface target: the least cover (surface minus pipe top). Pipe network target: the least gap between pipes. Default 0."),
  minCoverDepth: z.number().nonnegative().optional().describe("Surface targets only: the least cover over the pipe top, used as minClearance when that isn't given."),
  sampleSpacing: z.number().positive().optional(),
});
/**
 * The clearance check_interference sends: for a surface target the clearance is the cover, so `minCoverDepth` stands in
 * when `minClearance` isn't given (it used to be ignored, seen live 2026-12-04). Between pipe networks cover means
 * nothing, so it is refused there rather than dropped.
 */
export function coverClearance(targetType: string, minClearance?: number, minCoverDepth?: number): number | undefined {
  if (minCoverDepth === undefined) return minClearance;
  if (targetType !== "surface") {
    throw new Error("minCoverDepth applies only to targetType 'surface'; between pipe networks give minClearance (the least gap between pipes).");
  }
  if (minClearance !== undefined && minClearance !== minCoverDepth) {
    throw new Error(`minClearance (${minClearance}) and minCoverDepth (${minCoverDepth}) differ; for a surface target they are the same cover limit, so give one.`);
  }
  return minCoverDepth;
}

const PipeCreateArgsSchema = z.object({
  action: z.literal("create"),
  name: z.string(),
  partsList: z.string(),
  referenceSurface: z.string().optional(),
  referenceAlignment: z.string().optional(),
  style: z.string().optional(),
  layer: z.string().optional(),
});
/**
 * A pipe's inverts or slope: both inverts, one invert (the other end stays), one invert and a slope, or a slope with
 * `hold`. PipeMath.InvertsAfter in the plugin refuses anything that says too much or too little.
 */
const PipeSetInvertsArgsSchema = z.object({
  action: z.literal("set_pipe_inverts"),
  networkName: z.string().min(1),
  pipeName: z.string().min(1),
  startInvert: z.number().finite().optional(),
  endInvert: z.number().finite().optional(),
  slopePercent: z.number().finite().optional(),
  hold: z.enum(["start", "end"]).optional(),
});
const PipeAddPipeArgsSchema = z.object({
  action: z.literal("add_pipe"),
  networkName: z.string(),
  startPoint: Point3DSchema.optional(),
  endPoint: Point3DSchema.optional(),
  startStructure: z.string().optional(),
  endStructure: z.string().optional(),
  partName: z.string(),
  name: z.string().optional(),
  /** The same as name: get_pipe calls it pipeName, so a caller naturally passes that here too. */
  pipeName: z.string().optional(),
  diameter: z.number().optional(),
}).superRefine((value, ctx) => {
  if (!value.startPoint && !value.startStructure) {
    ctx.addIssue({ code: z.ZodIssueCode.custom, message: "Either startPoint or startStructure is required.", path: ["startPoint"] });
  }
  if (!value.endPoint && !value.endStructure) {
    ctx.addIssue({ code: z.ZodIssueCode.custom, message: "Either endPoint or endStructure is required.", path: ["endPoint"] });
  }
});
const PipeAddStructureArgsSchema = z.object({
  action: z.literal("add_structure"),
  networkName: z.string(),
  x: z.number(),
  y: z.number(),
  partName: z.string(),
  name: z.string().optional(),
  /** The same as name: get_structure calls it structureName, so a caller naturally passes that here too. */
  structureName: z.string().optional(),
  rimElevation: z.number().optional(),
  sumpDepth: z.number().optional().describe(STRUCTURE_DEPTH_NOTE),
});
const PipeCatalogListArgsSchema = z.object({ action: z.literal("catalog_list"), partsList: z.string().optional(), includeSizes: z.boolean().optional() });
const PipeCalculateHglArgsSchema = z.object({
  action: z.literal("calculate_hgl"),
  networkName: z.string(),
  tailwaterElevation: z.number().optional(),
  designFlow: z.number().optional(),
  manningsN: z.number().positive().optional(),
});
const PipeHydraulicAnalysisArgsSchema = z.object({
  action: z.literal("hydraulic_analysis"),
  networkName: z.string(),
  designFlow: z.number().optional(),
  manningsN: z.number().positive().optional(),
  minCoverDepth: z.number().nonnegative().optional(),
  minVelocity: z.number().nonnegative().optional(),
  maxVelocity: z.number().positive().optional(),
  minSlope: z.number().nonnegative().optional(),
});
const PipeStructurePropertiesArgsSchema = z.object({
  action: z.literal("get_structure_properties"),
  networkName: z.string(),
  structureName: z.string(),
});
/**
 * size_network's defaults. The schema fills in Manning's n for a call through the tool; `execute` applies it again,
 * because workflowDomain.ts's pipe_network_design calls `execute` directly, without the schema. Left to the schema
 * alone, a workflow call without it sized every pipe with n = NaN and reported the existing size as large enough.
 */
const DEFAULT_MANNINGS_N = 0.013;

/**
 * The velocity window size_network prefers when none is given: the usual 2-10 ft/s, in the drawing's units (in a
 * metric drawing 0.61-3.05 m/s), as the plugin's hydraulic analysis defaults its own limits. It can only be chosen
 * once the network's units are read, so the schemas leave the window out; a fixed 2-10 in the schema was taken as
 * 2-10 m/s in a metric drawing.
 */
export function defaultVelocityWindow(drawingUnits: string): { min: number; max: number } {
  const toDrawingUnits = drawingUnits === "feet" ? 1 : 0.3048;
  return { min: 2 * toDrawingUnits, max: 10 * toDrawingUnits };
}
const PipeSizeNetworkArgsSchema = z.object({
  action: z.literal("size_network"),
  networkName: z.string(),
  partsList: z.string().optional(),
  defaultDesignFlow: z.number().positive().optional(),
  perPipeDesignFlows: z.array(PipeFlowSchema).optional(),
  manningsN: z.number().positive().optional().default(DEFAULT_MANNINGS_N),
  targetVelocityMin: z.number().positive().optional().describe(TARGET_VELOCITY_MIN_NOTE),
  targetVelocityMax: z.number().positive().optional().describe(TARGET_VELOCITY_MAX_NOTE),
  maxDepthRatio: z.number().min(0.1).max(1).optional().describe(MAX_DEPTH_RATIO_NOTE),
  applyChanges: z.boolean().optional().default(false),
});
/** The parts to draw in a profile view and their labels, as the plugin's profileViewAddPipeParts takes them. */
const partsToDrawShape = {
  startStructure: z.string().optional(),
  endStructure: z.string().optional(),
  partNames: z.array(z.string()).min(1).max(1000).optional(),
  allParts: z.boolean().optional(),
  labels: z.boolean().optional(),
  pipeLabelStyle: z.string().optional(),
  structureLabelStyle: z.string().optional(),
};
const PipeAddToProfileViewArgsSchema = z.object({
  action: z.literal("add_to_profile_view"),
  networkName: z.string(),
  profileViewName: z.string(),
  ...partsToDrawShape,
});

/** The partsToDrawShape arguments of a call. */
function partsToDraw(args: Record<string, unknown>) {
  return Object.fromEntries(Object.keys(partsToDrawShape).map((key) => [key, args[key]]));
}

/** True when the call says which parts to draw; refuses half a run or two ways at once before anything is created. */
function drawsParts(args: Record<string, unknown>): boolean {
  const given = (name: unknown) => typeof name === "string" && name.trim() !== "";
  const run = args.startStructure != null || args.endStructure != null;
  const ways = [run, args.partNames != null, args.allParts === true].filter(Boolean).length;
  if (ways > 1 || (run && !(given(args.startStructure) && given(args.endStructure)))) {
    throw invalidInput("Say which parts to draw one way only: startStructure and endStructure together, partNames, or allParts.");
  }
  return ways === 1;
}

/** Refuses a structure or part name the network doesn't have, so automate_profile_view fails before its first write. */
function requireParts(args: Record<string, unknown>, network: PipeNetworkDetail): void {
  if (!network.structures) return; // the plugin checks it then
  const known = (parts: Array<{ name: string }>) => new Set(parts.map((part) => part.name.toLowerCase()));
  const structures = known(network.structures);
  const all = known([...network.pipes, ...network.structures]);
  const run = [args.startStructure, args.endStructure].filter((name): name is string => typeof name === "string");
  const missing = [
    ...run.filter((name) => !structures.has(name.toLowerCase())),
    ...((args.partNames ?? []) as string[]).filter((name) => !all.has(name.toLowerCase())),
  ];
  if (missing.length > 0) {
    throw invalidInput(`Pipe network '${network.name}' has no ${run.length > 0 ? "structure" : "pipe or structure"} named ${missing.map((name) => `'${name}'`).join(", ")}. Nothing was created.`);
  }
}

const PipeAutomateProfileViewArgsSchema = z.object({
  action: z.literal("automate_profile_view"),
  networkName: z.string(),
  profileViewName: z.string(),
  insertX: z.number(),
  insertY: z.number(),
  alignmentName: z.string().optional(),
  surfaceName: z.string().optional(),
  existingProfileName: z.string().optional(),
  surfaceProfileName: z.string().optional(),
  createSurfaceProfileIfMissing: z.boolean().optional().default(true),
  style: z.string().optional(),
  bandSet: z.string().optional(),
  designProfileName: z.string().optional(),
  ...partsToDrawShape,
});
const PipeListPressureNetworksArgsSchema = z.object({ action: z.literal("list_pressure_networks") });
const PipeGetPressureNetworkArgsSchema = z.object({ action: z.literal("get_pressure_network"), name: z.string() });
const PipeCreatePressureNetworkArgsSchema = z.object({
  action: z.literal("create_pressure_network"),
  name: z.string(),
  partsList: z.string(),
  layer: z.string().optional(),
  referenceAlignment: z.string().optional(),
  referenceSurface: z.string().optional(),
});
/**
 * `build_pressure_network`: a new network and all its pipes in one call (one approval, one undo step; a failing row
 * leaves nothing behind). Two pipe ends that meet are joined (connectEnds, default true); three or more at one point
 * need a tee or cross fitting, so they are listed, not joined.
 */
const PipeBuildPressureNetworkArgsSchema = z.object({
  action: z.literal("build_pressure_network"),
  name: z.string().min(1),
  partsList: z.string().min(1),
  layer: z.string().optional(),
  referenceAlignment: z.string().optional(),
  referenceSurface: z.string().optional(),
  pipes: z.array(z.object({
    startPoint: Point3DSchema,
    endPoint: Point3DSchema,
    partName: z.string().min(1),
    diameter: z.number().positive().optional(),
  })).min(1).max(500),
  connectEnds: z.boolean().optional().describe(CONNECT_ENDS_NOTE),
});
const PipeDeletePressureNetworkArgsSchema = z.object({ action: z.literal("delete_pressure_network"), name: z.string() });
const PipeAssignPressurePartsListArgsSchema = z.object({
  action: z.literal("assign_pressure_parts_list"),
  networkName: z.string(),
  partsList: z.string(),
});
const PipeSetPressureCoverArgsSchema = z.object({
  action: z.literal("set_pressure_cover"),
  networkName: z.string(),
  cover: z.number().positive(),
  runNames: z.array(z.string().min(1)).min(1).optional(),
  coverAt: z.enum(["bends", "cut_length"]).optional(),
});
/** A new pipe run along points or a polyline, at a depth of cover below the network's reference surface. */
const PipeAddPressureRunArgsSchema = z.object({
  action: z.literal("add_pressure_run"),
  networkName: z.string(),
  runName: z.string().min(1),
  partName: z.string().min(1),
  cover: z.number().positive(),
  points: z.array(z.object({ x: z.number(), y: z.number() })).min(2).max(500).optional(),
  polylineHandle: z.string().optional(),
  addBends: z.boolean().optional(),
}).refine((value) => (value.points === undefined) !== (value.polylineHandle === undefined), { message: "Give points or polylineHandle, one of the two." });
const PipeValidatePressureNetworkArgsSchema = z.object({
  action: z.literal("validate_pressure_network"),
  networkName: z.string(),
  minCoverDepth: z.number().nonnegative().optional(),
  maxCoverDepth: z.number().nonnegative().optional(),
});
const PipeExportPressureNetworkArgsSchema = z.object({
  action: z.literal("export_pressure_network"),
  networkName: z.string(),
  includeCoordinates: z.boolean().optional().default(true),
});
const PipeConnectPressureNetworksArgsSchema = z.object({
  action: z.literal("connect_pressure_networks"),
  targetNetwork: z.string(),
  sourceNetwork: z.string(),
});
const PipeExportStormSewersArgsSchema = z.object({
  action: z.literal("export_storm_sewers"),
  outputPath: z.string().min(1),
  networkNames: z.array(z.string().min(1)).optional(),
  overwrite: z.boolean().optional(),
});
const PipeAddPressurePipeArgsSchema = z.object({
  action: z.literal("add_pressure_pipe"),
  networkName: z.string(),
  partName: z.string(),
  // z is required, as for gravity pipes: left out it was 0, a pipe at elevation 0 (audit 2026-12-22).
  startPoint: Point3DSchema,
  endPoint: Point3DSchema,
  diameter: z.number().optional(),
});
const PipeGetPressurePipePropertiesArgsSchema = z.object({
  action: z.literal("get_pressure_pipe_properties"),
  networkName: z.string(),
  pipeName: z.string(),
});
const PipeResizePressurePipeArgsSchema = z.object({
  action: z.literal("resize_pressure_pipe"),
  networkName: z.string(),
  pipeName: z.string(),
  newPartName: z.string(),
  newDiameter: z.number().optional(),
});
const PipeAddPressureFittingArgsSchema = z.object({
  action: z.literal("add_pressure_fitting"),
  networkName: z.string(),
  partName: z.string(),
  position: Point3DSchema,
  rotation: z.number().optional(),
});
const PipeGetPressureFittingPropertiesArgsSchema = z.object({
  action: z.literal("get_pressure_fitting_properties"),
  networkName: z.string(),
  fittingName: z.string(),
});
const PipeAddPressureAppurtenanceArgsSchema = z.object({
  action: z.literal("add_pressure_appurtenance"),
  networkName: z.string(),
  partName: z.string(),
  position: Point3DSchema,
  rotation: z.number().optional(),
  onPipeName: z.string().optional(),
});

/** The parts of getPipeNetwork's answer the sizing and profile-view actions use. */
type PipeNetworkDetail = {
  name: string;
  partsList?: string;
  referenceAlignment?: string;
  referenceSurface?: string;
  /** The drawing's linear units: "feet", "meters" or "other" (older plugins leave it out). */
  units?: string;
  pipes: Array<{
    name: string;
    /** Inner diameter, in drawing units. */
    diameter: number;
    /** The fall from start to end as a ratio (older plugins: Civil 3D's Pipe.Slope, its absolute value); the sizing
     * uses slopePercent when present. */
    slope: number | null;
    /** Fall over horizontal length, in percent, from the pipe's centerline ends (newer plugins). */
    slopePercent?: number | null;
    /** The catalog size the pipe has now ("15 inch Concrete Pipe"), when the plugin reports it. */
    partSizeName?: string | null;
    length: number;
  }>;
  structures?: Array<{ name: string }>;
};

type PartsCatalogResponse = {
  /** pipeParts: the pipe sizes alone (newer plugins); parts has the structures too. */
  partsLists: Array<{ name: string | null; parts: string[]; pipeParts?: string[] }>;
};

/** One drawing unit, in each unit a catalog size may be written in. */
const PER_DRAWING_UNIT: Record<"feet" | "meters", Record<string, number>> = {
  feet: { in: 12, mm: 304.8, cm: 30.48, m: 0.3048, ft: 1 },
  meters: { in: 39.37007874, mm: 1000, cm: 100, m: 1, ft: 3.280839895 },
};

/**
 * A part's size from its catalog name, in drawing units: the first number, in the unit written after it ("15 inch
 * Concrete Pipe", '15" RCP', "375 mm PVC", "0.6 m"). With no unit written, inches in a drawing in feet and
 * millimetres in one in meters, as Civil 3D's catalogs name them. Null when the name has no number or the drawing's
 * units are neither feet nor meters.
 */
export function partDiameter(partName: string, drawingUnits: string): number | null {
  if (drawingUnits !== "feet" && drawingUnits !== "meters") return null;
  const match = partName.match(/(\d+(?:\.\d+)?)\s*(millimet(?:er|re)s?|mm|centimet(?:er|re)s?|cm|inch(?:es)?|in\b|"|''|feet|foot|ft\b|'|met(?:er|re)s?|m\b)?/i);
  if (!match) return null;
  const value = Number(match[1]);
  if (!Number.isFinite(value)) return null;
  const word = (match[2] ?? "").toLowerCase();
  const unit = word.startsWith("mil") || word === "mm" ? "mm"
    : word.startsWith("cent") || word === "cm" ? "cm"
    : word.startsWith("inch") || word === "in" || word === '"' || word === "''" ? "in"
    : word.startsWith("fe") || word.startsWith("fo") || word === "ft" || word === "'" ? "ft"
    : word.startsWith("met") || word === "m" ? "m"
    : drawingUnits === "feet" ? "in" : "mm";
  return value / PER_DRAWING_UNIT[drawingUnits][unit];
}

/**
 * Full-flow capacity of a circular pipe, Manning's equation Q = (k/n) A R^(2/3) S^(1/2) with R = D/4: k = 1.486 in
 * feet (Q in cubic feet per second), 1 in meters (cubic meters per second). The slope is in percent; a flat pipe
 * counts as a tiny slope, not zero.
 */
export function fullFlowCapacity(diameter: number, slopePct: number, manningsN: number, drawingUnits: string): number {
  const k = drawingUnits === "feet" ? 1.486 : 1;
  const slope = Math.max(Math.abs(slopePct) / 100, 1e-6);
  const area = Math.PI * diameter * diameter / 4;
  const hydraulicRadius = diameter / 4;
  return (k / manningsN) * area * Math.pow(hydraulicRadius, 2 / 3) * Math.sqrt(slope);
}

/** Depth ratio at which a circular pipe carries the most by Manning's equation; deeper than this it counts as full. */
const DEPTH_OF_MOST_FLOW = 0.938;

/** Area and flow of a circular pipe running `depthRatio` (y/D) deep, as fractions of the full pipe's. */
function partFullRatios(depthRatio: number): { area: number; flow: number } {
  const angle = 2 * Math.acos(1 - 2 * depthRatio);
  if (!(angle > 0)) return { area: 0, flow: 0 };
  const area = (angle - Math.sin(angle)) / (2 * Math.PI);
  return { area, flow: area * Math.pow(1 - Math.sin(angle) / angle, 2 / 3) };
}

/**
 * How deep and how fast `flow` runs in a circular pipe of this capacity (Manning's equation, uniform flow): the depth as
 * a fraction of the diameter, and Q / wetted area. A flow at or over the capacity runs full, at Q / the whole area. The
 * same math as the plugin's hydraulic analysis (PipeMath.cs), so the two answers agree.
 */
export function partFullFlow(flow: number, capacity: number, diameter: number): { depthRatio: number; velocity: number } {
  const fullArea = Math.PI * diameter * diameter / 4;
  const flowRatio = flow / capacity;
  if (!(flowRatio < 1)) return { depthRatio: 1, velocity: fullArea > 0 ? flow / fullArea : 0 };
  let low = 0;
  let high = DEPTH_OF_MOST_FLOW;
  for (let i = 0; i < 60; i++) {
    const mid = (low + high) / 2;
    if (partFullRatios(mid).flow >= flowRatio) high = mid;
    else low = mid;
  }
  return { depthRatio: high, velocity: flow / (fullArea * partFullRatios(high).area) };
}

/** The smallest diameter whose full-flow capacity carries `flow`, by bisection (doubling the upper bound first). */
function solveRequiredDiameter(flow: number, slopePct: number, manningsN: number, drawingUnits: string): number {
  // Every comparison with NaN is false, so the bisection below would end at its starting size and look like an answer.
  if (!(manningsN > 0) || !Number.isFinite(manningsN)) {
    throw new Error(`Manning's n must be a positive number to size a pipe (got ${manningsN}).`);
  }
  let low = 0.001;
  let high = 1;
  while (fullFlowCapacity(high, slopePct, manningsN, drawingUnits) < flow && high < 1_000_000) high *= 2;
  for (let i = 0; i < 60; i++) {
    const mid = (low + high) / 2;
    if (fullFlowCapacity(mid, slopePct, manningsN, drawingUnits) >= flow) high = mid;
    else low = mid;
  }
  return high;
}

/**
 * Picks the catalog part for one pipe: the smallest at least `requiredDiameter`, else the largest there is. Null when no
 * part name has a size that can be read in the drawing's units. Velocity doesn't choose the size: until 2026-12-29 a
 * steep pipe was upsized until flow / full area fell inside the window, though the water in a bigger pipe on the same
 * slope runs about as fast (20 cfs at 10 %: 19.7 ft/s in an 18" and in a 21").
 */
function chooseBestPart(partNames: string[], requiredDiameter: number, drawingUnits: string) {
  const candidates = partNames
    .map((name) => ({ name, diameter: partDiameter(name, drawingUnits) }))
    .filter((candidate): candidate is { name: string; diameter: number } => candidate.diameter != null)
    .sort((a, b) => a.diameter - b.diameter);

  return candidates.find((candidate) => candidate.diameter >= requiredDiameter) ?? candidates[candidates.length - 1] ?? null;
}

/** What to do about a design-flow velocity outside the wanted window, or undefined inside it. */
function velocityWarning(velocity: number, min: number, max: number, drawingUnits: string): string | undefined {
  const units = drawingUnits === "feet" ? "ft/s" : "m/s";
  const flows = `The design flow runs at ${velocity.toFixed(2)} ${units}`;
  if (velocity > max) {
    return `${flows}, faster than ${max.toFixed(2)}. A bigger pipe on the same slope doesn't slow it: flatten the slope, add a drop, or use a pipe that stands the velocity.`;
  }
  if (velocity < min) {
    return `${flows}, slower than ${min.toFixed(2)}, so it may not clean itself. A bigger pipe doesn't help: steepen the slope.`;
  }
  return undefined;
}

/**
 * size_network's decision for one pipe, without touching the drawing: the recommendation it reports and, when
 * `applyChanges` and the pipe's part isn't the chosen one already, the part to swap to (the part sets the size; no
 * separate diameter is sent). Flow is in cubic feet per second in a drawing in feet, cubic meters per second in one
 * in meters; velocities in feet or meters per second. The size carries the flow, full or no deeper than
 * `maxDepthRatio`; a velocity outside the window is a warning only. A drawing in other units, or a pipe with no design
 * flow, is only reported.
 */
export function sizePipe(
  pipe: PipeNetworkDetail["pipes"][number],
  partNames: string[],
  designFlow: number | undefined,
  options: { manningsN: number; velocityMin: number; velocityMax: number; maxDepthRatio?: number; applyChanges: boolean; drawingUnits: string },
): { recommendation: Record<string, unknown>; swapTo: string | null } {
  const base = { pipeName: pipe.name, currentPart: pipe.partSizeName ?? null, currentDiameter: pipe.diameter };
  if (!designFlow) {
    return { recommendation: { ...base, status: "skipped", reason: "No design flow was supplied for this pipe." }, swapTo: null };
  }
  if (options.drawingUnits !== "feet" && options.drawingUnits !== "meters") {
    return {
      recommendation: { ...base, status: "skipped", reason: "The drawing's units aren't feet or meters, so catalog sizes can't be compared with it." },
      swapTo: null,
    };
  }
  // slope is a ratio (both from older and newer plugins); sizing works on its size only, so its sign doesn't matter.
  const slopePct = pipe.slopePercent ?? (pipe.slope ?? 0) * 100;
  // A pipe held to a depth carries this fraction of its full flow, so it is sized for that much more.
  const depthLimit = options.maxDepthRatio ?? 1;
  const usable = depthLimit >= DEPTH_OF_MOST_FLOW ? 1 : Math.min(1, partFullRatios(depthLimit).flow);
  const requiredDiameter = solveRequiredDiameter(designFlow / usable, slopePct, options.manningsN, options.drawingUnits);
  const selected = chooseBestPart(partNames, requiredDiameter, options.drawingUnits);
  if (!selected) {
    return { recommendation: { ...base, status: "skipped", reason: "No catalog part name has a size that could be read." }, swapTo: null };
  }
  // The largest there is when none is big enough: a pipe set to it would look sized and still be too small.
  const undersized = selected.diameter < requiredDiameter;
  // The part the pipe has now, by name when the plugin says it; else by size (a thousandth of a drawing unit).
  const alreadyThere = pipe.partSizeName
    ? pipe.partSizeName.trim().toLowerCase() === selected.name.trim().toLowerCase()
    : Math.abs(selected.diameter - pipe.diameter) < 1e-3;
  const swapTo = options.applyChanges && !alreadyThere && !undersized ? selected.name : null;
  const capacity = fullFlowCapacity(selected.diameter, slopePct, options.manningsN, options.drawingUnits);
  const running = partFullFlow(designFlow, capacity, selected.diameter);
  // Over capacity the pipe itself is too small, and a bigger one does slow the flow: `reason` says that.
  const warning = designFlow > capacity ? undefined : velocityWarning(running.velocity, options.velocityMin, options.velocityMax, options.drawingUnits);
  return {
    recommendation: {
      ...base,
      designFlow,
      slopePercent: Number(slopePct.toFixed(4)),
      requiredDiameter: Number(requiredDiameter.toFixed(4)),
      selectedPart: selected.name,
      selectedDiameter: Number(selected.diameter.toFixed(4)),
      selectedVelocity: Number(running.velocity.toFixed(3)),
      depthRatio: Number(running.depthRatio.toFixed(3)),
      percentOfCapacity: Number((designFlow / capacity * 100).toFixed(1)),
      ...(warning ? { velocityWarning: warning } : {}),
      units: options.drawingUnits,
      changeNeeded: !alreadyThere,
      applied: swapTo != null,
      status: undersized ? "undersized" : "ok",
      ...(undersized ? { reason: `No pipe in the parts list is big enough for this flow${options.maxDepthRatio != null ? " at this depth" : ""} (selectedPart is the largest), so the pipe was left as it is.` } : {}),
    },
    swapTo,
  };
}

/**
 * The pipe domain's actions and exposures, listed in toolManifest.ts. exposures[0] is the canonical `civil3d_pipe`
 * tool; the rest are aliases (exposed with CIVIL3D_ENABLE_TOOL_ALIASES=true, always callable over HTTP).
 */
export const PIPE_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "pipe",
  actions: {
    // Gravity networks (PipeNetworkCommands.cs): list, get, get_pipe, get_structure, check_interference and
    // catalog_list read; create, add_pipe and add_structure write (approval). calculate_hgl, hydraulic_analysis and
    // get_structure_properties are read-only calculations in PipeHydraulicsCommands.cs.
    list: {
      action: "list",
      inputSchema: PipeListArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listPipeNetworks"],
      execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listPipeNetworks", {})),
    },
    get: {
      action: "get",
      inputSchema: PipeGetArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getPipeNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getPipeNetwork", { name: args.name })),
    },
    get_pipe: {
      action: "get_pipe",
      inputSchema: PipeGetPipeArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getPipe"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getPipe", { networkName: args.networkName, pipeName: args.pipeName })),
    },
    get_structure: {
      action: "get_structure",
      inputSchema: PipeGetStructureArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getStructure"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getStructure", { networkName: args.networkName, structureName: args.structureName })),
    },
    check_interference: {
      action: "check_interference",
      inputSchema: PipeCheckInterferenceArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["checkPipeNetworkInterference"],
      execute: async (args) => {
        const typed = args as z.infer<typeof PipeCheckInterferenceArgsSchema>;
        // Checked before connecting, so a refused minCoverDepth never reaches the plugin.
        const minClearance = coverClearance(typed.targetType, typed.minClearance, typed.minCoverDepth);
        return await withApplicationConnection(async (appClient) => await appClient.sendCommand("checkPipeNetworkInterference", {
          networkName: typed.networkName,
          targetType: typed.targetType,
          targetName: typed.targetName,
          minClearance,
          sampleSpacing: typed.sampleSpacing,
        }));
      },
    },
    create: {
      action: "create",
      inputSchema: PipeCreateArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createPipeNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("createPipeNetwork", {
        name: args.name,
        partsList: args.partsList,
        referenceSurface: args.referenceSurface,
        referenceAlignment: args.referenceAlignment,
        style: args.style,
        layer: args.layer,
      })),
    },
    set_pipe_inverts: {
      action: "set_pipe_inverts",
      inputSchema: PipeSetInvertsArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setPipeInverts"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("setPipeInverts", {
        networkName: args.networkName,
        pipeName: args.pipeName,
        startInvert: args.startInvert,
        endInvert: args.endInvert,
        slopePercent: args.slopePercent,
        hold: args.hold,
      })),
    },
    add_pipe: {
      action: "add_pipe",
      inputSchema: PipeAddPipeArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addPipeToNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("addPipeToNetwork", {
        networkName: args.networkName,
        startPoint: args.startPoint,
        endPoint: args.endPoint,
        startStructure: args.startStructure,
        endStructure: args.endStructure,
        partName: args.partName,
        name: args.name ?? args.pipeName,
        diameter: args.diameter,
      })),
    },
    add_structure: {
      action: "add_structure",
      inputSchema: PipeAddStructureArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addStructureToNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("addStructureToNetwork", {
        networkName: args.networkName,
        x: args.x,
        y: args.y,
        partName: args.partName,
        name: args.name ?? args.structureName,
        rimElevation: args.rimElevation,
        sumpDepth: args.sumpDepth,
      })),
    },
    catalog_list: {
      action: "catalog_list",
      inputSchema: PipeCatalogListArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listPipePartsCatalog"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listPipePartsCatalog", { partsList: args.partsList, includeSizes: args.includeSizes })),
    },
    calculate_hgl: {
      action: "calculate_hgl",
      inputSchema: PipeCalculateHglArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["calculatePipeNetworkHgl"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("calculatePipeNetworkHgl", {
        networkName: args.networkName,
        tailwaterElevation: args.tailwaterElevation ?? null,
        designFlow: args.designFlow ?? null,
        manningsN: args.manningsN ?? 0.013,
      })),
    },
    hydraulic_analysis: {
      action: "hydraulic_analysis",
      inputSchema: PipeHydraulicAnalysisArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["analyzePipeNetworkHydraulics"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("analyzePipeNetworkHydraulics", {
        networkName: args.networkName,
        designFlow: args.designFlow ?? null,
        manningsN: args.manningsN ?? 0.013,
        // Left out, the plugin picks defaults in the drawing's units (feet or meters).
        minCoverDepth: args.minCoverDepth ?? null,
        minVelocity: args.minVelocity ?? null,
        maxVelocity: args.maxVelocity ?? null,
        minSlope: args.minSlope ?? 0.5,
      })),
    },
    get_structure_properties: {
      action: "get_structure_properties",
      inputSchema: PipeStructurePropertiesArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getPipeStructureProperties"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getPipeStructureProperties", {
        networkName: args.networkName,
        structureName: args.structureName,
      })),
    },
    // For each pipe in the network: its design flow (perPipeDesignFlows by name, else defaultDesignFlow; pipes with
    // neither are skipped), the diameter Manning's equation needs at the pipe's slope, and the best catalog part
    // (sizePipe: catalog sizes read in the drawing's units, Manning's in feet or meters to match). With applyChanges a
    // pipe whose part isn't that one already is swapped to it; otherwise it only recommends. Declared a non-retryable
    // edit because applying is a drawing change; without applyChanges it only reads (readOnlyWhen), so no approval.
    // Each swap is its own resizePipeInNetwork call, so applying makes one undo step per resized pipe.
    size_network: {
      action: "size_network",
      inputSchema: PipeSizeNetworkArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["analyze", "edit", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["getPipeNetwork", "listPipePartsCatalog", "resizePipeInNetwork"],
      readOnlyWhen: (args) => args.applyChanges !== true,
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const network = await appClient.sendCommand("getPipeNetwork", { name: args.networkName }) as PipeNetworkDetail;
        const partsListName = args.partsList ?? network.partsList;
        if (!partsListName) throw invalidInput("No parts list was provided and the pipe network does not expose one.");

        const catalog = await appClient.sendCommand("listPipePartsCatalog", { partsList: partsListName }) as PartsCatalogResponse;
        const list = catalog.partsLists.find((item) => item.name?.toLowerCase() === String(partsListName).toLowerCase());
        const parts = list?.pipeParts ?? list?.parts ?? [];
        if (parts.length === 0) throw invalidInput(`Parts list '${partsListName}' does not contain any pipe parts.`);

        const perPipeDesignFlows = (args.perPipeDesignFlows ?? []) as Array<z.infer<typeof PipeFlowSchema>>;
        const flowMap = new Map(perPipeDesignFlows.map((item) => [item.pipeName.toLowerCase(), item.designFlow]));
        const recommendations: Array<Record<string, unknown>> = [];
        let appliedCount = 0;

        const drawingUnits = network.units ?? "other";
        const velocityWindow = defaultVelocityWindow(drawingUnits);
        for (const pipe of network.pipes) {
          const flow = flowMap.get(pipe.name.toLowerCase()) ?? args.defaultDesignFlow;
          const { recommendation, swapTo } = sizePipe(pipe, parts, flow == null ? undefined : Number(flow), {
            manningsN: Number(args.manningsN ?? DEFAULT_MANNINGS_N),
            velocityMin: Number(args.targetVelocityMin ?? velocityWindow.min),
            velocityMax: Number(args.targetVelocityMax ?? velocityWindow.max),
            maxDepthRatio: args.maxDepthRatio == null ? undefined : Number(args.maxDepthRatio),
            applyChanges: Boolean(args.applyChanges),
            drawingUnits,
          });
          if (swapTo) {
            await appClient.sendCommand("resizePipeInNetwork", { networkName: args.networkName, pipeName: pipe.name, newPartName: swapTo });
            appliedCount++;
          }
          recommendations.push(recommendation);
        }

        return { networkName: args.networkName, partsList: partsListName, units: drawingUnits, applyChanges: args.applyChanges, appliedCount, recommendations };
      }),
    },
    // Uses the network's reference alignment and surface unless given. Creates the existing-ground profile (default
    // name EG_<alignment>) only when it is missing and createSurfaceProfileIfMissing is set, then a profile view, then
    // draws the parts asked for in it (none unless asked): up to three plugin writes, so up to three undo steps (the
    // plugin has no single-transaction method for them).
    automate_profile_view: {
      action: "automate_profile_view",
      inputSchema: PipeAutomateProfileViewArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "manage", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["getPipeNetwork", "listProfiles", "createProfileFromSurface", "profileViewCreate", "profileViewAddPipeParts"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const drawParts = drawsParts(args);
        const network = await appClient.sendCommand("getPipeNetwork", { name: args.networkName }) as PipeNetworkDetail;
        if (drawParts) requireParts(args, network);
        const alignmentName = args.alignmentName ?? network.referenceAlignment;
        if (!alignmentName) throw invalidInput("The pipe network does not expose a reference alignment. Provide 'alignmentName' explicitly.");

        const surfaceName = args.surfaceName ?? network.referenceSurface;
        const profileName = String(args.existingProfileName ?? args.surfaceProfileName ?? `EG_${alignmentName}`);
        const profileList = await appClient.sendCommand("listProfiles", { alignmentName }) as { profiles?: Array<{ name: string; type?: string }> };
        const existing = (profileList.profiles ?? []).find((profile) => profile.name.toLowerCase() === profileName.toLowerCase());

        let profileWarning: string | null = null; // a ground profile that came out empty
        if (!existing) {
          if (!args.createSurfaceProfileIfMissing) throw invalidInput(`Profile '${profileName}' does not exist and automatic creation is disabled.`);
          if (!surfaceName) throw invalidInput("No surface was supplied or found on the pipe network, so the EG profile cannot be created.");
          const made = await appClient.sendCommand("createProfileFromSurface", { alignmentName, profileName, surfaceName }) as { warning?: string | null };
          profileWarning = made?.warning ?? null;
        }

        const profileView = await appClient.sendCommand("profileViewCreate", {
          alignmentName,
          profileViewName: args.profileViewName,
          insertX: args.insertX,
          insertY: args.insertY,
          style: args.style,
          bandSet: args.bandSet,
          // The bands' ground is this profile, unless the caller named a profile that isn't a ground one.
          bandGroundProfile: !existing || existing.type === "surface" ? profileName : undefined,
          bandDesignProfile: args.designProfileName,
        });
        const partsDrawn = drawParts
          ? await appClient.sendCommand("profileViewAddPipeParts", { networkName: args.networkName, profileViewName: args.profileViewName, ...partsToDraw(args) })
          : null;

        return { networkName: args.networkName, alignmentName, surfaceName: surfaceName ?? null, profileName, profileWarning, profileView, partsDrawn };
      }),
    },
    // Draws chosen parts of a gravity network in an existing profile view, with labels (ProfileViewPartCommands.cs):
    // one undo step.
    add_to_profile_view: {
      action: "add_to_profile_view",
      inputSchema: PipeAddToProfileViewArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileViewAddPipeParts"],
      execute: async (args) => {
        if (!drawsParts(args)) throw invalidInput("Say which parts to draw: startStructure and endStructure (the run between them), partNames, or allParts=true for the whole network.");
        return await withApplicationConnection(async (appClient) => await appClient.sendCommand("profileViewAddPipeParts", {
          networkName: args.networkName,
          profileViewName: args.profileViewName,
          ...partsToDraw(args),
        }));
      },
    },
    // Pressure networks (PressureNetworkCommands.cs): one plugin call per action. Reads: list_pressure_networks,
    // get_pressure_network, export_pressure_network (approval by its name), get_pressure_pipe_properties,
    // get_pressure_fitting_properties, validate_pressure_network.
    // Everything else writes the drawing and needs approval.
    list_pressure_networks: {
      action: "list_pressure_networks",
      inputSchema: PipeListPressureNetworksArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listPressureNetworks"],
      execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listPressureNetworks", {})),
    },
    get_pressure_network: {
      action: "get_pressure_network",
      inputSchema: PipeGetPressureNetworkArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getPressureNetworkInfo"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getPressureNetworkInfo", { name: args.name })),
    },
    create_pressure_network: {
      action: "create_pressure_network",
      inputSchema: PipeCreatePressureNetworkArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createPressureNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("createPressureNetwork", {
        name: args.name,
        partsList: args.partsList,
        layer: args.layer,
        referenceAlignment: args.referenceAlignment,
        referenceSurface: args.referenceSurface,
      })),
    },
    delete_pressure_network: {
      action: "delete_pressure_network",
      inputSchema: PipeDeletePressureNetworkArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["delete"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deletePressureNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("deletePressureNetwork", { name: args.name })),
    },
    assign_pressure_parts_list: {
      action: "assign_pressure_parts_list",
      inputSchema: PipeAssignPressurePartsListArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["assignPressurePartsList"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("assignPressurePartsList", {
        networkName: args.networkName,
        partsList: args.partsList,
      })),
    },
    set_pressure_cover: {
      action: "set_pressure_cover",
      inputSchema: PipeSetPressureCoverArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setPressureNetworkCover"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("setPressureNetworkCover", {
        networkName: args.networkName,
        cover: args.cover,
        runNames: args.runNames,
        coverAt: args.coverAt,
      })),
    },
    add_pressure_run: {
      action: "add_pressure_run",
      inputSchema: PipeAddPressureRunArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addPressureRun"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("addPressureRun", {
        networkName: args.networkName,
        runName: args.runName,
        partName: args.partName,
        cover: args.cover,
        points: args.points,
        polylineHandle: args.polylineHandle,
        addBends: args.addBends,
      })),
    },
    validate_pressure_network: {
      action: "validate_pressure_network",
      inputSchema: PipeValidatePressureNetworkArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "analyze", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["validatePressureNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("validatePressureNetwork", { networkName: args.networkName, minCoverDepth: args.minCoverDepth, maxCoverDepth: args.maxCoverDepth })),
    },
    // Returns the network as data in the answer and writes no file, so it is declared a read (`export` means a file).
    // Its name still contains "export", so approvalPolicy's name rule asks for a token all the same.
    export_pressure_network: {
      action: "export_pressure_network",
      inputSchema: PipeExportPressureNetworkArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["exportPressureNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("exportPressureNetwork", {
        networkName: args.networkName,
        includeCoordinates: args.includeCoordinates,
      })),
    },
    // Whole gravity networks to a Storm Sewers .stm file (StormSewersCommands.cs); writes a file, so it needs approval.
    export_storm_sewers: {
      action: "export_storm_sewers",
      inputSchema: PipeExportStormSewersArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["export", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["exportStormSewers"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("exportStormSewers", {
        outputPath: args.outputPath,
        networkNames: args.networkNames,
        overwrite: args.overwrite ?? false,
      })),
    },
    // Civil 3D's own merge command, its windows hidden and answered by the plugin (DialogRowPicker.cs): one undo step.
    connect_pressure_networks: {
      action: "connect_pressure_networks",
      inputSchema: PipeConnectPressureNetworksArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["connectPressureNetworks"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("connectPressureNetworks", {
        targetNetwork: args.targetNetwork,
        sourceNetwork: args.sourceNetwork,
      })),
    },
    // One transaction: the network and every pipe, or nothing (buildPressureNetwork checks every row first).
    build_pressure_network: {
      action: "build_pressure_network",
      inputSchema: PipeBuildPressureNetworkArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["buildPressureNetwork"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("buildPressureNetwork", {
        name: args.name,
        partsList: args.partsList,
        layer: args.layer,
        referenceAlignment: args.referenceAlignment,
        referenceSurface: args.referenceSurface,
        pipes: args.pipes,
        connectEnds: args.connectEnds ?? true,
      })),
    },
    add_pressure_pipe: {
      action: "add_pressure_pipe",
      inputSchema: PipeAddPressurePipeArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addPressurePipe"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("addPressurePipe", {
        networkName: args.networkName,
        partName: args.partName,
        startPoint: args.startPoint,
        endPoint: args.endPoint,
        diameter: args.diameter,
      })),
    },
    get_pressure_pipe_properties: {
      action: "get_pressure_pipe_properties",
      inputSchema: PipeGetPressurePipePropertiesArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getPressurePipeProperties"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getPressurePipeProperties", {
        networkName: args.networkName,
        pipeName: args.pipeName,
      })),
    },
    resize_pressure_pipe: {
      action: "resize_pressure_pipe",
      inputSchema: PipeResizePressurePipeArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["resizePressurePipe"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("resizePressurePipe", {
        networkName: args.networkName,
        pipeName: args.pipeName,
        newPartName: args.newPartName,
        newDiameter: args.newDiameter,
      })),
    },
    add_pressure_fitting: {
      action: "add_pressure_fitting",
      inputSchema: PipeAddPressureFittingArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addPressureFitting"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("addPressureFitting", {
        networkName: args.networkName,
        partName: args.partName,
        position: args.position,
        rotation: args.rotation,
      })),
    },
    get_pressure_fitting_properties: {
      action: "get_pressure_fitting_properties",
      inputSchema: PipeGetPressureFittingPropertiesArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getPressureFittingProperties"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getPressureFittingProperties", {
        networkName: args.networkName,
        fittingName: args.fittingName,
      })),
    },
    add_pressure_appurtenance: {
      action: "add_pressure_appurtenance",
      inputSchema: PipeAddPressureAppurtenanceArgsSchema,
      responseSchema: GenericPipeResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addPressureAppurtenance"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("addPressureAppurtenance", {
        networkName: args.networkName,
        partName: args.partName,
        position: args.position,
        rotation: args.rotation,
        onPipeName: args.onPipeName,
      })),
    },
  },
  // exposures[0] is the canonical tool; each alias fixes its action (or a subset) and passes arguments through.
  exposures: [
    {
      toolName: "civil3d_pipe",
      displayName: "Civil 3D Pipe",
      description: "Reads, analyzes, designs, and manages Civil 3D gravity and pressure pipe systems through a single domain tool. size_network with applyChanges resizes each pipe as its own undo step, and automate_profile_view creates the EG profile, the profile view and (when told which parts) the pipes drawn in it as separate undo steps. size_network picks the smallest part that carries the design flow and reports how deep and fast it runs. add_to_profile_view draws a pipe run, named parts or the whole network in an existing profile view, with labels, in one undo step. In pipe data, slope (a ratio) and slopePercent are both the fall from start to end: positive when the pipe runs downhill toward its end. build_pressure_network makes a pressure network and all its pipes in one undo step (a failing row leaves nothing) and joins pipe ends that meet (connectEnds, default true; three or more ends at one point need a fitting and are listed); pressure pipe data gives minimumCover and maximumCover (worked out from the reference surface). validate_pressure_network lists ends joined to nothing and, with minCoverDepth or maxCoverDepth (drawing units, from the engineer), pipes outside those cover limits; it checks nothing else and never says the network is valid. add_pressure_run lays a new pipe run along points or a polyline at a set cover below the network's reference surface, with bends; set_pressure_cover moves runs already there (all, or runNames) to another cover, where they follow the ground from then on. Cover is held at the bends, so read each pipe's cover back and tell the user every warning. connect_pressure_networks merges sourceNetwork into targetNetwork in one undo step (sourceNetwork is gone afterwards). export_storm_sewers writes whole gravity networks to a Storm Sewers .stm file. set_pipe_inverts raises or lowers a gravity pipe's ends: startInvert and/or endInvert, or slopePercent with one invert or with hold (start or end keeps its invert); no other pipe moves, but Civil 3D can raise a rim or move a sump to fit the pipe: the answer says so (warnings, for the user) and lists the other pipes at its structures.",
      inputShape: canonicalPipeInputShape,
      supportedActions: [
        "list", "get", "get_pipe", "get_structure", "check_interference", "create", "add_pipe", "add_structure",
        "catalog_list", "calculate_hgl", "hydraulic_analysis", "get_structure_properties", "size_network", "automate_profile_view", "add_to_profile_view",
        "list_pressure_networks", "get_pressure_network", "create_pressure_network", "build_pressure_network", "delete_pressure_network",
        "assign_pressure_parts_list", "add_pressure_run", "set_pressure_cover", "validate_pressure_network", "export_pressure_network",
        "add_pressure_pipe", "get_pressure_pipe_properties", "resize_pressure_pipe",
        "add_pressure_fitting", "get_pressure_fitting_properties", "add_pressure_appurtenance",
        "connect_pressure_networks", "export_storm_sewers", "set_pipe_inverts",
      ],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_pipe_network",
      displayName: "Civil 3D Pipe Network",
      description: "Reads Civil 3D pipe network data including networks, pipes, structures, and interference checks. In pipe data, slope (a ratio) and slopePercent are both the fall from start to end: positive when the pipe runs downhill toward its end.",
      inputShape: {
        action: z.enum(["list", "get", "get_pipe", "get_structure", "check_interference"]),
        name: z.string().optional(),
        networkName: z.string().optional(),
        pipeName: z.string().optional(),
        structureName: z.string().optional(),
        targetType: z.enum(["surface", "pipe_network"]).optional(),
        targetName: z.string().optional(),
        minClearance: z.number().optional(),
        minCoverDepth: z.number().nonnegative().optional().describe("Surface targets only: the least cover over the pipe top, used as minClearance when that isn't given."),
        sampleSpacing: z.number().positive().optional(),
      },
      supportedActions: ["list", "get", "get_pipe", "get_structure", "check_interference"],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_pipe_network_edit",
      displayName: "Civil 3D Pipe Network Edit",
      description: "Creates and modifies Civil 3D pipe networks, pipes, and structures.",
      inputShape: {
        action: z.enum(["create", "add_pipe", "add_structure"]),
        name: z.string().optional(),
        partsList: z.string().optional(),
        referenceSurface: z.string().optional(),
        referenceAlignment: z.string().optional(),
        style: z.string().optional(),
        layer: z.string().optional(),
        networkName: z.string().optional(),
        startPoint: Point3DSchema.optional(),
        endPoint: Point3DSchema.optional(),
        startStructure: z.string().optional(),
        endStructure: z.string().optional(),
        partName: z.string().optional(),
        diameter: z.number().optional(),
        x: z.number().optional(),
        y: z.number().optional(),
        rimElevation: z.number().optional(),
        sumpDepth: z.number().optional(),
        // add_pipe / add_structure take these as the new object's name too. Listed so the approval token's hash
        // (taken over this shape) covers them: 2026-12-10, from the server audit, a token approved for MH-3 also
        // made MH-9.
        pipeName: z.string().optional(),
        structureName: z.string().optional(),
      },
      supportedActions: ["create", "add_pipe", "add_structure"],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_pipe_catalog",
      displayName: "Civil 3D Pipe Catalog",
      description: "Lists available Civil 3D pipe parts lists and part names to help choose valid inputs for pipe network creation and editing tools.",
      inputShape: { partsList: z.string().optional() },
      supportedActions: ["catalog_list"],
      resolveAction: (rawArgs) => ({ action: "catalog_list", args: { action: "catalog_list", partsList: rawArgs.partsList } }),
    },
    {
      toolName: "civil3d_pipe_network_hgl_calculate",
      displayName: "Civil 3D Pipe Network HGL Calculate",
      description: "Calculates the hydraulic grade line of a gravity pipe network (friction losses only: no structure losses, no energy grade line) and which pipes are surcharged.",
      inputShape: { networkName: z.string(), tailwaterElevation: z.number().optional(), designFlow: z.number().optional(), manningsN: z.number().positive().optional() },
      supportedActions: ["calculate_hgl"],
      resolveAction: (rawArgs) => ({ action: "calculate_hgl", args: { action: "calculate_hgl", networkName: rawArgs.networkName, tailwaterElevation: rawArgs.tailwaterElevation, designFlow: rawArgs.designFlow, manningsN: rawArgs.manningsN } }),
    },
    {
      toolName: "civil3d_pipe_hydraulic_analysis",
      displayName: "Civil 3D Pipe Hydraulic Analysis",
      description: "Runs hydraulic capacity analysis on a gravity pipe network using Manning-based checks.",
      inputShape: { networkName: z.string(), designFlow: z.number().optional(), manningsN: z.number().positive().optional(), minCoverDepth: z.number().nonnegative().optional(), minVelocity: z.number().nonnegative().optional(), maxVelocity: z.number().positive().optional(), minSlope: z.number().nonnegative().optional() },
      supportedActions: ["hydraulic_analysis"],
      resolveAction: (rawArgs) => ({ action: "hydraulic_analysis", args: { action: "hydraulic_analysis", networkName: rawArgs.networkName, designFlow: rawArgs.designFlow, manningsN: rawArgs.manningsN, minCoverDepth: rawArgs.minCoverDepth, minVelocity: rawArgs.minVelocity, maxVelocity: rawArgs.maxVelocity, minSlope: rawArgs.minSlope } }),
    },
    {
      toolName: "civil3d_pipe_structure_properties",
      displayName: "Civil 3D Pipe Structure Properties",
      description: "Retrieves detailed properties for a structure in a gravity pipe network.",
      inputShape: { networkName: z.string(), structureName: z.string() },
      supportedActions: ["get_structure_properties"],
      resolveAction: (rawArgs) => ({ action: "get_structure_properties", args: { action: "get_structure_properties", networkName: rawArgs.networkName, structureName: rawArgs.structureName } }),
    },
    {
      toolName: "civil3d_pipe_network_size",
      displayName: "Civil 3D Pipe Network Size",
      description: "Sizes gravity-network pipes with Manning's equation: the smallest catalog part that carries the design flow, full or no deeper than maxDepthRatio, with the depth and velocity it runs at. Optionally applies the selected sizes back to the drawing (applyChanges; each resized pipe is its own undo step).",
      inputShape: { networkName: z.string(), partsList: z.string().optional(), defaultDesignFlow: z.number().positive().optional(), perPipeDesignFlows: z.array(PipeFlowSchema).optional(), manningsN: z.number().positive().optional().default(0.013), targetVelocityMin: z.number().positive().optional().describe(TARGET_VELOCITY_MIN_NOTE), targetVelocityMax: z.number().positive().optional().describe(TARGET_VELOCITY_MAX_NOTE), maxDepthRatio: z.number().min(0.1).max(1).optional().describe(MAX_DEPTH_RATIO_NOTE), applyChanges: z.boolean().optional().default(false) },
      supportedActions: ["size_network"],
      resolveAction: (rawArgs) => ({ action: "size_network", args: { action: "size_network", networkName: rawArgs.networkName, partsList: rawArgs.partsList, defaultDesignFlow: rawArgs.defaultDesignFlow, perPipeDesignFlows: rawArgs.perPipeDesignFlows, manningsN: rawArgs.manningsN, targetVelocityMin: rawArgs.targetVelocityMin, targetVelocityMax: rawArgs.targetVelocityMax, maxDepthRatio: rawArgs.maxDepthRatio, applyChanges: rawArgs.applyChanges } }),
    },
    {
      toolName: "civil3d_pipe_profile_view_automation",
      displayName: "Civil 3D Pipe Profile View Automation",
      description: "Automates a gravity-pipe profile-view setup by resolving the network alignment/surface, creating an EG profile if needed, creating the profile view with optional style and band set, and drawing the pipe run in it when told which parts (startStructure + endStructure, partNames or allParts). Each of the three is its own undo step.",
      inputShape: { networkName: z.string(), profileViewName: z.string(), insertX: z.number(), insertY: z.number(), alignmentName: z.string().optional(), surfaceName: z.string().optional(), existingProfileName: z.string().optional(), surfaceProfileName: z.string().optional(), createSurfaceProfileIfMissing: z.boolean().optional().default(true), style: z.string().optional(), bandSet: z.string().optional(), designProfileName: z.string().optional(), ...partsToDrawShape },
      supportedActions: ["automate_profile_view"],
      resolveAction: (rawArgs) => ({ action: "automate_profile_view", args: { action: "automate_profile_view", networkName: rawArgs.networkName, profileViewName: rawArgs.profileViewName, insertX: rawArgs.insertX, insertY: rawArgs.insertY, alignmentName: rawArgs.alignmentName, surfaceName: rawArgs.surfaceName, existingProfileName: rawArgs.existingProfileName, surfaceProfileName: rawArgs.surfaceProfileName, createSurfaceProfileIfMissing: rawArgs.createSurfaceProfileIfMissing, style: rawArgs.style, bandSet: rawArgs.bandSet, designProfileName: rawArgs.designProfileName, ...partsToDraw(rawArgs) } }),
    },
    {
      toolName: "civil3d_pressure_network_list",
      displayName: "Civil 3D Pressure Network List",
      description: "Lists all pressure networks in the active Civil 3D drawing with summary counts for pipes, fittings, and appurtenances.",
      inputShape: {},
      supportedActions: ["list_pressure_networks"],
      resolveAction: () => ({ action: "list_pressure_networks", args: { action: "list_pressure_networks" } }),
    },
    {
      toolName: "civil3d_pressure_network_get_info",
      displayName: "Civil 3D Pressure Network Get Info",
      description: "Gets detailed information about a pressure network including its pipes, fittings, and appurtenances.",
      inputShape: { name: z.string() },
      supportedActions: ["get_pressure_network"],
      resolveAction: (rawArgs) => ({ action: "get_pressure_network", args: { action: "get_pressure_network", name: rawArgs.name } }),
    },
    {
      toolName: "civil3d_pressure_network_create",
      displayName: "Civil 3D Pressure Network Create",
      description: "Creates a new pressure network in the active Civil 3D drawing.",
      inputShape: { name: z.string(), partsList: z.string(), layer: z.string().optional(), referenceAlignment: z.string().optional(), referenceSurface: z.string().optional() },
      supportedActions: ["create_pressure_network"],
      resolveAction: (rawArgs) => ({ action: "create_pressure_network", args: { action: "create_pressure_network", name: rawArgs.name, partsList: rawArgs.partsList, layer: rawArgs.layer, referenceAlignment: rawArgs.referenceAlignment, referenceSurface: rawArgs.referenceSurface } }),
    },
    {
      toolName: "civil3d_pressure_network_delete",
      displayName: "Civil 3D Pressure Network Delete",
      description: "Deletes a pressure network and all its components from the drawing.",
      inputShape: { name: z.string() },
      supportedActions: ["delete_pressure_network"],
      resolveAction: (rawArgs) => ({ action: "delete_pressure_network", args: { action: "delete_pressure_network", name: rawArgs.name } }),
    },
    {
      toolName: "civil3d_pressure_network_assign_parts_list",
      displayName: "Civil 3D Pressure Network Assign Parts List",
      description: "Assigns a pressure parts list to an existing pressure network.",
      inputShape: { networkName: z.string(), partsList: z.string() },
      supportedActions: ["assign_pressure_parts_list"],
      resolveAction: (rawArgs) => ({ action: "assign_pressure_parts_list", args: { action: "assign_pressure_parts_list", networkName: rawArgs.networkName, partsList: rawArgs.partsList } }),
    },
    {
      toolName: "civil3d_pressure_network_validate",
      displayName: "Civil 3D Pressure Network Validate",
      description: "Checks a pressure network for ends joined to nothing (and ends that meet but aren't joined) and, with minCoverDepth or maxCoverDepth, for pipes outside those cover limits. Changes nothing.",
      inputShape: { networkName: z.string(), minCoverDepth: z.number().nonnegative().optional(), maxCoverDepth: z.number().nonnegative().optional() },
      supportedActions: ["validate_pressure_network"],
      resolveAction: (rawArgs) => ({ action: "validate_pressure_network", args: { action: "validate_pressure_network", networkName: rawArgs.networkName, minCoverDepth: rawArgs.minCoverDepth, maxCoverDepth: rawArgs.maxCoverDepth } }),
    },
    {
      toolName: "civil3d_pressure_network_export",
      displayName: "Civil 3D Pressure Network Export",
      description: "Exports a pressure network as structured data including pipes, fittings, and appurtenances.",
      inputShape: { networkName: z.string(), includeCoordinates: z.boolean().optional().default(true) },
      supportedActions: ["export_pressure_network"],
      resolveAction: (rawArgs) => ({ action: "export_pressure_network", args: { action: "export_pressure_network", networkName: rawArgs.networkName, includeCoordinates: rawArgs.includeCoordinates } }),
    },
    {
      toolName: "civil3d_pressure_pipe_add",
      displayName: "Civil 3D Pressure Pipe Add",
      description: "Adds a pressure pipe segment to an existing pressure network.",
      inputShape: { networkName: z.string(), partName: z.string(), startPoint: Point3DSchema, endPoint: Point3DSchema, diameter: z.number().optional() },
      supportedActions: ["add_pressure_pipe"],
      resolveAction: (rawArgs) => ({ action: "add_pressure_pipe", args: { action: "add_pressure_pipe", networkName: rawArgs.networkName, partName: rawArgs.partName, startPoint: rawArgs.startPoint, endPoint: rawArgs.endPoint, diameter: rawArgs.diameter } }),
    },
    {
      toolName: "civil3d_pressure_pipe_get_properties",
      displayName: "Civil 3D Pressure Pipe Get Properties",
      description: "Gets detailed properties of a specific pressure pipe including diameter, length, material, and cover depth.",
      inputShape: { networkName: z.string(), pipeName: z.string() },
      supportedActions: ["get_pressure_pipe_properties"],
      resolveAction: (rawArgs) => ({ action: "get_pressure_pipe_properties", args: { action: "get_pressure_pipe_properties", networkName: rawArgs.networkName, pipeName: rawArgs.pipeName } }),
    },
    {
      toolName: "civil3d_pressure_pipe_resize",
      displayName: "Civil 3D Pressure Pipe Resize",
      description: "Changes the part and optional diameter of an existing pressure pipe.",
      inputShape: { networkName: z.string(), pipeName: z.string(), newPartName: z.string(), newDiameter: z.number().optional() },
      supportedActions: ["resize_pressure_pipe"],
      resolveAction: (rawArgs) => ({ action: "resize_pressure_pipe", args: { action: "resize_pressure_pipe", networkName: rawArgs.networkName, pipeName: rawArgs.pipeName, newPartName: rawArgs.newPartName, newDiameter: rawArgs.newDiameter } }),
    },
    {
      toolName: "civil3d_pressure_fitting_add",
      displayName: "Civil 3D Pressure Fitting Add",
      description: "Adds a pressure fitting such as an elbow, tee, reducer, or cap to a pressure network.",
      inputShape: { networkName: z.string(), partName: z.string(), position: Point3DSchema, rotation: z.number().optional() },
      supportedActions: ["add_pressure_fitting"],
      resolveAction: (rawArgs) => ({ action: "add_pressure_fitting", args: { action: "add_pressure_fitting", networkName: rawArgs.networkName, partName: rawArgs.partName, position: rawArgs.position, rotation: rawArgs.rotation } }),
    },
    {
      toolName: "civil3d_pressure_fitting_get_properties",
      displayName: "Civil 3D Pressure Fitting Get Properties",
      description: "Gets detailed properties of a pressure fitting including type, location, and part size.",
      inputShape: { networkName: z.string(), fittingName: z.string() },
      supportedActions: ["get_pressure_fitting_properties"],
      resolveAction: (rawArgs) => ({ action: "get_pressure_fitting_properties", args: { action: "get_pressure_fitting_properties", networkName: rawArgs.networkName, fittingName: rawArgs.fittingName } }),
    },
    {
      toolName: "civil3d_pressure_appurtenance_add",
      displayName: "Civil 3D Pressure Appurtenance Add",
      description: "Adds a pressure appurtenance such as a valve, hydrant, or meter to a pressure network.",
      inputShape: { networkName: z.string(), partName: z.string(), position: Point3DSchema, rotation: z.number().optional(), onPipeName: z.string().optional() },
      supportedActions: ["add_pressure_appurtenance"],
      resolveAction: (rawArgs) => ({ action: "add_pressure_appurtenance", args: { action: "add_pressure_appurtenance", networkName: rawArgs.networkName, partName: rawArgs.partName, position: rawArgs.position, rotation: rawArgs.rotation, onPipeName: rawArgs.onPipeName } }),
    },
  ],
};

// size_network (with applyChanges, one resizePipeInNetwork per pipe) and automate_profile_view (the EG profile, then
// the view) make several plugin writes in one call. 2026-12-10, from the server audit: when a later write was refused
// (busy host, conflict) the answer said not_started although earlier ones were in the drawing; marked as the
// multi-change workflows are (workflowDomain.ts, callOutcome.ts markStepsMayHaveRun).
for (const name of ["size_network", "automate_profile_view"]) {
  const action = PIPE_DOMAIN_DEFINITION.actions[name];
  const run = action.execute;
  action.execute = async (args) => {
    try {
      return await run(args);
    } catch (error) {
      throw markStepsMayHaveRun(error);
    }
  };
}
