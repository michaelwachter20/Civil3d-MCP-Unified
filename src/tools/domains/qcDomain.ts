// QC domain: `civil3d_qc` and its `civil3d_qc_*` aliases, listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts).
// Each action is one call to QcCommands.cs (`qc*` methods). audit_drawing (qcAuditDrawing) is the whole-drawing health
// check (idea from HorizunGroup/horizun-civil3d-mcp, Apache-2.0). The checks only read the drawing (no approval);
// generate_report writes a text file through the plugin's FileBoundary, so it is declared "export" and approvalPolicy
// asks for an approvalToken. Details per action are in the comments below.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

/**
 * The QC domain file: `civil3d_qc` and its aliases `civil3d_qc_check_alignment`, `_check_profile`,
 * `_check_corridor`, `_check_pipe_network`, `_check_surface` and `civil3d_qc_report_generate`. The plugin side is
 * QcCommands.cs (which also serves the label and layer checks of standardsDomain.ts); domainRuntime.ts turns these
 * definitions into validated, approval-checked MCP tools.
 *
 * Every action forwards to one plugin method and answers with findings (severity error / warning / info, a `type`
 * and a message). A limit left out (maxGrade, minCover, ...) is sent as null and that check is skipped; the
 * `check*` switches default to on.
 */

const GenericQcResponseSchema = z.object({}).passthrough();

// check_pipe_network's slope limits are in PERCENT, like every other pipe tool's; the plugin compares them with
// Pipe.Slope, a ratio, so execute divides by 100 (it took the ratio before, which nothing told the AI, so 1 for 1 %
// let every pipe pass).
const PIPE_MAX_SLOPE_NOTE = "steepest pipe slope allowed, in PERCENT (2 for 2 %)";
const PIPE_MIN_SLOPE_NOTE = "flattest pipe slope allowed, in PERCENT (0.5 for 0.5 %)";
/** A percent slope limit as the ratio QcCommands compares with Pipe.Slope; null (check skipped) when not given. */
function percentToRatio(percent: unknown): number | null {
  return typeof percent === "number" ? percent / 100 : null;
}

// The report's profile section is on here although the plugin's own default is off (it reads every profile entity by
// entity, which is slow in a big drawing): the report is meant as the full QC pass the alias promises.
const INCLUDE_PROFILES_NOTE = "check every profile of every alignment (default true, like the other include flags; slow in a drawing with many profiles: pass false to skip)";

/**
 * Every argument any `civil3d_qc` action takes, all optional except `action`: the one input schema MCP clients see.
 * The per-action `*ArgsSchema` objects below say what each action needs and validate the call.
 */
const canonicalQcInputShape = {
  action: z.enum([
    "audit_drawing",
    "check_alignment",
    "check_profile",
    "check_corridor",
    "check_pipe_network",
    "check_surface",
    "generate_report",
    "clearance_check",
  ]),
  exampleLimit: z.number().int().min(0).max(200).optional(),
  name: z.string().optional(),
  designSpeed: z.number().optional().describe("check_alignment, check_profile: design speed, mph in a drawing in feet, km/h otherwise"),
  maxSuperelevation: z.number().optional().describe("check_alignment: maximum superelevation in PERCENT for the AASHTO minimum radius (default 8)"),
  minReverseTangent: z.number().optional().describe("check_alignment: shortest tangent allowed between reverse curves, drawing units"),
  brokenBackSeconds: z.number().optional().describe("check_alignment: broken-back guideline in seconds of travel (default 6)"),
  checkTangents: z.boolean().optional(),
  checkCurves: z.boolean().optional(),
  checkSpirals: z.boolean().optional(),
  alignmentName: z.string().optional(),
  profileName: z.string().optional(),
  maxGrade: z.number().optional().describe("check_profile: steepest grade allowed, in PERCENT (6 for 6 %)"),
  minGrade: z.number().optional().describe("check_profile: flattest tangent grade allowed for drainage, in PERCENT (0.5 for 0.5 %)"),
  maxGradeBreak: z.number().optional().describe("check_profile: largest grade change allowed without a vertical curve, in PERCENT (default 0.5)"),
  minKValue: z.number().optional(),
  minCover: z.number().optional(),
  maxCover: z.number().optional().describe("check_pipe_network: the most cover allowed over a pipe, drawing units"),
  maxSlope: z.number().optional().describe(`check_pipe_network: ${PIPE_MAX_SLOPE_NOTE}`),
  minSlope: z.number().optional().describe(`check_pipe_network: ${PIPE_MIN_SLOPE_NOTE}`),
  minVelocity: z.number().optional(),
  maxVelocity: z.number().optional(),
  spikeThreshold: z.number().optional(),
  flatTriangleThreshold: z.number().optional(),
  outputPath: z.string().optional(),
  overwrite: z.boolean().optional(),
  pathLayers: z.array(z.string()).optional().describe("clearance_check: layers of the path, * and ? allowed (default ATR*, Vehicle Tracking's swept paths)"),
  obstacleLayers: z.array(z.string()).optional().describe("clearance_check: layers of what the path must clear (kerbs, buildings, poles), * and ? allowed"),
  minClearance: z.number().nonnegative().optional().describe("clearance_check: list every path closer than this, drawing units"),
  sampleSpacing: z.number().positive().optional().describe("clearance_check: how far apart the path is measured along (default its length / 200)"),
  includeAlignments: z.boolean().optional(),
  includeProfiles: z.boolean().optional().describe(`generate_report: ${INCLUDE_PROFILES_NOTE}`),
  includeCorridors: z.boolean().optional(),
  includePipeNetworks: z.boolean().optional(),
  includeSurfaces: z.boolean().optional(),
  includeLabels: z.boolean().optional(),
};

/**
 * `audit_drawing`: a whole-drawing health check to run before working in a drawing - units, coordinate system, xrefs
 * and whether each resolved, and per object kind the data-shortcut references that are stale or broken and the
 * surfaces and corridors that are out of date. Unreadable parts are reported as unknown, never as fine. Up to
 * `exampleLimit` (default 50) problems are named.
 */
const QcAuditDrawingArgsSchema = z.object({
  action: z.literal("audit_drawing"),
  exampleLimit: z.number().int().min(0).max(200).optional(),
});

/**
 * `check_alignment`: zero-length or invalid lines, curves and spirals, read per sub-entity. With `designSpeed` (mph in
 * a drawing in feet, km/h otherwise): curves under AASHTO 2018's minimum radius at `maxSuperelevation` percent
 * (default 8) and broken-back curves (a tangent between same-direction curves shorter than `brokenBackSeconds`,
 * default 6, of travel). With `minReverseTangent`: short tangents between reverse curves. The answer's `criteria`
 * says what was checked and on what basis.
 */
const QcAlignmentArgsSchema = z.object({
  action: z.literal("check_alignment"),
  name: z.string(),
  designSpeed: z.number().positive().optional(),
  maxSuperelevation: z.number().min(0).max(16).optional(),
  minReverseTangent: z.number().nonnegative().optional(),
  brokenBackSeconds: z.number().positive().max(30).optional(),
  checkTangents: z.boolean().optional(),
  checkCurves: z.boolean().optional(),
  checkSpirals: z.boolean().optional(),
});

/**
 * `check_profile`, grades in PERCENT (6 for 6 %; it used to be a fraction, which nothing told the AI, so 6 found
 * nothing): grades above `maxGrade`, tangents flatter than `minGrade` (drainage), vertical curves with K below
 * `minKValue`, with `designSpeed` curves shorter than AASHTO's minimum (0.6 V m, 3 V ft), and tangents meeting with a
 * grade change above `maxGradeBreak` (default 0.5) and no vertical curve. A ground (EG) profile skips the minimum
 * grade and grade breaks.
 */
const QcProfileArgsSchema = z.object({
  action: z.literal("check_profile"),
  alignmentName: z.string(),
  profileName: z.string(),
  maxGrade: z.number().positive().max(100).optional(),
  minGrade: z.number().nonnegative().max(100).optional(),
  maxGradeBreak: z.number().nonnegative().max(100).optional(),
  minKValue: z.number().positive().optional(),
  designSpeed: z.number().positive().optional(),
});

/** `check_corridor`: checks one corridor by name (qcCheckCorridor); no limits to pass. */
const QcCorridorArgsSchema = z.object({
  action: z.literal("check_corridor"),
  name: z.string(),
});

/**
 * `check_pipe_network`: each pipe of a gravity network against the limits given: slopes in PERCENT (sent to the
 * plugin as a ratio), cover in drawing units. Cover is the value stored on the pipe. Civil 3D stores no velocity, so a
 * velocity limit only answers "pipe_velocity_unknown" (hydraulic_analysis works velocities out).
 */
const QcPipeNetworkArgsSchema = z.object({
  action: z.literal("check_pipe_network"),
  name: z.string(),
  minCover: z.number().nonnegative().optional(),
  maxCover: z.number().positive().optional(),
  maxSlope: z.number().positive().optional().describe(PIPE_MAX_SLOPE_NOTE),
  minSlope: z.number().nonnegative().optional().describe(PIPE_MIN_SLOPE_NOTE),
  minVelocity: z.number().nonnegative().optional(),
  maxVelocity: z.number().positive().optional(),
});

/**
 * `check_surface`: sanity checks from the surface's general properties (no points, no triangles, an elevation range
 * over ten times `spikeThreshold`, a flat or near-zero surface). It doesn't look at single triangles.
 */
const QcSurfaceArgsSchema = z.object({
  action: z.literal("check_surface"),
  name: z.string(),
  spikeThreshold: z.number().positive().optional(),
  flatTriangleThreshold: z.number().nonnegative().optional(),
});

/**
 * `generate_report`: runs simpler versions of the checks over every object of the included kinds and writes a .txt
 * report to `outputPath` (inside the export roots, FileBoundary.cs; an existing file only with `overwrite`). The
 * drawing isn't changed.
 */
const QcReportArgsSchema = z.object({
  action: z.literal("generate_report"),
  outputPath: z.string(),
  overwrite: z.boolean().optional(),
  includeAlignments: z.boolean().optional(),
  includeProfiles: z.boolean().optional().describe(INCLUDE_PROFILES_NOTE),
  includeCorridors: z.boolean().optional(),
  includePipeNetworks: z.boolean().optional(),
  includeSurfaces: z.boolean().optional(),
  includeLabels: z.boolean().optional(),
});

/**
 * The QC domain: `civil3d_qc` (checks of an alignment, profile, corridor, pipe network or surface, and the QC
 * report file) and its aliases. Every action is one call to QcCommands.cs; each check answers with findings
 * (severity, type, message). The report writes a .txt file through FileBoundary. Label and layer checks are in the
 * standards domain. Listed in toolManifest.ts; exposures[0] is the canonical tool.
 */
export const QC_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "qc",
  actions: {
    audit_drawing: {
      action: "audit_drawing",
      inputSchema: QcAuditDrawingArgsSchema,
      responseSchema: GenericQcResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcAuditDrawing"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcAuditDrawing", { exampleLimit: args.exampleLimit ?? 50 }),
      ),
    },
    check_alignment: {
      action: "check_alignment",
      inputSchema: QcAlignmentArgsSchema,
      responseSchema: GenericQcResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcCheckAlignment"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcCheckAlignment", {
          name: args.name,
          designSpeed: args.designSpeed ?? null,
          maxSuperelevation: args.maxSuperelevation ?? null,
          minReverseTangent: args.minReverseTangent ?? null,
          brokenBackSeconds: args.brokenBackSeconds ?? null,
          checkTangents: args.checkTangents ?? true,
          checkCurves: args.checkCurves ?? true,
          checkSpirals: args.checkSpirals ?? true,
        }),
      ),
    },
    check_profile: {
      action: "check_profile",
      inputSchema: QcProfileArgsSchema,
      responseSchema: GenericQcResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcCheckProfile"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcCheckProfile", {
          alignmentName: args.alignmentName,
          profileName: args.profileName,
          maxGradePercent: args.maxGrade ?? null,
          minGradePercent: args.minGrade ?? null,
          maxGradeBreakPercent: args.maxGradeBreak ?? null,
          minKValue: args.minKValue ?? null,
          designSpeed: args.designSpeed ?? null,
        }),
      ),
    },
    check_corridor: {
      action: "check_corridor",
      inputSchema: QcCorridorArgsSchema,
      responseSchema: GenericQcResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcCheckCorridor"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcCheckCorridor", { name: args.name }),
      ),
    },
    check_pipe_network: {
      action: "check_pipe_network",
      inputSchema: QcPipeNetworkArgsSchema,
      responseSchema: GenericQcResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcCheckPipeNetwork"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcCheckPipeNetwork", {
          name: args.name,
          minCover: args.minCover ?? null,
          maxCover: args.maxCover ?? null,
          maxSlope: percentToRatio(args.maxSlope),
          minSlope: percentToRatio(args.minSlope),
          minVelocity: args.minVelocity ?? null,
          maxVelocity: args.maxVelocity ?? null,
        }),
      ),
    },
    check_surface: {
      action: "check_surface",
      inputSchema: QcSurfaceArgsSchema,
      responseSchema: GenericQcResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcCheckSurface"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcCheckSurface", {
          name: args.name,
          spikeThreshold: args.spikeThreshold ?? null,
          flatTriangleThreshold: args.flatTriangleThreshold ?? null,
        }),
      ),
    },
    // The least plan distance from path layers (swept paths) to obstacle layers; changes nothing.
    clearance_check: {
      action: "clearance_check",
      inputSchema: z.object({
        action: z.literal("clearance_check"),
        obstacleLayers: z.array(z.string().min(1)).min(1),
        pathLayers: z.array(z.string().min(1)).optional(),
        minClearance: z.number().nonnegative().optional(),
        sampleSpacing: z.number().positive().optional(),
      }),
      responseSchema: GenericQcResponseSchema,
      capabilities: ["query", "analyze"],
      requiresActiveDrawing: true,
      safeForRetry: true,
      pluginMethods: ["qcClearanceCheck"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcClearanceCheck", {
          obstacleLayers: args.obstacleLayers,
          pathLayers: args.pathLayers,
          minClearance: args.minClearance,
          sampleSpacing: args.sampleSpacing,
        }),
      ),
    },
    // Writes a text file (inside the export roots), so it is declared "export" and needs the user's approval.
    generate_report: {
      action: "generate_report",
      inputSchema: QcReportArgsSchema,
      responseSchema: GenericQcResponseSchema,
      // Writes a file: "export" makes it need the user's approval, as every other file-writing action does.
      capabilities: ["query", "analyze", "generate", "export"],
      requiresActiveDrawing: true,
      safeForRetry: false,
      pluginMethods: ["qcReportGenerate"],
      execute: async (args) => await withApplicationConnection(
        async (appClient) => await appClient.sendCommand("qcReportGenerate", {
          outputPath: args.outputPath,
          overwrite: args.overwrite ?? false,
          includeAlignments: args.includeAlignments ?? true,
          // On by default here, off in the plugin: see INCLUDE_PROFILES_NOTE.
          includeProfiles: args.includeProfiles ?? true,
          includeCorridors: args.includeCorridors ?? true,
          includePipeNetworks: args.includePipeNetworks ?? true,
          includeSurfaces: args.includeSurfaces ?? true,
          includeLabels: args.includeLabels ?? true,
        }),
      ),
    },
  },
  exposures: [
    {
      toolName: "civil3d_qc",
      displayName: "Civil 3D QC",
      description: "Runs Civil 3D quality-control checks for alignments, profiles, corridors, pipe networks, surfaces, and consolidated QC reporting through a single domain tool. audit_drawing is a whole-drawing health check worth running before working in a drawing: unresolved xrefs, stale or broken data-shortcut references, out-of-date surfaces and corridors, units and coordinate system. clearance_check measures the least plan distance from objects on path layers (default ATR*, Vehicle Tracking's swept paths) to objects on obstacle layers, and lists every path closer than minClearance.",
      inputShape: canonicalQcInputShape,
      supportedActions: [
        "audit_drawing",
        "check_alignment",
        "check_profile",
        "check_corridor",
        "check_pipe_network",
        "check_surface",
        "generate_report",
        "clearance_check",
      ],
      resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }),
    },
    {
      toolName: "civil3d_qc_check_alignment",
      displayName: "Civil 3D QC Check Alignment",
      description: "Checks a Civil 3D alignment: zero-length or invalid pieces, and with designSpeed AASHTO 2018 minimum radius and broken-back curves; with minReverseTangent short tangents between reverse curves.",
      inputShape: {
        name: z.string(),
        designSpeed: z.number().positive().optional().describe("mph in a drawing in feet, km/h otherwise"),
        maxSuperelevation: z.number().min(0).max(16).optional().describe("maximum superelevation in PERCENT for the minimum radius (default 8)"),
        minReverseTangent: z.number().nonnegative().optional().describe("shortest tangent allowed between reverse curves, drawing units"),
        brokenBackSeconds: z.number().positive().max(30).optional().describe("broken-back guideline in seconds of travel (default 6)"),
        checkTangents: z.boolean().optional(),
        checkCurves: z.boolean().optional(),
        checkSpirals: z.boolean().optional(),
      },
      supportedActions: ["check_alignment"],
      resolveAction: (rawArgs) => ({
        action: "check_alignment",
        args: {
          action: "check_alignment",
          name: rawArgs.name,
          designSpeed: rawArgs.designSpeed,
          maxSuperelevation: rawArgs.maxSuperelevation,
          minReverseTangent: rawArgs.minReverseTangent,
          brokenBackSeconds: rawArgs.brokenBackSeconds,
          checkTangents: rawArgs.checkTangents,
          checkCurves: rawArgs.checkCurves,
          checkSpirals: rawArgs.checkSpirals,
        },
      }),
    },
    {
      toolName: "civil3d_qc_check_profile",
      displayName: "Civil 3D QC Check Profile",
      description: "Checks a Civil 3D profile, grades in PERCENT: steepest and flattest grades, K values, with designSpeed AASHTO's minimum vertical curve length, and grade breaks without a vertical curve.",
      inputShape: {
        alignmentName: z.string(),
        profileName: z.string(),
        maxGrade: z.number().positive().max(100).optional().describe("steepest grade allowed, in PERCENT (6 for 6 %)"),
        minGrade: z.number().nonnegative().max(100).optional().describe("flattest tangent grade allowed for drainage, in PERCENT"),
        maxGradeBreak: z.number().nonnegative().max(100).optional().describe("largest grade change allowed without a vertical curve, in PERCENT (default 0.5)"),
        minKValue: z.number().positive().optional(),
        designSpeed: z.number().positive().optional().describe("mph in a drawing in feet, km/h otherwise"),
      },
      supportedActions: ["check_profile"],
      resolveAction: (rawArgs) => ({
        action: "check_profile",
        args: {
          action: "check_profile",
          alignmentName: rawArgs.alignmentName,
          profileName: rawArgs.profileName,
          maxGrade: rawArgs.maxGrade,
          minGrade: rawArgs.minGrade,
          maxGradeBreak: rawArgs.maxGradeBreak,
          minKValue: rawArgs.minKValue,
          designSpeed: rawArgs.designSpeed,
        },
      }),
    },
    {
      toolName: "civil3d_qc_check_corridor",
      displayName: "Civil 3D QC Check Corridor",
      description: "Runs QC checks on a Civil 3D corridor.",
      inputShape: { name: z.string() },
      supportedActions: ["check_corridor"],
      resolveAction: (rawArgs) => ({
        action: "check_corridor",
        args: { action: "check_corridor", name: rawArgs.name },
      }),
    },
    {
      toolName: "civil3d_qc_check_pipe_network",
      displayName: "Civil 3D QC Check Pipe Network",
      description: "Runs QC checks on a Civil 3D pipe network: slopes in PERCENT, cover and velocity in drawing units.",
      inputShape: {
        name: z.string(),
        minCover: z.number().nonnegative().optional(),
        maxCover: z.number().positive().optional(),
        maxSlope: z.number().positive().optional().describe(PIPE_MAX_SLOPE_NOTE),
        minSlope: z.number().nonnegative().optional().describe(PIPE_MIN_SLOPE_NOTE),
        minVelocity: z.number().nonnegative().optional(),
        maxVelocity: z.number().positive().optional(),
      },
      supportedActions: ["check_pipe_network"],
      resolveAction: (rawArgs) => ({
        action: "check_pipe_network",
        args: {
          action: "check_pipe_network",
          name: rawArgs.name,
          minCover: rawArgs.minCover,
          maxCover: rawArgs.maxCover,
          maxSlope: rawArgs.maxSlope,
          minSlope: rawArgs.minSlope,
          minVelocity: rawArgs.minVelocity,
          maxVelocity: rawArgs.maxVelocity,
        },
      }),
    },
    {
      toolName: "civil3d_qc_check_surface",
      displayName: "Civil 3D QC Check Surface",
      description: "Runs QC checks on a Civil 3D TIN surface.",
      inputShape: {
        name: z.string(),
        spikeThreshold: z.number().positive().optional(),
        flatTriangleThreshold: z.number().nonnegative().optional(),
      },
      supportedActions: ["check_surface"],
      resolveAction: (rawArgs) => ({
        action: "check_surface",
        args: {
          action: "check_surface",
          name: rawArgs.name,
          spikeThreshold: rawArgs.spikeThreshold,
          flatTriangleThreshold: rawArgs.flatTriangleThreshold,
        },
      }),
    },
    {
      toolName: "civil3d_qc_report_generate",
      displayName: "Civil 3D QC Report Generate",
      description: "Runs a full QC pass over the active drawing and writes a consolidated report to disk.",
      inputShape: {
        outputPath: z.string(),
        overwrite: z.boolean().optional(),
        includeAlignments: z.boolean().optional(),
        includeProfiles: z.boolean().optional().describe(INCLUDE_PROFILES_NOTE),
        includeCorridors: z.boolean().optional(),
        includePipeNetworks: z.boolean().optional(),
        includeSurfaces: z.boolean().optional(),
        includeLabels: z.boolean().optional(),
      },
      supportedActions: ["generate_report"],
      resolveAction: (rawArgs) => ({
        action: "generate_report",
        args: {
          action: "generate_report",
          outputPath: rawArgs.outputPath,
          overwrite: rawArgs.overwrite,
          includeAlignments: rawArgs.includeAlignments,
          includeProfiles: rawArgs.includeProfiles,
          includeCorridors: rawArgs.includeCorridors,
          includePipeNetworks: rawArgs.includePipeNetworks,
          includeSurfaces: rawArgs.includeSurfaces,
          includeLabels: rawArgs.includeLabels,
        },
      }),
    },
  ],
};
