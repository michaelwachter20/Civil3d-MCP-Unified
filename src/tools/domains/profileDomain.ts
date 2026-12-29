// Profile domain: `civil3d_profile` and its `civil3d_profile_*` aliases, listed in MIGRATED_DOMAIN_DEFINITIONS
// (toolManifest.ts). Plugin side: ProfileCommands.cs and ProfileEditCommands.cs. Reads (list, get, get_elevation,
// sample_elevations, report, check_k_values) need no approval; every write (create_*, delete, PVI/curve/grade edits,
// view_create, view_band_set) is declared non-retryable or delete, so approvalPolicy asks for an approvalToken. Only
// `report` has logic in Node (sampling and the summary). Details per action are in the comments below.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/**
 * The profile domain: `civil3d_profile` (vertical profiles of an alignment, their PVIs, curves and grades, and
 * profile views) and its aliases (`civil3d_profile_report`, `civil3d_profile_add_pvi`, ...). The plugin side is
 * ProfileCommands.cs (read, create, delete, sample) and ProfileEditCommands.cs (PVIs, curves, grades, K values,
 * profile views and bands). A profile is always named together with its alignment (alignmentName + profileName).
 *
 * Every action forwards to one plugin method except `report`, which samples the profile and summarizes it here.
 */
// ─── Shared schemas ───────────────────────────────────────────────────────────

const GenericProfileResponseSchema = z.object({}).passthrough();

// set_grade takes the grade as a fraction, as get shows it (ProfileEditCommands refuses anything above 1), while the QC
// profile checks take percent: said on every schema that has it, so 2 isn't sent for 2 %.
const SET_GRADE_NOTE = "set_grade: the new grade as a FRACTION, as get shows it: 0.02 = 2 %, -0.015 = -1.5 % (values above 1 are refused). The PVI at the tangent's down-station end moves up or down, so the next tangent's grade changes too";

const ProfileSummarySchema = z.object({
  name: z.string(),
  handle: z.string(),
  type: z.enum(["surface", "layout", "superimposed"]),
  style: z.string(),
  startStation: z.number(),
  endStation: z.number(),
  minElevation: z.number(),
  maxElevation: z.number(),
});

const ProfileListResponseSchema = z.object({
  alignmentName: z.string(),
  profiles: z.array(ProfileSummarySchema),
});

const ProfileEntitySchema = z.object({
  index: z.number(),
  type: z.enum(["tangent", "circular_curve", "parabola", "asymmetric_parabola"]),
  startStation: z.number(),
  endStation: z.number(),
  startElevation: z.number(),
  endElevation: z.number(),
  grade: z.number().nullable(),
  length: z.number(),
});

const ProfileDetailResponseSchema = z.object({
  name: z.string(),
  handle: z.string(),
  type: z.string(),
  style: z.string(),
  layer: z.string(),
  startStation: z.number(),
  endStation: z.number(),
  minElevation: z.number(),
  maxElevation: z.number(),
  entityCount: z.number(),
  entitiesTruncated: z.boolean().optional(),
  entities: z.array(ProfileEntitySchema),
  pviCount: z.number(),
  units: z.object({
    horizontal: z.string(),
    vertical: z.string(),
  }),
});

/**
 * The plugin's warning on an alignment with station equations (AlignmentCommands.RawStationNote): these stations are
 * raw ones, not those the labels show; null otherwise. 2026-12-10, from the server audit: the strict schemas below
 * didn't list it, so zod dropped it (report carries it inside `samples`).
 */
const STATION_NOTE = z.string().nullish();

const ProfileElevationResponseSchema = z.object({
  station: z.number(),
  elevation: z.number(),
  grade: z.number(),
  units: z.string(),
  stationNote: STATION_NOTE,
});

const ProfileSamplePointSchema = z.object({
  station: z.number(),
  elevation: z.number(),
  grade: z.number().nullable(),
});

const ProfileSampleElevationsResponseSchema = z.object({
  alignmentName: z.string(),
  profileName: z.string(),
  startStation: z.number(),
  endStation: z.number(),
  interval: z.number(),
  samples: z.array(ProfileSamplePointSchema),
  units: z.string(),
  stationNote: STATION_NOTE,
});

/** The `report` action's answer: the profile, its samples, and a summary computed in Node. */
const ProfileReportResponseSchema = z.object({
  profile: ProfileDetailResponseSchema,
  samples: ProfileSampleElevationsResponseSchema,
  summary: z.object({
    sampledStationCount: z.number(),
    startStation: z.number(),
    endStation: z.number(),
    interval: z.number(),
    minimumElevation: z.number(),
    maximumElevation: z.number(),
    elevationRange: z.number(),
    averageGrade: z.number().nullable(),
    totalAscendingLength: z.number(),
    totalDescendingLength: z.number(),
    tangentCount: z.number(),
    curveCount: z.number(),
    pviCount: z.number(),
  }),
});

// ─── Per-action input schemas ─────────────────────────────────────────────────

const ProfileListArgsSchema = z.object({
  action: z.literal("list"),
  alignmentName: z.string(),
});

const ProfileGetArgsSchema = z.object({
  action: z.literal("get"),
  alignmentName: z.string(),
  profileName: z.string(),
  entityLimit: z.number().int().positive().optional(),
});

const ProfileGetElevationArgsSchema = z.object({
  action: z.literal("get_elevation"),
  alignmentName: z.string(),
  profileName: z.string(),
  station: z.number(),
});

const ProfileSampleElevationsArgsSchema = z.object({
  action: z.literal("sample_elevations"),
  alignmentName: z.string(),
  profileName: z.string(),
  interval: z.number().positive(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
});

/** `compare`: an as-built profile against the design profile of one alignment, station by station (read only). */
const ProfileCompareArgsSchema = z.object({
  action: z.literal("compare"),
  alignmentName: z.string().min(1),
  designProfile: z.string().min(1),
  asBuiltProfile: z.string().min(1),
  interval: z.number().positive(),
  tolerance: z.number().nonnegative(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  worstCount: z.number().int().min(0).max(200).optional(),
});

const ProfileCreateFromSurfaceArgsSchema = z.object({
  action: z.literal("create_from_surface"),
  alignmentName: z.string(),
  profileName: z.string(),
  surfaceName: z.string(),
  style: z.string().optional(),
  layer: z.string().optional(),
  labelSet: z.string().optional(),
  offset: z.number().optional(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
});

const ProfileCreateLayoutArgsSchema = z.object({
  action: z.literal("create_layout"),
  alignmentName: z.string(),
  profileName: z.string(),
  style: z.string().optional(),
  layer: z.string().optional(),
  labelSet: z.string().optional(),
});

const ProfileDeleteArgsSchema = z.object({
  action: z.literal("delete"),
  alignmentName: z.string(),
  profileName: z.string(),
});

const ProfileReportArgsSchema = z.object({
  action: z.literal("report"),
  alignmentName: z.string(),
  profileName: z.string(),
  interval: z.number().positive().optional(),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  maximumSamples: z.number().int().positive().max(400).optional(),
});

const ProfileAddPviArgsSchema = z.object({
  action: z.literal("add_pvi"),
  alignmentName: z.string(),
  profileName: z.string(),
  station: z.number(),
  elevation: z.number(),
});

/** Several PVIs (with optional vertical curves) in one undo step; every row is checked before any is added. */
const ProfilePviRowSchema = z.object({
  station: z.number(),
  elevation: z.number(),
  curveLength: z.number().positive().optional().describe("A symmetric vertical curve of this length at the PVI (interior PVIs only)."),
});

const ProfileAddPvisArgsSchema = z.object({
  action: z.literal("add_pvis"),
  alignmentName: z.string(),
  profileName: z.string(),
  pvis: z.array(ProfilePviRowSchema).min(1).max(500),
});

/** One PVI to change in place: the PVI at `station`, and what changes about it. */
const ProfilePviEditSchema = z.object({
  station: z.number().describe("the PVI's present station"),
  newStation: z.number().optional().describe("move it here; it can't pass a neighbouring PVI"),
  elevation: z.number().optional().describe("its new elevation"),
  raiseBy: z.number().optional().describe("or raise it by this much (negative lowers)"),
});

const EDIT_PVIS_NOTE = "edit_pvis: PVIs to change in place, [{station, newStation?, elevation? or raiseBy?}]; curves keep their length (or their K when set by K)";
const RAISE_BY_NOTE = "edit_pvis: raise every PVI by this much (negative lowers), or those from startStation to endStation";
const BAND_GROUND_NOTE = "view_create, view_band_set: the ground profile the bands show (default: the alignment's only ground profile)";
const BAND_DESIGN_NOTE = "view_create, view_band_set: the design profile the bands show (default: the alignment's only design profile)";

const ProfileEditPvisArgsSchema = z.object({
  action: z.literal("edit_pvis"),
  alignmentName: z.string(),
  profileName: z.string(),
  edits: z.array(ProfilePviEditSchema).min(1).max(500).optional().describe(EDIT_PVIS_NOTE),
  raiseBy: z.number().optional().describe(RAISE_BY_NOTE),
  startStation: z.number().optional().describe("with raiseBy only"),
  endStation: z.number().optional().describe("with raiseBy only"),
});

const ProfileDeletePviArgsSchema = z.object({
  action: z.literal("delete_pvi"),
  alignmentName: z.string(),
  profileName: z.string(),
  station: z.number(),
});

const ProfileAddCurveArgsSchema = z.object({
  action: z.literal("add_curve"),
  alignmentName: z.string(),
  profileName: z.string(),
  pviStation: z.number(),
  length: z.number().positive(),
  // Civil 3D's API adds symmetric curves only; an asymmetric one drawn by hand is still read (ProfileEntitySchema).
  curveType: z.enum(["symmetric_parabola"]).optional().default("symmetric_parabola"),
});

const ProfileSetGradeArgsSchema = z.object({
  action: z.literal("set_grade"),
  alignmentName: z.string(),
  profileName: z.string(),
  entityIndex: z.number().int().min(0),
  grade: z.number().describe(SET_GRADE_NOTE),
});

const ProfileCheckKValuesArgsSchema = z.object({
  action: z.literal("check_k_values"),
  alignmentName: z.string(),
  profileName: z.string(),
  designSpeed: z.number().positive(),
});

const ProfileViewCreateArgsSchema = z.object({
  action: z.literal("view_create"),
  alignmentName: z.string(),
  profileViewName: z.string(),
  insertX: z.number(),
  insertY: z.number(),
  style: z.string().optional(),
  bandSet: z.string().optional(),
  layer: z.string().optional(),
  bandGroundProfile: z.string().optional().describe(BAND_GROUND_NOTE),
  bandDesignProfile: z.string().optional().describe(BAND_DESIGN_NOTE),
});

const ProfileViewBandSetArgsSchema = z.object({
  action: z.literal("view_band_set"),
  profileViewName: z.string(),
  bandSetName: z.string(),
  bandGroundProfile: z.string().optional().describe(BAND_GROUND_NOTE),
  bandDesignProfile: z.string().optional().describe(BAND_DESIGN_NOTE),
});

// ─── Canonical input shape (union of all action fields) ───────────────────────

/**
 * Every argument any `civil3d_profile` action takes, all optional except `action`: the single input schema MCP
 * clients see. The per-action `*ArgsSchema` objects above say what each action needs and validate the call.
 */
const canonicalProfileInputShape = {
  action: z.enum([
    "list",
    "get",
    "get_elevation",
    "sample_elevations",
    "compare",
    "create_from_surface",
    "create_layout",
    "delete",
    "report",
    "add_pvi",
    "add_pvis",
    "edit_pvis",
    "delete_pvi",
    "add_curve",
    "set_grade",
    "check_k_values",
    "view_create",
    "view_band_set",
  ]),
  alignmentName: z.string().optional(),
  designProfile: z.string().optional().describe("compare: the design profile"),
  asBuiltProfile: z.string().optional().describe("compare: the as-built profile (deviation = as-built minus design)"),
  tolerance: z.number().nonnegative().optional().describe("compare: largest deviation that passes, drawing units"),
  worstCount: z.number().int().min(0).max(200).optional(),
  profileName: z.string().optional(),
  profileViewName: z.string().optional(),
  station: z.number().optional(),
  elevation: z.number().optional(),
  pvis: z.array(ProfilePviRowSchema).optional().describe("add_pvis: [{station, elevation, curveLength?}], all checked before any is added, one undo step"),
  edits: z.array(ProfilePviEditSchema).optional().describe(EDIT_PVIS_NOTE),
  raiseBy: z.number().optional().describe(RAISE_BY_NOTE),
  startStation: z.number().optional(),
  endStation: z.number().optional(),
  interval: z.number().optional(),
  maximumSamples: z.number().int().positive().max(400).optional(),
  surfaceName: z.string().optional(),
  offset: z.number().optional().describe(
    "create_from_surface: sample the surface along a line this far from the alignment (right positive, drawing units), for a ditch or edge EG profile; startStation/endStation limit it.",
  ),
  style: z.string().optional(),
  layer: z.string().optional(),
  labelSet: z.string().optional(),
  pviStation: z.number().optional(),
  length: z.number().positive().optional(),
  curveType: z.enum(["symmetric_parabola"]).optional(),
  entityIndex: z.number().int().min(0).optional().describe("set_grade: the entity, numbered by station as get shows"),
  grade: z.number().optional().describe(SET_GRADE_NOTE),
  designSpeed: z.number().positive().optional(),
  insertX: z.number().optional(),
  insertY: z.number().optional(),
  bandSet: z.string().optional(),
  bandSetName: z.string().optional(),
  bandGroundProfile: z.string().optional().describe(BAND_GROUND_NOTE),
  bandDesignProfile: z.string().optional().describe(BAND_DESIGN_NOTE),
};

// ─── Report helper ────────────────────────────────────────────────────────────

/** How many stations sampleProfileElevations would return (both ends included), checked before asking for them. */
function estimateSampleCount(startStation: number, endStation: number, interval: number) {
  const length = Math.max(0, endStation - startStation);
  return Math.floor(length / interval) + 2;
}

// ─── Domain definition ────────────────────────────────────────────────────────

/**
 * The profile domain's actions and exposures, listed in toolManifest.ts. exposures[0] is the canonical
 * `civil3d_profile` tool; the others are aliases (exposed with CIVIL3D_ENABLE_TOOL_ALIASES=true).
 */
export const PROFILE_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "profile",
  // Action -> plugin method. Read-only: list (listProfiles), get (getProfile), get_elevation (getProfileElevation),
  // sample_elevations (sampleProfileElevations), report (both of the last two, summarized in Node), check_k_values
  // (profileCheckKValues, AASHTO minimum K per design speed). Writes needing approval: create_from_surface
  // (createProfileFromSurface), create_layout (createLayoutProfile), delete (deleteProfile), add_pvi / delete_pvi /
  // add_curve / set_grade (profileAddPvi / profileDeletePvi / profileAddCurve / profileSetGrade), view_create
  // (profileViewCreate), view_band_set (profileViewBandSet).
  actions: {
    list: {
      action: "list",
      inputSchema: ProfileListArgsSchema,
      responseSchema: ProfileListResponseSchema,
      capabilities: ["query"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["listProfiles"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("listProfiles", {
          alignmentName: args.alignmentName,
        }),
      ),
    },
    get: {
      action: "get",
      inputSchema: ProfileGetArgsSchema,
      responseSchema: ProfileDetailResponseSchema,
      capabilities: ["query", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getProfile"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getProfile", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          entityLimit: args.entityLimit ?? null,
        }),
      ),
    },
    get_elevation: {
      action: "get_elevation",
      inputSchema: ProfileGetElevationArgsSchema,
      responseSchema: ProfileElevationResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getProfileElevation"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("getProfileElevation", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          station: args.station,
        }),
      ),
    },
    // Read-only: compareProfiles (both profiles sampled at the same stations; DeviationMath statistics).
    compare: {
      action: "compare",
      inputSchema: ProfileCompareArgsSchema,
      responseSchema: z.object({}).passthrough(),
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["compareProfiles"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("compareProfiles", {
          alignmentName: args.alignmentName,
          designProfile: args.designProfile,
          asBuiltProfile: args.asBuiltProfile,
          interval: args.interval,
          tolerance: args.tolerance,
          startStation: args.startStation,
          endStation: args.endStation,
          worstCount: args.worstCount,
        }),
      ),
    },
    sample_elevations: {
      action: "sample_elevations",
      inputSchema: ProfileSampleElevationsArgsSchema,
      responseSchema: ProfileSampleElevationsResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["sampleProfileElevations"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("sampleProfileElevations", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          startStation: args.startStation,
          endStation: args.endStation,
          interval: args.interval,
        }),
      ),
    },
    create_from_surface: {
      action: "create_from_surface",
      inputSchema: ProfileCreateFromSurfaceArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createProfileFromSurface"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createProfileFromSurface", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          surfaceName: args.surfaceName,
          style: args.style,
          layer: args.layer,
          labelSet: args.labelSet,
          offset: args.offset,
          sampleStart: args.startStation,
          sampleEnd: args.endStation,
        }),
      ),
    },
    create_layout: {
      action: "create_layout",
      inputSchema: ProfileCreateLayoutArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["createLayoutProfile"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("createLayoutProfile", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          style: args.style,
          layer: args.layer,
          labelSet: args.labelSet,
        }),
      ),
    },
    delete: {
      action: "delete",
      inputSchema: ProfileDeleteArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["delete"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["deleteProfile"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("deleteProfile", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
        }),
      ),
    },
    // getProfile, then elevations every `interval` (default: a twentieth of the range, at least 25) between the given
    // or the profile's own start and end stations. Refuses before sampling when that would exceed maximumSamples
    // (default 150), so a long profile can't produce a huge answer. averageGrade is the plain mean of the sampled
    // grades; ascending/descending lengths add up the entities by the sign of their grade.
    report: {
      action: "report",
      inputSchema: ProfileReportArgsSchema,
      responseSchema: ProfileReportResponseSchema,
      capabilities: ["query", "analyze", "generate"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["getProfile", "sampleProfileElevations"],
      execute: async (args) => await withApplicationConnection(async (appClient) => {
        const profile = ProfileDetailResponseSchema.parse(
          await appClient.sendCommand("getProfile", {
            alignmentName: args.alignmentName,
            profileName: args.profileName,
            entityLimit: 20000,
          }),
        );

        const startStation = Number(args.startStation ?? profile.startStation);
        const endStation = Number(args.endStation ?? profile.endStation);
        const interval = Number(args.interval ?? Math.max((endStation - startStation) / 20, 25));
        const maximumSamples = Number(args.maximumSamples ?? 150);
        const sampleCount = estimateSampleCount(startStation, endStation, interval);

        if (sampleCount > maximumSamples) {
          // Coded as an input problem (2026-12-10, from the server audit, as alignment report): uncoded after the
          // getProfile read, it read "Outcome unknown ... may or may not be in the drawing".
          throw Object.assign(new Error(
            `Profile report would require ${sampleCount} samples, which exceeds the maximum of ${maximumSamples}. ` +
            "Increase the interval or maximumSamples.",
          ), { code: "CIVIL3D.INVALID_INPUT" });
        }

        const samples = ProfileSampleElevationsResponseSchema.parse(
          await appClient.sendCommand("sampleProfileElevations", {
            alignmentName: args.alignmentName,
            profileName: args.profileName,
            startStation,
            endStation,
            interval,
          }),
        );

        const elevations = samples.samples.map((s) => s.elevation);
        // Math.min/max of nothing is +-Infinity, which would come back as a "minimum elevation"; refuse instead.
        if (elevations.length === 0) {
          throw Object.assign(new Error(
            `Profile '${args.profileName}' gave no elevations between stations ${startStation} and ${endStation}, ` +
            "so there is nothing to report. Check the station range lies on the profile (see the profile's start and " +
            "end stations) and try again.",
          ), { code: "CIVIL3D.INVALID_INPUT" });
        }
        const grades = samples.samples
          .map((s) => s.grade)
          .filter((g): g is number => g !== null);

        // Only the part of each entity inside the reported range: a report on 500 ft gave the whole profile's lengths.
        const lengthInRange = (e: { startStation: number; endStation: number }) =>
          Math.max(0, Math.min(e.endStation, samples.endStation) - Math.max(e.startStation, samples.startStation));
        const inRange = profile.entities.filter((e) => lengthInRange(e) > 0);
        const totalAscendingLength = inRange
          .filter((e) => (e.grade ?? 0) > 0)
          .reduce((sum, e) => sum + lengthInRange(e), 0);
        const totalDescendingLength = inRange
          .filter((e) => (e.grade ?? 0) < 0)
          .reduce((sum, e) => sum + lengthInRange(e), 0);
        const tangentCount = inRange.filter((e) => e.type === "tangent").length;
        const curveCount = inRange.length - tangentCount;
        const averageGrade = grades.length > 0
          ? grades.reduce((sum, g) => sum + g, 0) / grades.length
          : null;

        return ProfileReportResponseSchema.parse({
          profile,
          samples,
          summary: {
            sampledStationCount: samples.samples.length,
            startStation: samples.startStation,
            endStation: samples.endStation,
            interval: samples.interval,
            minimumElevation: Math.min(...elevations),
            maximumElevation: Math.max(...elevations),
            elevationRange: Math.max(...elevations) - Math.min(...elevations),
            averageGrade,
            totalAscendingLength,
            totalDescendingLength,
            tangentCount,
            curveCount,
            pviCount: profile.pviCount,
          },
        });
      }),
    },
    // Editing (ProfileEditCommands.cs): writes, each one undo step, approval-gated where the action is a delete or
    // non-retryable change.
    add_pvi: {
      action: "add_pvi",
      inputSchema: ProfileAddPviArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileAddPvi"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileAddPvi", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          station: args.station,
          elevation: args.elevation,
        }),
      ),
    },
    add_pvis: {
      action: "add_pvis",
      inputSchema: ProfileAddPvisArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileAddPvis"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileAddPvis", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          pvis: args.pvis,
        }),
      ),
    },
    // ProfilePviEditCommands.cs: the same profile object, so labels and corridors on it stay connected.
    edit_pvis: {
      action: "edit_pvis",
      inputSchema: ProfileEditPvisArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileEditPvis"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileEditPvis", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          edits: args.edits,
          raiseBy: args.raiseBy,
          startStation: args.startStation,
          endStation: args.endStation,
        }),
      ),
    },
    delete_pvi: {
      action: "delete_pvi",
      inputSchema: ProfileDeletePviArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["delete", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileDeletePvi"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileDeletePvi", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          station: args.station,
        }),
      ),
    },
    add_curve: {
      action: "add_curve",
      inputSchema: ProfileAddCurveArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["create", "edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileAddCurve"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileAddCurve", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          pviStation: args.pviStation,
          length: args.length,
          curveType: args.curveType,
        }),
      ),
    },
    set_grade: {
      action: "set_grade",
      inputSchema: ProfileSetGradeArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["edit"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileSetGrade"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileSetGrade", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          entityIndex: args.entityIndex,
          grade: args.grade,
        }),
      ),
    },
    check_k_values: {
      action: "check_k_values",
      inputSchema: ProfileCheckKValuesArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["analyze", "inspect"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["profileCheckKValues"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileCheckKValues", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          designSpeed: args.designSpeed,
        }),
      ),
    },
    view_create: {
      action: "view_create",
      inputSchema: ProfileViewCreateArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["create"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileViewCreate"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileViewCreate", {
          alignmentName: args.alignmentName,
          profileViewName: args.profileViewName,
          insertX: args.insertX,
          insertY: args.insertY,
          style: args.style,
          bandSet: args.bandSet,
          layer: args.layer,
          bandGroundProfile: args.bandGroundProfile,
          bandDesignProfile: args.bandDesignProfile,
        }),
      ),
    },
    view_band_set: {
      action: "view_band_set",
      inputSchema: ProfileViewBandSetArgsSchema,
      responseSchema: GenericProfileResponseSchema,
      capabilities: ["edit", "manage"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["profileViewBandSet"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("profileViewBandSet", {
          profileViewName: args.profileViewName,
          bandSetName: args.bandSetName,
          bandGroundProfile: args.bandGroundProfile,
          bandDesignProfile: args.bandDesignProfile,
        }),
      ),
    },
  },
  // exposures[0] is the canonical tool; each alias fixes its action and passes the matching arguments through.
  exposures: [
    {
      toolName: "civil3d_profile",
      displayName: "Civil 3D Profile",
      description: "Reads Civil 3D vertical profiles, reports geometry, and manages creation, editing, and deletion through a single domain tool. compare checks an as-built profile against the design profile station by station (as-built minus design, tolerance, RMSE, the 95 % accuracy figures, worst stations). edit_pvis raises, lowers or moves a design profile's existing PVIs in place, so its labels, views and corridors stay connected; the answer names the corridors to rebuild. view_create and view_band_set fill the bands with the ground and design profile and list them.",
      inputShape: canonicalProfileInputShape,
      supportedActions: [
        "list",
        "get",
        "get_elevation",
        "sample_elevations",
        "compare",
        "create_from_surface",
        "create_layout",
        "delete",
        "report",
        "add_pvi",
        "add_pvis",
        "edit_pvis",
        "delete_pvi",
        "add_curve",
        "set_grade",
        "check_k_values",
        "view_create",
        "view_band_set",
      ],
      resolveAction: (rawArgs) => ({
        action: String(rawArgs.action ?? ""),
        args: rawArgs,
      }),
    },
    {
      toolName: "civil3d_profile_report",
      displayName: "Civil 3D Profile Report",
      description: "Builds a structured profile report by fetching profile detail and sampling elevations along the profile range.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        interval: z.number().positive().optional(),
        startStation: z.number().optional(),
        endStation: z.number().optional(),
        maximumSamples: z.number().int().positive().max(400).optional(),
      },
      supportedActions: ["report"],
      resolveAction: (rawArgs) => ({
        action: "report",
        args: {
          action: "report",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          interval: rawArgs.interval,
          startStation: rawArgs.startStation,
          endStation: rawArgs.endStation,
          maximumSamples: rawArgs.maximumSamples,
        },
      }),
    },
    {
      toolName: "civil3d_profile_add_pvi",
      displayName: "Civil 3D Profile Add PVI",
      description: "Adds a PVI (Point of Vertical Intersection) to a Civil 3D layout profile at the specified station and elevation.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        station: z.number(),
        elevation: z.number(),
      },
      supportedActions: ["add_pvi"],
      resolveAction: (rawArgs) => ({
        action: "add_pvi",
        args: {
          action: "add_pvi",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          station: rawArgs.station,
          elevation: rawArgs.elevation,
        },
      }),
    },
    {
      toolName: "civil3d_profile_delete_pvi",
      displayName: "Civil 3D Profile Delete PVI",
      description: "Deletes the PVI within 1 drawing unit of the given station from a Civil 3D layout profile; refused, naming the nearest, when none is that close.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        station: z.number(),
      },
      supportedActions: ["delete_pvi"],
      resolveAction: (rawArgs) => ({
        action: "delete_pvi",
        args: {
          action: "delete_pvi",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          station: rawArgs.station,
        },
      }),
    },
    {
      toolName: "civil3d_profile_add_curve",
      displayName: "Civil 3D Profile Add Curve",
      description: "Adds a symmetric parabolic vertical curve at an existing PVI in a Civil 3D layout profile.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        pviStation: z.number(),
        length: z.number().positive(),
        curveType: z.enum(["symmetric_parabola"]).optional().default("symmetric_parabola"),
      },
      supportedActions: ["add_curve"],
      resolveAction: (rawArgs) => ({
        action: "add_curve",
        args: {
          action: "add_curve",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          pviStation: rawArgs.pviStation,
          length: rawArgs.length,
          curveType: rawArgs.curveType,
        },
      }),
    },
    {
      toolName: "civil3d_profile_set_grade",
      displayName: "Civil 3D Profile Set Grade",
      description: "Sets the grade (slope) of a tangent entity in a Civil 3D layout profile. Grade is expressed as a decimal fraction (0.02 = 2%). The PVI at its down-station end moves, so the next tangent's grade changes too.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        entityIndex: z.number().int().min(0).describe("The tangent, numbered by station as civil3d_profile get shows"),
        grade: z.number().describe("the new grade as a FRACTION, as civil3d_profile get shows it: 0.02 = 2 %, -0.015 = -1.5 % (values above 1 are refused)"),
      },
      supportedActions: ["set_grade"],
      resolveAction: (rawArgs) => ({
        action: "set_grade",
        args: {
          action: "set_grade",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          entityIndex: rawArgs.entityIndex,
          grade: rawArgs.grade,
        },
      }),
    },
    {
      toolName: "civil3d_profile_get_elevation",
      displayName: "Civil 3D Profile Get Elevation",
      description: "Samples the elevation and instantaneous grade of a Civil 3D profile at a given station.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        station: z.number(),
      },
      supportedActions: ["get_elevation"],
      resolveAction: (rawArgs) => ({
        action: "get_elevation",
        args: {
          action: "get_elevation",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          station: rawArgs.station,
        },
      }),
    },
    {
      toolName: "civil3d_profile_check_k_values",
      displayName: "Civil 3D Profile Check K Values",
      description: "Validates the K value of every vertical curve in a Civil 3D layout profile against AASHTO minimum K values for the specified design speed. Returns a pass/fail report per curve.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        designSpeed: z.number().positive(),
      },
      supportedActions: ["check_k_values"],
      resolveAction: (rawArgs) => ({
        action: "check_k_values",
        args: {
          action: "check_k_values",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          designSpeed: rawArgs.designSpeed,
        },
      }),
    },
    {
      toolName: "civil3d_profile_view_create",
      displayName: "Civil 3D Profile View Create",
      description: "Creates a Civil 3D profile view at the specified insertion point in model space. Optionally applies a style and band set.",
      inputShape: {
        alignmentName: z.string(),
        profileViewName: z.string(),
        insertX: z.number(),
        insertY: z.number(),
        style: z.string().optional(),
        bandSet: z.string().optional(),
        bandGroundProfile: z.string().optional().describe(BAND_GROUND_NOTE),
        bandDesignProfile: z.string().optional().describe(BAND_DESIGN_NOTE),
      },
      supportedActions: ["view_create"],
      resolveAction: (rawArgs) => ({
        action: "view_create",
        args: {
          action: "view_create",
          alignmentName: rawArgs.alignmentName,
          profileViewName: rawArgs.profileViewName,
          insertX: rawArgs.insertX,
          insertY: rawArgs.insertY,
          style: rawArgs.style,
          bandSet: rawArgs.bandSet,
          bandGroundProfile: rawArgs.bandGroundProfile,
          bandDesignProfile: rawArgs.bandDesignProfile,
        },
      }),
    },
    {
      toolName: "civil3d_profile_view_band_set",
      displayName: "Civil 3D Profile View Band Set",
      description: "Applies a band set style to an existing Civil 3D profile view, updating the data bands displayed above and below the grid.",
      inputShape: {
        profileViewName: z.string(),
        bandSetName: z.string(),
        bandGroundProfile: z.string().optional().describe(BAND_GROUND_NOTE),
        bandDesignProfile: z.string().optional().describe(BAND_DESIGN_NOTE),
      },
      supportedActions: ["view_band_set"],
      resolveAction: (rawArgs) => ({
        action: "view_band_set",
        args: {
          action: "view_band_set",
          profileViewName: rawArgs.profileViewName,
          bandSetName: rawArgs.bandSetName,
          bandGroundProfile: rawArgs.bandGroundProfile,
          bandDesignProfile: rawArgs.bandDesignProfile,
        },
      }),
    },
  ],
};
