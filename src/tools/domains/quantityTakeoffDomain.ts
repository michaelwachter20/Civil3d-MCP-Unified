// Quantity takeoff domain: canonical tool `civil3d_quantity_takeoff`, aliases `civil3d_qty_*` (one per action). Listed
// in MIGRATED_DOMAIN_DEFINITIONS (toolManifest.ts) and run by domainRuntime.ts. Every action is one call to
// QuantityCommands.cs (`qty*` methods). All are read-only queries except `export_to_csv`, which writes a CSV file
// through the plugin's FileBoundary (export capability, so approvalPolicy requires an approvalToken), and
// `compute_materials`, which adds a QTO material list to the drawing (create, approval, one undo step). Node only
// validates input (a region polygon needs at least 3 points, an export needs at least one section) and fills defaults.
import { z } from "zod";
import { withApplicationConnection } from "../../utils/ConnectionManager.js";
import type { DomainToolDefinition } from "../domainRuntime.js";

const GenericResponseSchema = z.object({}).passthrough();
const RegionSchema = z.array(z.object({ x: z.number(), y: z.number() }));

// surface_volume takes no corridorName: the plugin only echoed it back (the volume is always between the two surfaces).
// The part counted is the whole overlap, a `region` polygon, or a strip along an alignment (stations and widths).
const QtySurfaceVolumeArgs = z.object({ action: z.literal("surface_volume"), baseSurface: z.string(), comparisonSurface: z.string(), region: RegionSchema.optional(), alignmentName: z.string().min(1).optional(), startStation: z.number().finite().optional(), endStation: z.number().finite().optional(), leftWidth: z.number().nonnegative().optional(), rightWidth: z.number().nonnegative().optional(), cutFactor: z.number().positive().optional(), fillFactor: z.number().positive().optional() }).superRefine((v, ctx) => {
  const strip = [v.alignmentName, v.startStation, v.endStation, v.leftWidth, v.rightWidth];
  if (strip.some((item) => item !== undefined)) {
    if (v.region != null) ctx.addIssue({ code: z.ZodIssueCode.custom, message: "Give region or a station range, not both", path: ["region"] });
    if (v.alignmentName === undefined || v.leftWidth === undefined || v.rightWidth === undefined) ctx.addIssue({ code: z.ZodIssueCode.custom, message: "A station range needs alignmentName, leftWidth and rightWidth", path: ["alignmentName"] });
  }
  if (v.region != null && v.region.length < 3) ctx.addIssue({ code: z.ZodIssueCode.custom, message: "region polygon must contain at least 3 points", path: ["region"] });
});
const QtyPipeNetworkLengthsArgs = z.object({ action: z.literal("pipe_network_lengths"), name: z.string(), groupBySize: z.boolean().optional(), groupByMaterial: z.boolean().optional() });
const QtyPressureNetworkLengthsArgs = z.object({ action: z.literal("pressure_network_lengths"), name: z.string(), groupBySize: z.boolean().optional(), groupByMaterial: z.boolean().optional() });
const QtyParcelAreasArgs = z.object({ action: z.literal("parcel_areas"), siteName: z.string().optional(), parcelNames: z.array(z.string()).optional() });
const QtyAlignmentLengthsArgs = z.object({ action: z.literal("alignment_lengths"), names: z.array(z.string()).optional(), startStation: z.number().optional(), endStation: z.number().optional() });
const QtyPointCountByGroupArgs = z.object({ action: z.literal("point_count_by_group"), groupNames: z.array(z.string()).optional() });
/**
 * export_to_csv's include flags, each defaulting as QuantityCommands.QtyExportToCsvAsync does: alignment lengths on,
 * everything else off. They used to be sent as false when left out, which turned the alignment section off too, so a
 * call with only outputPath wrote an empty CSV; a call that leaves every section off is now refused instead.
 */
const EXPORT_INCLUDE_DEFAULTS = {
  includeCorridorVolumes: false,
  includeSurfaceVolumes: false,
  includePipeNetworks: false,
  includePressureNetworks: false,
  includeParcelAreas: false,
  includeAlignmentLengths: true,
} as const;
type ExportIncludeFlag = keyof typeof EXPORT_INCLUDE_DEFAULTS;

/** The include flags of an export_to_csv call with the plugin's defaults filled in. */
function exportIncludeFlags(args: Partial<Record<ExportIncludeFlag, boolean | undefined>>): Record<ExportIncludeFlag, boolean> {
  const flags = { ...EXPORT_INCLUDE_DEFAULTS } as Record<ExportIncludeFlag, boolean>;
  for (const key of Object.keys(EXPORT_INCLUDE_DEFAULTS) as ExportIncludeFlag[]) flags[key] = args[key] ?? EXPORT_INCLUDE_DEFAULTS[key];
  return flags;
}

const QtyExportToCsvArgs = z.object({ action: z.literal("export_to_csv"), outputPath: z.string(), overwrite: z.boolean().optional(), includeCorridorVolumes: z.boolean().optional(), includeSurfaceVolumes: z.boolean().optional(), includePipeNetworks: z.boolean().optional(), includePressureNetworks: z.boolean().optional(), includeParcelAreas: z.boolean().optional(), includeAlignmentLengths: z.boolean().optional().describe("export_to_csv: alignment lengths section (default true; the other include flags default false)"), corridorName: z.string().optional(), baseSurface: z.string().optional(), comparisonSurface: z.string().optional() })
  .refine((v) => Object.values(exportIncludeFlags(v)).some(Boolean), {
    message: "Every section is off, so the CSV would be empty: set at least one include flag to true (includeAlignmentLengths is on unless set to false).",
    path: ["includeAlignmentLengths"],
  });
const QtyCorridorVolumesArgs = z.object({ action: z.literal("corridor_volumes"), name: z.string() });
const QtyMaterialListsArgs = z.object({ action: z.literal("material_lists"), corridorName: z.string() });
/**
 * `compute_materials`: Compute Materials for earthwork. Adds a QTO material list to a sample-line group of the alignment
 * (existing ground as the base, the design surface as the comparison; both must be sampled in the group) and returns
 * Civil 3D's cut and fill totals and the areas at each sample line (QuantityCommands.QtyComputeMaterialsAsync).
 */
const QtyComputeMaterialsArgs = z.object({ action: z.literal("compute_materials"), alignmentName: z.string(), existingSurface: z.string(), designSurface: z.string(), sampleLineGroupName: z.string().optional(), listName: z.string().min(1).optional(), materialName: z.string().min(1).optional() });
/**
 * `earthwork_summary`: whole-surface cut and fill from a TIN volume surface. It takes no alignment or stations: the
 * plugin refuses them (the TIN volume API can't clip by station), so they aren't offered; volumes along an alignment
 * are earthwork_by_sections.
 */
const QtyEarthworkSummaryArgs = z.object({ action: z.literal("earthwork_summary"), baseSurface: z.string(), designSurface: z.string() });
/**
 * `earthwork_by_sections`: average-end-area cut and fill along `alignmentName` between `baseSurface` (existing ground)
 * and `designSurface`, from sections every `interval` across `leftWidth` / `rightWidth` (drawing units), with no sample
 * lines (QuantityCommands.QtyEarthworkBySectionsAsync, EarthworkMath; idea from the review of arihov/civil3d-mcp-bridge,
 * MIT). Read-only. An independent check on the TIN volume of earthwork_summary.
 */
const QtyEarthworkBySectionsArgs = z.object({ action: z.literal("earthwork_by_sections"), alignmentName: z.string(), baseSurface: z.string(), designSurface: z.string(), interval: z.number().positive(), leftWidth: z.number().nonnegative(), rightWidth: z.number().nonnegative(), startStation: z.number().optional(), endStation: z.number().optional(), cutFactor: z.number().positive().optional(), fillFactor: z.number().positive().optional(), includeStations: z.boolean().optional() });

const canonicalQuantityTakeoffInputShape = {
  action: z.enum(["surface_volume", "pipe_network_lengths", "pressure_network_lengths", "parcel_areas", "alignment_lengths", "point_count_by_group", "export_to_csv", "earthwork_summary", "earthwork_by_sections", "corridor_volumes", "material_lists", "compute_materials"]),
  name: z.string().optional(),
  startStation: z.number().optional().describe("alignment_lengths, earthwork_by_sections, surface_volume with alignmentName (earthwork_summary is whole-surface and takes no stations)"),
  endStation: z.number().optional().describe("alignment_lengths, earthwork_by_sections, surface_volume with alignmentName (earthwork_summary is whole-surface and takes no stations)"),
  baseSurface: z.string().optional(),
  comparisonSurface: z.string().optional(),
  corridorName: z.string().optional().describe("export_to_csv (corridor volumes), material_lists; surface_volume takes none"),
  region: RegionSchema.optional(),
  groupBySize: z.boolean().optional(),
  groupByMaterial: z.boolean().optional(),
  siteName: z.string().optional(),
  parcelNames: z.array(z.string()).optional(),
  names: z.array(z.string()).optional(),
  groupNames: z.array(z.string()).optional(),
  outputPath: z.string().optional(),
  overwrite: z.boolean().optional(),
  includeCorridorVolumes: z.boolean().optional(),
  includeSurfaceVolumes: z.boolean().optional(),
  includePipeNetworks: z.boolean().optional(),
  includePressureNetworks: z.boolean().optional(),
  includeParcelAreas: z.boolean().optional(),
  includeAlignmentLengths: z.boolean().optional().describe("export_to_csv: alignment lengths section (default true; the other include flags default false)"),
  designSurface: z.string().optional(),
  alignmentName: z.string().optional().describe("earthwork_by_sections: the alignment to sample along; surface_volume: count only the strip along it, leftWidth to rightWidth (earthwork_summary is whole-surface and takes none)"),
  interval: z.number().positive().optional().describe("earthwork_by_sections: distance between sections, drawing units"),
  leftWidth: z.number().nonnegative().optional().describe("earthwork_by_sections, surface_volume: width left of the alignment, drawing units"),
  rightWidth: z.number().nonnegative().optional().describe("earthwork_by_sections, surface_volume: width right of the alignment, drawing units"),
  cutFactor: z.number().positive().optional().describe("earthwork_by_sections: factor on cut in the mass ordinate (shrink or swell, default 1); surface_volume: adds adjusted volumes"),
  fillFactor: z.number().positive().optional().describe("earthwork_by_sections: factor on fill in the mass ordinate (default 1); surface_volume: adds adjusted volumes"),
  includeStations: z.boolean().optional().describe("earthwork_by_sections: return the per-station table (default true)"),
  existingSurface: z.string().optional().describe("compute_materials: existing ground (the base surface)"),
  sampleLineGroupName: z.string().optional().describe("compute_materials: the sample-line group (needed when the alignment has more than one)"),
  listName: z.string().optional().describe("compute_materials: the new material list's name (default Earthwork)"),
  materialName: z.string().optional().describe("compute_materials: the earthwork material's name (default Earthworks)"),
};

export const QUANTITY_TAKEOFF_DOMAIN_DEFINITION: DomainToolDefinition = {
  domain: "quantity_takeoff",
  actions: {
    // Read-only quantity queries, one plugin method each: surface_volume (qtySurfaceVolume), pipe_network_lengths
    // (qtyPipeNetworkLengths), pressure_network_lengths (qtyPressureNetworkLengths), parcel_areas (qtyParcelAreas),
    // alignment_lengths (qtyAlignmentLengths), point_count_by_group (qtyPointCountByGroup) and earthwork_summary
    // (qtyEarthworkSummary), corridor_volumes (qtyCorridorVolumes) and material_lists (qtyMaterialListGet).
  // export_to_csv (qtyExportToCsv) writes a file and needs approval.
    surface_volume: { action: "surface_volume", inputSchema: QtySurfaceVolumeArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtySurfaceVolume"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtySurfaceVolume", { baseSurface: args.baseSurface, comparisonSurface: args.comparisonSurface, region: args.region ?? null, alignmentName: args.alignmentName, startStation: args.startStation, endStation: args.endStation, leftWidth: args.leftWidth, rightWidth: args.rightWidth, cutFactor: args.cutFactor, fillFactor: args.fillFactor })) },
    pipe_network_lengths: { action: "pipe_network_lengths", inputSchema: QtyPipeNetworkLengthsArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyPipeNetworkLengths"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyPipeNetworkLengths", { name: args.name, groupBySize: args.groupBySize ?? false, groupByMaterial: args.groupByMaterial ?? false })) },
    pressure_network_lengths: { action: "pressure_network_lengths", inputSchema: QtyPressureNetworkLengthsArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyPressureNetworkLengths"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyPressureNetworkLengths", { name: args.name, groupBySize: args.groupBySize ?? false, groupByMaterial: args.groupByMaterial ?? false })) },
    parcel_areas: { action: "parcel_areas", inputSchema: QtyParcelAreasArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyParcelAreas"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyParcelAreas", { siteName: args.siteName ?? null, parcelNames: args.parcelNames ?? null })) },
    alignment_lengths: { action: "alignment_lengths", inputSchema: QtyAlignmentLengthsArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyAlignmentLengths"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyAlignmentLengths", { names: args.names ?? null, startStation: args.startStation ?? null, endStation: args.endStation ?? null })) },
    point_count_by_group: { action: "point_count_by_group", inputSchema: QtyPointCountByGroupArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyPointCountByGroup"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyPointCountByGroup", { groupNames: args.groupNames ?? null })) },
    export_to_csv: { action: "export_to_csv", inputSchema: QtyExportToCsvArgs, responseSchema: GenericResponseSchema, capabilities: ["export", "generate"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["qtyExportToCsv"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyExportToCsv", { outputPath: args.outputPath, overwrite: args.overwrite ?? false, ...exportIncludeFlags(args), corridorName: args.corridorName ?? null, baseSurface: args.baseSurface ?? null, comparisonSurface: args.comparisonSurface ?? null })) },
    // earthwork_by_sections: average end area from sections sampled across the alignment on both surfaces (no sample
    // lines); read-only, no approval (qtyEarthworkBySections). earthwork_summary sends its alignment and stations
    // always empty: the plugin refuses any of them, and the schema no longer offers them.
    earthwork_by_sections: { action: "earthwork_by_sections", inputSchema: QtyEarthworkBySectionsArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyEarthworkBySections"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyEarthworkBySections", { alignmentName: args.alignmentName, baseSurface: args.baseSurface, designSurface: args.designSurface, interval: args.interval, leftWidth: args.leftWidth, rightWidth: args.rightWidth, startStation: args.startStation ?? null, endStation: args.endStation ?? null, cutFactor: args.cutFactor ?? null, fillFactor: args.fillFactor ?? null, includeStations: args.includeStations ?? true })) },
    earthwork_summary: { action: "earthwork_summary", inputSchema: QtyEarthworkSummaryArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze", "generate"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyEarthworkSummary"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyEarthworkSummary", { baseSurface: args.baseSurface, designSurface: args.designSurface, alignmentName: null, startStation: null, endStation: null, stationInterval: null })) },
    corridor_volumes: { action: "corridor_volumes", inputSchema: QtyCorridorVolumesArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "analyze"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyCorridorVolumes"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyCorridorVolumes", { name: args.name })) },
    compute_materials: { action: "compute_materials", inputSchema: QtyComputeMaterialsArgs, responseSchema: GenericResponseSchema, capabilities: ["create", "analyze"], requiresActiveDrawing: true, safeForRetry: false, pluginMethods: ["qtyComputeMaterials"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyComputeMaterials", { alignmentName: args.alignmentName, existingSurface: args.existingSurface, designSurface: args.designSurface, sampleLineGroupName: args.sampleLineGroupName ?? null, listName: args.listName ?? null, materialName: args.materialName ?? null })) },
    material_lists: { action: "material_lists", inputSchema: QtyMaterialListsArgs, responseSchema: GenericResponseSchema, capabilities: ["query", "inspect"], requiresActiveDrawing: true, safeForRetry: true, pluginMethods: ["qtyMaterialListGet"], execute: async (args) => await withApplicationConnection(async (appClient) => await appClient.sendCommand("qtyMaterialListGet", { corridorName: args.corridorName })) },
  },
  exposures: [
    { toolName: "civil3d_quantity_takeoff", displayName: "Civil 3D Quantity Takeoff", description: "Calculates surface, corridor, network, parcel, alignment, point-group and earthwork quantities, reads a corridor's QTO material lists, and exports a quantity report to CSV. surface_volume can count only a region polygon, or a strip along an alignment between two stations. earthwork_summary is the whole-surface TIN volume; earthwork_by_sections is average end area along an alignment with mass ordinates, balance points and the volume moved between them (no sample lines needed). compute_materials is Compute Materials: it adds an earthwork material list (existing ground against a design surface, both sampled in the alignment's sample-line group) and gives Civil 3D's cut and fill; corridor_volumes reads such lists again.", inputShape: canonicalQuantityTakeoffInputShape, supportedActions: ["surface_volume", "pipe_network_lengths", "pressure_network_lengths", "parcel_areas", "alignment_lengths", "point_count_by_group", "export_to_csv", "earthwork_summary", "earthwork_by_sections", "corridor_volumes", "material_lists", "compute_materials"], resolveAction: (rawArgs) => ({ action: String(rawArgs.action ?? ""), args: rawArgs }) },
    { toolName: "civil3d_qty_surface_volume", displayName: "Civil 3D Quantity Surface Volume", description: "Calculates cut/fill volume between two surfaces: all of it, inside a region polygon, or in a strip along an alignment between two stations.", inputShape: { baseSurface: z.string(), comparisonSurface: z.string(), region: RegionSchema.optional(), alignmentName: z.string().min(1).optional(), startStation: z.number().finite().optional(), endStation: z.number().finite().optional(), leftWidth: z.number().nonnegative().optional(), rightWidth: z.number().nonnegative().optional(), cutFactor: z.number().positive().optional().describe("adds adjusted volumes (swell), as a Civil 3D volume surface does"), fillFactor: z.number().positive().optional().describe("adds adjusted volumes (shrinkage)") }, supportedActions: ["surface_volume"], resolveAction: (rawArgs) => ({ action: "surface_volume", args: { action: "surface_volume", ...rawArgs } }) },
    { toolName: "civil3d_qty_pipe_network_lengths", displayName: "Civil 3D Quantity Pipe Network Lengths", description: "Summarizes gravity pipe-network lengths.", inputShape: { name: z.string(), groupBySize: z.boolean().optional(), groupByMaterial: z.boolean().optional() }, supportedActions: ["pipe_network_lengths"], resolveAction: (rawArgs) => ({ action: "pipe_network_lengths", args: { action: "pipe_network_lengths", ...rawArgs } }) },
    { toolName: "civil3d_qty_pressure_network_lengths", displayName: "Civil 3D Quantity Pressure Network Lengths", description: "Summarizes pressure-network lengths.", inputShape: { name: z.string(), groupBySize: z.boolean().optional(), groupByMaterial: z.boolean().optional() }, supportedActions: ["pressure_network_lengths"], resolveAction: (rawArgs) => ({ action: "pressure_network_lengths", args: { action: "pressure_network_lengths", ...rawArgs } }) },
    { toolName: "civil3d_qty_parcel_areas", displayName: "Civil 3D Quantity Parcel Areas", description: "Lists parcel areas and perimeter data.", inputShape: { siteName: z.string().optional(), parcelNames: z.array(z.string()).optional() }, supportedActions: ["parcel_areas"], resolveAction: (rawArgs) => ({ action: "parcel_areas", args: { action: "parcel_areas", ...rawArgs } }) },
    { toolName: "civil3d_qty_alignment_lengths", displayName: "Civil 3D Quantity Alignment Lengths", description: "Calculates alignment lengths.", inputShape: { names: z.array(z.string()).optional(), startStation: z.number().optional(), endStation: z.number().optional() }, supportedActions: ["alignment_lengths"], resolveAction: (rawArgs) => ({ action: "alignment_lengths", args: { action: "alignment_lengths", ...rawArgs } }) },
    { toolName: "civil3d_qty_point_count_by_group", displayName: "Civil 3D Quantity Point Count By Group", description: "Counts points by point group.", inputShape: { groupNames: z.array(z.string()).optional() }, supportedActions: ["point_count_by_group"], resolveAction: (rawArgs) => ({ action: "point_count_by_group", args: { action: "point_count_by_group", ...rawArgs } }) },
    { toolName: "civil3d_qty_export_to_csv", displayName: "Civil 3D Quantity Export To CSV", description: "Exports a consolidated quantity report to CSV, with corridor and pressure network sections; surface volumes need both baseSurface and comparisonSurface. The answer lists `notes` on anything left out.", inputShape: { outputPath: z.string(), overwrite: z.boolean().optional(), includeCorridorVolumes: z.boolean().optional(), includeSurfaceVolumes: z.boolean().optional(), includePipeNetworks: z.boolean().optional(), includePressureNetworks: z.boolean().optional(), includeParcelAreas: z.boolean().optional(), includeAlignmentLengths: z.boolean().optional().describe("alignment lengths section (default true; the other include flags default false)"), corridorName: z.string().optional(), baseSurface: z.string().optional(), comparisonSurface: z.string().optional() }, supportedActions: ["export_to_csv"], resolveAction: (rawArgs) => ({ action: "export_to_csv", args: { action: "export_to_csv", ...rawArgs } }) },
    { toolName: "civil3d_qty_corridor_volumes", displayName: "Civil 3D Quantity Corridor Volumes", description: "Gets a corridor's volume quantities.", inputShape: { name: z.string() }, supportedActions: ["corridor_volumes"], resolveAction: (rawArgs) => ({ action: "corridor_volumes", args: { action: "corridor_volumes", ...rawArgs } }) },
    { toolName: "civil3d_qty_material_lists", displayName: "Civil 3D Quantity Material Lists", description: "Reads the QTO material lists of a corridor's sample line groups.", inputShape: { corridorName: z.string() }, supportedActions: ["material_lists"], resolveAction: (rawArgs) => ({ action: "material_lists", args: { action: "material_lists", ...rawArgs } }) },
    { toolName: "civil3d_qty_earthwork_by_sections", displayName: "Civil 3D Quantity Earthwork By Sections", description: "Average-end-area cut and fill along an alignment between two surfaces, from sections every interval across leftWidth / rightWidth (no sample lines), with cumulative volumes and mass ordinates.", inputShape: { alignmentName: z.string(), baseSurface: z.string(), designSurface: z.string(), interval: z.number().positive(), leftWidth: z.number().nonnegative(), rightWidth: z.number().nonnegative(), startStation: z.number().optional(), endStation: z.number().optional(), cutFactor: z.number().positive().optional(), fillFactor: z.number().positive().optional(), includeStations: z.boolean().optional() }, supportedActions: ["earthwork_by_sections"], resolveAction: (rawArgs) => ({ action: "earthwork_by_sections", args: { action: "earthwork_by_sections", ...rawArgs } }) },
    { toolName: "civil3d_qty_earthwork_summary", displayName: "Civil 3D Quantity Earthwork Summary", description: "Whole-surface earthwork between two surfaces from a TIN volume surface (cut, fill, net); it takes no alignment or stations. For volumes by station along an alignment use civil3d_qty_earthwork_by_sections.", inputShape: { baseSurface: z.string(), designSurface: z.string() }, supportedActions: ["earthwork_summary"], resolveAction: (rawArgs) => ({ action: "earthwork_summary", args: { action: "earthwork_summary", ...rawArgs } }) },
  ],
};
