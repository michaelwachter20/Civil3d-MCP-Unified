/**
 * civil3d_orchestrate: turns a plain-language request (or an explicit toolName) into a plan and, with
 * `execute: true`, runs it. It is exposed by the docs domain (docsDomain.ts, loaded with a dynamic import) and kept
 * visible in compact mode. The pieces live in src/orchestration/: IntentRouter picks the route, ProjectContextService
 * reads the drawing and selection, SelectionResolver fills names from the selection, WorkflowPlanner writes the plan.
 * This file joins them, decides whether the call can run, and runs the chosen tool through executeRegisteredTool,
 * the same handler an MCP or HTTP call gets, so validation and approval are never skipped (a write still needs its
 * approvalToken, given here or in toolParameters). It never touches a drawing itself.
 *
 * executeToolCallViaOrchestrator is also used by the HTTP bridge (httpBridge.ts) for its legacy endpoints.
 */
import { z } from "zod";
import { hasRequiredValue, routeIntent, type RouteParams, type RouteResult } from "../orchestration/IntentRouter.js";
import { findToolCatalogEntry } from "../orchestration/ToolCatalog.js";
import { getProjectContext, type ProjectContext } from "../orchestration/ProjectContextService.js";
import { ORCHESTRATE_INPUT_SHAPE } from "../orchestration/orchestrateInput.js";
import { buildWorkflowPlan } from "../orchestration/WorkflowPlanner.js";
import { resolveParamsFromSelection } from "../orchestration/SelectionResolver.js";
import { executeRegisteredTool } from "./toolHandlerRegistry.js";
import { runAside } from "../utils/requestContext.js";
import { findManifestAction, MIGRATED_DOMAIN_DEFINITIONS } from "./toolManifest.js";
import { takeImages, type DomainToolDefinition, type DomainToolExposure } from "./domainRuntime.js";
import { TOOL_CATALOG } from "./tool_catalog.js";


const Civil3DOrchestrateInputSchema = z.object({ ...ORCHESTRATE_INPUT_SHAPE, approvalToken: z.string().min(1).optional() });

/** Parsed civil3d_orchestrate arguments (also built by executeToolCallViaOrchestrator for HTTP calls). */
export type OrchestrateArgs = z.infer<typeof Civil3DOrchestrateInputSchema>;

/** The RouteParams fields that may be copied out of toolParameters into the route's parameters. */
const ROUTE_PARAM_KEYS: Array<keyof RouteParams> = [
  "name",
  "alignmentName",
  "corridorName",
  "profileName",
  "surfaceName",
  "projectFolder",
  "shortcutName",
  "shortcutType",
  "templatePath",
  "saveAs",
  "limit",
  "layerPrefix",
  "networkName",
  "pipeName",
  "structureName",
  "fittingName",
  "partName",
  "partsList",
  "targetType",
  "targetName",
  "targetNetwork",
  "sourceNetwork",
  "newPartName",
  "startPoint",
  "endPoint",
  "position",
  "baseSurface",
  "comparisonSurface",
  "style",
  "layer",
  "labelSet",
  "filePath",
  "outputPath",
  "overwrite",
  "gridSpacing",
  "designSpeed",
  "inflow",
  "outflow",
  "bottomElevation",
  "topElevation",
  "minCoverDepth",
  "maxCoverDepth",
  "payItems",
];

/** The route-parameter fields that are set in `source`. */
function pickRouteParams(
  source?: Record<string, unknown>,
): Partial<RouteParams> {
  if (!source) {
    return {};
  }

  return Object.fromEntries(
    ROUTE_PARAM_KEYS
      .filter((key) => source[key] !== undefined)
      .map((key) => [key, source[key]]),
  ) as Partial<RouteParams>;
}

/** Parameters for a routed request: a value given as an argument wins over the one extracted from the text. */
function buildMergedParams(args: OrchestrateArgs, routed: ReturnType<typeof routeIntent>) {
  return {
    name: args.name ?? routed.extractedParams.name,
    alignmentName: args.alignmentName ?? routed.extractedParams.alignmentName,
    corridorName: args.corridorName ?? routed.extractedParams.corridorName,
    profileName: args.profileName ?? routed.extractedParams.profileName,
    surfaceName: args.surfaceName ?? routed.extractedParams.surfaceName,
    projectFolder: args.projectFolder ?? routed.extractedParams.projectFolder,
    shortcutName: args.shortcutName ?? routed.extractedParams.shortcutName,
    shortcutType: args.shortcutType ?? routed.extractedParams.shortcutType,
    templatePath: args.templatePath ?? routed.extractedParams.templatePath,
    saveAs: args.saveAs ?? routed.extractedParams.saveAs,
    limit: args.limit ?? routed.extractedParams.limit,
    layerPrefix: args.layerPrefix ?? routed.extractedParams.layerPrefix,
    networkName: args.networkName ?? routed.extractedParams.networkName,
    pipeName: args.pipeName ?? routed.extractedParams.pipeName,
    structureName: args.structureName ?? routed.extractedParams.structureName,
    fittingName: args.fittingName ?? routed.extractedParams.fittingName,
    partName: args.partName ?? routed.extractedParams.partName,
    partsList: args.partsList ?? routed.extractedParams.partsList,
    targetType: args.targetType ?? routed.extractedParams.targetType,
    targetName: args.targetName ?? routed.extractedParams.targetName,
    targetNetwork: args.targetNetwork ?? routed.extractedParams.targetNetwork,
    sourceNetwork: args.sourceNetwork ?? routed.extractedParams.sourceNetwork,
    newPartName: args.newPartName ?? routed.extractedParams.newPartName,
    startPoint: args.startPoint ?? routed.extractedParams.startPoint,
    endPoint: args.endPoint ?? routed.extractedParams.endPoint,
    position: args.position ?? routed.extractedParams.position,
    baseSurface: args.baseSurface ?? routed.extractedParams.baseSurface,
    comparisonSurface: args.comparisonSurface ?? routed.extractedParams.comparisonSurface,
    style: args.style ?? routed.extractedParams.style,
    layer: args.layer ?? routed.extractedParams.layer,
    labelSet: args.labelSet ?? routed.extractedParams.labelSet,
    filePath: args.filePath ?? routed.extractedParams.filePath,
    outputPath: args.outputPath ?? routed.extractedParams.outputPath,
    overwrite: args.overwrite ?? routed.extractedParams.overwrite,
    gridSpacing: args.gridSpacing ?? routed.extractedParams.gridSpacing,
    designSpeed: args.designSpeed ?? routed.extractedParams.designSpeed,
    speedUnits: routed.extractedParams.speedUnits,
    inflow: args.inflow ?? routed.extractedParams.inflow,
    outflow: args.outflow ?? routed.extractedParams.outflow,
    bottomElevation: args.bottomElevation ?? routed.extractedParams.bottomElevation,
    topElevation: args.topElevation ?? routed.extractedParams.topElevation,
    minCoverDepth: args.minCoverDepth ?? routed.extractedParams.minCoverDepth,
    maxCoverDepth: args.maxCoverDepth ?? routed.extractedParams.maxCoverDepth,
    payItems: args.payItems ?? routed.extractedParams.payItems,
  };
}

/** Parameters for a direct (toolName) call: values from the text, then explicit arguments, then toolParameters. */
function buildDirectParams(args: OrchestrateArgs): RouteParams {
  const extractedRequestParams = args.request ? routeIntent(args.request).extractedParams : {};

  return {
    ...extractedRequestParams,
    name: args.name ?? extractedRequestParams.name,
    alignmentName: args.alignmentName ?? extractedRequestParams.alignmentName,
    corridorName: args.corridorName ?? extractedRequestParams.corridorName,
    profileName: args.profileName ?? extractedRequestParams.profileName,
    surfaceName: args.surfaceName ?? extractedRequestParams.surfaceName,
    projectFolder: args.projectFolder ?? extractedRequestParams.projectFolder,
    shortcutName: args.shortcutName ?? extractedRequestParams.shortcutName,
    shortcutType: args.shortcutType ?? extractedRequestParams.shortcutType,
    templatePath: args.templatePath ?? extractedRequestParams.templatePath,
    saveAs: args.saveAs ?? extractedRequestParams.saveAs,
    limit: args.limit ?? extractedRequestParams.limit,
    layerPrefix: args.layerPrefix ?? extractedRequestParams.layerPrefix,
    networkName: args.networkName ?? extractedRequestParams.networkName,
    pipeName: args.pipeName ?? extractedRequestParams.pipeName,
    structureName: args.structureName ?? extractedRequestParams.structureName,
    fittingName: args.fittingName ?? extractedRequestParams.fittingName,
    partName: args.partName ?? extractedRequestParams.partName,
    partsList: args.partsList ?? extractedRequestParams.partsList,
    targetType: args.targetType ?? extractedRequestParams.targetType,
    targetName: args.targetName ?? extractedRequestParams.targetName,
    targetNetwork: args.targetNetwork ?? extractedRequestParams.targetNetwork,
    sourceNetwork: args.sourceNetwork ?? extractedRequestParams.sourceNetwork,
    newPartName: args.newPartName ?? extractedRequestParams.newPartName,
    startPoint: args.startPoint ?? extractedRequestParams.startPoint,
    endPoint: args.endPoint ?? extractedRequestParams.endPoint,
    position: args.position ?? extractedRequestParams.position,
    baseSurface: args.baseSurface ?? extractedRequestParams.baseSurface,
    comparisonSurface: args.comparisonSurface ?? extractedRequestParams.comparisonSurface,
    style: args.style ?? extractedRequestParams.style,
    layer: args.layer ?? extractedRequestParams.layer,
    labelSet: args.labelSet ?? extractedRequestParams.labelSet,
    filePath: args.filePath ?? extractedRequestParams.filePath,
    outputPath: args.outputPath ?? extractedRequestParams.outputPath,
    overwrite: args.overwrite ?? extractedRequestParams.overwrite,
    gridSpacing: args.gridSpacing ?? extractedRequestParams.gridSpacing,
    designSpeed: args.designSpeed ?? extractedRequestParams.designSpeed,
    inflow: args.inflow ?? extractedRequestParams.inflow,
    outflow: args.outflow ?? extractedRequestParams.outflow,
    bottomElevation: args.bottomElevation ?? extractedRequestParams.bottomElevation,
    topElevation: args.topElevation ?? extractedRequestParams.topElevation,
    minCoverDepth: args.minCoverDepth ?? extractedRequestParams.minCoverDepth,
    maxCoverDepth: args.maxCoverDepth ?? extractedRequestParams.maxCoverDepth,
    payItems: args.payItems ?? extractedRequestParams.payItems,
    ...pickRouteParams(args.toolParameters),
  };
}

/** The route for an exact toolName (and toolAction or toolParameters.action); unknown tools are an error. */
function buildDirectRoute(args: OrchestrateArgs): RouteResult {
  const requestedToolName = args.toolName;
  if (!requestedToolName) {
    throw new Error("toolName is required for direct tool orchestration.");
  }

  const requestedAction =
    args.toolAction
    ?? (typeof args.toolParameters?.action === "string"
      ? String(args.toolParameters.action)
      : undefined);

  const match = findToolCatalogEntry(requestedToolName, requestedAction);
  if (!match) {
    throw new Error(
      requestedAction
        ? `Tool '${requestedToolName}' with action '${requestedAction}' was not found in the tool catalog.`
        : `Tool '${requestedToolName}' was not found in the tool catalog.`,
    );
  }

  return {
    match,
    confidence: 1,
    missingFields: [],
    extractedParams: {},
    reasoning: requestedAction
      ? `Used exact tool override for '${requestedToolName}' action '${requestedAction}'.`
      : `Used exact tool override for '${requestedToolName}'.`,
  };
}

/** The route's required fields that aren't given in `params`. */
function findMissingRequiredFields(
  requiredFields: string[],
  params: Record<string, unknown> | RouteParams,
) {
  const paramRecord = params as Record<string, unknown>;
  return requiredFields.filter((field) => !hasRequiredValue(paramRecord[field]));
}

/** Everything a direct call needs: its route, parameters, the exact arguments for the tool, and what's missing. */
function buildDirectExecutionContext(args: OrchestrateArgs) {
  const routed = buildDirectRoute(args);
  const params = buildDirectParams(args);
  const exactParameters = buildExactToolParameters(args, params, routed.match.action);
  const missingFields = findMissingRequiredFields(routed.match.requiredFields, exactParameters);

  return {
    routed,
    params,
    exactParameters,
    missingFields,
  };
}

/** The manifest exposure registered under `toolName`, if any. */
function findExposure(toolName: string | undefined): DomainToolExposure | undefined {
  if (!toolName) return undefined;
  for (const definition of MIGRATED_DOMAIN_DEFINITIONS as DomainToolDefinition[]) {
    const exposure = definition.exposures.find((candidate) => candidate.toolName === toolName);
    if (exposure) return exposure;
  }
  return undefined;
}

/**
 * The arguments sent to the tool on a direct call: the action (explicit, from toolParameters, or the route's own
 * unless it is the placeholder "execute"), then the route parameters, then toolParameters, which win; undefined
 * values are dropped.
 *
 * A single-action alias (an exposure whose input has no `action`) gets no `action` unless it is one the alias
 * supports: the explicit routes name their action with a readable verb ("generate", "check", "export"), and an alias's
 * resolveAction spreads the raw arguments over its own fixed action, so that verb replaced it and every direct call to
 * civil3d_detention_stage_storage, civil3d_pay_items_export and the like failed as an unsupported action.
 */
function buildExactToolParameters(
  args: OrchestrateArgs,
  params: RouteParams,
  selectedAction: string,
): Record<string, unknown> {
  const parameterObject = args.toolParameters ?? {};
  const explicitAction =
    args.toolAction
    ?? (typeof parameterObject.action === "string" ? String(parameterObject.action) : undefined)
    ?? (selectedAction !== "execute" ? selectedAction : undefined);

  const exactParameters: Record<string, unknown> = {
    ...(explicitAction ? { action: explicitAction } : {}),
    ...params,
    ...parameterObject,
  };

  const exposure = findExposure(args.toolName);
  if (exposure && !("action" in exposure.inputShape)
    && !(typeof exactParameters.action === "string" && exposure.supportedActions.includes(exactParameters.action))) {
    delete exactParameters.action;
  }

  return Object.fromEntries(
    Object.entries(exactParameters).filter(([, value]) => value !== undefined),
  );
}

/** The exact arguments a direct (toolName) call would send, without reading the drawing or running anything. For tests. */
export function directToolArguments(args: OrchestrateArgs): Record<string, unknown> {
  return buildDirectExecutionContext(Civil3DOrchestrateInputSchema.parse(args)).exactParameters;
}

/** What planning uses when it doesn't read the drawing: no counts, no object types, no selection. */
const EMPTY_PROJECT_CONTEXT: ProjectContext = { drawingInfo: null, objectTypes: [], selectedObjects: [] };

/**
 * Whether planning this route needs the drawing's context from the plugin: only when the routed tool action works on
 * the active drawing (the action's manifest declaration, else the catalog entry's; an unknown tool counts as yes).
 * Knowledge tools and the like plan and run without Civil 3D.
 */
function routeNeedsDrawingContext(routed: RouteResult): boolean {
  if (routed.match.intent === "corridor_prerequisites") return true;
  const manifestAction = findManifestAction(routed.match.toolName, routed.match.action);
  if (manifestAction) return manifestAction.actionDefinition.requiresActiveDrawing;
  return TOOL_CATALOG.find((entry) => entry.toolName === routed.match.toolName)?.requiresActiveDrawing ?? true;
}

/** The answer for the corridor_prerequisites intent (a plain request to build a corridor): what has to exist first, in order. */
function buildCorridorAdvice() {
  return {
    recommendedSequence: [
      "Create or identify an alignment.",
      "Create or identify an existing ground surface.",
      "Create an EG profile from that alignment and surface.",
      "Create a design profile or layout profile.",
      "Choose an assembly before corridor creation.",
    ],
    requiredObjects: ["alignment", "surface", "profile", "assembly"],
  };
}

/** Whether the drawing has what the intent needs (alignments, surfaces, profiles), with a suggestion for each gap. */
function buildContextAwareAdvice(intent: ReturnType<typeof routeIntent>, projectContext: Awaited<ReturnType<typeof getProjectContext>>) {
  const drawingInfo = (projectContext.drawingInfo ?? {}) as {
    objectCounts?: {
      surfaces?: number;
      alignments?: number;
      profiles?: number;
      corridors?: number;
    };
  };

  const objectCounts = drawingInfo.objectCounts ?? {};
  const hasSurfaces = (objectCounts.surfaces ?? 0) > 0;
  const hasAlignments = (objectCounts.alignments ?? 0) > 0;
  const hasProfiles = (objectCounts.profiles ?? 0) > 0;

  if (intent.match.intent === "create_profile_from_surface") {
    return {
      prerequisitesSatisfied: hasSurfaces && hasAlignments,
      suggestions: [
        !hasAlignments ? "No alignments detected. Create or identify an alignment before creating a profile from surface." : null,
        !hasSurfaces ? "No surfaces detected. Create or identify a surface before creating a profile from surface." : null,
      ].filter(Boolean),
    };
  }

  if (intent.match.intent === "list_profiles" || intent.match.intent === "create_layout_profile") {
    return {
      prerequisitesSatisfied: hasAlignments,
      suggestions: [
        !hasAlignments ? "No alignments detected. Select or identify an alignment before working with profiles." : null,
      ].filter(Boolean),
    };
  }

  if (intent.match.intent === "corridor_prerequisites") {
    return {
      prerequisitesSatisfied: hasAlignments && hasSurfaces && hasProfiles,
      suggestions: [
        !hasAlignments ? "No alignments detected. Corridor creation usually starts with an alignment." : null,
        !hasSurfaces ? "No surfaces detected. Existing ground is commonly needed for corridor targeting and profile generation." : null,
        !hasProfiles ? "No profiles detected. A design or existing-ground profile is typically needed before creating a corridor." : null,
      ].filter(Boolean),
    };
  }

  if (intent.match.intent === "get_surface_statistics" || intent.match.intent === "analyze_surface_slope" || intent.match.intent === "calculate_surface_volume") {
    return {
      prerequisitesSatisfied: hasSurfaces,
      suggestions: [
        !hasSurfaces ? "No surfaces detected. Create or identify the required Civil 3D surfaces before running this analysis." : null,
      ].filter(Boolean),
    };
  }

  if (intent.match.intent === "generate_surface_volume_report" || intent.match.intent === "sample_surface_elevations") {
    return {
      prerequisitesSatisfied: hasSurfaces,
      suggestions: [
        !hasSurfaces ? "No surfaces detected. Create or identify the required Civil 3D surface before running this request." : null,
      ].filter(Boolean),
    };
  }

  if (intent.match.intent === "check_stopping_distance") {
    return {
      prerequisitesSatisfied: hasAlignments && hasProfiles,
      suggestions: [
        !hasAlignments ? "No alignments detected. Select or identify an alignment before running stopping sight distance checks." : null,
        !hasProfiles ? "No profiles detected. Select or identify a profile before running stopping sight distance checks." : null,
      ].filter(Boolean),
    };
  }

  if (intent.match.intent === "generate_detention_stage_storage") {
    return {
      prerequisitesSatisfied: hasSurfaces,
      suggestions: [
        !hasSurfaces ? "No surfaces detected. A basin surface is required before generating a detention stage-storage table." : null,
      ].filter(Boolean),
    };
  }

  if (intent.match.intent === "calculate_slope_geometry") {
    return {
      prerequisitesSatisfied: hasAlignments,
      suggestions: [
        !hasAlignments ? "No alignments detected. Select or identify an alignment before running slope analysis." : null,
      ].filter(Boolean),
    };
  }

  return {
    prerequisitesSatisfied: true,
    suggestions: [],
  };
}

/** Runs a routed intent: builds the tool's arguments with the route's buildToolArgs and calls the registered tool. */
async function executeIntent(intent: ReturnType<typeof routeIntent>, params: RouteParams, approvalToken?: string) {
  if (intent.match.intent === "corridor_prerequisites") {
    return buildCorridorAdvice();
  }

  const toolArgs = intent.match.buildToolArgs(params as unknown as Record<string, unknown>);
  return await executeRegisteredTool(intent.match.toolName, withApprovalToken(toolArgs, approvalToken));
}

/** The tool's arguments with the approval token given to civil3d_orchestrate itself; one already in them wins. */
function withApprovalToken(toolArgs: Record<string, unknown>, approvalToken: string | undefined): Record<string, unknown> {
  return approvalToken === undefined || toolArgs.approvalToken !== undefined ? toolArgs : { ...toolArgs, approvalToken };
}

/**
 * Runs an exact tool call through the orchestrator's argument handling, without planning or reading the drawing
 * context. Throws "Missing required fields: ..." when the route needs fields that weren't given. Used by the HTTP
 * bridge's legacy endpoints.
 */
export async function executeToolCallViaOrchestrator(
  toolName: string,
  parameters: Record<string, unknown>,
) {
  const directExecution = buildDirectExecutionContext({
    toolName,
    toolAction: typeof parameters.action === "string"
      ? String(parameters.action)
      : undefined,
    toolParameters: parameters,
    ...pickRouteParams(parameters),
  });

  if (directExecution.missingFields.length > 0) {
    throw new Error(
      `Missing required fields: ${directExecution.missingFields.join(", ")}`,
    );
  }

  return await executeRegisteredTool(
    directExecution.routed.match.toolName,
    directExecution.exactParameters,
  );
}

/**
 * The civil3d_orchestrate action. Asks the plugin for the project context (drawing counts and selection) only when
 * the routed tool works on the active drawing; when that read fails while only planning, it plans without it and says
 * so (`projectContextNote`), and when executing it fails as the tool call would. Answers with the chosen tool and
 * action, the confidence, the parameters (and which came from the selection), advice, the plan and the missing
 * fields; a direct (toolName) call also returns `toolArguments`, exactly what is sent to the tool, so an approval can
 * be requested for those. Status: "planned" / "planned_needs_input" without `execute`; with it, "needs_input"
 * (nothing run: a field is missing, or nothing in the request matched a tool) or "executed" with the tool's result.
 */
export async function executeCivil3DOrchestrate(rawArgs: OrchestrateArgs) {
  const args = Civil3DOrchestrateInputSchema.parse(rawArgs);
  if (!args.request && !args.toolName) {
    throw new Error("civil3d_orchestrate requires either a request or a toolName.");
  }

  const directExecution = args.toolName ? buildDirectExecutionContext(args) : null;
  const routed = directExecution?.routed ?? routeIntent(args.request as string);
  let projectContext = EMPTY_PROJECT_CONTEXT;
  let projectContextRead = false;
  let projectContextNote: string | undefined;
  if (routeNeedsDrawingContext(routed)) {
    try {
      projectContext = await runAside(getProjectContext);
      projectContextRead = true;
    } catch (error) {
      if (args.execute === true) throw error;
      projectContextNote = "The drawing's context couldn't be read from Civil 3D " +
        `(${error instanceof Error ? error.message : String(error)}), so this plan doesn't reflect the drawing's ` +
        "contents or selection.";
    }
  } else {
    projectContextNote = `${routed.match.toolName} doesn't work on the drawing, so the drawing's context wasn't read.`;
  }
  const mergedParams = directExecution?.params ?? buildMergedParams(args, routed);
  const selectionResolution = resolveParamsFromSelection(mergedParams, projectContext, routed.match.domain);
  const params = selectionResolution.resolvedParams;
  const contextAdvice = buildContextAwareAdvice(routed, projectContext);
  // A direct call sends its exact arguments, rebuilt here so names filled from the selection are sent too
  // (toolParameters still win over them).
  const toolArguments = directExecution
    ? buildExactToolParameters(args, params, routed.match.action)
    : undefined;
  // Planned on what will be sent: a field given only in toolParameters was listed as missing.
  const workflowPlan = buildWorkflowPlan(routed, { ...params, ...toolArguments } as RouteParams, projectContext);
  const missingFields = findMissingRequiredFields(
    routed.match.requiredFields,
    toolArguments ?? params,
  );

  const response: Record<string, unknown> = {
    request: args.request ?? `direct:${args.toolName}`,
    selectedIntent: routed.match.intent,
    selectedTool: routed.match.toolName,
    selectedAction: routed.match.action,
    confidence: routed.confidence,
    reasoning: routed.reasoning,
    params,
    ...(toolArguments ? { toolArguments } : {}),
    inferredFromSelection: selectionResolution.inferredFromSelection,
    projectContext: projectContextRead ? projectContext : null,
    ...(projectContextNote ? { projectContextNote } : {}),
    contextAdvice,
    workflowPlan,
    missingFields,
    canExecute: missingFields.length === 0,
  };

  if (args.execute === true) {
    if (missingFields.length > 0) {
      response.status = "needs_input";
      response.message = `Missing required fields: ${missingFields.join(", ")}`;
      response.clarificationQuestions = workflowPlan.clarificationQuestions;
    } else if (routed.confidence === 0) {
      // Nothing in the request matched, and the router still returns its first route: "check k values" ran drawing info
      // and answered "executed" (seen live 2026-12-22).
      response.status = "needs_input";
      response.canExecute = false;
      response.message = "Nothing in the request matched a tool, so nothing was run. Find the tool with civil3d_tools action=search, or pass toolName and toolAction.";
    } else {
      response.status = "executed";
      const result = toolArguments
        ? await executeRegisteredTool(routed.match.toolName, withApprovalToken(toolArguments, args.approvalToken))
        : await executeIntent(routed, params, args.approvalToken);
      // Pictures go to the top of the answer, where domainRuntime's takeImages turns them into image blocks.
      const { result: imageless, images } = takeImages(result);
      response.result = imageless;
      if (images.length > 0) response.mcpImages = images;
    }
  } else {
    response.status = missingFields.length > 0 ? "planned_needs_input" : "planned";
    response.clarificationQuestions = workflowPlan.clarificationQuestions;
  }

  return response;
}
