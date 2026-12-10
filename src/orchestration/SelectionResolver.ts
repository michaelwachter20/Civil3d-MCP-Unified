/**
 * Fills route parameters the user didn't name from what is selected in the drawing, for civil3d_orchestrate.
 * Used only by src/tools/civil3d_orchestrate.ts, after ProjectContextService has read the selection from the plugin.
 * Pure function over that snapshot: it calls nothing and changes nothing. It only fills a field that is empty, and
 * only when exactly one selected object matches the type, so an ambiguous selection never picks a name.
 */
import { RouteParams } from "./IntentRouter.js";
import { ProjectContext } from "./ProjectContextService.js";

/** The fields of one selected object (as reported by the plugin's getProjectContext) that this file reads. */
interface SelectedObjectInfo {
  objectType?: string;
  name?: string;
}

/** The parameters after filling, and the names of the fields that came from the selection (shown in the answer). */
export interface SelectionResolution {
  resolvedParams: RouteParams;
  inferredFromSelection: string[];
}

/** The selection list from the context, or an empty list when the plugin sent none. */
function asSelectedObjects(projectContext: ProjectContext): SelectedObjectInfo[] {
  return Array.isArray(projectContext.selectedObjects)
    ? (projectContext.selectedObjects as SelectedObjectInfo[])
    : [];
}

/**
 * The name of the one selected object whose type contains `objectTypeMatch` (case-insensitive substring, so
 * "surface" matches "TinSurface"). Undefined when none or more than one match, or the name is blank.
 */
function findSelectedNameByType(projectContext: ProjectContext, objectTypeMatch: string): string | undefined {
  const matches = asSelectedObjects(projectContext).filter((item) => {
    const objectType = item.objectType?.toLowerCase() ?? "";
    return objectType.includes(objectTypeMatch);
  });

  if (matches.length !== 1) {
    return undefined;
  }

  const selectedName = matches[0]?.name?.trim();
  return selectedName && selectedName.length > 0 ? selectedName : undefined;
}

/** The routed tool domains whose `name` is an object of one selectable type, and that type. */
const NAME_TYPE_BY_DOMAIN: Record<string, string> = {
  surface: "surface",
  alignment: "alignment",
  corridor: "corridor",
};

/**
 * Copies `params` and fills `alignmentName`, `surfaceName` and the generic `name` from a single matching selected
 * object when they are empty. Values the user gave are never replaced. `name` is filled only from an object of the
 * routed tool's own type (`routedDomain`): 2026-12-10, from the server audit, it was filled from the selected surface,
 * then alignment, then corridor whatever the tool, so "alignment details" asked for the alignment named after the
 * selected surface. Other domains get no `name` from the selection.
 */
export function resolveParamsFromSelection(
  params: RouteParams,
  projectContext: ProjectContext,
  routedDomain: string | undefined,
): SelectionResolution {
  const resolvedParams: RouteParams = { ...params };
  const inferredFromSelection: string[] = [];

  if (!resolvedParams.alignmentName) {
    const selectedAlignmentName = findSelectedNameByType(projectContext, "alignment");
    if (selectedAlignmentName) {
      resolvedParams.alignmentName = selectedAlignmentName;
      inferredFromSelection.push("alignmentName");
    }
  }

  if (!resolvedParams.surfaceName) {
    const selectedSurfaceName = findSelectedNameByType(projectContext, "surface");
    if (selectedSurfaceName) {
      resolvedParams.surfaceName = selectedSurfaceName;
      inferredFromSelection.push("surfaceName");
    }
  }

  const nameType = routedDomain ? NAME_TYPE_BY_DOMAIN[routedDomain] : undefined;
  if (!resolvedParams.name && nameType) {
    const selectedObjectName = findSelectedNameByType(projectContext, nameType);
    if (selectedObjectName) {
      resolvedParams.name = selectedObjectName;
      inferredFromSelection.push("name");
    }
  }

  return {
    resolvedParams,
    inferredFromSelection,
  };
}
