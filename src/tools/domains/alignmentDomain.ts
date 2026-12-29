/**
 * The alignment domain: `civil3d_alignment` (list, inspect, station/offset conversions, create and delete, and
 * geometry editing) and its aliases (`civil3d_alignment_report`, `civil3d_alignment_add_tangent`, ...). The plugin
 * side is AlignmentCommands.cs (read, create, delete, sample) and AlignmentEditCommands.cs (entities, station
 * equations, offsets, widenings). Note that the plugin's editing methods take `alignmentName` while this tool's
 * canonical argument is `name`; the actions below rename it.
 *
 * Every action forwards to one plugin method except `report`, which samples stations and summarizes them here.
 *
 * Approval (approvalPolicy.ts): list, get, station_to_point, point_to_station, get_station_offset and report are
 * reads. create, delete, add_tangent, add_curve, add_spiral, delete_entity, set_station_equation, offset_create and
 * widen_transition change the drawing (one undo step each) and need an approvalToken.
 */
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const Point2DSchema = z.object({
  x: z.number(),
  y: z.number(),
});

/**
 * The plugin's warning on an alignment with station equations (AlignmentCommands.RawStationNote): the stations in the
 * answer are raw ones, not those the labels show; null otherwise. 2026-12-10, from the server audit: the strict schemas
 * didn't list it, so zod dropped the one warning that the stations differ from the plan's.
 */
const STATION_NOTE = z.string().nullish();

/** For actions whose answer isn't checked field by field: any object passes. */
const GenericAlignmentResponseSchema = z.object({}).passthrough();

const AlignmentSummarySchema = z.object({
  name: z.string(),
  handle: z.string(),
  type: z.enum(["centerline", "offset", "curb_return", "rail"]),
  length: z.number(),
  startStation: z.number(),
  endStation: z.number(),
  site: z.string().nullable(),
  profileCount: z.number(),
  isReference: z.boolean(),
});

const AlignmentListResponseSchema = z.object({
  alignments: z.array(AlignmentSummarySchema),
});

const AlignmentEntitySchema = z.object({
  index: z.number(),
  type: z.enum(["line", "arc", "spiral"]),
  startStation: z.number(),
  endStation: z.number(),
  length: z.number(),
});

const AlignmentDetailResponseSchema = z.object({
  name: z.string(),
  handle: z.string(),
  type: z.string(),
  style: z.string(),
  layer: z.string(),
  length: z.number(),
  startStation: z.number(),
  endStation: z.number(),
  entityCount: z.number(),
  entities: z.array(AlignmentEntitySchema),
  dependentProfiles: z.array(z.string()),
  dependentCorridors: z.array(z.string()),
  isReference: z.boolean(),
  stationEquations: z.array(z.object({
    rawStationBack: z.number(),
    stationBack: z.number(),
    stationAhead: z.number(),
    type: z.string(),
  })).optional(),
  stationNote: STATION_NOTE,
});

const AlignmentStationToPointResponseSchema = z.object({
  x: z.number(),
  y: z.number(),
  station: z.number(),
  offset: z.number(),
  units: z.string(),
  stationNote: STATION_NOTE,
});

const AlignmentPointToStationResponseSchema = z.object({
  station: z.number(),
  offset: z.number(),
  distanceFromAlignment: z.number(),
  units: z.string(),
  stationNote: STATION_NOTE,
});

const AlignmentReportStationSampleSchema = z.object({
  station: z.number(),
  x: z.number(),
  y: z.number(),
  offset: z.number(),
  units: z.string(),
});

const AlignmentStationSamplesResponseSchema = z.object({
  samples: z.array(AlignmentReportStationSampleSchema),
});

/** The `report` action's answer: the alignment detail, a summary computed in Node, and the station samples. */
const AlignmentReportResponseSchema = z.object({
  alignment: AlignmentDetailResponseSchema,
  summary: z.object({
    interval: z.number(),
    sampleCount: z.number(),
    startStation: z.number(),
    endStation: z.number(),
    length: z.number(),
    entityCount: z.number(),
    entityTypeBreakdown: z.object({
      line: z.number(),
      arc: z.number(),
      spiral: z.number(),
    }),
    dependentProfileCount: z.number(),
    dependentCorridorCount: z.number(),
  }),
  stationSamples: z.array(AlignmentReportStationSampleSchema),
});

/**
 * Every argument any `civil3d_alignment` action takes, all optional except `action`: the single input schema MCP
 * clients see. The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
/** The offset sign, checked live on 2027 (PointLocation, StationOffset, offset alignments): the AI was never told it. */
const OFFSET_DESCRIPTION = "Offset from the alignment in drawing units: positive to the RIGHT, negative to the left, looking up-station.";
const CURB_RETURN_OVERLAP_NOTE = "Straight overlap onto that road, more than 0 (Civil 3D refuses 0), e.g. 5 in a feet drawing or 1.5 in metres.";
const CURB_RETURN_CURVE_TYPE_NOTE ="create_curb_return: arc (default, one arc of radius) or three_centered (three arcs: radiusIn for arcInLength, radius in the middle, radiusOut for arcOutLength; all four required). Spiral returns aren't offered.";

const canonicalAlignmentInputShape = {
  action: z.enum([
    "list",
    "get",
    "pi_table",
    "station_to_point",
    "point_to_station",
    "create",
    "create_curb_return",
    "export_landxml",
    "delete",
    "report",
    "add_tangent",
    "add_curve",
    "add_spiral",
    "delete_entity",
    "set_station_equation",
    "get_station_offset",
    "offset_create",
    "widen_transition",
  ]),
  name: z.string().optional(),
  station: z.number().optional(),
  offset: z.number().optional().describe(OFFSET_DESCRIPTION),
  x: z.number().optional(),
  y: z.number().optional(),
  points: z.array(Point2DSchema).optional(),
  type: z.enum(["centerline", "offset"]).optional(),
  site: z.string().optional(),
  style: z.string().optional(),
  layer: z.string().optional(),
  labelSet: z.string().optional(),
  interval: z.number().positive().optional(),
  maximumSamples: z.number().int().positive().max(200).optional(),
  startX: z.number().optional(),
  startY: z.number().optional(),
  endX: z.number().optional(),
  endY: z.number().optional(),
  passThroughX: z.number().optional(),
  passThroughY: z.number().optional(),
  radius: z.number().positive().optional(),
  radii: z.array(z.number().positive().nullable()).optional().describe(
    "create: the curve radius at each interior point, in order (null for no curve there); checked to fit the tangents before anything is drawn. radius alone puts that radius at every interior point.",
  ),
  outputPath: z.string().optional().describe("export_landxml: the .xml file to write (inside the allowed export folders)"),
  overwrite: z.boolean().optional().describe("export_landxml: replace an existing file (default false)"),
  alignmentNames: z.array(z.string()).optional().describe("export_landxml: the alignments to write (default all, or none when surfaceNames or pipeNetworkNames are given)"),
  surfaceNames: z.array(z.string()).optional().describe("export_landxml: TIN surfaces to write; [\"*\"] for all"),
  pipeNetworkNames: z.array(z.string()).optional().describe("export_landxml: gravity pipe networks to write; [\"*\"] for all"),
  includeProfiles: z.boolean().optional().describe("export_landxml: write each alignment's profiles too (default true)"),
  incomingAlignment: z.string().optional().describe("create_curb_return: the road the return leaves"),
  incomingStation: z.number().optional().describe("create_curb_return: where it leaves the incoming road"),
  outgoingAlignment: z.string().optional().describe("create_curb_return: the road the return joins"),
  outgoingStation: z.number().optional().describe("create_curb_return: where it joins the outgoing road"),
  offsetIn: z.number().optional().describe("create_curb_return: offset from the incoming road (right positive), e.g. the edge of pavement"),
  offsetOut: z.number().optional().describe("create_curb_return: offset from the outgoing road"),
  overlapIn: z.number().positive().optional().describe("create_curb_return (required there): straight overlap onto the incoming road, more than 0"),
  overlapOut: z.number().positive().optional().describe("create_curb_return (required there): straight overlap onto the outgoing road, more than 0"),
  curveType: z.enum(["arc", "three_centered"]).optional().describe(CURB_RETURN_CURVE_TYPE_NOTE),
  radiusIn: z.number().positive().optional().describe("create_curb_return three_centered: radius of the first arc (radius is the middle one)"),
  radiusOut: z.number().positive().optional().describe("create_curb_return three_centered: radius of the last arc"),
  arcInLength: z.number().positive().optional().describe("create_curb_return three_centered: length of the first arc"),
  arcOutLength: z.number().positive().optional().describe("create_curb_return three_centered: length of the last arc"),
  spiralType: z.enum(["clothoid", "cubic", "biquadratic"]).optional(),
  fromEntityIndex: z.number().int().min(0).optional().describe("add_spiral / add_curve: the entity before the new one, by the index alignment get shows"),
  toEntityIndex: z.number().int().min(0).optional().describe("add_spiral / add_curve: the entity after the new one"),
  lengthOut: z.number().positive().optional().describe("add_spiral: the spiral out, when it differs from length"),
  length: z.number().positive().optional(),
  entityIndex: z.number().int().min(0).optional(),
  rawStation: z.number().optional().describe("set_station_equation: the back station, where the equation is (as measured along the alignment)"),
  nominalStation: z.number().optional().describe("set_station_equation: the ahead station, what stationing reads from there on"),
  direction: z.enum(["increasing", "decreasing"]).optional().describe("set_station_equation: which way stationing counts AFTER the equation (default increasing). An ahead station lower than the back one is still increasing: it is an overlap, not a reversal."),
  offsetName: z.string().optional(),
  side: z.enum(["left", "right"]).optional(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  startOffset: z.number().optional(),
  endOffset: z.number().optional(),
};

const AlignmentListArgsSchema = z.object({
  action: z.literal("list"),
});

const AlignmentGetArgsSchema = z.object({
  action: z.literal("get"),
  name: z.string(),
});

const AlignmentStationToPointArgsSchema = z.object({
  action: z.literal("station_to_point"),
  name: z.string(),
  station: z.number(),
  offset: z.number().optional().describe(OFFSET_DESCRIPTION),
});

const AlignmentPointToStationArgsSchema = z.object({
  action: z.literal("point_to_station"),
  name: z.string(),
  x: z.number(),
  y: z.number(),
});

const AlignmentCreateArgsSchema = z.object({
  action: z.literal("create"),
  name: z.string(),
  points: z.array(Point2DSchema).min(2),
  type: z.enum(["centerline", "offset"]).optional(),
  site: z.string().optional(),
  style: z.string().optional(),
  layer: z.string().optional(),
  labelSet: z.string().optional(),
  radius: z.number().positive().optional(),
  radii: z.array(z.number().positive().nullable()).optional(),
}).refine((args) => args.radii === undefined || args.radii.length === Math.max(0, args.points.length - 2), {
  message: "radii needs one entry per interior point (points.length - 2), null where there is no curve.",
  path: ["radii"],
});

const AlignmentDeleteArgsSchema = z.object({
  action: z.literal("delete"),
  name: z.string(),
});

const AlignmentReportArgsSchema = z.object({
  action: z.literal("report"),
  name: z.string(),
  interval: z.number().positive().optional(),
  offset: z.number().optional(),
  maximumSamples: z.number().int().positive().max(200).optional(),
});

const AlignmentAddTangentArgsSchema = z.object({
  action: z.literal("add_tangent"),
  name: z.string(),
  startX: z.number(),
  startY: z.number(),
  endX: z.number(),
  endY: z.number(),
});

/**
 * `add_curve`: a free curve between two entities (by index, as `get` lists them), given either its `radius` or a
 * point it passes through (`passThroughX` and `passThroughY`), not both.
 */
export const AlignmentAddCurveArgsSchema = z.object({
  action: z.literal("add_curve"),
  name: z.string(),
  fromEntityIndex: z.number().int().min(0),
  toEntityIndex: z.number().int().min(0),
  radius: z.number().positive().optional(),
  passThroughX: z.number().optional(),
  passThroughY: z.number().optional(),
}).refine((value) => {
  const hasRadius = value.radius !== undefined;
  const hasPoint = value.passThroughX !== undefined && value.passThroughY !== undefined;
  const partialPoint = (value.passThroughX === undefined) !== (value.passThroughY === undefined);
  return !partialPoint && hasRadius !== hasPoint;
}, {
  message: "Give either radius, or both passThroughX and passThroughY (not both kinds).",
  path: ["radius"],
});

const AlignmentAddSpiralArgsSchema = z.object({
  action: z.literal("add_spiral"),
  name: z.string(),
  spiralType: z.enum(["clothoid", "cubic", "biquadratic"]).optional().default("clothoid"),
  fromEntityIndex: z.number().int().min(0),
  toEntityIndex: z.number().int().min(0),
  radius: z.number().positive(),
  length: z.number().positive(),
  lengthOut: z.number().positive().optional(),
});

const AlignmentDeleteEntityArgsSchema = z.object({
  action: z.literal("delete_entity"),
  name: z.string(),
  entityIndex: z.number().int().min(0),
});

/**
 * `set_station_equation`: back station `rawStation`, ahead station `nominalStation`, and `direction`, the way stationing
 * counts after the equation (default increasing). It used to be decreasing whenever the ahead station was lower than
 * the back one, so an ordinary overlap equation (back 10+50 = ahead 10+00) made stationing count down from there on.
 */
const AlignmentSetStationEquationArgsSchema = z.object({
  action: z.literal("set_station_equation"),
  name: z.string(),
  rawStation: z.number(),
  nominalStation: z.number(),
  direction: z.enum(["increasing", "decreasing"]).optional(),
});

const AlignmentGetStationOffsetArgsSchema = z.object({
  action: z.literal("get_station_offset"),
  name: z.string(),
  x: z.number(),
  y: z.number(),
});

const AlignmentOffsetCreateArgsSchema = z.object({
  action: z.literal("offset_create"),
  name: z.string(),
  offsetName: z.string(),
  offset: z.number().describe(OFFSET_DESCRIPTION),
  style: z.string().optional(),
  layer: z.string().optional(),
  labelSet: z.string().optional(),
});

const AlignmentWidenTransitionArgsSchema = z.object({
  action: z.literal("widen_transition"),
  name: z.string(),
  side: z.enum(["left", "right"]),
  startStation: z.number(),
  endStation: z.number(),
  startOffset: z.number(),
  endOffset: z.number(),
  offsetName: z.string().optional(),
});

/**
 * Stations from start to end every `interval`, always ending exactly on `endStation`, rounded to 6 decimals. Throws
 * before building the list when it would exceed `maximumSamples`, so a long alignment with a small interval fails
 * with advice instead of a huge answer.
 */
function buildStationSequence(startStation: number, endStation: number, interval: number, maximumSamples: number) {
  const stations: number[] = [];
  const length = Math.max(0, endStation - startStation);
  const estimatedSamples = Math.floor(length / interval) + 2;

  if (estimatedSamples > maximumSamples) {
    // Coded as an input problem (2026-12-10, from the server audit): uncoded after the getAlignment read, it was
    // reported as "Outcome unknown ... may or may not be in the drawing" for a report that changes nothing.
    throw Object.assign(new Error(
      `Alignment report would require ${estimatedSamples} samples, which exceeds the maximum of ${maximumSamples}. ` +
      "Increase the interval or maximumSamples.",
    ), { code: "CIVIL3D.INVALID_INPUT" });
  }

  let currentStation = startStation;
  while (currentStation < endStation) {
    stations.push(Number(currentStation.toFixed(6)));
    currentStation += interval;
  }

  if (stations.length === 0 || stations[stations.length - 1] !== endStation) {
    // Rounding up could land past the alignment's end, which the plugin refuses.
    stations.push(Math.min(Number(endStation.toFixed(6)), endStation));
  }

  return stations;
}

/**
 * The alignment domain's actions and exposures, listed in toolManifest.ts. exposures[0] is the canonical
 * `civil3d_alignment` tool; the others are aliases (exposed with CIVIL3D_ENABLE_TOOL_ALIASES=true).
 */
export const ALIGNMENT_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "alignment",
  actions: {
    // Reads (AlignmentCommands.cs): list -> listAlignments, get -> getAlignment, station_to_point ->
    // alignmentStationToPoint, point_to_station -> alignmentPointToStation. create -> createAlignment (from a list of
    // points) and delete -> deleteAlignment write and need approval.
    list: {
      action: "list",
      inputSchema: AlignmentListArgsSchema,
      responseSchema: AlignmentListResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listAlignments"],
      execute: async () => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listAlignments", {}),
      ),
    },
    get: {
      action: "get",
      inputSchema: AlignmentGetArgsSchema,
      responseSchema: AlignmentDetailResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getAlignment"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getAlignment", {
          name: args.name,
        }),
      ),
    },
    // The PI table: start, each PI (station, x, y, deflection, radii, tangent, PC/PT), end. Read only.
    pi_table: {
      action: "pi_table",
      inputSchema: z.object({ action: z.literal("pi_table"), name: z.string() }),
      responseSchema: z.object({}).passthrough(),
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["alignmentPiTable"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentPiTable", { name: args.name }),
      ),
    },
    // A curb return between two roads: Civil 3D's connected alignment (one arc, or three for three_centered), tied to
    // both roads. A create.
    create_curb_return: {
      action: "create_curb_return",
      inputSchema: z.object({
        action: z.literal("create_curb_return"),
        name: z.string().min(1),
        incomingAlignment: z.string(),
        incomingStation: z.number(),
        outgoingAlignment: z.string(),
        outgoingStation: z.number(),
        radius: z.number().positive(),
        offsetIn: z.number().optional(),
        offsetOut: z.number().optional(),
        // Civil 3D refuses an overlap of 0 ("ConnectionOverlapLengthIn should be greater than 0.0", checked live
        // 2026-12-11), so both are required rather than defaulted to a length that would be a guess.
        overlapIn: z.number().positive().describe(CURB_RETURN_OVERLAP_NOTE),
        overlapOut: z.number().positive().describe(CURB_RETURN_OVERLAP_NOTE),
        curveType: z.enum(["arc", "three_centered"]).optional().describe(CURB_RETURN_CURVE_TYPE_NOTE),
        radiusIn: z.number().positive().optional(),
        radiusOut: z.number().positive().optional(),
        arcInLength: z.number().positive().optional(),
        arcOutLength: z.number().positive().optional(),
        style: z.string().optional(),
        layer: z.string().optional(),
        labelSet: z.string().optional(),
      }).superRefine((value, ctx) => {
        if (value.curveType !== "three_centered") return;
        for (const key of ["radiusIn", "radiusOut", "arcInLength", "arcOutLength"] as const) {
          if (value[key] === undefined) {
            ctx.addIssue({ code: z.ZodIssueCode.custom, path: [key], message: `${key} is required for curveType three_centered` });
          }
        }
      }),
      responseSchema: z.object({}).passthrough(),
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createCurbReturn"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createCurbReturn", {
          name: args.name,
          incomingAlignment: args.incomingAlignment,
          incomingStation: args.incomingStation,
          outgoingAlignment: args.outgoingAlignment,
          outgoingStation: args.outgoingStation,
          radius: args.radius,
          offsetIn: args.offsetIn,
          offsetOut: args.offsetOut,
          overlapIn: args.overlapIn,
          overlapOut: args.overlapOut,
          curveType: args.curveType,
          radiusIn: args.radiusIn,
          radiusOut: args.radiusOut,
          arcInLength: args.arcInLength,
          arcOutLength: args.arcOutLength,
          style: args.style,
          layer: args.layer,
          labelSet: args.labelSet,
        }),
      ),
    },
    // LandXML 1.2 of alignments and their profiles, surfaces and pipe networks, written by the plugin and read back; writes a file, so it needs
    // approval (export).
    export_landxml: {
      action: "export_landxml",
      inputSchema: z.object({
        action: z.literal("export_landxml"),
        outputPath: z.string().min(1),
        alignmentNames: z.array(z.string().min(1)).optional(),
        surfaceNames: z.array(z.string().min(1)).optional(),
        pipeNetworkNames: z.array(z.string().min(1)).optional(),
        includeProfiles: z.boolean().optional(),
        overwrite: z.boolean().optional(),
      }),
      responseSchema: z.object({}).passthrough(),
      capabilities: ["export", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["exportLandXml"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("exportLandXml", {
          outputPath: args.outputPath,
          alignmentNames: args.alignmentNames,
          surfaceNames: args.surfaceNames,
          pipeNetworkNames: args.pipeNetworkNames,
          includeProfiles: args.includeProfiles ?? true,
          overwrite: args.overwrite ?? false,
        }),
      ),
    },
    station_to_point: {
      action: "station_to_point",
      inputSchema: AlignmentStationToPointArgsSchema,
      responseSchema: AlignmentStationToPointResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["alignmentStationToPoint"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentStationToPoint", {
          name: args.name,
          station: args.station,
          offset: args.offset ?? 0,
        }),
      ),
    },
    point_to_station: {
      action: "point_to_station",
      inputSchema: AlignmentPointToStationArgsSchema,
      responseSchema: AlignmentPointToStationResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["alignmentPointToStation"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentPointToStation", {
          name: args.name,
          x: args.x,
          y: args.y,
        }),
      ),
    },
    create: {
      action: "create",
      inputSchema: AlignmentCreateArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createAlignment"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createAlignment", {
          name: args.name,
          points: args.points,
          type: args.type,
          site: args.site,
          style: args.style,
          layer: args.layer,
          labelSet: args.labelSet,
          radius: args.radius,
          radii: args.radii,
        }),
      ),
    },
    delete: {
      action: "delete",
      inputSchema: AlignmentDeleteArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["delete"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deleteAlignment"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deleteAlignment", {
          name: args.name,
        }),
      ),
    },
    // getAlignment, then the alignment sampled every `interval` (default: a twentieth of its length, at least 25) at
    // `offset`, at most maximumSamples (default 100, max 200) stations, plus counts of lines, arcs and spirals.
    report: {
      action: "report",
      inputSchema: AlignmentReportArgsSchema,
      responseSchema: AlignmentReportResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getAlignment", "alignmentSampleStations"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const alignment = AlignmentDetailResponseSchema.parse(
          await appClient.sendCommand("getAlignment", {
            name: args.name,
          }),
        );

        const interval = Number(
          args.interval ?? Math.max((alignment.endStation - alignment.startStation) / 20, 25),
        );
        const maximumSamples = Number(args.maximumSamples ?? 100);
        const stations = buildStationSequence(
          alignment.startStation,
          alignment.endStation,
          interval,
          maximumSamples,
        );

        const stationSamples = AlignmentStationSamplesResponseSchema.parse(
          await appClient.sendCommand("alignmentSampleStations", {
            name: args.name,
            stations,
            offset: args.offset ?? 0,
          }),
        ).samples;

        const entityTypeBreakdown = alignment.entities.reduce(
          (accumulator, entity) => {
            accumulator[entity.type] += 1;
            return accumulator;
          },
          { line: 0, arc: 0, spiral: 0 },
        );

        return {
          alignment,
          summary: {
            interval,
            sampleCount: stationSamples.length,
            startStation: alignment.startStation,
            endStation: alignment.endStation,
            length: alignment.length,
            entityCount: alignment.entityCount,
            entityTypeBreakdown,
            dependentProfileCount: alignment.dependentProfiles.length,
            dependentCorridorCount: alignment.dependentCorridors.length,
          },
          stationSamples,
        };
      }),
    },
    // Geometry editing (AlignmentEditCommands.cs, each takes `alignmentName`): add_tangent, add_curve, add_spiral,
    // delete_entity, set_station_equation, offset_create and widen_transition write and need approval;
    // get_station_offset is a read.
    add_tangent: {
      action: "add_tangent",
      inputSchema: AlignmentAddTangentArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["alignmentAddTangent"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentAddTangent", {
          alignmentName: args.name,
          startX: args.startX,
          startY: args.startY,
          endX: args.endX,
          endY: args.endY,
        }),
      ),
    },
    // A free curve between entities fromEntityIndex and toEntityIndex (the plugin's AddFreeCurve), by radius or by a
    // pass-through point; a write (approval).
    add_curve: {
      action: "add_curve",
      inputSchema: AlignmentAddCurveArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["alignmentAddCurve"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentAddCurve", {
          alignmentName: args.name,
          fromEntityIndex: args.fromEntityIndex,
          toEntityIndex: args.toEntityIndex,
          passThroughX: args.passThroughX,
          passThroughY: args.passThroughY,
          radius: args.radius,
        }),
      ),
    },
    add_spiral: {
      action: "add_spiral",
      inputSchema: AlignmentAddSpiralArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["alignmentAddSpiral"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentAddSpiral", {
          alignmentName: args.name,
          spiralType: args.spiralType,
          fromEntityIndex: args.fromEntityIndex,
          toEntityIndex: args.toEntityIndex,
          radius: args.radius,
          length: args.length,
          lengthOut: args.lengthOut,
        }),
      ),
    },
    delete_entity: {
      action: "delete_entity",
      inputSchema: AlignmentDeleteEntityArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["edit", "delete"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["alignmentDeleteEntity"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentDeleteEntity", {
          alignmentName: args.name,
          entityIndex: args.entityIndex,
        }),
      ),
    },
    set_station_equation: {
      action: "set_station_equation",
      inputSchema: AlignmentSetStationEquationArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["alignmentSetStationEquation"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentSetStationEquation", {
          alignmentName: args.name,
          rawStation: args.rawStation,
          nominalStation: args.nominalStation,
          direction: args.direction ?? "increasing",
        }),
      ),
    },
    get_station_offset: {
      action: "get_station_offset",
      inputSchema: AlignmentGetStationOffsetArgsSchema,
      responseSchema: AlignmentPointToStationResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["alignmentGetStationOffset"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentGetStationOffset", {
          alignmentName: args.name,
          x: args.x,
          y: args.y,
        }),
      ),
    },
    offset_create: {
      action: "offset_create",
      inputSchema: AlignmentOffsetCreateArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["alignmentOffsetCreate"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentOffsetCreate", {
          alignmentName: args.name,
          offsetName: args.offsetName,
          offset: args.offset,
          style: args.style,
          layer: args.layer,
          labelSet: args.labelSet,
        }),
      ),
    },
    widen_transition: {
      action: "widen_transition",
      inputSchema: AlignmentWidenTransitionArgsSchema,
      responseSchema: GenericAlignmentResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["alignmentWidenTransition"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("alignmentWidenTransition", {
          alignmentName: args.name,
          side: args.side,
          startStation: args.startStation,
          endStation: args.endStation,
          startOffset: args.startOffset,
          endOffset: args.endOffset,
          offsetName: args.offsetName,
        }),
      ),
    },
  },
  // exposures[0] is the canonical tool. The aliases take `alignmentName` and map it to the actions' `name`.
  exposures: [
    {
      toolName: "civil3d_alignment",
      displayName: "Civil 3D Alignment",
      description: "Reads Civil 3D alignments, reports geometry, and manages editing actions through a single domain tool. pi_table gives the PI table (each PI's station, x, y, deflection, radius, tangent, PC and PT), with Civil 3D's own PI beside it for simple curves. create_curb_return makes a curb return between two roads as Civil 3D's connected alignment (one arc of the radius given, or three for curveType three_centered; offsets, and overlaps of more than 0 onto each road), tied to both roads. export_landxml writes alignments (lines, arcs, spirals) and their profiles, TIN surfaces (surfaceNames) and gravity pipe networks (pipeNetworkNames) as LandXML 1.2 without Civil 3D's dialog, then reads the file back and says whether it matches the drawing.",
      inputShape: canonicalAlignmentInputShape,
      supportedActions: [
        "list",
        "get",
        "pi_table",
        "station_to_point",
        "point_to_station",
        "create",
        "create_curb_return",
        "export_landxml",
        "delete",
        "report",
        "add_tangent",
        "add_curve",
        "add_spiral",
        "delete_entity",
        "set_station_equation",
        "get_station_offset",
        "offset_create",
        "widen_transition",
      ],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_alignment_report",
      displayName: "Civil 3D Alignment Report",
      description: "Builds a structured alignment report by fetching alignment geometry and sampling station locations.",
      inputShape: {
        alignmentName: z.string(),
        interval: z.number().positive().optional(),
        offset: z.number().optional().describe(OFFSET_DESCRIPTION),
        maximumSamples: z.number().int().positive().max(200).optional(),
      },
      supportedActions: ["report"],
      resolveAction: (rawArgs) => ({
        action: "report",
        args: {
          action: "report",
          name: rawArgs.alignmentName,
          interval: rawArgs.interval,
          offset: rawArgs.offset,
          maximumSamples: rawArgs.maximumSamples,
        },
      }),
    },
    {
      toolName: "civil3d_alignment_add_tangent",
      displayName: "Civil 3D Alignment Add Tangent",
      description: "Appends a fixed tangent (straight line) entity to a Civil 3D alignment using two end points.",
      inputShape: {
        alignmentName: z.string(),
        startX: z.number(),
        startY: z.number(),
        endX: z.number(),
        endY: z.number(),
      },
      supportedActions: ["add_tangent"],
      resolveAction: (rawArgs) => ({
        action: "add_tangent",
        args: {
          action: "add_tangent",
          name: rawArgs.alignmentName,
          startX: rawArgs.startX,
          startY: rawArgs.startY,
          endX: rawArgs.endX,
          endY: rawArgs.endY,
        },
      }),
    },
    {
      toolName: "civil3d_alignment_add_spiral",
      displayName: "Civil 3D Alignment Add Spiral",
      description: "Appends a spiral (transition curve) entity to a Civil 3D alignment. Clothoid, cubic, and biquadratic spiral types are supported.",
      inputShape: {
        alignmentName: z.string(),
        spiralType: z.enum(["clothoid", "cubic", "biquadratic"]).optional().default("clothoid"),
        fromEntityIndex: z.number().int().min(0),
        toEntityIndex: z.number().int().min(0),
        radius: z.number().positive(),
        length: z.number().positive(),
        lengthOut: z.number().positive().optional(),
      },
      supportedActions: ["add_spiral"],
      resolveAction: (rawArgs) => ({
        action: "add_spiral",
        args: {
          action: "add_spiral",
          name: rawArgs.alignmentName,
          spiralType: rawArgs.spiralType,
          fromEntityIndex: rawArgs.fromEntityIndex,
          toEntityIndex: rawArgs.toEntityIndex,
          radius: rawArgs.radius,
          length: rawArgs.length,
          lengthOut: rawArgs.lengthOut,
        },
      }),
    },
    {
      toolName: "civil3d_alignment_delete_entity",
      displayName: "Civil 3D Alignment Delete Entity",
      description: "Deletes a single entity (tangent, curve, or spiral) from a Civil 3D alignment by its zero-based index.",
      inputShape: {
        alignmentName: z.string(),
        entityIndex: z.number().int().min(0),
      },
      supportedActions: ["delete_entity"],
      resolveAction: (rawArgs) => ({
        action: "delete_entity",
        args: {
          action: "delete_entity",
          name: rawArgs.alignmentName,
          entityIndex: rawArgs.entityIndex,
        },
      }),
    },
    {
      toolName: "civil3d_alignment_set_station_equation",
      displayName: "Civil 3D Alignment Set Station Equation",
      description: "Adds a station equation to a Civil 3D alignment: at back station rawStation, stationing reads nominalStation (the ahead station) and counts in direction (default increasing, also when the ahead station is lower: an overlap).",
      inputShape: {
        alignmentName: z.string(),
        rawStation: z.number(),
        nominalStation: z.number(),
        direction: z.enum(["increasing", "decreasing"]).optional(),
      },
      supportedActions: ["set_station_equation"],
      resolveAction: (rawArgs) => ({
        action: "set_station_equation",
        args: {
          action: "set_station_equation",
          name: rawArgs.alignmentName,
          rawStation: rawArgs.rawStation,
          nominalStation: rawArgs.nominalStation,
          direction: rawArgs.direction,
        },
      }),
    },
    {
      toolName: "civil3d_alignment_get_station_offset",
      displayName: "Civil 3D Alignment Get Station Offset",
      description: "Returns the station, offset, and perpendicular distance of an XY point relative to a Civil 3D alignment.",
      inputShape: {
        alignmentName: z.string(),
        x: z.number(),
        y: z.number(),
      },
      supportedActions: ["get_station_offset"],
      resolveAction: (rawArgs) => ({
        action: "get_station_offset",
        args: {
          action: "get_station_offset",
          name: rawArgs.alignmentName,
          x: rawArgs.x,
          y: rawArgs.y,
        },
      }),
    },
    {
      toolName: "civil3d_alignment_offset_create",
      displayName: "Civil 3D Alignment Offset Create",
      description: "Creates a new offset alignment at a constant distance from an existing base alignment.",
      inputShape: {
        alignmentName: z.string(),
        offsetName: z.string(),
        offset: z.number().describe(OFFSET_DESCRIPTION),
        style: z.string().optional(),
        layer: z.string().optional(),
        labelSet: z.string().optional(),
      },
      supportedActions: ["offset_create"],
      resolveAction: (rawArgs) => ({
        action: "offset_create",
        args: {
          action: "offset_create",
          name: rawArgs.alignmentName,
          offsetName: rawArgs.offsetName,
          offset: rawArgs.offset,
          style: rawArgs.style,
          layer: rawArgs.layer,
          labelSet: rawArgs.labelSet,
        },
      }),
    },
    {
      toolName: "civil3d_alignment_widen_transition",
      displayName: "Civil 3D Alignment Widen Transition",
      description: "Creates a variable-offset widening or narrowing transition region on a Civil 3D alignment.",
      inputShape: {
        alignmentName: z.string(),
        side: z.enum(["left", "right"]),
        startStation: z.number(),
        endStation: z.number(),
        startOffset: z.number(),
        endOffset: z.number(),
        offsetName: z.string().optional(),
      },
      supportedActions: ["widen_transition"],
      resolveAction: (rawArgs) => ({
        action: "widen_transition",
        args: {
          action: "widen_transition",
          name: rawArgs.alignmentName,
          side: rawArgs.side,
          startStation: rawArgs.startStation,
          endStation: rawArgs.endStation,
          startOffset: rawArgs.startOffset,
          endOffset: rawArgs.endOffset,
          offsetName: rawArgs.offsetName,
        },
      }),
    },
  ],
};
