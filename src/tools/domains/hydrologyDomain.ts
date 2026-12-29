/**
 * The hydrology domain: `civil3d_hydrology` and its aliases `civil3d_catchment`, `civil3d_time_of_concentration`,
 * `civil3d_stm` and the three `civil3d_hydrology_*_workflow` tools. Every action is one plugin call, so there is no
 * logic here beyond the argument schemas; the work is in the plugin:
 *   - HydrologyCommands.cs: flow path, low point, Rational runoff, watershed and catchment area by sampling the
 *     surface, and the runoff workflows (which call DetentionCommands and PipeHydraulicsCommands);
 *   - CatchmentCommands.cs: Civil 3D catchment objects and groups;
 *   - TimeOfConcentrationCommands.cs: Tc and SCS hydrographs, pure formulas that need no drawing;
 *   - StmCommands.cs: Storm and Sanitary Analysis export/import, which open Civil 3D's own dialogs.
 * The surface-sampling results are approximations; their response schemas below are checked on every answer.
 *
 * Approval (approvalPolicy.ts): almost everything is a read. set_catchment_properties and copy_catchment_to_group
 * change the drawing, export_stm (export), import_stm (import) and open_storm_sanitary_analysis (edit: the dialog can
 * resize pipes) open Civil 3D's dialogs; those five need an approvalToken. The three workflows only calculate and
 * need none.
 */
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const AreaUnitsSchema = z.enum(["acres", "hectares"]);
const IntensityUnitsSchema = z.enum(["in_per_hr", "mm_per_hr"]);
const DetentionMethodSchema = z.enum(["modified_rational", "triangular_hydrograph"]);
// The stage-storage step (DetentionCommands) works out orifice and weir outlets only; a riser was computed as an orifice.
const OutletTypeSchema = z.enum(["orifice", "weir"]);
/** The stage-storage step reads outletDiameter in inches and gives discharge only in a drawing in feet. */
const OUTLET_DIAMETER_NOTE = "runoff_detention_workflow: orifice diameter in INCHES (e.g. 12), whatever the drawing's units; discharge is only worked out in a drawing in feet";

/** For actions whose answer isn't checked field by field: any object passes. */
const GenericHydrologyResponseSchema = z.object({}).passthrough();

const HydrologyCapabilitiesResponseSchema = z.object({
  domain: z.literal("hydrology"),
  operations: z.array(z.object({
    name: z.string(),
    status: z.enum(["implemented", "planned"]),
    description: z.string(),
  })),
  notes: z.array(z.string()),
});

const HydrologyFlowPathResponseSchema = z.object({
  surfaceName: z.string(),
  status: z.enum(["complete", "stopped_flat", "stopped_local_minimum", "max_steps_reached"]),
  stepDistance: z.number(),
  stepCount: z.number(),
  totalDistance: z.number(),
  dropElevation: z.number(),
  startPoint: z.object({
    x: z.number(),
    y: z.number(),
    elevation: z.number(),
  }),
  endPoint: z.object({
    x: z.number(),
    y: z.number(),
    elevation: z.number(),
  }),
  points: z.array(z.object({
    x: z.number(),
    y: z.number(),
    elevation: z.number(),
  })),
  units: z.object({
    horizontal: z.string(),
    vertical: z.string(),
  }),
});

const HydrologyLowPointResponseSchema = z.object({
  surfaceName: z.string(),
  sampleSpacing: z.number(),
  sampledPointCount: z.number(),
  lowPoint: z.object({
    x: z.number(),
    y: z.number(),
    elevation: z.number(),
  }),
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
  areaUnits: AreaUnitsSchema,
  intensityUnits: IntensityUnitsSchema,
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

const HydrologyWatershedResponseSchema = z.object({
  surfaceName: z.string(),
  outletPoint: z.object({
    x: z.number(),
    y: z.number(),
    elevation: z.number(),
  }),
  gridSpacing: z.number(),
  searchRadius: z.number(),
  contributingPointCount: z.number(),
  boundaryPoints: z.array(z.object({
    x: z.number(),
    y: z.number(),
    elevation: z.number(),
  })),
  approximateArea: z.number(),
  /** Set when the watershed runs past the search square, so the area is too small. */
  note: z.string().nullish(),
  units: z.object({
    horizontal: z.string(),
    vertical: z.string(),
    area: z.string(),
  }),
});

const HydrologyCatchmentAreaResponseSchema = z.object({
  surfaceName: z.string(),
  outletPoint: z.object({
    x: z.number(),
    y: z.number(),
    elevation: z.number(),
  }),
  sampleSpacing: z.number(),
  maxDistance: z.number(),
  contributingCellCount: z.number(),
  catchmentArea: z.number(),
  /** Set when the catchment runs past maxDistance, so the area is too small. */
  note: z.string().nullish(),
  elevationStatistics: z.object({
    minimum: z.number(),
    maximum: z.number(),
    average: z.number(),
    relief: z.number(),
  }),
  units: z.object({
    horizontal: z.string(),
    vertical: z.string(),
    area: z.string(),
  }),
});

/**
 * Every argument any `civil3d_hydrology` action takes, all optional except `action`: the single input schema MCP
 * clients see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalHydrologyInputShape = {
  action: z.enum([
    "list_capabilities",
    "trace_flow_path",
    "find_low_point",
    "estimate_runoff",
    "delineate_watershed",
    "calculate_catchment_area",
    "list_catchment_groups",
    "get_catchment_group",
    "list_catchments",
    "get_catchment_properties",
    "set_catchment_properties",
    "copy_catchment_to_group",
    "get_catchment_flow_path",
    "get_catchment_boundary",
    "list_tc_methods",
    "calculate_tc",
    "generate_hydrograph",
    "list_ssa_capabilities",
    "export_stm",
    "import_stm",
    "open_storm_sanitary_analysis",
    "watershed_runoff_workflow",
    "runoff_detention_workflow",
    "runoff_pipe_workflow",
  ]),
  surfaceName: z.string().optional(),
  x: z.number().optional(),
  y: z.number().optional(),
  outletX: z.number().optional(),
  outletY: z.number().optional(),
  stepDistance: z.number().optional(),
  maxSteps: z.number().int().optional(),
  sampleSpacing: z.number().optional(),
  gridSpacing: z.number().optional(),
  searchRadius: z.number().optional(),
  maxDistance: z.number().optional(),
  drainageArea: z.number().optional(),
  runoffCoefficient: z.number().optional(),
  rainfallIntensity: z.number().optional(),
  areaUnits: AreaUnitsSchema.optional(),
  intensityUnits: IntensityUnitsSchema.optional(),
  groupName: z.string().optional(),
  catchmentName: z.string().optional(),
  targetGroupName: z.string().optional(),
  manningsCoefficient: z.number().optional(),
  curveNumber: z.number().optional(),
  description: z.string().optional(),
  newName: z.string().optional(),
  method: z.string().optional(),
  flowLength_ft: z.number().optional(),
  elevationDifference_ft: z.number().optional(),
  manningsN: z.number().optional(),
  rainfall2yr24hr_in: z.number().optional(),
  slope_ftPerFt: z.number().optional(),
  slope_percent: z.number().optional(),
  surfaceType: z.enum(["paved", "unpaved"]).optional(),
  hydraulicRadius_ft: z.number().optional(),
  drainageArea_mi2: z.number().optional(),
  runoffDepth_in: z.number().optional(),
  timeOfConcentration_hr: z.number().optional(),
  stormDuration_hr: z.number().optional(),
  filePath: z.string().optional(),
  overwrite: z.boolean().optional(),
  findLowPointSampleSpacing: z.number().optional(),
  catchmentSampleSpacing: z.number().optional(),
  runoffAreaUnits: AreaUnitsSchema.optional(),
  allowableOutflow: z.number().optional().describe("In the drawing's flow units: cfs in a drawing in feet, m³/s in a metric one"),
  stormDuration: z.number().optional(),
  detentionMethod: DetentionMethodSchema.optional(),
  sideSlope: z.number().optional(),
  bottomWidth: z.number().optional(),
  freeboardDepth: z.number().optional(),
  basinSurfaceName: z.string().optional(),
  bottomElevation: z.number().optional(),
  topElevation: z.number().optional(),
  elevationIncrement: z.number().optional(),
  outletType: OutletTypeSchema.optional(),
  outletDiameter: z.number().optional().describe(OUTLET_DIAMETER_NOTE),
  weirLength: z.number().optional(),
  dischargeCoefficient: z.number().optional(),
  networkName: z.string().optional(),
  designFlowMultiplier: z.number().optional(),
  tailwaterElevation: z.number().optional(),
  minCoverDepth: z.number().optional(),
  minVelocity: z.number().optional(),
  maxVelocity: z.number().optional(),
  minSlope: z.number().optional(),
};

const HydrologyListCapabilitiesArgsSchema = z.object({
  action: z.literal("list_capabilities"),
});

const HydrologyTraceFlowPathArgsSchema = z.object({
  action: z.literal("trace_flow_path"),
  surfaceName: z.string(),
  x: z.number(),
  y: z.number(),
  stepDistance: z.number().positive().optional(),
  maxSteps: z.number().int().positive().optional(),
});

const HydrologyFindLowPointArgsSchema = z.object({
  action: z.literal("find_low_point"),
  surfaceName: z.string(),
  sampleSpacing: z.number().positive().optional(),
});

const HydrologyEstimateRunoffArgsSchema = z.object({
  action: z.literal("estimate_runoff"),
  drainageArea: z.number().positive(),
  runoffCoefficient: z.number().min(0).max(1),
  rainfallIntensity: z.number().positive(),
  areaUnits: AreaUnitsSchema,
  intensityUnits: IntensityUnitsSchema,
});

const HydrologyDelineateWatershedArgsSchema = z.object({
  action: z.literal("delineate_watershed"),
  surfaceName: z.string(),
  outletX: z.number(),
  outletY: z.number(),
  gridSpacing: z.number().positive().optional(),
  searchRadius: z.number().positive().optional(),
});

const HydrologyCalculateCatchmentAreaArgsSchema = z.object({
  action: z.literal("calculate_catchment_area"),
  surfaceName: z.string(),
  outletX: z.number(),
  outletY: z.number(),
  sampleSpacing: z.number().positive().optional(),
  maxDistance: z.number().positive().optional(),
});

const ListCatchmentGroupsArgsSchema = z.object({
  action: z.literal("list_catchment_groups"),
});

const GetCatchmentGroupArgsSchema = z.object({
  action: z.literal("get_catchment_group"),
  groupName: z.string(),
});

const ListCatchmentsArgsSchema = z.object({
  action: z.literal("list_catchments"),
});

const GetCatchmentPropertiesArgsSchema = z.object({
  action: z.literal("get_catchment_properties"),
  catchmentName: z.string(),
  groupName: z.string().optional().describe("The catchment's group, when the same name is used in more than one group"),
});

// The curve number lives in the runoff method's data (SCSRunoffData etc.); checked live 2026-12-11.
const CATCHMENT_CURVE_NUMBER_NOTE = "set_catchment_properties: the curve number of the catchment's runoff method (SCS, SBUH, or SWMM with SCS curve-number infiltration), read back after setting. A catchment with another runoff method (rational, time of concentration) has none, and it is refused: its runoff method is not changed.";

const SetCatchmentPropertiesArgsSchema = z.object({
  action: z.literal("set_catchment_properties"),
  catchmentName: z.string(),
  groupName: z.string().optional().describe("The catchment's group, when the same name is used in more than one group"),
  runoffCoefficient: z.number().min(0).max(1).optional(),
  manningsCoefficient: z.number().positive().optional(),
  curveNumber: z.number().min(0).max(100).optional().describe(CATCHMENT_CURVE_NUMBER_NOTE),
  description: z.string().optional(),
  newName: z.string().optional(),
});

const CopyCatchmentToGroupArgsSchema = z.object({
  action: z.literal("copy_catchment_to_group"),
  catchmentName: z.string(),
  groupName: z.string().optional().describe("The catchment's group, when the same name is used in more than one group"),
  targetGroupName: z.string(),
});

const GetCatchmentFlowPathArgsSchema = z.object({
  action: z.literal("get_catchment_flow_path"),
  catchmentName: z.string(),
  groupName: z.string().optional().describe("The catchment's group, when the same name is used in more than one group"),
});

const GetCatchmentBoundaryArgsSchema = z.object({
  action: z.literal("get_catchment_boundary"),
  catchmentName: z.string(),
  groupName: z.string().optional().describe("The catchment's group, when the same name is used in more than one group"),
});

const ListTcMethodsArgsSchema = z.object({
  action: z.literal("list_tc_methods"),
});

const CalculateTcArgsSchema = z.object({
  action: z.literal("calculate_tc"),
  method: z.string(),
  flowLength_ft: z.number().positive().optional(),
  elevationDifference_ft: z.number().positive().optional(),
  manningsN: z.number().positive().optional(),
  rainfall2yr24hr_in: z.number().positive().optional(),
  slope_ftPerFt: z.number().positive().optional(),
  slope_percent: z.number().positive().optional(),
  surfaceType: z.enum(["paved", "unpaved"]).optional(),
  hydraulicRadius_ft: z.number().positive().optional(),
  runoffCoefficient: z.number().min(0).max(1).optional(),
  curveNumber: z.number().min(1).max(100).optional(),
});

const GenerateHydrographArgsSchema = z.object({
  action: z.literal("generate_hydrograph"),
  drainageArea_mi2: z.number().positive(),
  runoffDepth_in: z.number().positive(),
  timeOfConcentration_hr: z.number().positive(),
  method: z.string().optional(),
  stormDuration_hr: z.number().positive().optional(),
});

const ListSsaCapabilitiesArgsSchema = z.object({
  action: z.literal("list_ssa_capabilities"),
});

const ExportStmArgsSchema = z.object({
  action: z.literal("export_stm"),
});

const ImportStmArgsSchema = z.object({
  action: z.literal("import_stm"),
});

/**
 * The analysis dialog (AnalyzeGravityNetwork) works on the drawing's gravity networks and takes no file, so a
 * `filePath` is refused rather than silently ignored.
 */
const OpenStormSanitaryAnalysisArgsSchema = z.object({
  action: z.literal("open_storm_sanitary_analysis"),
  filePath: z.string().optional(),
}).refine((value) => value.filePath === undefined, {
  message: "open_storm_sanitary_analysis takes no file: the analysis dialog works on the drawing's gravity networks. " +
    "Leave out filePath (to bring in an .stm file, use import_stm).",
  path: ["filePath"],
});

const WatershedRunoffWorkflowArgsSchema = z.object({
  action: z.literal("watershed_runoff_workflow"),
  surfaceName: z.string(),
  outletX: z.number().optional(),
  outletY: z.number().optional(),
  findLowPointSampleSpacing: z.number().positive().optional(),
  gridSpacing: z.number().positive().optional(),
  searchRadius: z.number().positive().optional(),
  catchmentSampleSpacing: z.number().positive().optional(),
  maxDistance: z.number().positive().optional(),
  runoffCoefficient: z.number().min(0).max(1),
  rainfallIntensity: z.number().positive(),
  intensityUnits: IntensityUnitsSchema,
  runoffAreaUnits: AreaUnitsSchema.optional(),
}).superRefine((value, ctx) => {
  const hasOutletX = value.outletX != null;
  const hasOutletY = value.outletY != null;
  if (hasOutletX !== hasOutletY) {
    ctx.addIssue({
      code: z.ZodIssueCode.custom,
      message: "Provide both outletX and outletY, or omit both to auto-detect the low point.",
      path: hasOutletX ? ["outletY"] : ["outletX"],
    });
  }
});

const RunoffDetentionWorkflowArgsSchema = z.object({
  action: z.literal("runoff_detention_workflow"),
  drainageArea: z.number().positive(),
  areaUnits: AreaUnitsSchema,
  runoffCoefficient: z.number().min(0).max(1),
  rainfallIntensity: z.number().positive(),
  intensityUnits: IntensityUnitsSchema,
  allowableOutflow: z.number().positive(),
  stormDuration: z.number().positive().optional(),
  detentionMethod: DetentionMethodSchema.optional(),
  sideSlope: z.number().positive().optional(),
  bottomWidth: z.number().nonnegative().optional(),
  freeboardDepth: z.number().nonnegative().optional(),
  basinSurfaceName: z.string().optional(),
  bottomElevation: z.number().optional(),
  topElevation: z.number().optional(),
  elevationIncrement: z.number().positive().optional(),
  outletType: OutletTypeSchema.optional(),
  outletDiameter: z.number().positive().optional().describe(OUTLET_DIAMETER_NOTE),
  weirLength: z.number().positive().optional(),
  dischargeCoefficient: z.number().positive().optional(),
}).superRefine((value, ctx) => {
  const stageFieldsProvided = [value.basinSurfaceName, value.bottomElevation, value.topElevation]
    .filter((field) => field != null)
    .length;
  if (stageFieldsProvided > 0 && stageFieldsProvided < 3) {
    ctx.addIssue({
      code: z.ZodIssueCode.custom,
      message: "Provide basinSurfaceName, bottomElevation, and topElevation together to generate stage-storage output.",
      path: ["basinSurfaceName"],
    });
  }
});

const RunoffPipeWorkflowArgsSchema = z.object({
  action: z.literal("runoff_pipe_workflow"),
  networkName: z.string(),
  drainageArea: z.number().positive(),
  areaUnits: AreaUnitsSchema,
  runoffCoefficient: z.number().min(0).max(1),
  rainfallIntensity: z.number().positive(),
  intensityUnits: IntensityUnitsSchema,
  designFlowMultiplier: z.number().positive().optional(),
  tailwaterElevation: z.number().optional(),
  manningsN: z.number().positive().optional(),
  minCoverDepth: z.number().nonnegative().optional(),
  minVelocity: z.number().nonnegative().optional(),
  maxVelocity: z.number().positive().optional(),
  minSlope: z.number().nonnegative().optional(),
});

/**
 * The hydrology domain's actions and exposures, listed in toolManifest.ts. exposures[0] is the canonical
 * `civil3d_hydrology` tool; the others are aliases (exposed with CIVIL3D_ENABLE_TOOL_ALIASES=true).
 */
export const HYDROLOGY_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "hydrology",
  actions: {
    // Surface analysis and Rational runoff (HydrologyCommands.cs), all reads: list_capabilities ->
    // listHydrologyCapabilities, trace_flow_path -> traceHydrologyFlowPath, find_low_point -> findHydrologyLowPoint,
    // estimate_runoff -> estimateHydrologyRunoff, delineate_watershed -> delineateWatershed,
    // calculate_catchment_area -> calculateCatchmentArea.
    list_capabilities: {
      action: "list_capabilities",
      inputSchema: HydrologyListCapabilitiesArgsSchema,
      responseSchema: HydrologyCapabilitiesResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listHydrologyCapabilities"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listHydrologyCapabilities", {}),
      ),
    },
    trace_flow_path: {
      action: "trace_flow_path",
      inputSchema: HydrologyTraceFlowPathArgsSchema,
      responseSchema: HydrologyFlowPathResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["traceHydrologyFlowPath"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("traceHydrologyFlowPath", {
          surfaceName: args.surfaceName,
          x: args.x,
          y: args.y,
          stepDistance: args.stepDistance,
          maxSteps: args.maxSteps,
        }),
      ),
    },
    find_low_point: {
      action: "find_low_point",
      inputSchema: HydrologyFindLowPointArgsSchema,
      responseSchema: HydrologyLowPointResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["findHydrologyLowPoint"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("findHydrologyLowPoint", {
          surfaceName: args.surfaceName,
          sampleSpacing: args.sampleSpacing,
        }),
      ),
    },
    estimate_runoff: {
      action: "estimate_runoff",
      inputSchema: HydrologyEstimateRunoffArgsSchema,
      responseSchema: HydrologyRunoffResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["estimateHydrologyRunoff"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("estimateHydrologyRunoff", {
          drainageArea: args.drainageArea,
          runoffCoefficient: args.runoffCoefficient,
          rainfallIntensity: args.rainfallIntensity,
          areaUnits: args.areaUnits,
          intensityUnits: args.intensityUnits,
        }),
      ),
    },
    delineate_watershed: {
      action: "delineate_watershed",
      inputSchema: HydrologyDelineateWatershedArgsSchema,
      responseSchema: HydrologyWatershedResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["delineateWatershed"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("delineateWatershed", {
          surfaceName: args.surfaceName,
          outletX: args.outletX,
          outletY: args.outletY,
          gridSpacing: args.gridSpacing,
          searchRadius: args.searchRadius,
        }),
      ),
    },
    calculate_catchment_area: {
      action: "calculate_catchment_area",
      inputSchema: HydrologyCalculateCatchmentAreaArgsSchema,
      responseSchema: HydrologyCatchmentAreaResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["calculateCatchmentArea"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("calculateCatchmentArea", {
          surfaceName: args.surfaceName,
          outletX: args.outletX,
          outletY: args.outletY,
          sampleSpacing: args.sampleSpacing,
          maxDistance: args.maxDistance,
        }),
      ),
    },
    // Catchment objects (CatchmentCommands.cs). Reads, except set_catchment_properties and copy_catchment_to_group,
    // which write and need approval.
    list_catchment_groups: {
      action: "list_catchment_groups",
      inputSchema: ListCatchmentGroupsArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listCatchmentGroups"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listCatchmentGroups", {}),
      ),
    },
    get_catchment_group: {
      action: "get_catchment_group",
      inputSchema: GetCatchmentGroupArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCatchmentGroup"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCatchmentGroup", { groupName: args.groupName }),
      ),
    },
    list_catchments: {
      action: "list_catchments",
      inputSchema: ListCatchmentsArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listCatchments"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listCatchments", {}),
      ),
    },
    get_catchment_properties: {
      action: "get_catchment_properties",
      inputSchema: GetCatchmentPropertiesArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCatchmentProperties"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCatchmentProperties", { catchmentName: args.catchmentName, groupName: args.groupName ?? null }),
      ),
    },
    set_catchment_properties: {
      action: "set_catchment_properties",
      inputSchema: SetCatchmentPropertiesArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["setCatchmentProperties"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("setCatchmentProperties", {
          catchmentName: args.catchmentName,
          groupName: args.groupName ?? null,
          runoffCoefficient: args.runoffCoefficient,
          manningsCoefficient: args.manningsCoefficient,
          curveNumber: args.curveNumber,
          description: args.description,
          newName: args.newName,
        }),
      ),
    },
    copy_catchment_to_group: {
      action: "copy_catchment_to_group",
      inputSchema: CopyCatchmentToGroupArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["create", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["copyCatchmentToGroup"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("copyCatchmentToGroup", {
          catchmentName: args.catchmentName,
          groupName: args.groupName ?? null,
          targetGroupName: args.targetGroupName,
        }),
      ),
    },
    get_catchment_flow_path: {
      action: "get_catchment_flow_path",
      inputSchema: GetCatchmentFlowPathArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCatchmentFlowPath"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCatchmentFlowPath", { catchmentName: args.catchmentName, groupName: args.groupName ?? null }),
      ),
    },
    get_catchment_boundary: {
      action: "get_catchment_boundary",
      inputSchema: GetCatchmentBoundaryArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getCatchmentBoundary"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getCatchmentBoundary", { catchmentName: args.catchmentName, groupName: args.groupName ?? null }),
      ),
    },
    // Time of concentration and hydrographs: formulas only (requiresActiveDrawing is false), no drawing data.
    list_tc_methods: {
      action: "list_tc_methods",
      inputSchema: ListTcMethodsArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: false,
      safeForRetry: true,
      pluginMethods: ["listTcMethods"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listTcMethods", {}),
      ),
    },
    calculate_tc: {
      action: "calculate_tc",
      inputSchema: CalculateTcArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: false,
      safeForRetry: true,
      pluginMethods: ["calculateTimeOfConcentration"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("calculateTimeOfConcentration", {
          method: args.method,
          flowLength_ft: args.flowLength_ft,
          elevationDifference_ft: args.elevationDifference_ft,
          manningsN: args.manningsN,
          rainfall2yr24hr_in: args.rainfall2yr24hr_in,
          slope_ftPerFt: args.slope_ftPerFt,
          slope_percent: args.slope_percent,
          surfaceType: args.surfaceType,
          hydraulicRadius_ft: args.hydraulicRadius_ft,
          runoffCoefficient: args.runoffCoefficient,
          curveNumber: args.curveNumber,
        }),
      ),
    },
    generate_hydrograph: {
      action: "generate_hydrograph",
      inputSchema: GenerateHydrographArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: false,
      safeForRetry: true,
      pluginMethods: ["generateHydrograph"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("generateHydrograph", {
          drainageArea_mi2: args.drainageArea_mi2,
          runoffDepth_in: args.runoffDepth_in,
          timeOfConcentration_hr: args.timeOfConcentration_hr,
          method: args.method,
          stormDuration_hr: args.stormDuration_hr,
        }),
      ),
    },
    list_ssa_capabilities: {
      action: "list_ssa_capabilities",
      inputSchema: ListSsaCapabilitiesArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listSsaCapabilities"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listSsaCapabilities", {}),
      ),
    },
    // There is no command-line version of these commands in 2027 (only AeccExportStormSewerData / AeccImportStormSewerData,
    // window-driven; searched the binaries 2026-12-04), so the AI can't pass a network or file.
    // STM export/import send no arguments on purpose: they open Civil 3D's interactive dialogs, and the user picks the
    // file there, so no path from the AI reaches the file system. Both are approval-gated (export / import).
    export_stm: {
      action: "export_stm",
      inputSchema: ExportStmArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["export"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["exportStm"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("exportStm", {}),
      ),
    },
    import_stm: {
      action: "import_stm",
      inputSchema: ImportStmArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["import"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["importStm"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("importStm", {}),
      ),
    },
    // Opens Storm and Sanitary Analysis (AnalyzeGravityNetwork) and answers when the user closes it. It takes no file
    // (a filePath is refused). The dialog can resize pipes and change their results in the drawing (one undo step), so
    // it is declared an edit and, like export_stm / import_stm, needs approval.
    open_storm_sanitary_analysis: {
      action: "open_storm_sanitary_analysis",
      inputSchema: OpenStormSanitaryAnalysisArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["inspect", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["openStormSanitaryAnalysis"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("openStormSanitaryAnalysis", {}),
      ),
    },
    // The three workflows are native: one plugin call each, which runs every step inside the plugin.
    watershed_runoff_workflow: {
      action: "watershed_runoff_workflow",
      inputSchema: WatershedRunoffWorkflowArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["watershedRunoffWorkflow"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("watershedRunoffWorkflow", {
          surfaceName: args.surfaceName,
          outletX: args.outletX,
          outletY: args.outletY,
          findLowPointSampleSpacing: args.findLowPointSampleSpacing,
          gridSpacing: args.gridSpacing,
          searchRadius: args.searchRadius,
          catchmentSampleSpacing: args.catchmentSampleSpacing,
          maxDistance: args.maxDistance,
          runoffCoefficient: args.runoffCoefficient,
          rainfallIntensity: args.rainfallIntensity,
          intensityUnits: args.intensityUnits,
          runoffAreaUnits: args.runoffAreaUnits,
        }),
      ),
    },
    runoff_detention_workflow: {
      action: "runoff_detention_workflow",
      inputSchema: RunoffDetentionWorkflowArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["runoffDetentionWorkflow"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("runoffDetentionWorkflow", {
          drainageArea: args.drainageArea,
          areaUnits: args.areaUnits,
          runoffCoefficient: args.runoffCoefficient,
          rainfallIntensity: args.rainfallIntensity,
          intensityUnits: args.intensityUnits,
          allowableOutflow: args.allowableOutflow,
          stormDuration: args.stormDuration,
          detentionMethod: args.detentionMethod,
          sideSlope: args.sideSlope,
          bottomWidth: args.bottomWidth,
          freeboardDepth: args.freeboardDepth,
          basinSurfaceName: args.basinSurfaceName,
          bottomElevation: args.bottomElevation,
          topElevation: args.topElevation,
          elevationIncrement: args.elevationIncrement,
          outletType: args.outletType,
          outletDiameter: args.outletDiameter,
          weirLength: args.weirLength,
          dischargeCoefficient: args.dischargeCoefficient,
        }),
      ),
    },
    runoff_pipe_workflow: {
      action: "runoff_pipe_workflow",
      inputSchema: RunoffPipeWorkflowArgsSchema,
      responseSchema: GenericHydrologyResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["runoffPipeWorkflow"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("runoffPipeWorkflow", {
          networkName: args.networkName,
          drainageArea: args.drainageArea,
          areaUnits: args.areaUnits,
          runoffCoefficient: args.runoffCoefficient,
          rainfallIntensity: args.rainfallIntensity,
          intensityUnits: args.intensityUnits,
          designFlowMultiplier: args.designFlowMultiplier,
          tailwaterElevation: args.tailwaterElevation,
          manningsN: args.manningsN,
          minCoverDepth: args.minCoverDepth,
          minVelocity: args.minVelocity,
          maxVelocity: args.maxVelocity,
          minSlope: args.minSlope,
        }),
      ),
    },
  },
  // exposures[0] is the canonical tool; each alias fixes its action (or a subset) and passes the arguments through.
  exposures: [
    {
      toolName: "civil3d_hydrology",
      displayName: "Civil 3D Hydrology",
      description: "Provides hydrology, catchment, time-of-concentration, SSA, and drainage workflow operations through a single domain tool. export_stm, import_stm and open_storm_sanitary_analysis open Civil 3D's own window and the user finishes it there (network, file and options are picked in the window; nothing else can be passed): tell the user before calling.",
      inputShape: canonicalHydrologyInputShape,
      supportedActions: [
        "list_capabilities",
        "trace_flow_path",
        "find_low_point",
        "estimate_runoff",
        "delineate_watershed",
        "calculate_catchment_area",
        "list_catchment_groups",
        "get_catchment_group",
        "list_catchments",
        "get_catchment_properties",
        "set_catchment_properties",
        "copy_catchment_to_group",
        "get_catchment_flow_path",
        "get_catchment_boundary",
        "list_tc_methods",
        "calculate_tc",
        "generate_hydrograph",
        "list_ssa_capabilities",
        "export_stm",
        "import_stm",
        "open_storm_sanitary_analysis",
        "watershed_runoff_workflow",
        "runoff_detention_workflow",
        "runoff_pipe_workflow",
      ],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_catchment",
      displayName: "Civil 3D Catchment Management",
      description: "Manages Civil 3D catchments and catchment groups including properties, flow paths, and boundaries.",
      inputShape: {
        action: z.enum([
          "list_catchment_groups",
          "get_catchment_group",
          "list_catchments",
          "get_catchment_properties",
          "set_catchment_properties",
          "copy_catchment_to_group",
          "get_catchment_flow_path",
          "get_catchment_boundary",
        ]),
        groupName: z.string().optional(),
        catchmentName: z.string().optional(),
        targetGroupName: z.string().optional(),
        runoffCoefficient: z.number().min(0).max(1).optional(),
        manningsCoefficient: z.number().positive().optional(),
        curveNumber: z.number().min(0).max(100).optional().describe(CATCHMENT_CURVE_NUMBER_NOTE),
        description: z.string().optional(),
        newName: z.string().optional(),
      },
      supportedActions: [
        "list_catchment_groups",
        "get_catchment_group",
        "list_catchments",
        "get_catchment_properties",
        "set_catchment_properties",
        "copy_catchment_to_group",
        "get_catchment_flow_path",
        "get_catchment_boundary",
      ],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_time_of_concentration",
      displayName: "Civil 3D Time of Concentration & Hydrograph",
      description: "Calculates time of concentration using standard methods and generates hydrographs.",
      inputShape: {
        action: z.enum(["list_tc_methods", "calculate_tc", "generate_hydrograph"]),
        method: z.string().optional(),
        flowLength_ft: z.number().positive().optional(),
        elevationDifference_ft: z.number().positive().optional(),
        manningsN: z.number().positive().optional(),
        rainfall2yr24hr_in: z.number().positive().optional(),
        slope_ftPerFt: z.number().positive().optional(),
        slope_percent: z.number().positive().optional(),
        surfaceType: z.enum(["paved", "unpaved"]).optional(),
        hydraulicRadius_ft: z.number().positive().optional(),
        runoffCoefficient: z.number().min(0).max(1).optional(),
        curveNumber: z.number().min(1).max(100).optional(),
        drainageArea_mi2: z.number().positive().optional(),
        runoffDepth_in: z.number().positive().optional(),
        timeOfConcentration_hr: z.number().positive().optional(),
        stormDuration_hr: z.number().positive().optional(),
      },
      supportedActions: ["list_tc_methods", "calculate_tc", "generate_hydrograph"],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_stm",
      displayName: "Civil 3D Storm Sewers (STM)",
      description: "Launches Civil 3D's interactive Hydraflow Storm Sewers (.stm) export and import and its Analyze Gravity Network dialogs. File selection remains under direct user control in Civil 3D.",
      inputShape: {
        action: z.enum(["list_ssa_capabilities", "export_stm", "import_stm", "open_storm_sanitary_analysis"]),
      },
      supportedActions: ["list_ssa_capabilities", "export_stm", "import_stm", "open_storm_sanitary_analysis"],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_hydrology_watershed_runoff_workflow",
      displayName: "Civil 3D Hydrology Watershed Runoff Workflow",
      description: "Builds a complete watershed-to-runoff analysis by locating or using an outlet, delineating the watershed, calculating catchment area, converting area units, and estimating Rational Method runoff.",
      inputShape: {
        surfaceName: z.string(),
        outletX: z.number().optional(),
        outletY: z.number().optional(),
        findLowPointSampleSpacing: z.number().positive().optional(),
        gridSpacing: z.number().positive().optional(),
        searchRadius: z.number().positive().optional(),
        catchmentSampleSpacing: z.number().positive().optional(),
        maxDistance: z.number().positive().optional(),
        runoffCoefficient: z.number().min(0).max(1),
        rainfallIntensity: z.number().positive(),
        intensityUnits: IntensityUnitsSchema,
        runoffAreaUnits: AreaUnitsSchema.optional(),
      },
      supportedActions: ["watershed_runoff_workflow"],
      resolveAction: (rawArgs) => ({ action: "watershed_runoff_workflow", args: { action: "watershed_runoff_workflow", ...rawArgs } }),
    },
    {
      toolName: "civil3d_hydrology_runoff_detention_workflow",
      displayName: "Civil 3D Hydrology Runoff Detention Workflow",
      description: "Builds a runoff-to-detention workflow by estimating Rational Method runoff, sizing a detention basin, and optionally generating a stage-storage-discharge table.",
      inputShape: {
        drainageArea: z.number().positive(),
        areaUnits: AreaUnitsSchema,
        runoffCoefficient: z.number().min(0).max(1),
        rainfallIntensity: z.number().positive(),
        intensityUnits: IntensityUnitsSchema,
        allowableOutflow: z.number().positive().describe("In the drawing's flow units: cfs in a drawing in feet, m³/s in a metric one"),
        stormDuration: z.number().positive().optional(),
        detentionMethod: DetentionMethodSchema.optional(),
        sideSlope: z.number().positive().optional(),
        bottomWidth: z.number().nonnegative().optional(),
        freeboardDepth: z.number().nonnegative().optional(),
        basinSurfaceName: z.string().optional(),
        bottomElevation: z.number().optional(),
        topElevation: z.number().optional(),
        elevationIncrement: z.number().positive().optional(),
        outletType: OutletTypeSchema.optional(),
        outletDiameter: z.number().positive().optional().describe(OUTLET_DIAMETER_NOTE),
        weirLength: z.number().positive().optional(),
        dischargeCoefficient: z.number().positive().optional(),
      },
      supportedActions: ["runoff_detention_workflow"],
      resolveAction: (rawArgs) => ({ action: "runoff_detention_workflow", args: { action: "runoff_detention_workflow", ...rawArgs } }),
    },
    {
      toolName: "civil3d_hydrology_runoff_pipe_workflow",
      displayName: "Civil 3D Hydrology Runoff Pipe Workflow",
      description: "Builds a runoff-to-pipe-network workflow by estimating Rational Method runoff, then performing HGL and hydraulic capacity analysis on a gravity pipe network.",
      inputShape: {
        networkName: z.string(),
        drainageArea: z.number().positive(),
        areaUnits: AreaUnitsSchema,
        runoffCoefficient: z.number().min(0).max(1),
        rainfallIntensity: z.number().positive(),
        intensityUnits: IntensityUnitsSchema,
        designFlowMultiplier: z.number().positive().optional(),
        tailwaterElevation: z.number().optional(),
        manningsN: z.number().positive().optional(),
        minCoverDepth: z.number().nonnegative().optional(),
        minVelocity: z.number().nonnegative().optional(),
        maxVelocity: z.number().positive().optional(),
        minSlope: z.number().nonnegative().optional(),
      },
      supportedActions: ["runoff_pipe_workflow"],
      resolveAction: (rawArgs) => ({ action: "runoff_pipe_workflow", args: { action: "runoff_pipe_workflow", ...rawArgs } }),
    },
  ],
};
