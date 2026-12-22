// Intersection domain: the `civil3d_intersection` tool plus the aliases `civil3d_intersection_list` and
// `civil3d_intersection_get`. Listed in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts).
// Read-only: list -> listIntersections, get -> getIntersection, both in IntersectionCommands.cs; no approval.
// Creating intersections is not offered because the managed API doesn't expose it (see the tool description).
// Its catalog domain is "alignment" (there is no separate "intersection" ToolDomain), so the catalog and the
// orchestrator group it with alignments.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const GenericResponseSchema = z.object({}).passthrough();

const IntersectionListArgs = z.object({ action: z.literal("list") });
const IntersectionGetArgs = z.object({ action: z.literal("get"), name: z.string(), includeCorridorInfo: z.boolean().optional(), includeCurbReturns: z.boolean().optional() });

export const INTERSECTION_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "alignment",
  actions: {
    list: { action: "list", inputSchema: IntersectionListArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["listIntersections"], execute: async () => await withApplicationConnection(async (appClient) => await appClient.sendCommand("listIntersections", {})) },
    get: { action: "get", inputSchema: IntersectionGetArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["getIntersection"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("getIntersection", { name: args.name, includeCorridorInfo: args.includeCorridorInfo ?? false, includeCurbReturns: args.includeCurbReturns ?? false })) },
  },
  exposures: [
    { toolName: "civil3d_intersection", displayName: "Civil 3D Intersection", description: "Lists and inspects Civil 3D intersections. Creation remains available through Civil 3D's native Create Intersection command, which is not exposed by the managed API.", inputShape: { action: z.enum(["list", "get"]), name: z.string().optional(), includeCorridorInfo: z.boolean().optional(), includeCurbReturns: z.boolean().optional() }, supportedActions: ["list", "get"], resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }) },
    { toolName: "civil3d_intersection_list", displayName: "Civil 3D Intersection List", description: "Lists intersections in the active drawing.", inputShape: {}, supportedActions: ["list"], resolveAction: (rawArgs) => ({ action: "list", args: { action: "list", ...rawArgs } }) },
    { toolName: "civil3d_intersection_get", displayName: "Civil 3D Intersection Get", description: "Gets detailed intersection properties.", inputShape: { name: z.string(), includeCorridorInfo: z.boolean().optional(), includeCurbReturns: z.boolean().optional() }, supportedActions: ["get"], resolveAction: (rawArgs) => ({ action: "get", args: { action: "get", ...rawArgs } }) },
  ],
};
