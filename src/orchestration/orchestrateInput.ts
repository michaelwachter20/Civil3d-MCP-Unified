/**
 * The arguments of civil3d_orchestrate, in one place: docsDomain.ts lists them on the MCP tools and civil3d_orchestrate.ts
 * parses them. They were two lists, and 23 fields the orchestrator takes (networkName, projectFolder, partsList, ...)
 * were missing from the tool, so a client that sent them had them dropped (audit, 2026-12-22).
 */
import { z } from "zod";

/** The orchestrator's input: `request` or `toolName` (+ toolAction, toolParameters), plus any route parameter given directly. */
export const ORCHESTRATE_INPUT_SHAPE = {
  request: z.string().min(1).optional().describe("Natural-language Civil 3D request."),
  execute: z.boolean().optional().describe("When true, execute the selected action if enough parameters are available."),
  toolName: z.string().optional().describe("Exact registered tool name to plan or execute through the orchestrator."),
  toolAction: z.string().optional().describe("Optional exact action when targeting a multi-action tool directly."),
  toolParameters: z.record(z.string(), z.unknown()).optional().describe("Optional exact tool parameters when targeting a tool directly."),
  name: z.string().optional(),
  alignmentName: z.string().optional(),
  corridorName: z.string().optional(),
  profileName: z.string().optional(),
  surfaceName: z.string().optional(),
  projectFolder: z.string().optional(),
  shortcutName: z.string().optional(),
  shortcutType: z.string().optional(),
  templatePath: z.string().optional(),
  saveAs: z.string().optional(),
  limit: z.number().optional(),
  layerPrefix: z.string().optional(),
  networkName: z.string().optional(),
  pipeName: z.string().optional(),
  structureName: z.string().optional(),
  fittingName: z.string().optional(),
  partName: z.string().optional(),
  partsList: z.string().optional(),
  targetType: z.string().optional(),
  targetName: z.string().optional(),
  targetNetwork: z.string().optional(),
  sourceNetwork: z.string().optional(),
  newPartName: z.string().optional(),
  startPoint: z.object({ x: z.number(), y: z.number(), z: z.number().optional() }).optional(),
  endPoint: z.object({ x: z.number(), y: z.number(), z: z.number().optional() }).optional(),
  position: z.object({ x: z.number(), y: z.number(), z: z.number().optional() }).optional(),
  baseSurface: z.string().optional(),
  comparisonSurface: z.string().optional(),
  style: z.string().optional(),
  layer: z.string().optional(),
  labelSet: z.string().optional(),
  filePath: z.string().optional(),
  outputPath: z.string().optional(),
  overwrite: z.boolean().optional(),
  gridSpacing: z.number().optional(),
  designSpeed: z.number().optional(),
  inflow: z.number().optional(),
  outflow: z.number().optional(),
  bottomElevation: z.number().optional(),
  topElevation: z.number().optional(),
  minCoverDepth: z.number().optional(),
  maxCoverDepth: z.number().optional(),
  payItems: z.array(
    z.object({
      code: z.string(),
      description: z.string(),
      unit: z.string(),
      unitPrice: z.number().nonnegative(),
    })
  ).optional(),
};
