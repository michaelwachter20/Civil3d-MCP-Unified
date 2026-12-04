// The tool manifest: the list of every domain definition (MIGRATED_DOMAIN_DEFINITIONS) and the startup registration
// built from it (registerManifestTools, called by register.ts). Also answers "which action is this tool call?" for
// the approval tools (findManifestAction*), and decides which exposures MCP clients see (compact mode, or every alias
// with CIVIL3D_ENABLE_TOOL_ALIASES=true). Everything that lists tools (catalog, civil3d_docs, the orchestrator,
// docs/tools.generated.md via scripts/generate-tool-docs.mjs) derives from this file, so adding or renaming an action
// means running `npm run docs:generate` (CLAUDE.md rule 6). Registration calls no plugin and needs no Civil 3D.
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { SEARCH_MODE_CORE_TOOLS, toolMode } from "./toolSearch.js";
import {
  buildDomainToolCatalogEntries,
  captureDomainToolHandlers,
  registerSelectedDomainTools,
  type DomainActionDefinition,
  type DomainToolDefinition,
  type DomainToolExposure,
} from "./domainRuntime.js";
import { ALIGNMENT_DOMAIN_DEFINITION } from "./domains/alignmentDomain.js";
import { SURFACE_DOMAIN_DEFINITION } from "./domains/surfaceDomain.js";
import { PROFILE_DOMAIN_DEFINITION } from "./domains/profileDomain.js";
import { CORRIDOR_DOMAIN_DEFINITION } from "./domains/corridorDomain.js";
import { SECTION_DOMAIN_DEFINITION } from "./domains/sectionDomain.js";
import { PIPE_DOMAIN_DEFINITION } from "./domains/pipeDomain.js";
import { ASSEMBLY_DOMAIN_DEFINITION } from "./domains/assemblyDomain.js";
import { POINT_DOMAIN_DEFINITION } from "./domains/pointDomain.js";
import { GRADING_DOMAIN_DEFINITION } from "./domains/gradingDomain.js";
import { PARCEL_DOMAIN_DEFINITION } from "./domains/parcelDomain.js";
import { SURVEY_DOMAIN_DEFINITION } from "./domains/surveyDomain.js";
import { PLAN_PRODUCTION_DOMAIN_DEFINITION } from "./domains/planProductionDomain.js";
import { PROJECT_DOMAIN_DEFINITION } from "./domains/projectDomain.js";
import { STANDARDS_DOMAIN_DEFINITION } from "./domains/standardsDomain.js";
import { QC_DOMAIN_DEFINITION } from "./domains/qcDomain.js";
import { HYDROLOGY_DOMAIN_DEFINITION } from "./domains/hydrologyDomain.js";
import { QUANTITY_TAKEOFF_DOMAIN_DEFINITION } from "./domains/quantityTakeoffDomain.js";
import { SUPERELEVATION_DOMAIN_DEFINITION } from "./domains/superelevationDomain.js";
import { INTERSECTION_DOMAIN_DEFINITION } from "./domains/intersectionDomain.js";
import { SIGHT_DISTANCE_DOMAIN_DEFINITION } from "./domains/sightDistanceDomain.js";
import { DETENTION_DOMAIN_DEFINITION } from "./domains/detentionDomain.js";
import { SLOPE_ANALYSIS_DOMAIN_DEFINITION } from "./domains/slopeAnalysisDomain.js";
import { COST_ESTIMATION_DOMAIN_DEFINITION } from "./domains/costEstimationDomain.js";
import { GEOMETRY_DOMAIN_DEFINITION } from "./domains/geometryDomain.js";
import { DRAWING_RUNTIME_DOMAIN_DEFINITION } from "./domains/drawingRuntimeDomain.js";
import { COORDINATE_SYSTEM_DOMAIN_DEFINITION } from "./domains/coordinateSystemDomain.js";
import { JOB_DOMAIN_DEFINITION } from "./domains/jobDomain.js";
import { PLUGIN_DOMAIN_DEFINITION } from "./domains/pluginDomain.js";
import { REPORT_DOMAIN_DEFINITION } from "./domains/reportDomain.js";
import { SESSION_DOMAIN_DEFINITION } from "./domains/sessionDomain.js";
import { DOCS_DOMAIN_DEFINITION } from "./domains/docsDomain.js";
import { WORKFLOW_DOMAIN_DEFINITION } from "./domains/workflowDomain.js";
import { SCRIPTING_DOMAIN_DEFINITION } from "./domains/scriptingDomain.js";
import type { ToolCatalogEntry } from "./toolMetadata.js";

/**
 * The tool manifest: every domain definition, in the order their tools are registered. Adding a domain means a new
 * file in domains/ and an entry here (and its name in ToolDomain, toolMetadata.ts); register.ts doesn't change.
 * Everything that lists tools derives from this array: the MCP registration, the handler registry used by HTTP
 * and civil3d_orchestrate, the catalog resource, civil3d_docs, the orchestrator's routes, docs/tools.generated.md.
 */
export const MIGRATED_DOMAIN_DEFINITIONS = [
  ALIGNMENT_DOMAIN_DEFINITION,
  SURFACE_DOMAIN_DEFINITION,
  PROFILE_DOMAIN_DEFINITION,
  CORRIDOR_DOMAIN_DEFINITION,
  SECTION_DOMAIN_DEFINITION,
  PIPE_DOMAIN_DEFINITION,
  ASSEMBLY_DOMAIN_DEFINITION,
  POINT_DOMAIN_DEFINITION,
  GRADING_DOMAIN_DEFINITION,
  PARCEL_DOMAIN_DEFINITION,
  SURVEY_DOMAIN_DEFINITION,
  PLAN_PRODUCTION_DOMAIN_DEFINITION,
  PROJECT_DOMAIN_DEFINITION,
  STANDARDS_DOMAIN_DEFINITION,
  QC_DOMAIN_DEFINITION,
  HYDROLOGY_DOMAIN_DEFINITION,
  QUANTITY_TAKEOFF_DOMAIN_DEFINITION,
  SUPERELEVATION_DOMAIN_DEFINITION,
  INTERSECTION_DOMAIN_DEFINITION,
  SIGHT_DISTANCE_DOMAIN_DEFINITION,
  DETENTION_DOMAIN_DEFINITION,
  SLOPE_ANALYSIS_DOMAIN_DEFINITION,
  COST_ESTIMATION_DOMAIN_DEFINITION,
  GEOMETRY_DOMAIN_DEFINITION,
  DRAWING_RUNTIME_DOMAIN_DEFINITION,
  COORDINATE_SYSTEM_DOMAIN_DEFINITION,
  JOB_DOMAIN_DEFINITION,
  WORKFLOW_DOMAIN_DEFINITION,
  PLUGIN_DOMAIN_DEFINITION,
  REPORT_DOMAIN_DEFINITION,
  SESSION_DOMAIN_DEFINITION,
  DOCS_DOMAIN_DEFINITION,
  SCRIPTING_DOMAIN_DEFINITION,
];

/** One catalog entry per exposure of every domain (tool_catalog.ts adds civil3d_help). */
export const GENERATED_TOOL_CATALOG_ENTRIES: ToolCatalogEntry[] = MIGRATED_DOMAIN_DEFINITIONS.flatMap(
  (definition) => buildDomainToolCatalogEntries(definition),
);

/** The domain, exposure and action a tool name + action resolve to (see findManifestAction). */
export interface ManifestActionMatch {
  definition: DomainToolDefinition;
  exposure: DomainToolExposure;
  actionDefinition: DomainActionDefinition;
}

/**
 * Finds the exposure named `toolName` that supports `action`, with the action's definition; used by the approval
 * tools to learn an action's capabilities without running it.
 */
export function findManifestAction(toolName: string, action: string): ManifestActionMatch | undefined {
  for (const definition of MIGRATED_DOMAIN_DEFINITIONS as DomainToolDefinition[]) {
    const exposure = definition.exposures.find(
      (candidate) => candidate.toolName === toolName && candidate.supportedActions.includes(action),
    );
    const actionDefinition = definition.actions[action];
    if (exposure && actionDefinition) {
      return { definition, exposure, actionDefinition };
    }
  }
  return undefined;
}

/**
 * The same, from the action name a tool shows: `civil3d_script` offers `run`, which is `script_run` inside. The
 * exposure's resolveAction gives the inside name from the call's parameters.
 */
export function findManifestActionByCall(toolName: string, action: string, parameters: Record<string, unknown>): ManifestActionMatch | undefined {
  for (const definition of MIGRATED_DOMAIN_DEFINITIONS as DomainToolDefinition[]) {
    const exposure = definition.exposures.find((candidate) => candidate.toolName === toolName);
    if (!exposure) continue;
    const resolved = exposure.resolveAction(parameters).action;
    const actionDefinition = definition.actions[resolved];
    if (actionDefinition && resolved !== action && resolved.endsWith(`_${action}`)) {
      return { definition, exposure, actionDefinition };
    }
  }
  return undefined;
}

/**
 * Registers every domain at startup: all handlers are captured for HTTP and orchestration, and the exposures that
 * selectManifestExposures picks are listed to the MCP client. CIVIL3D_ENABLE_TOOL_ALIASES is read once, here, so a
 * change needs a server restart. In search mode (CIVIL3D_TOOL_MODE=search) only SEARCH_MODE_CORE_TOOLS are listed and
 * the other selected exposures are returned, for civil3d_tools to find and run; the listed core tools are added to
 * `core` when given, so civil3d_tools_call can run them too.
 */
export function registerManifestTools(
  server: McpServer,
  core?: Array<{ exposure: DomainToolExposure; definition: DomainToolDefinition }>,
): Array<{ exposure: DomainToolExposure; definition: DomainToolDefinition }> {
  const includeAliases = process.env.CIVIL3D_ENABLE_TOOL_ALIASES?.trim().toLowerCase() === "true";
  // Search mode (toolSearch.ts): only the everyday tools are listed; the rest are found and run through civil3d_tools.
  const searchMode = toolMode() === "search";
  const hidden: Array<{ exposure: DomainToolExposure; definition: DomainToolDefinition }> = [];
  for (const definition of MIGRATED_DOMAIN_DEFINITIONS) {
    captureDomainToolHandlers(definition);
    const selected = selectManifestExposures(definition, includeAliases);
    const listed = searchMode ? selected.filter((exposure) => SEARCH_MODE_CORE_TOOLS.has(exposure.toolName)) : selected;
    if (searchMode) {
      hidden.push(...selected.filter((exposure) => !listed.includes(exposure)).map((exposure) => ({ exposure, definition })));
      core?.push(...listed.map((exposure) => ({ exposure, definition })));
    }
    registerSelectedDomainTools(server, definition, listed);
  }
  return hidden;
}

/**
 * Which exposures MCP clients see. With aliases enabled, all of them. In compact mode (the default): the canonical
 * tool of each domain (exposures[0]); every scripting tool, since each is first-class; and civil3d_orchestrate
 * next to civil3d_docs. Fewer overlapping tool descriptions help the model pick; the aliases stay callable over
 * HTTP and through the orchestrator either way.
 */
export function selectManifestExposures(
  definition: DomainToolDefinition,
  includeAliases = false,
): DomainToolExposure[] {
  if (includeAliases) {
    return definition.exposures;
  }

  // Code execution tools are each first-class (execute, query, command,
  // skills, saved scripts), so all of them stay visible in compact mode.
  if (definition.domain === "scripting") {
    return definition.exposures;
  }

  const canonical = definition.exposures[0];
  if (!canonical) {
    return [];
  }

  const selected = [canonical];
  if (definition.domain === "docs") {
    const orchestrator = definition.exposures.find(
      (exposure) => exposure.toolName === "civil3d_orchestrate",
    );
    if (orchestrator && orchestrator !== canonical) {
      selected.push(orchestrator);
    }
  }

  return selected;
}
