// Slope analysis domain: canonical tool `civil3d_slope_analysis`, alias `civil3d_slope_geometry_calculate`. Listed in
// MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts) and run by domainRuntime.ts. Its one action is a read-only query (no
// approval) forwarded to SlopeAnalysisCommands.cs; Node only fills defaults (2:1 cut, 3:1 fill, 10-unit interval).
// Geotechnical stability is deliberately not offered (see the tool description).
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const GenericResponseSchema = z.object({}).passthrough();
/** The plugin offsets the hinge point by roadwayWidth from the centreline, so it is a half width, whatever the name says. */
const ROADWAY_HALF_WIDTH_NOTE = "HALF width: the distance from the centreline to the edge where the side slope starts, drawing units (default 0). For a 24 ft road give 12.";

const SlopeGeometryArgs = z.object({ action: z.literal("geometry_calculate"), alignmentName: z.string().optional(), profileName: z.string().optional(), surfaceName: z.string().optional(), cutSlopeRatio: z.number().positive().optional(), fillSlopeRatio: z.number().positive().optional(), benchWidth: z.number().nonnegative().optional(), benchHeightInterval: z.number().positive().optional(), stationStart: z.number().optional(), stationEnd: z.number().optional(), stationInterval: z.number().positive().optional(), roadwayWidth: z.number().nonnegative().optional().describe(ROADWAY_HALF_WIDTH_NOTE) });

export const SLOPE_ANALYSIS_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "slope_analysis",
  actions: {
    // geometry_calculate: daylight and bench geometry along an alignment/profile against a surface (calculateSlopeGeometry); read-only.
    geometry_calculate: { action: "geometry_calculate", inputSchema: SlopeGeometryArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["calculateSlopeGeometry"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("calculateSlopeGeometry", { alignmentName: args.alignmentName ?? null, profileName: args.profileName ?? null, surfaceName: args.surfaceName ?? null, cutSlopeRatio: args.cutSlopeRatio ?? 2.0, fillSlopeRatio: args.fillSlopeRatio ?? 3.0, benchWidth: args.benchWidth ?? 0, benchHeightInterval: args.benchHeightInterval ?? 20, stationStart: args.stationStart ?? null, stationEnd: args.stationEnd ?? null, stationInterval: args.stationInterval ?? 10, roadwayWidth: args.roadwayWidth ?? null })) },
  },
  exposures: [
    { toolName: "civil3d_slope_analysis", displayName: "Civil 3D Slope Analysis", description: "Calculates slope geometry through a single domain tool. Geotechnical stability checks require an engineer-approved external analysis model and are not advertised as a Civil 3D managed-API operation.", inputShape: { action: z.enum(["geometry_calculate"]), alignmentName: z.string().optional(), profileName: z.string().optional(), surfaceName: z.string().optional(), cutSlopeRatio: z.number().optional(), fillSlopeRatio: z.number().optional(), benchWidth: z.number().optional(), benchHeightInterval: z.number().optional(), stationStart: z.number().optional(), stationEnd: z.number().optional(), stationInterval: z.number().positive().optional(), roadwayWidth: z.number().optional().describe(ROADWAY_HALF_WIDTH_NOTE) }, supportedActions: ["geometry_calculate"],
      // Listed so the catalog has this one action as a route (2026-12-10, from the server audit: a single action got
      // only an "execute" route, so civil3d_orchestrate sent no action and toolAction geometry_calculate wasn't found).
      operations: ["geometry_calculate"], resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }) },
    { toolName: "civil3d_slope_geometry_calculate", displayName: "Civil 3D Slope Geometry Calculate", description: "Calculates daylight and slope geometry along an alignment.", inputShape: { alignmentName: z.string().optional(), profileName: z.string().optional(), surfaceName: z.string().optional(), cutSlopeRatio: z.number().positive().optional(), fillSlopeRatio: z.number().positive().optional(), benchWidth: z.number().nonnegative().optional(), benchHeightInterval: z.number().positive().optional(), stationStart: z.number().optional(), stationEnd: z.number().optional(), stationInterval: z.number().positive().optional(), roadwayWidth: z.number().nonnegative().optional().describe(ROADWAY_HALF_WIDTH_NOTE) }, supportedActions: ["geometry_calculate"], resolveAction: (rawArgs) => ({ action: "geometry_calculate", args: { action: "geometry_calculate", ...rawArgs } }) },
  ],
};
