// Intersection domain: the `civil3d_intersection` tool plus the aliases `civil3d_intersection_list` and
// `civil3d_intersection_get`. Listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts).
// list -> listIntersections and get -> getIntersection (IntersectionCommands.cs) are reads; create -> createIntersection
// (IntersectionCreator.cs) needs approval. The API can't make an intersection, so that one runs Civil 3D's own wizard
// out of sight.
// Its catalog domain is "alignment" (there is no separate "intersection" ToolDomain), so the catalog and the
// orchestrator group it with alignments.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const GenericResponseSchema = z.object({}).passthrough();

const IntersectionListArgs = z.object({ action: z.literal("list") });
const IntersectionGetArgs = z.object({ action: z.literal("get"), name: z.string(), includeCorridorInfo: z.boolean().optional(), includeCurbReturns: z.boolean().optional() });

const width = z.number().positive().optional();
const slope = z.number().min(-20).max(20).optional();
/** What create takes besides the two roads; what is left out is the drawing's own command setting. */
const createShape = {
  x: z.number().optional().describe("create: with y, which crossing, when the roads meet more than once"),
  y: z.number().optional(),
  crowns: z.enum(["main_road", "all"]).optional().describe("create: main_road (default) bends the side road to the main road's crown; all keeps both crowns"),
  mainLeftWidth: width.describe("create: centerline to edge of pavement; also mainRightWidth, sideLeftWidth, sideRightWidth"),
  mainRightWidth: width,
  sideLeftWidth: width,
  sideRightWidth: width,
  curbRadius: width.describe("create: curb return radius"),
  mainSlopePercent: slope.describe("create: cross slope of the main road, -2 falls to the outside; sideSlopePercent likewise"),
  sideSlopePercent: slope,
  createCorridor: z.boolean().optional().describe("create: default true, with Civil 3D's own intersection assemblies"),
  surfaceName: z.string().min(1).optional().describe("create: the surface the corridor daylights to; needed when the drawing has several"),
};
const IntersectionCreateArgs = z.object({ action: z.literal("create"), mainRoadAlignment: z.string().min(1), intersectingRoadAlignment: z.string().min(1), name: z.string().min(1).optional(), ...createShape });
const IntersectionCreateResponse = z.object({ created: z.boolean(), name: z.string(), handle: z.string() }).passthrough();

export const INTERSECTION_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "alignment",
  actions: {
    list: { action: "list", inputSchema: IntersectionListArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["listIntersections"], execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listIntersections", {})) },
    get: { action: "get", inputSchema: IntersectionGetArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["getIntersection"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getIntersection", { name: args.name, includeCorridorInfo: args.includeCorridorInfo ?? false, includeCurbReturns: args.includeCurbReturns ?? false })) },
    create: {
      action: "create", inputSchema: IntersectionCreateArgs, responseSchema: IntersectionCreateResponse, capabilities: ["create"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["createIntersection"],
      execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("createIntersection", {
        mainRoadAlignment: args.mainRoadAlignment, intersectingRoadAlignment: args.intersectingRoadAlignment, name: args.name, x: args.x, y: args.y, crowns: args.crowns,
        mainLeftWidth: args.mainLeftWidth, mainRightWidth: args.mainRightWidth, sideLeftWidth: args.sideLeftWidth, sideRightWidth: args.sideRightWidth,
        curbRadius: args.curbRadius, mainSlopePercent: args.mainSlopePercent, sideSlopePercent: args.sideSlopePercent, createCorridor: args.createCorridor, surfaceName: args.surfaceName,
      })),
    },
  },
  exposures: [
    { toolName: "civil3d_intersection", displayName: "Civil 3D Intersection", description: "Lists, inspects and creates Civil 3D intersections. create makes one where mainRoadAlignment (it has to run through) and intersectingRoadAlignment (it crosses or ends there) meet: edges, curb returns, their profiles and, unless createCorridor=false, a corridor with Civil 3D's own assemblies. Both roads need one design profile, and the side road's is changed near the crossing to meet the main road: tell the user before, and what sideProfileChanged says after. One undo step.", inputShape: { action: z.enum(["list", "get", "create"]), name: z.string().optional(), includeCorridorInfo: z.boolean().optional(), includeCurbReturns: z.boolean().optional(), mainRoadAlignment: z.string().optional().describe("create: the road that runs through"), intersectingRoadAlignment: z.string().optional().describe("create: the road that crosses it or ends on it"), ...createShape }, supportedActions: ["list", "get", "create"], resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }) },
    { toolName: "civil3d_intersection_list", displayName: "Civil 3D Intersection List", description: "Lists intersections in the active drawing.", inputShape: {}, supportedActions: ["list"], resolveAction: (rawArgs) => ({ action: "list", args: { action: "list", ...rawArgs } }) },
    { toolName: "civil3d_intersection_get", displayName: "Civil 3D Intersection Get", description: "Gets detailed intersection properties.", inputShape: { name: z.string(), includeCorridorInfo: z.boolean().optional(), includeCurbReturns: z.boolean().optional() }, supportedActions: ["get"], resolveAction: (rawArgs) => ({ action: "get", args: { action: "get", ...rawArgs } }) },
  ],
};
