// Surface domain: `civil3d_surface` and its `civil3d_surface_*` aliases, listed in MIGRATED_DOMAIN_DEFINITIONS
// (toolManifest.ts). Plugin side: SurfaceCommands.cs, plus HydrologyCommands.cs (traceHydrologyFlowPath,
// estimateHydrologyRunoff) for drainage_workflow. Reads (list, get*, statistics, volumes, analyze_*, sampling, the two
// workflows) need no approval. Writes (create, delete, add_points/breakline/boundary, extract_contours, watershed_add,
// contour_interval_set, create_from_dem) are non-retryable, delete or import, so approvalPolicy asks for an
// approvalToken. comparison_workflow and drainage_workflow combine several plugin calls here; everything else is a
// one-call forwarder. Details per action are in the comments below.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/**
 * The surface domain: `civil3d_surface` and its aliases (`civil3d_surface_edit`, `civil3d_surface_volume_*`,
 * `civil3d_surface_analyze_*`, ...). Each action declares its input schema, response schema, capabilities and the
 * plugin methods it calls (SurfaceCommands.cs, plus the hydrology methods for the drainage workflow);
 * domainRuntime.ts turns that into validated, approval-checked MCP tools.
 *
 * Most actions forward their arguments to one plugin method. Two run in Node: `comparison_workflow` and
 * `drainage_workflow` call several plugin methods in turn and combine the answers. The response schemas below are
 * the shapes the plugin returns; when one changes on the C# side, change it here too, or the response check fails.
 */
const Point2DSchema = z.object({
  x: z.number(),
  y: z.number(),
});

const Point3DSchema = z.object({
  x: z.number(),
  y: z.number(),
  z: z.number(),
});

const Point2DOr3DSchema = z.union([Point3DSchema, Point2DSchema]);

/**
 * add_breakline makes standard breaklines only (SurfaceCommands.AddSurfaceBreaklineAsync refuses any other type), so
 * wall and proximity aren't offered. Proximity and non-destructive breaklines from drawing objects:
 * add_breaklines_from_objects with `kind`.
 */
const BreaklineTypeSchema = z.enum(["standard"]);
const BREAKLINE_TYPE_NOTE = "add_breakline: only standard; for proximity or non-destructive breaklines from drawing objects use add_breaklines_from_objects with kind";

/** For actions whose answer isn't checked field by field: any object passes. */
const GenericSurfaceResponseSchema = z.object({}).passthrough();

/** `a - b`, or null when either is unknown: a missing figure counted as 0 read as a huge difference. */
function differenceOrNull(a: number | null, b: number | null): number | null {
  return a === null || b === null ? null : a - b;
}

const SurfaceSummarySchema = z.object({
  name: z.string(),
  handle: z.string(),
  type: z.enum(["TIN", "Grid", "TINVolume", "GridVolume"]),
  isReference: z.boolean(),
  sourcePath: z.string().nullable(),
});

const SurfaceListResponseSchema = z.object({
  surfaces: z.array(SurfaceSummarySchema),
});

const SurfaceDetailResponseSchema = z.object({
  name: z.string(),
  handle: z.string(),
  type: z.enum(["TIN", "Grid", "TINVolume", "GridVolume"]),
  style: z.string(),
  layer: z.string(),
  statistics: z.object({
    minimumElevation: z.number(),
    maximumElevation: z.number(),
    meanElevation: z.number(),
    // Null on grid and volume surfaces, which have no terrain properties.
    area2d: z.number().nullable(),
    area3d: z.number().nullable(),
    numberOfPoints: z.number().nullable(),
    numberOfTriangles: z.number().nullable(),
  }),
  boundingBox: z.object({
    minX: z.number(),
    minY: z.number(),
    maxX: z.number(),
    maxY: z.number(),
  }),
  units: z.string(),
  isReference: z.boolean(),
  dependentAlignments: z.array(z.string()),
  dependentCorridors: z.array(z.string()),
  // Surfaces that paste this one in (getSurface sends them; they were dropped here). Volume surfaces and sample line
  // groups aren't checked: reading what they use needs them open for write, which crashed Civil 3D in a read.
  dependentSurfaces: z.array(z.string()).optional(),
  dependentSampleLineGroups: z.array(z.string()).nullable().optional(),
  // The plugin's "This surface has no points yet." next to zero statistics and a 0,0 box. 2026-12-10, from the server
  // audit: dropped here, an empty surface read as a real one at elevation 0 at the origin.
  note: z.string().optional(),
});

const SurfaceElevationResponseSchema = z.object({
  elevation: z.number(),
  // The slope there (a ratio: 0.05 is 5 %), as a percent, and which way the ground falls (degrees clockwise from north).
  slope: z.number().nullable().optional(),
  slopePercent: z.number().nullable().optional(),
  downhillAzimuth: z.number().nullable().optional(),
  units: z.string(),
  surfaceName: z.string(),
});

const SurfaceVolumeResultSchema = z.object({
  baseSurface: z.string(),
  comparisonSurface: z.string(),
  cutVolume: z.number(),
  fillVolume: z.number(),
  netVolume: z.number(),
  cutArea: z.number().nullable(),
  fillArea: z.number().nullable(),
  method: z.string(),
  units: z.object({
    volume: z.string(),
    area: z.string(),
  }),
});

/** computeSurfaceVolume's answer. Cut and fill areas are null: the API's TIN volume properties don't give them. */
const SurfaceVolumeResponseSchema = z.object({
  cutVolume: z.number(),
  fillVolume: z.number(),
  netVolume: z.number(),
  cutArea: z.number().nullable(),
  fillArea: z.number().nullable(),
  units: z.object({
    volume: z.string(),
    area: z.string(),
  }),
});

const SurfaceStatisticsResultSchema = z.object({
  surfaceName: z.string(),
  minimumElevation: z.number(),
  maximumElevation: z.number(),
  meanElevation: z.number(),
  // Null on TIN volume surfaces (areas) and grid surfaces (triangles), as in SurfaceDetailResponseSchema. 2026-12-10,
  // from the server audit: required numbers made statistics_get fail on those surfaces after the plugin had answered.
  area2d: z.number().nullable(),
  area3d: z.number().nullable(),
  numberOfPoints: z.number(),
  numberOfTriangles: z.number().nullable(),
  // Set by the plugin for a surface with no data: the statistics are then zeros, and `note` says so.
  isEmpty: z.boolean().optional(),
  note: z.string().optional(),
  units: z.object({
    horizontal: z.string(),
    vertical: z.string(),
    area: z.string(),
  }),
});

const FlowPathPointSchema = z.object({
  x: z.number(),
  y: z.number(),
  elevation: z.number(),
});

/** A sample off the surface keeps its row: elevation null and `status` "outside_surface", never dropped or 0. */
const SurfaceElevationAlongResponseSchema = z.object({
  surfaceName: z.string(),
  samples: z.array(z.object({ x: z.number(), y: z.number(), elevation: z.number().nullable(), status: z.string().optional() })),
  units: z.string(),
}).passthrough();

const HydrologyFlowPathResponseSchema = z.object({
  surfaceName: z.string(),
  status: z.enum(["complete", "stopped_flat", "stopped_local_minimum", "max_steps_reached"]),
  stepDistance: z.number(),
  stepCount: z.number(),
  totalDistance: z.number(),
  dropElevation: z.number(),
  startPoint: FlowPathPointSchema,
  endPoint: FlowPathPointSchema,
  points: z.array(FlowPathPointSchema),
  units: z.object({
    horizontal: z.string(),
    vertical: z.string(),
  }),
});

const HydrologyRunoffResponseSchema = z.object({
  method: z.literal("rational"),
  drainageArea: z.number(),
  runoffCoefficient: z.number(),
  rainfallIntensity: z.number(),
  areaUnits: z.enum(["acres", "hectares"]),
  intensityUnits: z.enum(["in_per_hr", "mm_per_hr"]),
  runoffRate: z.object({
    cfs: z.number(),
    cubicMetersPerSecond: z.number(),
  }),
  normalizedInputs: z.object({
    drainageAreaAcres: z.number(),
    drainageAreaHectares: z.number(),
    rainfallIntensityInPerHr: z.number(),
    rainfallIntensityMmPerHr: z.number(),
  }),
});

const DrainageElevationProfileSchema = z.object({
  surfaceName: z.string(),
  sampleCount: z.number(),
  startElevation: z.number(),
  endElevation: z.number(),
  minimumElevation: z.number(),
  maximumElevation: z.number(),
  totalDrop: z.number(),
  units: z.string(),
  samples: z.array(FlowPathPointSchema),
});

const SurfaceComparisonWorkflowResponseSchema = z.object({
  baseSurface: SurfaceDetailResponseSchema,
  comparisonSurface: SurfaceDetailResponseSchema,
  volumeAnalysis: SurfaceVolumeResponseSchema,
  summary: z.object({
    baseSurfaceName: z.string(),
    comparisonSurfaceName: z.string(),
    elevationDeltaMean: z.number(),
    elevationDeltaMin: z.number(),
    elevationDeltaMax: z.number(),
    // Null when either surface has no such figure (grid and volume surfaces).
    area2dDelta: z.number().nullable(),
    area3dDelta: z.number().nullable(),
    pointCountDelta: z.number().nullable(),
    triangleCountDelta: z.number().nullable(),
    netVolumeDirection: z.enum(["cut", "fill", "balanced"]),
  }),
});

const SurfaceDrainageWorkflowResponseSchema = z.object({
  surface: SurfaceDetailResponseSchema,
  flowPath: HydrologyFlowPathResponseSchema,
  elevationProfile: DrainageElevationProfileSchema,
  runoffEstimate: HydrologyRunoffResponseSchema,
});

const CrossingBreaklinesSchema = z.enum(["first", "last", "average", "none"]);
const BuildLimitSchema = z.enum(["maximumTriangleLength", "maximumAngle", "minimumElevation", "maximumElevation"]);
const SurfaceBuildOptionsGetArgsSchema = z.object({ action: z.literal("build_options_get"), name: z.string().min(1) });
/** The limits given are set, `turnOff` switches limits off, the rest stays; then the surface is rebuilt. */
const SurfaceBuildOptionsSetArgsSchema = z.object({
  action: z.literal("build_options_set"),
  name: z.string().min(1),
  maximumTriangleLength: z.number().positive().optional(),
  maximumAngle: z.number().positive().max(180).optional(),
  minimumElevation: z.number().finite().optional(),
  maximumElevation: z.number().finite().optional(),
  crossingBreaklines: CrossingBreaklinesSchema.optional(),
  turnOff: z.array(BuildLimitSchema).optional(),
});
/** COGO points joined into breaklines by field code. The points are only read; `dryRun` lists the lines first. */
const SurfaceBreaklinesFromPointsArgsSchema = z.object({
  action: z.literal("breaklines_from_points"),
  name: z.string().min(1),
  codes: z.array(z.string().min(1)).min(1).max(100),
  pointGroup: z.string().optional(),
  maxGap: z.number().positive().optional(),
  beginWord: z.string().min(1).optional(),
  endWord: z.string().min(1).optional(),
  dryRun: z.boolean().optional(),
});

/**
 * Every argument any `civil3d_surface` action takes, all optional except `action`: this is the single input schema
 * the MCP client sees. Each action's own `*ArgsSchema` below says which arguments it actually needs and is what
 * validates the call.
 */
const canonicalSurfaceInputShape = {
  action: z.enum([
    "list",
    "get",
    "get_elevation",
    "get_elevation_along",
    "get_statistics",
    "create",
    "delete",
    "add_points",
    "add_breakline",
    "add_boundary",
    "extract_contours",
    "compute_volume",
    "volume_calculate",
    "volume_report",
    "volume_by_region",
    "analyze_slope",
    "analyze_elevation",
    "analyze_directions",
    "watershed_add",
    "contour_interval_set",
    "statistics_get",
    "sample_elevations",
    "create_from_dem",
    "comparison_workflow",
    "drainage_workflow",
    "deviation_check",
    "add_breaklines_from_objects",
    "add_contours_from_objects",
    "add_boundary_from_object",
    "paste",
    "set_analysis",
    "volume_to_elevation",
    "definition_get",
    "swap_edges",
    "check_edge_swaps",
    "edit_boundary",
    "update_boundaries",
    "build_options_get",
    "build_options_set",
    "breaklines_from_points",
  ]),
  name: z.string().optional(),
  elevation: z.number().optional().describe("volume_to_elevation: the flat elevation the surface is compared with"),
  inset: z.number().nonnegative().optional().describe("deviation_check with gridSpacing: how far inside both surfaces' extents the grid starts"),
  pointsFile: z.string().optional().describe("deviation_check: the built shots as a text file (.txt, .csv ...); only read, no COGO point is made"),
  pointsFormat: z.enum(["pnezd", "penz", "xyzd", "xyz"]).optional().describe("deviation_check with pointsFile: the column order (n = northing, e = easting; x = easting, y = northing); ask the user when it isn't clear"),
  tolerances: z.array(z.number().nonnegative()).optional().describe("deviation_check: also count pass and fail against each of these"),
  handles: z.array(z.string()).optional().describe("add_breaklines_from_objects: handles of polylines, 3D polylines, feature lines, lines, arcs; add_contours_from_objects: handles of contour polylines"),
  includeZero: z.boolean().optional().describe("add_contours_from_objects: also use objects at elevation 0 (left out by default: contours never given an elevation)"),
  handle: z.string().optional().describe("add_boundary_from_object, edit_boundary (a new outline): handle of a closed polyline, 3D polyline or feature line"),
  link: z.boolean().optional().describe("add_boundary_from_object: keep which object the boundary came from, so update_boundaries can update it after an edit"),
  boundaryName: z.string().optional().describe("edit_boundary: the boundary's name, or its number in definition order; not needed when there is one"),
  position: z.enum(["first", "last"]).optional().describe("edit_boundary: where in the definition; later operations win, so a hide boundary placed last also covers later edits"),
  newName: z.string().optional().describe("edit_boundary: a new name for the boundary"),
  kind: z.string().optional().describe("add_breaklines_from_objects: standard | proximity | non_destructive; set_analysis: elevations | slopes"),
  midOrdinate: z.number().positive().optional(),
  maxDistance: z.number().nonnegative().optional(),
  weedingDistance: z.number().nonnegative().optional(),
  weedingAngle: z.number().nonnegative().optional(),
  nonDestructive: z.boolean().optional(),
  pasteSurface: z.string().optional().describe("paste: the surface pasted into `name`"),
  count: z.number().int().min(1).max(64).optional().describe("set_analysis: equal bands over the range"),
  slopeUnit: z.enum(["percent", "ratio"]).optional(),
  maxSlope: z.number().positive().optional(),
  designSurface: z.string().optional(),
  builtSurface: z.string().optional(),
  pointGroup: z.string().optional(),
  tolerance: z.number().nonnegative().optional(),
  worstCount: z.number().int().min(0).max(200).optional(),
  x: z.number().optional(),
  y: z.number().optional(),
  points: z.array(Point2DOr3DSchema).optional(),
  style: z.string().optional(),
  layer: z.string().optional(),
  description: z.string().optional().describe("create, create_from_dem: the new surface's description; add_breakline: the breakline's. add_points has no place for one"),
  breaklineType: BreaklineTypeSchema.optional().describe(BREAKLINE_TYPE_NOTE),
  boundaryType: z.enum(["show", "hide", "outer", "data_clip"]).optional(),
  minorInterval: z.number().optional(),
  majorInterval: z.number().optional(),
  baseSurface: z.string().optional(),
  comparisonSurface: z.string().optional(),
  method: z.enum(["tin_volume", "average_end_area", "prismoidal", "grid", "points", "transect"]).optional(),
  format: z.enum(["summary", "detailed"]).optional(),
  boundary: z.array(Point2DSchema).optional(),
  ranges: z.array(z.object({ min: z.number(), max: z.number(), color: z.number().int().min(1).max(255).optional() })).optional().describe("set_analysis: the bands to write (the analyze_* actions read the stored bands and take none)"),
  depthThreshold: z.number().positive().optional(),
  mergeAdjacentWatersheds: z.boolean().optional(),
  gridSpacing: z.number().positive().optional(),
  startPoint: Point2DSchema.optional(),
  endPoint: Point2DSchema.optional(),
  numSamples: z.number().int().min(2).optional(),
  filePath: z.string().optional(),
  coordinateSystem: z.string().optional(),
  stepDistance: z.number().positive().optional(),
  maxSteps: z.number().int().positive().optional(),
  drainageArea: z.number().positive().optional(),
  runoffCoefficient: z.number().min(0).max(1).optional(),
  rainfallIntensity: z.number().positive().optional(),
  areaUnits: z.enum(["acres", "hectares"]).optional(),
  intensityUnits: z.enum(["in_per_hr", "mm_per_hr"]).optional(),
  maximumTriangleLength: z.number().positive().optional().describe("build_options_set: no triangle edge longer than this, drawing units"),
  maximumAngle: z.number().positive().max(180).optional().describe("build_options_set: largest angle between adjacent TIN lines, degrees"),
  minimumElevation: z.number().optional().describe("build_options_set: points below this are left out"),
  maximumElevation: z.number().optional().describe("build_options_set: points above this are left out"),
  crossingBreaklines: CrossingBreaklinesSchema.optional().describe("build_options_set: whose elevation counts where breaklines cross"),
  turnOff: z.array(BuildLimitSchema).optional().describe("build_options_set: limits to switch off"),
  codes: z.array(z.string()).optional().describe("breaklines_from_points: field codes to join, the first word of the raw description (EP takes EP, EP1, EP2, each its own line; EP1 takes only EP1)"),
  maxGap: z.number().positive().optional().describe("breaklines_from_points: a longer gap between shots starts a new line"),
  beginWord: z.string().optional().describe("breaklines_from_points: the crew's word that starts a line (EP1 BEG)"),
  endWord: z.string().optional().describe("breaklines_from_points: the crew's word that ends a line"),
  dryRun: z.boolean().optional().describe("breaklines_from_points: list the lines, add nothing"),
};

const SurfaceListArgsSchema = z.object({
  action: z.literal("list"),
});

/** `add_breaklines_from_objects`: drawing objects (by handle) as breaklines; warns when a boundary already exists. */
const SurfaceBreaklinesFromObjectsArgsSchema = z.object({
  action: z.literal("add_breaklines_from_objects"),
  name: z.string().min(1),
  handles: z.array(z.string().regex(/^[0-9A-Fa-f]{1,16}$/)).min(1).max(1000),
  kind: z.enum(["standard", "proximity", "non_destructive"]).optional(),
  midOrdinate: z.number().positive().optional(),
  maxDistance: z.number().nonnegative().optional(),
  weedingDistance: z.number().nonnegative().optional(),
  weedingAngle: z.number().nonnegative().optional(),
});

/** `add_contours_from_objects`: contour polylines (by handle) as surface data; objects at elevation 0 left out. */
const SurfaceContoursFromObjectsArgsSchema = z.object({
  action: z.literal("add_contours_from_objects"),
  name: z.string().min(1),
  handles: z.array(z.string().regex(/^[0-9A-Fa-f]{1,16}$/)).min(1).max(5000),
  midOrdinate: z.number().positive().optional(),
  maxDistance: z.number().positive().optional(),
  weedingDistance: z.number().nonnegative().optional(),
  weedingAngle: z.number().nonnegative().optional(),
  includeZero: z.boolean().optional(),
}).refine((value) => (value.maxDistance ?? 50) > (value.weedingDistance ?? 0), { message: "maxDistance must be greater than weedingDistance." });
/** `add_boundary_from_object`: a closed drawing object (by handle) as a boundary; `link` keeps which object, for `update_boundaries`. */
const SurfaceBoundaryFromObjectArgsSchema = z.object({
  action: z.literal("add_boundary_from_object"),
  name: z.string().min(1),
  handle: z.string().regex(/^[0-9A-Fa-f]{1,16}$/),
  boundaryType: z.enum(["outer", "hide", "show", "data_clip"]).optional(),
  nonDestructive: z.boolean().optional(),
  midOrdinate: z.number().positive().optional(),
  link: z.boolean().optional(),
});

/** `swap_edges`: swaps the triangle edges the `points` are on; all or nothing. */
const SurfaceSwapEdgesArgsSchema = z.object({
  action: z.literal("swap_edges"),
  name: z.string().min(1),
  points: z.array(Point2DSchema).min(1).max(500),
});

/** `check_edge_swaps`: which stored edge swaps still work; a trial that is rolled back. */
const SurfaceCheckEdgeSwapsArgsSchema = z.object({
  action: z.literal("check_edge_swaps"),
  name: z.string().min(1),
});

/** `edit_boundary`: a boundary's type, place, name or shape (`handle`: a new outline, which it is then linked to). */
const SurfaceEditBoundaryArgsSchema = z.object({
  action: z.literal("edit_boundary"),
  name: z.string().min(1),
  boundaryName: z.string().optional(),
  boundaryType: z.enum(["outer", "hide", "show", "data_clip"]).optional(),
  position: z.enum(["first", "last"]).optional(),
  newName: z.string().min(1).optional(),
  handle: z.string().regex(/^[0-9A-Fa-f]{1,16}$/).optional(),
}).refine((value) => value.boundaryType !== undefined || value.position !== undefined || value.newName !== undefined || value.handle !== undefined,
  { message: "Say what to change: boundaryType, position, newName or handle." });

/** `update_boundaries`: reads the outlines of linked boundaries again (one surface, or all). */
const SurfaceUpdateBoundariesArgsSchema = z.object({
  action: z.literal("update_boundaries"),
  name: z.string().min(1).optional(),
});

/** `paste`: pastes `pasteSurface` into TIN surface `name`; refuses itself, volume surfaces and loops. */
const SurfacePasteArgsSchema = z.object({
  action: z.literal("paste"),
  name: z.string().min(1),
  pasteSurface: z.string().min(1),
});

/**
 * `set_analysis`: writes elevation or slope bands (shown by styles with Elevations / Slopes on): `ranges` or `count`
 * equal bands. Slopes in percent unless `slopeUnit` is ratio. Warns when the style hides them.
 */
const SurfaceSetAnalysisArgsSchema = z.object({
  action: z.literal("set_analysis"),
  name: z.string().min(1),
  kind: z.enum(["elevations", "slopes"]),
  ranges: z.array(z.object({ min: z.number(), max: z.number(), color: z.number().int().min(1).max(255).optional() })).min(1).max(64).optional(),
  count: z.number().int().min(1).max(64).optional(),
  slopeUnit: z.enum(["percent", "ratio"]).optional(),
  maxSlope: z.number().positive().optional(),
}).refine((value) => (value.ranges === undefined) !== (value.count === undefined), { message: "Give ranges or count, not both." });

/**
 * `deviation_check`: as-built versus design. Deviation = built minus design (positive above design) at each sample,
 * pass when |deviation| <= `tolerance` (drawing units). The built side is one of: `builtSurface` with `points`
 * [{x, y}] or `gridSpacing` (a grid over where both surfaces are; `inset` from their edges, `boundary`); `pointGroup` (each COGO point's own elevation; points are only read); `pointsFile` with `pointsFormat` (a survey
 * text file, only read: no COGO point is made); `points` [{x, y, z}] (shots typed in). `tolerances` also counts
 * pass and fail against each of several limits. Samples outside a surface are counted as missing with the reason, never as 0.
 */
const SurfaceDeviationCheckArgsSchema = z.object({
  action: z.literal("deviation_check"),
  designSurface: z.string().min(1),
  builtSurface: z.string().min(1).optional(),
  pointGroup: z.string().min(1).optional(),
  points: z.array(Point2DOr3DSchema).min(1).max(20000).optional(),
  pointsFile: z.string().min(1).optional(),
  pointsFormat: z.enum(["pnezd", "penz", "xyzd", "xyz"]).optional(),
  gridSpacing: z.number().positive().optional(),
  inset: z.number().nonnegative().optional(),
  boundary: z.array(Point2DSchema).min(3).optional(),
  tolerance: z.number().nonnegative(),
  tolerances: z.array(z.number().nonnegative()).min(1).max(20).optional(),
  worstCount: z.number().int().min(0).max(200).optional(),
}).superRefine((value, ctx) => {
  if (value.gridSpacing !== undefined && (value.builtSurface === undefined || value.points !== undefined)) {
    ctx.addIssue({ code: z.ZodIssueCode.custom, path: ["gridSpacing"], message: "gridSpacing goes with builtSurface instead of points." });
  }
  if ((value.pointsFile === undefined) !== (value.pointsFormat === undefined)) {
    ctx.addIssue({ code: z.ZodIssueCode.custom, path: ["pointsFormat"], message: "pointsFile and pointsFormat go together: the format says which column is the northing." });
  }
  const ways = [value.builtSurface !== undefined, value.pointGroup !== undefined, value.pointsFile !== undefined,
    value.builtSurface === undefined && value.pointGroup === undefined && value.pointsFile === undefined && value.points !== undefined].filter(Boolean).length;
  if (ways !== 1 || (value.points !== undefined && (value.pointGroup !== undefined || value.pointsFile !== undefined))) {
    ctx.addIssue({ code: z.ZodIssueCode.custom, path: ["builtSurface"],
      message: "Give the built side one way: builtSurface with points [{x, y}], or pointGroup, or pointsFile, or points [{x, y, z}]." });
  }
  if (value.builtSurface !== undefined && value.points === undefined && value.gridSpacing === undefined) {
    ctx.addIssue({ code: z.ZodIssueCode.custom, path: ["points"], message: "builtSurface needs points [{x, y}] to compare at, or gridSpacing for a grid over where both surfaces are." });
  }
});

const SurfaceGetArgsSchema = z.object({
  action: z.literal("get"),
  name: z.string(),
});

const SurfaceGetElevationArgsSchema = z.object({
  action: z.literal("get_elevation"),
  name: z.string(),
  x: z.number(),
  y: z.number(),
});

const SurfaceGetElevationAlongArgsSchema = z.object({
  action: z.literal("get_elevation_along"),
  name: z.string(),
  points: z.array(Point2DSchema).min(1),
});

// get_statistics takes no analysisType: the plugin only echoed it back, the statistics are the same whatever it said.
const SurfaceGetStatisticsArgsSchema = z.object({
  action: z.literal("get_statistics"),
  name: z.string(),
});

const SurfaceCreateArgsSchema = z.object({
  action: z.literal("create"),
  name: z.string(),
  style: z.string().optional(),
  layer: z.string().optional(),
  description: z.string().optional(),
});

const SurfaceDeleteArgsSchema = z.object({
  action: z.literal("delete"),
  name: z.string(),
});

const SurfaceAddPointsArgsSchema = z.object({
  action: z.literal("add_points"),
  name: z.string(),
  points: z.array(Point3DSchema),
  description: z.string().optional(),
});

const SurfaceAddBreaklineArgsSchema = z.object({
  action: z.literal("add_breakline"),
  name: z.string(),
  breaklineType: BreaklineTypeSchema.describe(BREAKLINE_TYPE_NOTE),
  points: z.array(Point3DSchema),
  description: z.string().optional(),
});

const SurfaceAddBoundaryArgsSchema = z.object({
  action: z.literal("add_boundary"),
  name: z.string(),
  boundaryType: z.enum(["show", "hide", "outer", "data_clip"]),
  points: z.array(Point2DSchema),
});

const SurfaceExtractContoursArgsSchema = z.object({
  action: z.literal("extract_contours"),
  name: z.string(),
  minorInterval: z.number(),
  majorInterval: z.number(),
});

const SurfaceComputeVolumeArgsSchema = z.object({
  action: z.literal("compute_volume"),
  baseSurface: z.string(),
  comparisonSurface: z.string(),
});

const SurfaceVolumeCalculateArgsSchema = z.object({
  action: z.literal("volume_calculate"),
  baseSurface: z.string(),
  comparisonSurface: z.string(),
  method: z.enum(["tin_volume", "average_end_area", "prismoidal"]).optional().describe("Only tin_volume is computed (the exact difference of the two TIN surfaces); average_end_area and prismoidal are refused. Average end area along an alignment: civil3d_quantity_takeoff action=earthwork_by_sections."),
});

const SurfaceVolumeReportArgsSchema = z.object({
  action: z.literal("volume_report"),
  baseSurface: z.string(),
  comparisonSurface: z.string(),
  format: z.enum(["summary", "detailed"]).optional(),
});

const SurfaceVolumeByRegionArgsSchema = z.object({
  action: z.literal("volume_by_region"),
  baseSurface: z.string(),
  comparisonSurface: z.string(),
  boundary: z.array(Point2DSchema).min(3),
});

// The analyze_* actions read the bands stored on the surface's Analysis tab and take no ranges: the plugin only echoed
// ranges/numRanges back, so they suggested a computation that never happened. Bands are written with set_analysis.
const SurfaceAnalyzeSlopeArgsSchema = z.object({
  action: z.literal("analyze_slope"),
  name: z.string(),
});

const SurfaceAnalyzeElevationArgsSchema = z.object({
  action: z.literal("analyze_elevation"),
  name: z.string(),
});

const SurfaceAnalyzeDirectionsArgsSchema = z.object({
  action: z.literal("analyze_directions"),
  name: z.string(),
});

const SurfaceWatershedAddArgsSchema = z.object({
  action: z.literal("watershed_add"),
  name: z.string(),
  depthThreshold: z.number().positive().optional(),
  mergeAdjacentWatersheds: z.boolean().optional(),
});

const SurfaceContourIntervalSetArgsSchema = z.object({
  action: z.literal("contour_interval_set"),
  name: z.string(),
  minorInterval: z.number().positive(),
  majorInterval: z.number().positive(),
});

/** `volume_to_elevation`: cut and fill between a surface and a flat elevation, in a boundary or the surface's extents. */
const SurfaceVolumeToElevationArgsSchema = z.object({
  action: z.literal("volume_to_elevation"),
  name: z.string().min(1),
  elevation: z.number(),
  boundary: z.array(Point2DSchema).min(3).optional(),
});

/** `definition_get`: what a surface is built from (its Definition tab), in order. */
const SurfaceDefinitionGetArgsSchema = z.object({
  action: z.literal("definition_get"),
  name: z.string().min(1),
});

const SurfaceStatisticsGetArgsSchema = z.object({
  action: z.literal("statistics_get"),
  name: z.string(),
});

const SurfaceSampleElevationsArgsSchema = z.object({
  action: z.literal("sample_elevations"),
  name: z.string(),
  method: z.enum(["grid", "points", "transect"]),
  gridSpacing: z.number().positive().optional(),
  points: z.array(Point2DSchema).optional(),
  startPoint: Point2DSchema.optional(),
  endPoint: Point2DSchema.optional(),
  numSamples: z.number().int().min(2).optional(),
  boundary: z.array(Point2DSchema).optional(),
});

const SurfaceCreateFromDemArgsSchema = z.object({
  action: z.literal("create_from_dem"),
  filePath: z.string(),
  name: z.string(),
  style: z.string().optional(),
  layer: z.string().optional(),
  description: z.string().optional(),
  /** The DEM file's own coordinate system code (e.g. LL83); Civil 3D transforms the grid into the drawing's system. */
  coordinateSystem: z.string().optional()
    .describe("The DEM file's own coordinate system code (e.g. LL83 for a latitude/longitude grid). Civil 3D transforms the grid into the drawing's coordinate system, which must be set. Leave out to import the grid as it is."),
});

const SurfaceComparisonWorkflowArgsSchema = z.object({
  action: z.literal("comparison_workflow"),
  baseSurface: z.string(),
  comparisonSurface: z.string(),
});

const SurfaceDrainageWorkflowArgsSchema = z.object({
  action: z.literal("drainage_workflow"),
  name: z.string(),
  x: z.number(),
  y: z.number(),
  stepDistance: z.number().positive().optional(),
  maxSteps: z.number().int().positive().optional(),
  drainageArea: z.number().positive(),
  runoffCoefficient: z.number().min(0).max(1),
  rainfallIntensity: z.number().positive(),
  areaUnits: z.enum(["acres", "hectares"]),
  intensityUnits: z.enum(["in_per_hr", "mm_per_hr"]),
});

/**
 * The surface domain's actions and exposures, listed in toolManifest.ts. The first exposure is the canonical
 * `civil3d_surface` tool (shown by default); the others are aliases, exposed only with
 * CIVIL3D_ENABLE_TOOL_ALIASES=true but always callable over HTTP and from civil3d_orchestrate.
 */
export const SURFACE_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "surface",
  // Action -> plugin method. Read-only: list (listSurfaces), get (getSurface), get_elevation (getSurfaceElevation),
  // get_elevation_along (getSurfaceElevationsAlong), get_statistics (getSurfaceStatistics), statistics_get
  // (getSurfaceStatisticsDetailed), compute_volume / volume_calculate / volume_report / volume_by_region
  // (computeSurfaceVolume / calculateSurfaceVolume / getSurfaceVolumeReport / calculateSurfaceVolumeByRegion),
  // analyze_slope / analyze_elevation / analyze_directions (analyzeSurface*), sample_elevations
  // (sampleSurfaceElevations), comparison_workflow and drainage_workflow (several calls, below). Writes needing
  // approval: create (createSurface), delete (deleteSurface), add_points / add_breakline / add_boundary
  // (addSurfacePoints / addSurfaceBreakline / addSurfaceBoundary), extract_contours (extractSurfaceContours),
  // watershed_add (addSurfaceWatershed), contour_interval_set (setSurfaceContourInterval), create_from_dem
  // (createSurfaceFromDem, an import).
  actions: {
    list: {
      action: "list",
      inputSchema: SurfaceListArgsSchema,
      responseSchema: SurfaceListResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listSurfaces"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listSurfaces", {}),
      ),
    },
    get: {
      action: "get",
      inputSchema: SurfaceGetArgsSchema,
      responseSchema: SurfaceDetailResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurface"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurface", {
          name: args.name,
        }),
      ),
    },
    get_elevation: {
      action: "get_elevation",
      inputSchema: SurfaceGetElevationArgsSchema,
      responseSchema: SurfaceElevationResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceElevation"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceElevation", {
          name: args.name,
          x: args.x,
          y: args.y,
        }),
      ),
    },
    get_elevation_along: {
      action: "get_elevation_along",
      inputSchema: SurfaceGetElevationAlongArgsSchema,
      responseSchema: SurfaceElevationAlongResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceElevationsAlong"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceElevationsAlong", {
          name: args.name,
          points: args.points,
        }),
      ),
    },
    get_statistics: {
      action: "get_statistics",
      inputSchema: SurfaceGetStatisticsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceStatistics"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceStatistics", {
          name: args.name,
        }),
      ),
    },
    create: {
      action: "create",
      inputSchema: SurfaceCreateArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSurface"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSurface", {
          name: args.name,
          style: args.style,
          layer: args.layer,
          description: args.description,
        }),
      ),
    },
    delete: {
      action: "delete",
      inputSchema: SurfaceDeleteArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["delete"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deleteSurface"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deleteSurface", {
          name: args.name,
        }),
      ),
    },
    add_points: {
      action: "add_points",
      inputSchema: SurfaceAddPointsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addSurfacePoints"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addSurfacePoints", {
          name: args.name,
          points: args.points,
          description: args.description,
        }),
      ),
    },
    add_breakline: {
      action: "add_breakline",
      inputSchema: SurfaceAddBreaklineArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addSurfaceBreakline"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addSurfaceBreakline", {
          name: args.name,
          breaklineType: args.breaklineType,
          points: args.points,
          description: args.description,
        }),
      ),
    },
    add_boundary: {
      action: "add_boundary",
      inputSchema: SurfaceAddBoundaryArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addSurfaceBoundary"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addSurfaceBoundary", {
          name: args.name,
          boundaryType: args.boundaryType,
          points: args.points,
        }),
      ),
    },
    extract_contours: {
      action: "extract_contours",
      inputSchema: SurfaceExtractContoursArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["create", "generate"],   // it adds polylines to the drawing, so it needs approval
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["extractSurfaceContours"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("extractSurfaceContours", {
          name: args.name,
          minorInterval: args.minorInterval,
          majorInterval: args.majorInterval,
        }),
      ),
    },
    // compute_volume, volume_calculate and volume_report all measure through a temporary TIN volume surface in the
    // plugin (a read, nothing is left in the drawing); volume_calculate's `method` must be tin_volume (the default):
    // the plugin refuses average_end_area and prismoidal with CIVIL3D.INVALID_INPUT.
    compute_volume: {
      action: "compute_volume",
      inputSchema: SurfaceComputeVolumeArgsSchema,
      responseSchema: SurfaceVolumeResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["computeSurfaceVolume"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("computeSurfaceVolume", {
          baseSurface: args.baseSurface,
          comparisonSurface: args.comparisonSurface,
        }),
      ),
    },
    volume_calculate: {
      action: "volume_calculate",
      inputSchema: SurfaceVolumeCalculateArgsSchema,
      responseSchema: SurfaceVolumeResultSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["calculateSurfaceVolume"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("calculateSurfaceVolume", {
          baseSurface: args.baseSurface,
          comparisonSurface: args.comparisonSurface,
          method: args.method ?? "tin_volume",
        }),
      ),
    },
    volume_report: {
      action: "volume_report",
      inputSchema: SurfaceVolumeReportArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceVolumeReport"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceVolumeReport", {
          baseSurface: args.baseSurface,
          comparisonSurface: args.comparisonSurface,
          format: args.format ?? "summary",
        }),
      ),
    },
    // Exact cut and fill inside a boundary polygon, from a temporary volume surface; the areas, and the volumes when Civil
    // 3D can't bound that surface, are a grid estimate, and the answer says so.
    volume_by_region: {
      action: "volume_by_region",
      inputSchema: SurfaceVolumeByRegionArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["calculateSurfaceVolumeByRegion"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("calculateSurfaceVolumeByRegion", {
          baseSurface: args.baseSurface,
          comparisonSurface: args.comparisonSurface,
          boundary: args.boundary,
        }),
      ),
    },
    // The analyze_* actions return the ranges stored on the surface's Analysis tab (set_analysis writes them); they fail
    // when none are stored.
    analyze_slope: {
      action: "analyze_slope",
      inputSchema: SurfaceAnalyzeSlopeArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["analyzeSurfaceSlope"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("analyzeSurfaceSlope", {
          name: args.name,
        }),
      ),
    },
    analyze_elevation: {
      action: "analyze_elevation",
      inputSchema: SurfaceAnalyzeElevationArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["analyzeSurfaceElevation"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("analyzeSurfaceElevation", {
          name: args.name,
        }),
      ),
    },
    analyze_directions: {
      action: "analyze_directions",
      inputSchema: SurfaceAnalyzeDirectionsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["analyzeSurfaceDirections"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("analyzeSurfaceDirections", {
          name: args.name,
        }),
      ),
    },
    watershed_add: {
      action: "watershed_add",
      inputSchema: SurfaceWatershedAddArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["addSurfaceWatershed"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("addSurfaceWatershed", {
          name: args.name,
          depthThreshold: args.depthThreshold ?? 0.1,
          mergeAdjacentWatersheds: args.mergeAdjacentWatersheds ?? false,
        }),
      ),
    },
    contour_interval_set: {
      action: "contour_interval_set",
      inputSchema: SurfaceContourIntervalSetArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setSurfaceContourInterval"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setSurfaceContourInterval", {
          name: args.name,
          minorInterval: args.minorInterval,
          majorInterval: args.majorInterval,
        }),
      ),
    },
    // Read-only: getSurfaceVolumeToElevation (Surface.GetBoundedVolumes with a datum; no temporary surface).
    volume_to_elevation: {
      action: "volume_to_elevation",
      inputSchema: SurfaceVolumeToElevationArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceVolumeToElevation"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceVolumeToElevation", {
          name: args.name,
          elevation: args.elevation,
          boundary: args.boundary,
        }),
      ),
    },
    // Read-only: getSurfaceDefinition (the TIN's operations: point groups, breaklines, boundaries, files, edits).
    definition_get: {
      action: "definition_get",
      inputSchema: SurfaceDefinitionGetArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceDefinition"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceDefinition", { name: args.name }),
      ),
    },
    statistics_get: {
      action: "statistics_get",
      inputSchema: SurfaceStatisticsGetArgsSchema,
      responseSchema: SurfaceStatisticsResultSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceStatisticsDetailed"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceStatisticsDetailed", {
          name: args.name,
        }),
      ),
    },
    add_breaklines_from_objects: {
      action: "add_breaklines_from_objects",
      inputSchema: SurfaceBreaklinesFromObjectsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceAddBreaklinesFromObjects"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceAddBreaklinesFromObjects", { ...args }),
      ),
    },
    add_contours_from_objects: {
      action: "add_contours_from_objects",
      inputSchema: SurfaceContoursFromObjectsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceAddContoursFromObjects"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceAddContoursFromObjects", {
          name: args.name,
          handles: args.handles,
          midOrdinate: args.midOrdinate,
          maxDistance: args.maxDistance,
          weedingDistance: args.weedingDistance,
          weedingAngle: args.weedingAngle,
          includeZero: args.includeZero,
        }),
      ),
    },
    add_boundary_from_object: {
      action: "add_boundary_from_object",
      inputSchema: SurfaceBoundaryFromObjectArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceAddBoundaryFromObject"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceAddBoundaryFromObject", { ...args }),
      ),
    },
    // Civil 3D swaps only an edge object, and can't change a boundary: SurfaceEditCommands.cs finds the edge, and adds a
    // changed boundary again in the old one's place.
    swap_edges: {
      action: "swap_edges",
      inputSchema: SurfaceSwapEdgesArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceSwapEdges"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceSwapEdges", { name: args.name, points: args.points }),
      ),
    },
    check_edge_swaps: {
      action: "check_edge_swaps",
      inputSchema: SurfaceCheckEdgeSwapsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["surfaceCheckEdgeSwaps"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceCheckEdgeSwaps", { name: args.name }),
      ),
    },
    edit_boundary: {
      action: "edit_boundary",
      inputSchema: SurfaceEditBoundaryArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceEditBoundary"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceEditBoundary", {
          name: args.name,
          boundary: args.boundaryName,
          boundaryType: args.boundaryType,
          position: args.position,
          newName: args.newName,
          handle: args.handle,
        }),
      ),
    },
    update_boundaries: {
      action: "update_boundaries",
      inputSchema: SurfaceUpdateBoundariesArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceUpdateBoundaries"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceUpdateBoundaries", { name: args.name }),
      ),
    },
    paste: {
      action: "paste",
      inputSchema: SurfacePasteArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfacePaste"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfacePaste", { name: args.name, pasteSurface: args.pasteSurface }),
      ),
    },
    build_options_get: {
      action: "build_options_get",
      inputSchema: SurfaceBuildOptionsGetArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurfaceBuildOptions"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getSurfaceBuildOptions", { name: args.name }),
      ),
    },
    build_options_set: {
      action: "build_options_set",
      inputSchema: SurfaceBuildOptionsSetArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setSurfaceBuildOptions"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setSurfaceBuildOptions", {
          name: args.name,
          maximumTriangleLength: args.maximumTriangleLength,
          maximumAngle: args.maximumAngle,
          minimumElevation: args.minimumElevation,
          maximumElevation: args.maximumElevation,
          crossingBreaklines: args.crossingBreaklines,
          turnOff: args.turnOff,
        }),
      ),
    },
    // A dryRun only lists the lines the shots make, so it needs no approval.
    breaklines_from_points: {
      action: "breaklines_from_points",
      inputSchema: SurfaceBreaklinesFromPointsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceBreaklinesFromPoints"],
      readOnlyWhen: (args) => args.dryRun === true,
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceBreaklinesFromPoints", {
          name: args.name,
          codes: args.codes,
          pointGroup: args.pointGroup,
          maxGap: args.maxGap,
          beginWord: args.beginWord,
          endWord: args.endWord,
          dryRun: args.dryRun ?? false,
        }),
      ),
    },
    set_analysis: {
      action: "set_analysis",
      inputSchema: SurfaceSetAnalysisArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["surfaceSetAnalysis"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceSetAnalysis", { ...args }),
      ),
    },
    deviation_check: {
      action: "deviation_check",
      inputSchema: SurfaceDeviationCheckArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["surfaceDeviationCheck"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("surfaceDeviationCheck", {
          designSurface: args.designSurface,
          builtSurface: args.builtSurface,
          pointGroup: args.pointGroup,
          points: args.points,
          pointsFile: args.pointsFile,
          pointsFormat: args.pointsFormat,
          gridSpacing: args.gridSpacing,
          inset: args.inset,
          boundary: args.boundary,
          tolerance: args.tolerance,
          tolerances: args.tolerances,
          worstCount: args.worstCount,
        }),
      ),
    },
    sample_elevations: {
      action: "sample_elevations",
      inputSchema: SurfaceSampleElevationsArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["sampleSurfaceElevations"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("sampleSurfaceElevations", {
          name: args.name,
          method: args.method,
          gridSpacing: args.gridSpacing,
          points: args.points,
          startPoint: args.startPoint,
          endPoint: args.endPoint,
          numSamples: args.numSamples,
          boundary: args.boundary,
        }),
      ),
    },
    // An import: approval-gated, and the plugin checks the path against the allowed import roots.
    create_from_dem: {
      action: "create_from_dem",
      inputSchema: SurfaceCreateFromDemArgsSchema,
      responseSchema: GenericSurfaceResponseSchema,
      capabilities: ["create", "import"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createSurfaceFromDem"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createSurfaceFromDem", {
          filePath: args.filePath,
          name: args.name,
          style: args.style,
          layer: args.layer,
          description: args.description,
          coordinateSystem: args.coordinateSystem,
        }),
      ),
    },
    // Two getSurface calls and one volume, then the differences (mean/min/max elevation, areas, counts) computed here.
    // netVolumeDirection is "fill" when the net volume from the plugin is positive, "cut" when negative.
    comparison_workflow: {
      action: "comparison_workflow",
      inputSchema: SurfaceComparisonWorkflowArgsSchema,
      responseSchema: SurfaceComparisonWorkflowResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurface", "computeSurfaceVolume"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const baseSurface = SurfaceDetailResponseSchema.parse(
          await appClient.sendCommand("getSurface", {
            name: args.baseSurface,
          }),
        );

        const comparisonSurface = SurfaceDetailResponseSchema.parse(
          await appClient.sendCommand("getSurface", {
            name: args.comparisonSurface,
          }),
        );

        const volumeAnalysis = SurfaceVolumeResponseSchema.parse(
          await appClient.sendCommand("computeSurfaceVolume", {
            baseSurface: args.baseSurface,
            comparisonSurface: args.comparisonSurface,
          }),
        );

        const netVolumeDirection = volumeAnalysis.netVolume > 0
          ? "fill"
          : volumeAnalysis.netVolume < 0
            ? "cut"
            : "balanced";

        return {
          baseSurface,
          comparisonSurface,
          volumeAnalysis,
          summary: {
            baseSurfaceName: baseSurface.name,
            comparisonSurfaceName: comparisonSurface.name,
            elevationDeltaMean: comparisonSurface.statistics.meanElevation - baseSurface.statistics.meanElevation,
            elevationDeltaMin: comparisonSurface.statistics.minimumElevation - baseSurface.statistics.minimumElevation,
            elevationDeltaMax: comparisonSurface.statistics.maximumElevation - baseSurface.statistics.maximumElevation,
            area2dDelta: differenceOrNull(comparisonSurface.statistics.area2d, baseSurface.statistics.area2d),
            area3dDelta: differenceOrNull(comparisonSurface.statistics.area3d, baseSurface.statistics.area3d),
            pointCountDelta: differenceOrNull(comparisonSurface.statistics.numberOfPoints, baseSurface.statistics.numberOfPoints),
            triangleCountDelta: differenceOrNull(comparisonSurface.statistics.numberOfTriangles, baseSurface.statistics.numberOfTriangles),
            netVolumeDirection,
          },
        };
      }),
    },
    // Traces the flow path downhill from (x, y), samples the surface along it, and estimates peak runoff with the
    // Rational Method from the given area, C and intensity. The runoff doesn't use the traced path; it is reported next
    // to it.
    drainage_workflow: {
      action: "drainage_workflow",
      inputSchema: SurfaceDrainageWorkflowArgsSchema,
      responseSchema: SurfaceDrainageWorkflowResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getSurface", "traceHydrologyFlowPath", "getSurfaceElevationsAlong", "estimateHydrologyRunoff"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const surface = SurfaceDetailResponseSchema.parse(
          await appClient.sendCommand("getSurface", {
            name: args.name,
          }),
        );

        const flowPath = HydrologyFlowPathResponseSchema.parse(
          await appClient.sendCommand("traceHydrologyFlowPath", {
            surfaceName: args.name,
            x: args.x,
            y: args.y,
            stepDistance: args.stepDistance,
            maxSteps: args.maxSteps,
          }),
        );

        const sampledElevations = SurfaceElevationAlongResponseSchema.parse(
          await appClient.sendCommand("getSurfaceElevationsAlong", {
            name: args.name,
            points: flowPath.points.map((point) => ({
              x: point.x,
              y: point.y,
            })),
          }),
        );

        const runoffEstimate = HydrologyRunoffResponseSchema.parse(
          await appClient.sendCommand("estimateHydrologyRunoff", {
            drainageArea: args.drainageArea,
            runoffCoefficient: args.runoffCoefficient,
            rainfallIntensity: args.rainfallIntensity,
            areaUnits: args.areaUnits,
            intensityUnits: args.intensityUnits,
          }),
        );

        // Samples off the surface come back with elevation null (never 0); only those on it count.
        const elevations = sampledElevations.samples
          .map((sample) => sample.elevation)
          .filter((elevation): elevation is number => elevation !== null);
        // Math.min/max of nothing is +-Infinity, which would come back as an elevation; refuse instead.
        if (elevations.length === 0) {
          throw Object.assign(new Error(
            `No elevations could be sampled on surface '${args.name}' along the flow path from (${args.x}, ${args.y}). ` +
            "Check that the start point lies inside the surface, then try again.",
          ), { code: "CIVIL3D.INVALID_INPUT" });
        }
        const startElevation = elevations[0];
        const endElevation = elevations[elevations.length - 1];

        return {
          surface,
          flowPath,
          elevationProfile: {
            surfaceName: sampledElevations.surfaceName,
            sampleCount: sampledElevations.samples.length,
            startElevation,
            endElevation,
            minimumElevation: Math.min(...elevations),
            maximumElevation: Math.max(...elevations),
            totalDrop: startElevation - endElevation,
            units: sampledElevations.units,
            samples: sampledElevations.samples,
          },
          runoffEstimate,
        };
      }),
    },
  },
  // exposures[0] is the canonical tool; each alias fixes its action and passes the matching arguments through.
  exposures: [
    {
      toolName: "civil3d_surface",
      displayName: "Civil 3D Surface",
      description: "Reads, analyzes, edits, and automates Civil 3D surface workflows through a single domain tool. get_elevation also gives the slope there (slope as a ratio, slopePercent) and downhillAzimuth (which way the ground falls, degrees clockwise from north). deviation_check is the as-built check: built minus design at points against a tolerance (pass/fail, mean, RMSE, the 95 % accuracy figures, worst samples), from a built surface (at points, or on a grid with gridSpacing over where both surfaces are), a COGO point group (only read), a survey text file (pointsFile, only read) or shots typed in. volume_to_elevation: the volume between a surface and a flat elevation, in a boundary or the whole surface: volumeAbove (surface above it; Civil 3D calls it fill) and volumeBelow (cut). definition_get: what a surface is built from (point groups, breaklines, boundaries, files, edits) in order. swap_edges swaps the triangle edges that points are on (each point on its edge; all or nothing). check_edge_swaps says which swaps in a surface no longer do anything, or flip another edge, since its points changed. edit_boundary changes a boundary's type, position, name or shape in place. add_boundary_from_object with link=true remembers the outline, and update_boundaries reads linked outlines again after they are edited. contour_interval_set changes the surface's style, so every surface with that style changes too (alsoChanged): tell the user. build_options_get and build_options_set read and change the build options (maximum triangle length, angle, elevation limits, crossing breaklines); a triangle length limit can open holes, so look at the area before and after; elevation limits don't reach points added with add_points. breaklines_from_points joins survey shots into breaklines by field code (EP1 with EP1); run it with dryRun=true first and show the user the lines; the points are only read.",
      inputShape: canonicalSurfaceInputShape,
      supportedActions: [
        "volume_to_elevation",
        "definition_get",
        "deviation_check",
        "add_breaklines_from_objects",
        "add_contours_from_objects",
        "add_boundary_from_object",
        "swap_edges",
        "check_edge_swaps",
        "edit_boundary",
        "update_boundaries",
        "paste",
        "set_analysis",
        "build_options_get",
        "build_options_set",
        "breaklines_from_points",
        "list",
        "get",
        "get_elevation",
        "get_elevation_along",
        "get_statistics",
        "create",
        "delete",
        "add_points",
        "add_breakline",
        "add_boundary",
        "extract_contours",
        "compute_volume",
        "volume_calculate",
        "volume_report",
        "volume_by_region",
        "analyze_slope",
        "analyze_elevation",
        "analyze_directions",
        "watershed_add",
        "contour_interval_set",
        "statistics_get",
        "sample_elevations",
        "create_from_dem",
        "comparison_workflow",
        "drainage_workflow",
      ],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_surface_edit",
      displayName: "Civil 3D Surface Edit",
      description: "Modifies Civil 3D surface data by adding points, breaklines, boundaries, extracting contours, and computing volumes.",
      inputShape: {
        action: z.enum(["add_points", "add_breakline", "add_boundary", "extract_contours", "compute_volume"]),
        name: z.string().optional(),
        points: z.array(Point2DOr3DSchema).optional(),
        description: z.string().optional(),
        breaklineType: BreaklineTypeSchema.optional().describe(BREAKLINE_TYPE_NOTE),
        boundaryType: z.enum(["show", "hide", "outer", "data_clip"]).optional(),
        minorInterval: z.number().optional(),
        majorInterval: z.number().optional(),
        baseSurface: z.string().optional(),
        comparisonSurface: z.string().optional(),
      },
      supportedActions: ["add_points", "add_breakline", "add_boundary", "extract_contours", "compute_volume"],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_surface_volume_calculate",
      displayName: "Civil 3D Surface Volume Calculate",
      description: "Calculate cut/fill volumes between two Civil 3D surfaces.",
      // Only the methods volume_calculate accepts (the canonical tool's wider enum also serves sample_elevations).
      inputShape: {
        baseSurface: z.string(),
        comparisonSurface: z.string(),
        method: z.enum(["tin_volume", "average_end_area", "prismoidal"]).optional().describe("Only tin_volume is computed (the exact difference of the two TIN surfaces); average_end_area and prismoidal are refused. Average end area along an alignment: civil3d_quantity_takeoff action=earthwork_by_sections."),
      },
      supportedActions: ["volume_calculate"],
      resolveAction: (rawArgs) => ({
        action: "volume_calculate",
        args: {
          action: "volume_calculate",
          baseSurface: rawArgs.baseSurface,
          comparisonSurface: rawArgs.comparisonSurface,
          method: rawArgs.method,
        },
      }),
    },
    {
      toolName: "civil3d_surface_volume_report",
      displayName: "Civil 3D Surface Volume Report",
      description: "Generate a formatted volume report comparing two Civil 3D surfaces.",
      inputShape: {
        baseSurface: z.string(),
        comparisonSurface: z.string(),
        format: z.enum(["summary", "detailed"]).optional(),
      },
      supportedActions: ["volume_report"],
      resolveAction: (rawArgs) => ({
        action: "volume_report",
        args: {
          action: "volume_report",
          baseSurface: rawArgs.baseSurface,
          comparisonSurface: rawArgs.comparisonSurface,
          format: rawArgs.format,
        },
      }),
    },
    {
      toolName: "civil3d_surface_volume_by_region",
      displayName: "Civil 3D Surface Volume By Region",
      description: "Calculate cut/fill volumes between two surfaces within a specific polygon region boundary.",
      inputShape: {
        baseSurface: z.string(),
        comparisonSurface: z.string(),
        boundary: z.array(Point2DSchema).min(3),
      },
      supportedActions: ["volume_by_region"],
      resolveAction: (rawArgs) => ({
        action: "volume_by_region",
        args: {
          action: "volume_by_region",
          baseSurface: rawArgs.baseSurface,
          comparisonSurface: rawArgs.comparisonSurface,
          boundary: rawArgs.boundary,
        },
      }),
    },
    {
      toolName: "civil3d_surface_analyze_slope",
      displayName: "Civil 3D Surface Analyze Slope",
      description: "Reads the slope bands stored on a Civil 3D surface's Analysis tab (civil3d_surface action=set_analysis writes them).",
      inputShape: {
        name: z.string(),
      },
      supportedActions: ["analyze_slope"],
      resolveAction: (rawArgs) => ({
        action: "analyze_slope",
        args: {
          action: "analyze_slope",
          name: rawArgs.name,
        },
      }),
    },
    {
      toolName: "civil3d_surface_analyze_elevation",
      displayName: "Civil 3D Surface Analyze Elevation",
      description: "Reads the elevation bands stored on a Civil 3D surface's Analysis tab (civil3d_surface action=set_analysis writes them).",
      inputShape: {
        name: z.string(),
      },
      supportedActions: ["analyze_elevation"],
      resolveAction: (rawArgs) => ({
        action: "analyze_elevation",
        args: {
          action: "analyze_elevation",
          name: rawArgs.name,
        },
      }),
    },
    {
      toolName: "civil3d_surface_analyze_directions",
      displayName: "Civil 3D Surface Analyze Directions",
      description: "Reads the direction (aspect) bands stored on a Civil 3D surface's Analysis tab.",
      inputShape: {
        name: z.string(),
      },
      supportedActions: ["analyze_directions"],
      resolveAction: (rawArgs) => ({
        action: "analyze_directions",
        args: {
          action: "analyze_directions",
          name: rawArgs.name,
        },
      }),
    },
    {
      toolName: "civil3d_surface_watershed_add",
      displayName: "Civil 3D Surface Watershed Add",
      description: "Adds watershed analysis results to a Civil 3D surface.",
      inputShape: {
        name: z.string(),
        depthThreshold: z.number().positive().optional(),
        mergeAdjacentWatersheds: z.boolean().optional(),
      },
      supportedActions: ["watershed_add"],
      resolveAction: (rawArgs) => ({
        action: "watershed_add",
        args: {
          action: "watershed_add",
          name: rawArgs.name,
          depthThreshold: rawArgs.depthThreshold,
          mergeAdjacentWatersheds: rawArgs.mergeAdjacentWatersheds,
        },
      }),
    },
    {
      toolName: "civil3d_surface_contour_interval_set",
      displayName: "Civil 3D Surface Contour Interval Set",
      description: "Set minor and major contour display intervals for a Civil 3D surface. The intervals belong to the surface's style, so every surface with that style changes too; the answer names the style and lists those surfaces (alsoChanged): tell the user.",
      inputShape: {
        name: z.string(),
        minorInterval: z.number().positive(),
        majorInterval: z.number().positive(),
      },
      supportedActions: ["contour_interval_set"],
      resolveAction: (rawArgs) => ({
        action: "contour_interval_set",
        args: {
          action: "contour_interval_set",
          name: rawArgs.name,
          minorInterval: rawArgs.minorInterval,
          majorInterval: rawArgs.majorInterval,
        },
      }),
    },
    {
      toolName: "civil3d_surface_statistics_get",
      displayName: "Civil 3D Surface Statistics Get",
      description: "Retrieve detailed statistics for a single Civil 3D surface.",
      inputShape: {
        name: z.string(),
      },
      supportedActions: ["statistics_get"],
      resolveAction: (rawArgs) => ({
        action: "statistics_get",
        args: {
          action: "statistics_get",
          name: rawArgs.name,
        },
      }),
    },
    {
      toolName: "civil3d_surface_sample_elevations",
      displayName: "Civil 3D Surface Sample Elevations",
      description: "Sample elevations on a Civil 3D surface using grid, point, or transect methods.",
      inputShape: {
        name: z.string(),
        method: z.enum(["grid", "points", "transect"]),
        gridSpacing: z.number().positive().optional(),
        points: z.array(Point2DSchema).optional(),
        startPoint: Point2DSchema.optional(),
        endPoint: Point2DSchema.optional(),
        numSamples: z.number().int().min(2).optional(),
        boundary: z.array(Point2DSchema).optional(),
      },
      supportedActions: ["sample_elevations"],
      resolveAction: (rawArgs) => ({
        action: "sample_elevations",
        args: {
          action: "sample_elevations",
          name: rawArgs.name,
          method: rawArgs.method,
          gridSpacing: rawArgs.gridSpacing,
          points: rawArgs.points,
          startPoint: rawArgs.startPoint,
          endPoint: rawArgs.endPoint,
          numSamples: rawArgs.numSamples,
          boundary: rawArgs.boundary,
        },
      }),
    },
    {
      toolName: "civil3d_surface_create_from_dem",
      displayName: "Civil 3D Surface Create From DEM",
      description: "Create a Civil 3D TIN surface by importing a DEM or raster terrain file. coordinateSystem is the file's own coordinate system code (e.g. LL83); Civil 3D transforms the grid into the drawing's coordinate system.",
      inputShape: {
        filePath: z.string(),
        name: z.string(),
        style: z.string().optional(),
        layer: z.string().optional(),
        description: z.string().optional(),
        coordinateSystem: z.string().optional(),
      },
      supportedActions: ["create_from_dem"],
      resolveAction: (rawArgs) => ({
        action: "create_from_dem",
        args: {
          action: "create_from_dem",
          filePath: rawArgs.filePath,
          name: rawArgs.name,
          style: rawArgs.style,
          layer: rawArgs.layer,
          description: rawArgs.description,
          coordinateSystem: rawArgs.coordinateSystem,
        },
      }),
    },
    {
      toolName: "civil3d_surface_comparison_workflow",
      displayName: "Civil 3D Surface Comparison Workflow",
      description: "Builds a structured surface comparison by fetching two surfaces and computing cut/fill differences.",
      inputShape: {
        baseSurface: z.string(),
        comparisonSurface: z.string(),
      },
      supportedActions: ["comparison_workflow"],
      resolveAction: (rawArgs) => ({
        action: "comparison_workflow",
        args: {
          action: "comparison_workflow",
          baseSurface: rawArgs.baseSurface,
          comparisonSurface: rawArgs.comparisonSurface,
        },
      }),
    },
    {
      toolName: "civil3d_surface_drainage_workflow",
      displayName: "Civil 3D Surface Drainage Workflow",
      description: "Runs a surface drainage workflow by tracing a flow path, sampling elevations, and estimating runoff.",
      inputShape: {
        surfaceName: z.string(),
        x: z.number(),
        y: z.number(),
        stepDistance: z.number().positive().optional(),
        maxSteps: z.number().int().positive().optional(),
        drainageArea: z.number().positive(),
        runoffCoefficient: z.number().min(0).max(1),
        rainfallIntensity: z.number().positive(),
        areaUnits: z.enum(["acres", "hectares"]),
        intensityUnits: z.enum(["in_per_hr", "mm_per_hr"]),
      },
      supportedActions: ["drainage_workflow"],
      resolveAction: (rawArgs) => ({
        action: "drainage_workflow",
        args: {
          action: "drainage_workflow",
          name: rawArgs.surfaceName,
          x: rawArgs.x,
          y: rawArgs.y,
          stepDistance: rawArgs.stepDistance,
          maxSteps: rawArgs.maxSteps,
          drainageArea: rawArgs.drainageArea,
          runoffCoefficient: rawArgs.runoffCoefficient,
          rainfallIntensity: rawArgs.rainfallIntensity,
          areaUnits: rawArgs.areaUnits,
          intensityUnits: rawArgs.intensityUnits,
        },
      }),
    },
  ],
};
