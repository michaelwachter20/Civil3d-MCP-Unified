/**
 * The corridor domain: `civil3d_corridor` and its aliases (`civil3d_corridor_summary`,
 * `civil3d_corridor_target_mapping_get/set`, `civil3d_corridor_region_add/edit/delete`). The reads, the rebuild and the
 * volumes are CorridorCommands.cs; target mappings and regions are CorridorEditingCommands.cs. domainRuntime.ts turns
 * the definition at the bottom into validated, approval-checked MCP tools.
 *
 * Every action forwards to one plugin method except `summary`, which runs in Node (see the definition's comment).
 * `rebuild` comes back at once with a job id (the plugin rebuilds in the background); the region and target-mapping
 * edits rebuild the corridor themselves, inside their own write, before they answer. The aliases name the corridor
 * `corridorName` (except `civil3d_corridor_summary`, which takes `name`) and rename it to `name`; the plugin's editing
 * methods take `corridorName` again.
 *
 * Approval (approvalPolicy.ts): list, get, get_surfaces, get_feature_lines, section_at, shape_quantities, compute_volumes, summary and
 * target_mapping_get are reads. create, rebuild, target_mapping_set, surface_add, region_add, region_edit and
 * region_delete change the drawing and need an approvalToken. `create` commits the corridor, then starts the same
 * rebuild job as `rebuild`. Each of them refuses while Civil 3D can't find a subassembly's file (it would build the
 * corridor without that part) unless `allowMissingSubassemblyFiles`.
 */
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";
import { JobLaunchResponseSchema } from "./sharedSchemas.js";

// ─── Shared schemas ───────────────────────────────────────────────────────────

const GenericCorridorResponseSchema = z.object({}).passthrough();

/** A corridor's build state as the plugin reports it: built, out of date (needs a rebuild), or failed to build. */
const CorridorStateSchema = z.enum(["built", "out_of_date", "error"]);

const CorridorSummarySchema = z.object({
  name: z.string(),
  handle: z.string(),
  baselineCount: z.number(),
  regionCount: z.number(),
  surfaceCount: z.number(),
  state: CorridorStateSchema,
  lastBuildTime: z.string().nullable(),
});

const CorridorListResponseSchema = z.object({
  corridors: z.array(CorridorSummarySchema),
});

/**
 * One region of a baseline: the assembly applied between two stations, sampled every `frequency` drawing units along
 * tangents, with its other spacings and the stations added by hand.
 */
const CorridorRegionSchema = z.object({
  name: z.string(),
  assemblyName: z.string(),
  startStation: z.number(),
  endStation: z.number(),
  frequency: z.number(),
  frequencyAtCurves: z.number().nullish(),
  frequencyAlongSpirals: z.number().nullish(),
  frequencyAlongProfileCurves: z.number().nullish(),
  curveSpacingRule: z.string().nullish(),
  addedStations: z.array(z.number()).nullish(),
});

const CorridorBaselineSchema = z.object({
  name: z.string(),
  alignmentName: z.string(),
  profileName: z.string(),
  regions: z.array(CorridorRegionSchema),
});

const CorridorSurfaceSchema = z.object({
  name: z.string(),
  // The built surface's handle, null when not built (CorridorCommands.cs ReadCorridorSurfaces). 2026-12-10, from the
  // server audit: not listed, so zod dropped it.
  surfaceId: z.string().nullish(),
  boundaries: z.array(z.string()),
});

const CorridorDetailResponseSchema = z.object({
  name: z.string(),
  handle: z.string(),
  style: z.string(),
  layer: z.string(),
  baselines: z.array(CorridorBaselineSchema),
  surfaces: z.array(CorridorSurfaceSchema),
  featureLineCount: z.number(),
  state: CorridorStateSchema,
  /** Subassembly files Civil 3D can't find; a rebuild would leave those parts out. Null when all are there. */
  missingSubassemblyFiles: z.array(z.object({ file: z.string(), assembly: z.string(), subassemblies: z.array(z.string()) })).nullish(),
});

const CorridorSurfacesResponseSchema = z.object({
  corridorName: z.string().optional(),
  surfaces: z.array(CorridorSurfaceSchema),
});

const CorridorFeatureLineSchema = z.record(z.string(), z.unknown());

const CorridorFeatureLinesResponseSchema = z.object({
  corridorName: z.string().optional(),
  featureLines: z.array(CorridorFeatureLineSchema),
});

// The plugin now returns {jobId, state:"running", message} and completes the
// rebuild on a background task. Use the shared job-launch envelope so the
// contract is explicit.
const CorridorRebuildResponseSchema = JobLaunchResponseSchema;

/**
 * Cut, fill and net volume between a corridor surface and a reference surface, in the drawing's volume units
 * (`units.volume`). The plugin takes Civil 3D's unadjusted volumes (no cut or fill factors) from a temporary TIN
 * volume surface.
 */
const CorridorVolumesResponseSchema = z.object({
  cutVolume: z.number(),
  fillVolume: z.number(),
  netVolume: z.number(),
  /** The strip that was counted, when a station range was given. */
  stationRange: z.record(z.string(), z.unknown()).nullish(),
  cutArea: z.number().nullable().optional(),
  fillArea: z.number().nullable().optional(),
  units: z.object({
    volume: z.string(),
    area: z.string().optional(),
  }),
  // The plugin's word on a result that isn't the whole corridor.
  warning: z.string().nullish(),
});

/**
 * What `summary` returns: the plugin's corridor detail and surface list as they came, the volumes (null when they
 * were skipped), and totals worked out in Node. `totalRegionLength` is the sum of every region's end minus start
 * station, in drawing units.
 */
const CorridorFullSummaryResponseSchema = z.object({
  corridor: CorridorDetailResponseSchema,
  surfaceInventory: CorridorSurfacesResponseSchema,
  volumeAnalysis: CorridorVolumesResponseSchema.nullable(),
  summary: z.object({
    baselineCount: z.number(),
    regionCount: z.number(),
    corridorSurfaceCount: z.number(),
    featureLineCount: z.number(),
    state: CorridorStateSchema,
    totalRegionLength: z.number(),
    selectedCorridorSurface: z.string().nullable(),
    referenceSurface: z.string().nullable(),
    volumeComputationStatus: z.enum(["computed", "skipped"]),
  }),
});

// ─── Per-action input schemas ─────────────────────────────────────────────────

/** On every action that rebuilds: build although some subassembly files are missing, leaving those parts out. */
const allowMissingSubassemblyFiles = z.boolean().optional();

const CorridorListArgsSchema = z.object({
  action: z.literal("list"),
});

const CorridorGetArgsSchema = z.object({
  action: z.literal("get"),
  name: z.string(),
});

/**
 * `create`: a corridor along an alignment and its profile with one region of an assembly (default over the whole
 * alignment, sampled every 25 units). `targetSurface` aims every surface (daylight) target at that surface;
 * `corridorSurface` adds a corridor surface from the `surfaceLinkCode` links (default Top). The plugin commits the
 * corridor, then starts a rebuild job (two undo steps); the answer's `rebuild.jobId` is for civil3d_job.
 */
const CorridorCreateArgsSchema = z.object({
  action: z.literal("create"),
  name: z.string().min(1),
  alignmentName: z.string().min(1),
  profileName: z.string().min(1),
  assemblyName: z.string().min(1),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  frequency: z.number().positive().optional(),
  targetSurface: z.string().optional(),
  corridorSurface: z.string().optional(),
  surfaceLinkCode: z.string().optional(),
  layer: z.string().optional(),
  allowMissingSubassemblyFiles,
});

/** `rereadTargets` also rebuilds regions Civil 3D takes as unchanged, for a 3D polyline target that was moved. */
const CorridorRebuildArgsSchema = z.object({
  action: z.literal("rebuild"),
  name: z.string(),
  rereadTargets: z.boolean().optional(),
  allowMissingSubassemblyFiles,
});

const CorridorGetSurfacesArgsSchema = z.object({
  action: z.literal("get_surfaces"),
  name: z.string(),
});

const CorridorGetFeatureLinesArgsSchema = z.object({
  action: z.literal("get_feature_lines"),
  name: z.string(),
});

/**
 * The corridor's design section at a station: its points, links and shapes from the built corridor. Civil 3D keeps
 * sections only at the stations it processed, so another station gives the nearest one (exact false, with a note).
 */
const CorridorSectionAtArgsSchema = z.object({
  action: z.literal("section_at"),
  exactStation: z.boolean().optional(),
  name: z.string(),
  station: z.number().finite(),
  baselineName: z.string().optional(),
});

/**
 * Shape quantities (pavement, base, curb...): each shape code's volume by average end area of its areas at the
 * processed stations, region by region. Civil 3D's QTO can't take corridor shapes through the API, so this reads the
 * corridor itself.
 */
const CorridorShapeQuantitiesArgsSchema = z.object({
  action: z.literal("shape_quantities"),
  name: z.string(),
  baselineName: z.string().optional(),
  shapeCodes: z.array(z.string().min(1)).optional(),
});

const CorridorComputeVolumesArgsSchema = z.object({
  action: z.literal("compute_volumes"),
  name: z.string(),
  corridorSurface: z.string(),
  referenceSurface: z.string(),
  alignmentName: z.string().min(1).optional(),
  startStation: z.number().finite().optional(),
  endStation: z.number().finite().optional(),
  leftWidth: z.number().nonnegative().optional(),
  rightWidth: z.number().nonnegative().optional(),
}).refine((value) => (value.leftWidth !== undefined && value.rightWidth !== undefined)
  || [value.alignmentName, value.startStation, value.endStation, value.leftWidth, value.rightWidth].every((item) => item === undefined), {
  message: "A station range needs leftWidth and rightWidth.", path: ["leftWidth"],
});

/**
 * Cut and fill between the ground and the corridor's links of one code (Datum, Top...), with no corridor surface:
 * average end area between the sections the corridor was built at.
 */
const CorridorEarthworkByCodeArgsSchema = z.object({
  action: z.literal("earthwork_by_code"),
  name: z.string(),
  linkCode: z.string().min(1),
  groundSurface: z.string().min(1),
  baselineName: z.string().optional(),
  startStation: z.number().finite().optional(),
  endStation: z.number().finite().optional(),
  cutFactor: z.number().positive().optional(),
  fillFactor: z.number().positive().optional(),
  includeStations: z.boolean().optional(),
});

const CorridorSummaryArgsSchema = z.object({
  action: z.literal("summary"),
  name: z.string(),
  corridorSurface: z.string().optional(),
  referenceSurface: z.string().optional(),
});

/**
 * Baselines and regions are picked by zero-based index (as get lists them), not by name. Without `regionIndex` the
 * read lists every region of the baseline; `baselineIndex` defaults to 0, the first baseline.
 */
const CorridorTargetMappingGetArgsSchema = z.object({
  action: z.literal("target_mapping_get"),
  name: z.string(),
  regionIndex: z.number().int().nonnegative().optional(),
  baselineIndex: z.number().int().nonnegative().optional(),
});

/**
 * One target to set: the subassembly target by name (parameterName, narrowed with subassemblyName when the left
 * and right subassemblies share it) or by `targetIndex` (target_mapping_get's order), and the object to aim it at. A
 * feature line is given by name, a polyline (2D or 3D) by its handle.
 */
const CorridorTargetSchema = z.object({
  parameterName: z.string().optional().describe("The target's name as target_mapping_get lists it. Matches every subassembly with that target unless subassemblyName narrows it."),
  targetIndex: z.number().int().nonnegative().optional().describe("Instead of parameterName: the target's index from target_mapping_get."),
  subassemblyName: z.string().optional().describe("Only this subassembly's target of that name (for example the left or the right lane)."),
  targetType: z.enum(["surface", "alignment", "profile", "feature_line", "polyline"]),
  targetName: z.string().describe("The object's name; a polyline's handle."),
  alignmentName: z.string().optional().describe("For a profile target: the alignment the profile belongs to (a profile name used on two alignments is refused without it)."),
});

/**
 * Sets subassembly targets on one region (`regionIndex` and `baselineIndex` default to 0): each entry names the
 * subassembly target parameter and the surface, alignment, profile or polyline to aim it at. The plugin rebuilds the
 * corridor afterwards.
 */
const CorridorTargetMappingSetArgsSchema = z.object({
  action: z.literal("target_mapping_set"),
  name: z.string(),
  regionIndex: z.number().int().nonnegative().optional(),
  baselineIndex: z.number().int().nonnegative().optional(),
  targets: z.array(CorridorTargetSchema.refine((target) => target.parameterName !== undefined || target.targetIndex !== undefined, {
    message: "Each target needs parameterName or targetIndex.",
  })),
  allowMissingSubassemblyFiles,
});

/**
 * A new region on a baseline (default the first): an assembly by name over a station range. `frequency` is the
 * sampling interval along tangents in drawing units (10 when left out); the curve and profile-curve frequencies default
 * to the same value, and spirals keep Civil 3D's own setting unless frequencyAlongSpirals is given. The plugin rebuilds the corridor afterwards.
 */
const CorridorRegionAddArgsSchema = z.object({
  action: z.literal("region_add"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
  assemblyName: z.string(),
  startStation: z.number(),
  endStation: z.number(),
  frequency: z.number().positive().optional(),
  frequencyAtCurves: z.number().positive().optional(),
  frequencyAlongProfileCurves: z.number().positive().optional(),
  frequencyAlongSpirals: z.number().positive().optional(),
  allowMissingSubassemblyFiles,
});

/**
 * Changes a region in place: its stations, section spacing, and sections added at given stations or at a sample line
 * group's lines. What is left out stays as it is. One undo step, with the rebuild.
 */
const CorridorRegionEditArgsSchema = z.object({
  action: z.literal("region_edit"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
  regionIndex: z.number().int().nonnegative(),
  startStation: z.number().finite().optional(),
  endStation: z.number().finite().optional(),
  frequency: z.number().positive().optional(),
  frequencyAtCurves: z.number().positive().optional(),
  frequencyAlongProfileCurves: z.number().positive().optional(),
  frequencyAlongSpirals: z.number().positive().optional(),
  addStations: z.array(z.number().finite()).optional(),
  sampleLineGroupName: z.string().optional(),
  clearAddedStations: z.boolean().optional(),
  allowMissingSubassemblyFiles,
});

const CorridorRegionDeleteArgsSchema = z.object({
  action: z.literal("region_delete"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
  regionIndex: z.number().int().nonnegative(),
  allowMissingSubassemblyFiles,
});

/**
 * A corridor surface from chosen link codes (Top for finished grade, Datum for subgrade); the codes must be ones the
 * built corridor has. Every code at once is allowed but warned about: its area and volumes mean nothing.
 */
const CorridorSurfaceAddArgsSchema = z.object({
  action: z.literal("surface_add"),
  name: z.string(),
  surfaceName: z.string().min(1),
  linkCodes: z.array(z.string().min(1)).min(1),
  asBreaklines: z.boolean().optional(),
  overhangCorrection: z.enum(["none", "top_links", "bottom_links"]).optional(),
  allowMissingSubassemblyFiles,
});

/** Many regions with one rebuild: the rows take what region_add takes, and optionally a name each. */
const CorridorRegionRowSchema = z.object({
  assemblyName: z.string().min(1),
  startStation: z.number().finite(),
  endStation: z.number().finite(),
  regionName: z.string().min(1).optional(),
  frequency: z.number().positive().optional(),
  frequencyAtCurves: z.number().positive().optional(),
  frequencyAlongProfileCurves: z.number().positive().optional(),
  frequencyAlongSpirals: z.number().positive().optional(),
});
const CorridorRegionsAddArgsSchema = z.object({
  action: z.literal("regions_add"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
  regions: z.array(CorridorRegionRowSchema).min(1).max(200),
  allowMissingSubassemblyFiles,
});

const CorridorTransitionsGetArgsSchema = z.object({
  action: z.literal("transitions_get"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
});

/** A subassembly parameter going from one value to another between two stations (a lane widening, a slope changing). */
const CorridorTransitionSchema = z.object({
  parameter: z.string().min(1),
  startStation: z.number().finite(),
  endStation: z.number().finite(),
  startValue: z.number().finite(),
  endValue: z.number().finite(),
  type: z.enum(["linear", "bay_taper", "cubic_in", "cubic_out", "parabolic_in", "parabolic_out", "reverse_parabolic"]).optional(),
});
const CorridorTransitionsSetArgsSchema = z.object({
  action: z.literal("transitions_set"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
  subassemblyName: z.string().min(1).optional(),
  setName: z.string().min(1).optional(),
  transitions: z.array(CorridorTransitionSchema).min(1).max(200).optional(),
  remove: z.array(z.string().min(1)).max(200).optional(),
  allowMissingSubassemblyFiles,
});

const CorridorOverridesGetArgsSchema = z.object({
  action: z.literal("overrides_get"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
  station: z.number().finite().optional(),
});

/** One subassembly parameter at one station: a value, or `clear` to put the design value back. */
const CorridorOverrideSchema = z.object({
  station: z.number().finite(),
  /** A check, seldom needed: refused when the station's section isn't this region's (where two meet it is the first's). */
  regionIndex: z.number().int().nonnegative().optional(),
  /** Where two regions meet: change a section just inside region `regionIndex`, added when it has none. */
  nextToJoint: z.boolean().optional(),
  subassembly: z.string().min(1),
  parameter: z.string().min(1),
  value: z.union([z.number(), z.boolean(), z.string()]).optional(),
  clear: z.boolean().optional(),
  comment: z.string().max(250).optional(),
}).refine((value) => (value.value !== undefined) !== (value.clear === true), { message: "Give value, or clear=true (not both)." });
const CorridorOverridesSetArgsSchema = z.object({
  action: z.literal("overrides_set"),
  name: z.string(),
  baselineIndex: z.number().int().nonnegative().optional(),
  overrides: z.array(CorridorOverrideSchema).min(1).max(200).optional(),
  clearStations: z.array(z.number().finite()).min(1).max(200).optional(),
  allowMissingSubassemblyFiles,
}).refine((value) => value.overrides !== undefined || value.clearStations !== undefined, { message: "Give overrides or clearStations." });

/** Design points of chosen codes by station, for the field; reads only, except the CSV it can write. */
const CorridorStakeoutArgsSchema = z.object({
  action: z.literal("stakeout_list"),
  name: z.string(),
  codes: z.array(z.string().min(1)).min(1),
  baselineName: z.string().optional(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  interval: z.number().positive().optional(),
  startNumber: z.number().int().positive().optional(),
  outputPath: z.string().min(1).optional(),
  overwrite: z.boolean().optional(),
  limit: z.number().int().min(1).max(5000).optional(),
});

const EdgeShotSchema = z.object({ x: z.number(), y: z.number(), z: z.number(), label: z.string().optional() });
/** Survey shots against one of the corridor's design lines, sideways and in height. */
const CorridorEdgeCheckArgsSchema = z.object({
  action: z.literal("edge_check"),
  name: z.string(),
  code: z.string().min(1),
  baselineName: z.string().optional(),
  pointGroup: z.string().optional(),
  points: z.array(EdgeShotSchema).min(1).max(10000).optional(),
  tolerance: z.number().nonnegative().optional(),
  horizontalTolerance: z.number().nonnegative().optional(),
  maxDistance: z.number().positive().optional(),
  limit: z.number().int().min(1).max(5000).optional(),
});

// ─── Canonical input shape ────────────────────────────────────────────────────

/**
 * Every argument any `civil3d_corridor` action takes, all optional except `action`: the one input schema MCP clients
 * see. The per-action `*ArgsSchema` objects above say what each action needs and validate the call.
 */
const canonicalCorridorInputShape = {
  action: z.enum([
    "list",
    "get",
    "create",
    "rebuild",
    "get_surfaces",
    "get_feature_lines",
    "section_at",
    "shape_quantities",
    "compute_volumes",
    "summary",
    "target_mapping_get",
    "target_mapping_set",
    "region_add",
    "region_edit",
    "region_delete",
    "surface_add",
    "regions_add",
    "transitions_get",
    "transitions_set",
    "stakeout_list",
    "edge_check",
    "earthwork_by_code",
    "overrides_get",
    "overrides_set",
  ]),
  name: z.string().optional(),
  corridorSurface: z.string().optional(),
  referenceSurface: z.string().optional(),
  regionIndex: z.number().int().nonnegative().optional(),
  baselineIndex: z.number().int().nonnegative().optional(),
  targets: z.array(CorridorTargetSchema).optional(),
  assemblyName: z.string().optional(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  frequency: z.number().positive().optional(),
  frequencyAtCurves: z.number().positive().optional(),
  frequencyAlongProfileCurves: z.number().positive().optional(),
  frequencyAlongSpirals: z.number().positive().optional(),
  alignmentName: z.string().optional(),
  profileName: z.string().optional(),
  targetSurface: z.string().optional(),
  surfaceLinkCode: z.string().optional(),
  layer: z.string().optional(),
  surfaceName: z.string().optional().describe("surface_add: the new corridor surface's name"),
  linkCodes: z.array(z.string()).optional().describe("surface_add: link codes the surface is made from (Top for finished grade, Datum for subgrade)"),
  asBreaklines: z.boolean().optional().describe("surface_add: add the links as breaklines (default true)"),
  overhangCorrection: z.enum(["none", "top_links", "bottom_links"]).optional().describe("surface_add: overhang correction (default none)"),
  station: z.number().optional().describe("section_at: the station (the nearest processed station is used, unless exactStation); overrides_get: list this section's parameters too"),
  exactStation: z.boolean().optional().describe("section_at: work out the section at this very station in a trial rebuild that is rolled back; takes as long as a rebuild, changes nothing"),
  baselineName: z.string().optional().describe("section_at: the baseline (default: the first whose range holds the station); shape_quantities: only this baseline"),
  shapeCodes: z.array(z.string()).optional().describe("shape_quantities: only these shape codes (default all)"),
  addStations: z.array(z.number()).optional().describe("region_edit: raw stations to add a section at"),
  sampleLineGroupName: z.string().optional().describe("region_edit: add a section at every sample line of this group on the baseline's alignment"),
  clearAddedStations: z.boolean().optional().describe("region_edit: first remove the sections added by hand"),
  regions: z.array(CorridorRegionRowSchema).optional().describe("regions_add: the table, a row per region (1-200)"),
  subassemblyName: z.string().optional().describe("transitions_set: whose parameters change (transitions_get lists them)"),
  setName: z.string().optional().describe("transitions_set: the set's name; one of the same name is replaced. Needed when the subassembly already has a set"),
  transitions: z.array(CorridorTransitionSchema).optional().describe("transitions_set: {parameter, startStation, endStation, startValue, endValue, type?}, values in the unit transitions_get shows"),
  remove: z.array(z.string()).optional().describe("transitions_set: names of sets to take out"),
  linkCode: z.string().optional().describe("earthwork_by_code: the corridor link code used as the design (Datum for subgrade, Top for finished grade)"),
  groundSurface: z.string().optional().describe("earthwork_by_code: the existing ground surface"),
  cutFactor: z.number().positive().optional().describe("earthwork_by_code: factor on cut in the mass ordinate (default 1)"),
  fillFactor: z.number().positive().optional().describe("earthwork_by_code: factor on fill in the mass ordinate (default 1)"),
  includeStations: z.boolean().optional().describe("earthwork_by_code: return the per-station table (default true)"),
  leftWidth: z.number().nonnegative().optional().describe("compute_volumes: with rightWidth, count only this strip along the alignment (startStation, endStation optional)"),
  rightWidth: z.number().nonnegative().optional().describe("compute_volumes: the strip's width right of the alignment"),
  overrides: z.array(CorridorOverrideSchema).optional().describe("overrides_set: {station, subassembly, parameter, value or clear, comment?, regionIndex? (refused when the section there is another region's), nextToJoint? (with regionIndex, where two regions meet: changes a section 0.1 inside that region, adding it if needed)}; overrides_get with a station lists the names and values"),
  clearStations: z.array(z.number()).optional().describe("overrides_set: take away every override at these stations"),
  codes: z.array(z.string()).optional().describe("stakeout_list: point codes to list, * and ? allowed (section_at shows a corridor's codes)"),
  interval: z.number().positive().optional().describe("stakeout_list: only stations that are a multiple of this"),
  startNumber: z.number().int().positive().optional().describe("stakeout_list: the first point number in the list and file (default 1)"),
  outputPath: z.string().optional().describe("stakeout_list: also write a CSV (point, northing, easting, elevation, description)"),
  overwrite: z.boolean().optional().describe("stakeout_list: replace an existing file (default false)"),
  code: z.string().optional().describe("edge_check: the design line's feature line code (get_feature_lines)"),
  pointGroup: z.string().optional().describe("edge_check: the shots, a COGO point group (only read)"),
  points: z.array(EdgeShotSchema).optional().describe("edge_check: the shots typed in, instead of pointGroup"),
  tolerance: z.number().nonnegative().optional().describe("edge_check: largest height difference that passes, drawing units"),
  horizontalTolerance: z.number().nonnegative().optional().describe("edge_check: largest distance sideways that passes, drawing units"),
  maxDistance: z.number().positive().optional().describe("edge_check: leave out shots farther than this from the line"),
  limit: z.number().int().min(1).max(5000).optional().describe("stakeout_list, edge_check: rows in the answer (default 200)"),
  rereadTargets: z.boolean().optional().describe("rebuild: also rebuild regions whose 3D polyline target was moved (a plain rebuild may keep the old line)"),
  allowMissingSubassemblyFiles: z.boolean().optional().describe("Actions that rebuild: go on although Civil 3D can't find a subassembly's file, leaving that part out (ask the user first)"),
};

// ─── Domain definition ────────────────────────────────────────────────────────

/**
 * The corridor domain: `civil3d_corridor` (list, inspect, rebuild, corridor surfaces and feature lines, volumes,
 * target mappings, regions) and its aliases. The plugin side is CorridorCommands.cs and CorridorEditingCommands.cs.
 * `rebuild` returns a job ({jobId, state, message}) and finishes in the background: follow it with civil3d_job.
 * `summary` runs in Node: the corridor, its surfaces and, when a corridor surface (or the only one) and a
 * reference surface are known, the volumes between them. Listed in toolManifest.ts; exposures[0] is the canonical
 * tool.
 */
export const CORRIDOR_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "corridor",
  actions: {
    list: {
      action: "list",
      inputSchema: CorridorListArgsSchema,
      responseSchema: CorridorListResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listCorridors"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listCorridors", {}),
      ),
    },
    get: {
      action: "get",
      inputSchema: CorridorGetArgsSchema,
      responseSchema: CorridorDetailResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridor"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridor", {
          name: args.name,
        }),
      ),
    },
    create: {
      action: "create",
      inputSchema: CorridorCreateArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createCorridor"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createCorridor", {
          name: args.name,
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          assemblyName: args.assemblyName,
          startStation: args.startStation,
          endStation: args.endStation,
          frequency: args.frequency,
          targetSurface: args.targetSurface,
          corridorSurface: args.corridorSurface,
          surfaceLinkCode: args.surfaceLinkCode,
          layer: args.layer,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    rebuild: {
      action: "rebuild",
      inputSchema: CorridorRebuildArgsSchema,
      responseSchema: CorridorRebuildResponseSchema,
      capabilities: ["manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["rebuildCorridor"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("rebuildCorridor", {
          name: args.name,
          rereadTargets: args.rereadTargets,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    get_surfaces: {
      action: "get_surfaces",
      inputSchema: CorridorGetSurfacesArgsSchema,
      responseSchema: CorridorSurfacesResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorSurfaces"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorSurfaces", {
          name: args.name,
        }),
      ),
    },
    get_feature_lines: {
      action: "get_feature_lines",
      inputSchema: CorridorGetFeatureLinesArgsSchema,
      responseSchema: CorridorFeatureLinesResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorFeatureLines"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorFeatureLines", {
          name: args.name,
        }),
      ),
    },
    section_at: {
      action: "section_at",
      inputSchema: CorridorSectionAtArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorSection"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorSection", {
          corridorName: args.name,
          station: args.station,
          baselineName: args.baselineName,
          exactStation: args.exactStation,
        }),
      ),
    },
    shape_quantities: {
      action: "shape_quantities",
      inputSchema: CorridorShapeQuantitiesArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorShapeQuantities"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorShapeQuantities", {
          corridorName: args.name,
          baselineName: args.baselineName,
          shapeCodes: args.shapeCodes,
        }),
      ),
    },
    // `corridorSurface` is the name of one of the corridor's own surfaces (get_surfaces), `referenceSurface` any
    // surface in the drawing (usually existing ground).
    // The plugin makes a temporary TIN volume surface inside CivilExecution.MeasureAsync: under a document lock (Civil 3D
    // refuses to create a surface without one) with a transaction that is never committed, so nothing is kept; the lock
    // leaves one blank undo step. Declared as a read, so no approval.
    compute_volumes: {
      action: "compute_volumes",
      inputSchema: CorridorComputeVolumesArgsSchema,
      responseSchema: CorridorVolumesResponseSchema,
      capabilities: ["analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["computeCorridorVolumes"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("computeCorridorVolumes", {
          name: args.name,
          corridorSurface: args.corridorSurface,
          referenceSurface: args.referenceSurface,
          alignmentName: args.alignmentName,
          startStation: args.startStation,
          endStation: args.endStation,
          leftWidth: args.leftWidth,
          rightWidth: args.rightWidth,
        }),
      ),
    },
    earthwork_by_code: {
      action: "earthwork_by_code",
      inputSchema: CorridorEarthworkByCodeArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorEarthwork"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorEarthwork", {
          corridorName: args.name,
          linkCode: args.linkCode,
          groundSurface: args.groundSurface,
          baselineName: args.baselineName,
          startStation: args.startStation,
          endStation: args.endStation,
          cutFactor: args.cutFactor,
          fillFactor: args.fillFactor,
          includeStations: args.includeStations ?? true,
        }),
      ),
    },
    summary: {
      action: "summary",
      inputSchema: CorridorSummaryArgsSchema,
      responseSchema: CorridorFullSummaryResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridor", "getCorridorSurfaces", "computeCorridorVolumes"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const corridor = CorridorDetailResponseSchema.parse(
          await appClient.sendCommand("getCorridor", { name: args.name }),
        );

        const surfaceInventory = CorridorSurfacesResponseSchema.parse(
          await appClient.sendCommand("getCorridorSurfaces", { name: args.name }),
        );

        // Volumes need both surfaces: the corridor surface asked for, else the corridor's only surface; the reference
        // surface is never guessed. Without both, the volumes are skipped rather than failing the summary.
        const selectedCorridorSurface = (args.corridorSurface as string | undefined)
          ?? (surfaceInventory.surfaces.length === 1 ? surfaceInventory.surfaces[0].name : null);
        const referenceSurface = (args.referenceSurface as string | undefined) ?? null;

        let volumeAnalysis: z.infer<typeof CorridorVolumesResponseSchema> | null = null;
        if (selectedCorridorSurface && referenceSurface) {
          volumeAnalysis = CorridorVolumesResponseSchema.parse(
            await appClient.sendCommand("computeCorridorVolumes", {
              name: args.name,
              corridorSurface: selectedCorridorSurface,
              referenceSurface,
            }),
          );
        }

        const regionCount = corridor.baselines.reduce(
          (total, baseline) => total + baseline.regions.length,
          0,
        );

        const totalRegionLength = corridor.baselines.reduce(
          (baselineTotal, baseline) =>
            baselineTotal + baseline.regions.reduce(
              (regionTotal, region) => regionTotal + (region.endStation - region.startStation),
              0,
            ),
          0,
        );

        return CorridorFullSummaryResponseSchema.parse({
          corridor,
          surfaceInventory,
          volumeAnalysis,
          summary: {
            baselineCount: corridor.baselines.length,
            regionCount,
            corridorSurfaceCount: surfaceInventory.surfaces.length,
            featureLineCount: corridor.featureLineCount,
            state: corridor.state,
            totalRegionLength,
            selectedCorridorSurface,
            referenceSurface,
            volumeComputationStatus: volumeAnalysis ? "computed" : "skipped",
          },
        });
      }),
    },
    target_mapping_get: {
      action: "target_mapping_get",
      inputSchema: CorridorTargetMappingGetArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorTargetMappings"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorTargetMappings", {
          corridorName: args.name,
          regionIndex: args.regionIndex ?? null,
          baselineIndex: args.baselineIndex ?? 0,
        }),
      ),
    },
    target_mapping_set: {
      action: "target_mapping_set",
      inputSchema: CorridorTargetMappingSetArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setCorridorTargetMappings"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setCorridorTargetMappings", {
          corridorName: args.name,
          regionIndex: args.regionIndex ?? 0,
          baselineIndex: args.baselineIndex ?? 0,
          targets: args.targets,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    surface_add: {
      action: "surface_add",
      inputSchema: CorridorSurfaceAddArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["corridorAddSurface"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("corridorAddSurface", {
          corridorName: args.name,
          surfaceName: args.surfaceName,
          linkCodes: args.linkCodes,
          asBreaklines: args.asBreaklines,
          overhangCorrection: args.overhangCorrection,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    region_add: {
      action: "region_add",
      inputSchema: CorridorRegionAddArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addCorridorRegion"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addCorridorRegion", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
          assemblyName: args.assemblyName,
          startStation: args.startStation,
          endStation: args.endStation,
          frequency: args.frequency ?? 10,
          frequencyAtCurves: args.frequencyAtCurves ?? null,
          frequencyAlongProfileCurves: args.frequencyAlongProfileCurves ?? null,
          frequencyAlongSpirals: args.frequencyAlongSpirals ?? null,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    regions_add: {
      action: "regions_add",
      inputSchema: CorridorRegionsAddArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addCorridorRegions"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addCorridorRegions", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
          regions: args.regions,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    transitions_get: {
      action: "transitions_get",
      inputSchema: CorridorTransitionsGetArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorTransitions"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorTransitions", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
        }),
      ),
    },
    transitions_set: {
      action: "transitions_set",
      inputSchema: CorridorTransitionsSetArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setCorridorTransitions"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setCorridorTransitions", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
          subassemblyName: args.subassemblyName,
          setName: args.setName,
          transitions: args.transitions,
          remove: args.remove,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    overrides_get: {
      action: "overrides_get",
      inputSchema: CorridorOverridesGetArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCorridorOverrides"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorOverrides", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
          station: args.station,
        }),
      ),
    },
    overrides_set: {
      action: "overrides_set",
      inputSchema: CorridorOverridesSetArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setCorridorOverrides"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setCorridorOverrides", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
          overrides: args.overrides,
          clearStations: args.clearStations,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    // Reads the drawing only. With outputPath it writes a file, so that call needs approval.
    stakeout_list: {
      action: "stakeout_list",
      inputSchema: CorridorStakeoutArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "export"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["getCorridorStakeout"],
      readOnlyWhen: (args) => !args.outputPath,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCorridorStakeout", {
          corridorName: args.name,
          codes: args.codes,
          baselineName: args.baselineName,
          startStation: args.startStation,
          endStation: args.endStation,
          interval: args.interval,
          startNumber: args.startNumber,
          outputPath: args.outputPath,
          overwrite: args.overwrite ?? false,
          limit: args.limit,
        }),
      ),
    },
    edge_check: {
      action: "edge_check",
      inputSchema: CorridorEdgeCheckArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["checkCorridorEdge"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("checkCorridorEdge", {
          corridorName: args.name,
          code: args.code,
          baselineName: args.baselineName,
          pointGroup: args.pointGroup,
          points: args.points,
          tolerance: args.tolerance,
          horizontalTolerance: args.horizontalTolerance,
          maxDistance: args.maxDistance,
          limit: args.limit,
        }),
      ),
    },
    region_edit: {
      action: "region_edit",
      inputSchema: CorridorRegionEditArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["editCorridorRegion"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("editCorridorRegion", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
          regionIndex: args.regionIndex,
          startStation: args.startStation,
          endStation: args.endStation,
          frequency: args.frequency,
          frequencyAtCurves: args.frequencyAtCurves,
          frequencyAlongProfileCurves: args.frequencyAlongProfileCurves,
          frequencyAlongSpirals: args.frequencyAlongSpirals,
          addStations: args.addStations,
          sampleLineGroupName: args.sampleLineGroupName,
          clearAddedStations: args.clearAddedStations,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
    region_delete: {
      action: "region_delete",
      inputSchema: CorridorRegionDeleteArgsSchema,
      responseSchema: GenericCorridorResponseSchema,
      capabilities: ["delete", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deleteCorridorRegion"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deleteCorridorRegion", {
          corridorName: args.name,
          baselineIndex: args.baselineIndex ?? 0,
          regionIndex: args.regionIndex,
          allowMissingSubassemblyFiles: args.allowMissingSubassemblyFiles,
        }),
      ),
    },
  },
  // The canonical tool first; the aliases (listed only with CIVIL3D_ENABLE_TOOL_ALIASES=true) take `corridorName`
  // and pass it on as `name` (the summary alias takes `name` directly).
  exposures: [
    {
      toolName: "civil3d_corridor",
      displayName: "Civil 3D Corridor",
      description: "Creates and reads Civil 3D corridors, controls rebuild, computes volumes, and manages regions and target mappings through a single domain tool. create builds a corridor from an alignment, its profile and an assembly (optionally aiming daylight targets at a surface and adding a Top corridor surface), then starts a rebuild job. section_at gives the design cross-section at a station (points with codes, offset and elevation; links; shapes with areas), at the nearest station Civil 3D processed, or with exactStation=true at that very station (a trial rebuild, nothing kept). shape_quantities gives the volume of each shape code (pavement, base...) by average end area along the corridor. region_edit changes a region in place: its stations, the section spacing on tangents, curves, spirals and profile curves, and extra sections at given stations or at every line of a sample line group. regions_add adds a table of regions with one rebuild (all or nothing). transitions_get lists the subassembly parameters that can change by station and the transitions there are; transitions_set makes one (a lane widening from station to station). overrides_set changes a subassembly parameter at single stations (a driveway cut, one odd section) and overrides_get lists such changes; they don't follow the design, so prefer a transition for a length of road. earthwork_by_code is cut and fill between the ground and the corridor's own links of a code (Datum...) by average end area, with no corridor surface. compute_volumes takes leftWidth and rightWidth (and stations) to count only a strip along the alignment. stakeout_list gives northing, easting and elevation of the design points of chosen codes by station, and can write them as a CSV; it makes no points. edge_check compares survey shots (a point group, only read, or typed in) with a design line: how far off sideways and in height.",
      inputShape: canonicalCorridorInputShape,
      supportedActions: [
        "list",
        "get",
        "create",
        "rebuild",
        "get_surfaces",
        "get_feature_lines",
        "section_at",
        "shape_quantities",
        "compute_volumes",
        "summary",
        "target_mapping_get",
        "target_mapping_set",
        "region_add",
        "region_edit",
        "region_delete",
        "surface_add",
        "regions_add",
        "transitions_get",
        "transitions_set",
        "stakeout_list",
        "edge_check",
        "earthwork_by_code",
        "overrides_get",
        "overrides_set",
      ],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_corridor_summary",
      displayName: "Civil 3D Corridor Summary",
      description: "Builds a corridor summary by fetching corridor details, corridor surfaces, and optional volume analysis against a reference surface.",
      inputShape: {
        name: z.string(),
        corridorSurface: z.string().optional(),
        referenceSurface: z.string().optional(),
      },
      supportedActions: ["summary"],
      resolveAction: (rawArgs) => ({
        action: "summary",
        args: {
          action: "summary",
          name: rawArgs.name,
          corridorSurface: rawArgs.corridorSurface,
          referenceSurface: rawArgs.referenceSurface,
        },
      }),
    },
    {
      toolName: "civil3d_corridor_target_mapping_get",
      displayName: "Civil 3D Corridor Target Mapping Get",
      description: "Retrieve the current subassembly target mappings for a Civil 3D corridor. Returns all target parameters for each baseline region.",
      inputShape: {
        corridorName: z.string(),
        regionIndex: z.number().int().nonnegative().optional(),
        baselineIndex: z.number().int().nonnegative().optional(),
      },
      supportedActions: ["target_mapping_get"],
      resolveAction: (rawArgs) => ({
        action: "target_mapping_get",
        args: {
          action: "target_mapping_get",
          name: rawArgs.corridorName,
          regionIndex: rawArgs.regionIndex,
          baselineIndex: rawArgs.baselineIndex,
        },
      }),
    },
    {
      toolName: "civil3d_corridor_target_mapping_set",
      displayName: "Civil 3D Corridor Target Mapping Set",
      description: "Set or update subassembly target mappings on a Civil 3D corridor region. Assigns surfaces, alignments, profiles, or polylines as targets for subassembly parameters.",
      inputShape: {
        corridorName: z.string(),
        regionIndex: z.number().int().nonnegative().optional(),
        baselineIndex: z.number().int().nonnegative().optional(),
        targets: z.array(CorridorTargetSchema),
      },
      supportedActions: ["target_mapping_set"],
      resolveAction: (rawArgs) => ({
        action: "target_mapping_set",
        args: {
          action: "target_mapping_set",
          name: rawArgs.corridorName,
          regionIndex: rawArgs.regionIndex,
          baselineIndex: rawArgs.baselineIndex,
          targets: rawArgs.targets,
        },
      }),
    },
    {
      toolName: "civil3d_corridor_region_add",
      displayName: "Civil 3D Corridor Region Add",
      description: "Add a new region to a Civil 3D corridor baseline, defining which assembly applies over a station range and at what sampling frequency.",
      inputShape: {
        corridorName: z.string(),
        baselineIndex: z.number().int().nonnegative().optional(),
        assemblyName: z.string(),
        startStation: z.number(),
        endStation: z.number(),
        frequency: z.number().positive().optional(),
        frequencyAtCurves: z.number().positive().optional(),
        frequencyAlongProfileCurves: z.number().positive().optional(),
        frequencyAlongSpirals: z.number().positive().optional(),
      },
      supportedActions: ["region_add"],
      resolveAction: (rawArgs) => ({
        action: "region_add",
        args: {
          action: "region_add",
          name: rawArgs.corridorName,
          baselineIndex: rawArgs.baselineIndex,
          assemblyName: rawArgs.assemblyName,
          startStation: rawArgs.startStation,
          endStation: rawArgs.endStation,
          frequency: rawArgs.frequency,
          frequencyAtCurves: rawArgs.frequencyAtCurves,
          frequencyAlongProfileCurves: rawArgs.frequencyAlongProfileCurves,
          frequencyAlongSpirals: rawArgs.frequencyAlongSpirals,
        },
      }),
    },
    {
      toolName: "civil3d_corridor_region_delete",
      displayName: "Civil 3D Corridor Region Delete",
      description: "Delete a region from a Civil 3D corridor baseline by its zero-based index. Rebuilds the corridor after deletion.",
      inputShape: {
        corridorName: z.string(),
        baselineIndex: z.number().int().nonnegative().optional(),
        regionIndex: z.number().int().nonnegative(),
      },
      supportedActions: ["region_delete"],
      resolveAction: (rawArgs) => ({
        action: "region_delete",
        args: {
          action: "region_delete",
          name: rawArgs.corridorName,
          baselineIndex: rawArgs.baselineIndex,
          regionIndex: rawArgs.regionIndex,
        },
      }),
    },
  ],
};
