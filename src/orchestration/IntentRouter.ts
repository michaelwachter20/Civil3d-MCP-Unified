/**
 * The routing step of civil3d_orchestrate: picks the route in ToolCatalog.ts that best fits a plain-language request
 * and pulls parameter values out of the text. It is plain string matching (no model, no drawing access), written for
 * requests such as `create surface named EG_Test` or `volume between surfaces "EG" and "FG"`.
 * Used by src/tools/civil3d_orchestrate.ts (routeIntent, RouteParams, RouteResult); SelectionResolver and
 * WorkflowPlanner use its types. Pure: it calls nothing outside this process and changes nothing.
 *
 * An exact tool name in the request wins outright with confidence 1. Otherwise every route is scored on its
 * keywords, title and domain words, explicit routes get a bonus for the ranking, and confidence is the best score
 * without that bonus over 8, capped at 1.
 * The best route is always returned, even when nothing matched well, so callers should look at `confidence`.
 */
import { TOOL_CATALOG, ToolCatalogEntry } from "./ToolCatalog.js";

/** Values the router can extract from a request; the same names the routes' buildToolArgs read. */
export interface RouteParams {
  name?: string;
  alignmentName?: string;
  corridorName?: string;
  profileName?: string;
  assemblyName?: string;
  surfaceName?: string;
  projectFolder?: string;
  shortcutName?: string;
  shortcutType?: string;
  templatePath?: string;
  saveAs?: string;
  limit?: number;
  layerPrefix?: string;
  networkName?: string;
  pipeName?: string;
  structureName?: string;
  fittingName?: string;
  partName?: string;
  partsList?: string;
  targetType?: string;
  targetName?: string;
  newPartName?: string;
  startPoint?: { x: number; y: number; z?: number };
  endPoint?: { x: number; y: number; z?: number };
  position?: { x: number; y: number; z?: number };
  baseSurface?: string;
  comparisonSurface?: string;
  style?: string;
  layer?: string;
  labelSet?: string;
  filePath?: string;
  outputPath?: string;
  overwrite?: boolean;
  gridSpacing?: number;
  designSpeed?: number;
  /** The speed unit the request names next to a number ("45 mph", "80 km/h"); left out, the plugin follows the drawing. */
  speedUnits?: "mph" | "kmh";
  inflow?: number;
  outflow?: number;
  bottomElevation?: number;
  topElevation?: number;
  minCoverDepth?: number;
  maxCoverDepth?: number;
  payItems?: Array<{
    code: string;
    description: string;
    unit: string;
    unitPrice: number;
  }>;
}

/** The chosen route, how sure the router is (0 to 1), the required fields still missing, and why it chose it. */
export interface RouteResult {
  match: ToolCatalogEntry;
  confidence: number;
  missingFields: string[];
  extractedParams: RouteParams;
  reasoning: string;
}

/** Lower case, punctuation (except _ and -) to spaces, single spaces: the form both requests and keywords are compared in. */
function normalize(text: string): string {
  return text.toLowerCase().replace(/[^a-z0-9_\s-]/g, " ").replace(/\s+/g, " ").trim();
}

type Point3D = { x: number; y: number; z?: number };

/** The keyword plus simple plurals ("surface" -> "surfaces", "body" -> "bodies", last word of a phrase), so plurals match. */
function buildKeywordVariants(keyword: string): string[] {
  const variants = new Set<string>([keyword]);

  const pluralize = (value: string) => {
    if (value.endsWith("y")) {
      return `${value.slice(0, -1)}ies`;
    }

    if (!value.endsWith("s")) {
      return `${value}s`;
    }

    return value;
  };

  variants.add(pluralize(keyword));

  const parts = keyword.split(" ").filter(Boolean);
  if (parts.length > 1) {
    const last = parts[parts.length - 1];
    variants.add([...parts.slice(0, -1), pluralize(last)].join(" "));
  }

  return [...variants];
}

/** The first single- or double-quoted text, used as a fallback object name. */
function extractQuotedValue(request: string): string | undefined {
  const quoteMatch = request.match(/["']([^"']+)["']/);
  return quoteMatch?.[1]?.trim();
}

/**
 * Where a field label may start: not inside another word, so "name" doesn't match in "alignmentName: CL-1", "top"
 * doesn't match in "stop 2", and "surface" doesn't match in "base surface" (idea from Jjo37/new-acad).
 */
const LABEL_START = "(?<![A-Za-z0-9_])(?<!\\b(?:base|comparison|design|existing|reference)\\s)";

/** The value after `<label>:` or `<label>=`, up to the next `word:` label, comma, semicolon or end. */
function extractNamedValue(request: string, fieldLabel: string): string | undefined {
  const expression = new RegExp(
    `${LABEL_START}${fieldLabel}\\s*[:=]\\s*(.+?)(?=\\s+[a-z][a-z0-9_]*(?:\\s+[a-z][a-z0-9_]*)?\\s*[:=]|[,;]|$)`,
    "i",
  );
  const match = request.match(expression);
  return match?.[1]?.trim();
}

/** The number after a label (the colon or equals sign is optional: "spacing 10" works). */
function extractNamedNumber(request: string, fieldLabel: string): number | undefined {
  const expression = new RegExp(`${LABEL_START}${fieldLabel}\\s*[:=]?\\s*(-?\\d+(?:\\.\\d+)?)`, "i");
  const match = request.match(expression);
  return match ? Number(match[1]) : undefined;
}

/** A path after a label, as `label: value` or a quoted value, without its quotes. */
function extractPathValue(request: string, fieldLabel: string): string | undefined {
  const named = extractNamedValue(request, fieldLabel);
  if (named) {
    return named.replace(/^['"]|['"]$/g, "").trim();
  }

  const quoted = new RegExp(`${LABEL_START}${fieldLabel}\\s*[=:]?\\s*["']([^"']+)["']`, "i").exec(request)?.[1]?.trim();
  return quoted;
}

/** A point written as `label: (x, y[, z])`, parentheses optional. */
function extractPoint3D(request: string, fieldLabel: string): Point3D | undefined {
  const namedMatch = new RegExp(
    `${LABEL_START}${fieldLabel}\\s*[:=]\\s*\\(?\\s*(-?\\d+(?:\\.\\d+)?)\\s*,\\s*(-?\\d+(?:\\.\\d+)?)(?:\\s*,\\s*(-?\\d+(?:\\.\\d+)?))?\\s*\\)?`,
    "i",
  ).exec(request);

  if (!namedMatch) {
    return undefined;
  }

  return {
    x: Number(namedMatch[1]),
    y: Number(namedMatch[2]),
    ...(namedMatch[3] !== undefined ? { z: Number(namedMatch[3]) } : {}),
  };
}

/**
 * Refuses a name capture that starts with a linking word ("from", "for", ...). The leading `\s*` matters: the pattern
 * before the capture can give back its spaces, so the capture would otherwise start at " from" and slip past. The word
 * must be followed by a space or the end, so names such as "In-Road" or "At_Grade" still count.
 */
const NAME_STOP_WORD_LOOKAHEAD = String.raw`(?!\s*(?:from|on|for|using|with|of|to|in|at)(?:\s|$))`;

/**
 * An object's name from phrasing such as "surface named EG", "rebuild corridor Main Road" or "for alignment CL-1";
 * the name stops at the next keyword (alignment, profile, spacing, file, layer, ...), so "on alignment" isn't swallowed.
 * The words are whole words ("comparison surface" is not "on surface"), and a labelled `surface: X` is left to the labels.
 */
function extractObjectName(request: string, objectType: string): string | undefined {
  const stopPattern = String.raw`(?=\s+(?:(?:on|for|using|with|from)\s+)?(?:alignment|profile|surface|corridor|assembly|design\s*speed|grid\s*spacing|spacing|file(?:path)?|output(?:path)?|inflow|outflow|bottom(?:\s+elevation)?|top(?:\s+elevation)?|style|layer|labelset)\b|$)`;
  const directMatch = new RegExp(`${objectType}\\s+(?:named|called)\\s*["']?([^"',;]+?)["']?${stopPattern}`, "i").exec(request)?.[1]?.trim();
  if (directMatch) {
    return directMatch;
  }

  // 2026-12-10, from the server audit: `\b` after the object type, so "show surfaces" doesn't name an "s", and a word
  // that describes the request rather than names an object ("show surface details") is no name; delete, remove and
  // "<type> statistics for X" name the object too, so the selection doesn't fill in another one.
  // A name never starts with a linking word: without this, "create profile from surface EG" names the profile "from".
  const verbMatch = notAName(new RegExp(`\\b(?:get|show|inspect|rebuild|update|refresh|sample|analyze|check|create|delete|remove)\\s+(?:the\\s+)?${objectType}\\b(?!\\s*[:=])\\s*["']?${NAME_STOP_WORD_LOOKAHEAD}([^"',;]+?)["']?${stopPattern}`, "i")
    .exec(request)?.[1]?.trim());
  if (verbMatch) {
    return verbMatch;
  }

  const aboutMatch = new RegExp(`\\b${objectType}\\s+(?:statistics|stats|details|info|properties)\\s+(?:for|of)\\s+["']?${NAME_STOP_WORD_LOOKAHEAD}([^"',;]+?)["']?${stopPattern}`, "i")
    .exec(request)?.[1]?.trim();
  if (aboutMatch) {
    return aboutMatch;
  }

  const forMatch = new RegExp(`\\b(?:for|on|using|with)\\s+(?:the\\s+|an?\\s+)?${objectType}\\b(?!\\s*[:=])\\s*["']?${NAME_STOP_WORD_LOOKAHEAD}([^"',;]+?)["']?${stopPattern}`, "i").exec(request)?.[1]?.trim();
  return notAName(forMatch);
}

/** Words that follow an object type to say what is wanted about it, never its name ("show surface details"). */
const NOT_NAMES = new Set(["details", "detail", "info", "information", "statistics", "stats", "properties", "data"]);

/** The captured name, or undefined when it is only one of NOT_NAMES. */
function notAName(name: string | undefined): string | undefined {
  return name && !NOT_NAMES.has(name.toLowerCase()) ? name : undefined;
}

/** A network/pipe/structure/fitting name: `<type>: X` / `<type> name: X` first, then phrasing such as "pipe named P-1". */
function extractSimpleNamedObject(request: string, objectType: string): string | undefined {
  return extractNamedValue(request, `${objectType}(?:\\s*name)?`)
    ?? extractObjectName(request, objectType);
}

/** Base and comparison surfaces from "between surfaces A and B", or from `base:` / `comparison:` (or `design:`) labels. */
function extractSurfacePair(request: string) {
  const betweenMatch = /between\s+surfaces?\s+["']?([^"',;]+)["']?\s+and\s+["']?([^"',;]+)["']?/i.exec(request);
  if (betweenMatch) {
    return {
      baseSurface: betweenMatch[1].trim(),
      comparisonSurface: betweenMatch[2].trim(),
    };
  }

  return {
    baseSurface: extractNamedValue(request, "base(?:\\s+surface)?"),
    comparisonSurface: extractNamedValue(request, "comparison(?:\\s+surface)?") ?? extractNamedValue(request, "design(?:\\s+surface)?"),
  };
}

/**
 * Whether a field counts as given: non-blank string, finite number, non-empty array, or any other non-null value.
 * The one rule for the whole orchestrator: the router, WorkflowPlanner and civil3d_orchestrate.ts all use it.
 */
export function hasRequiredValue(value: unknown): boolean {
  if (typeof value === "string") {
    return value.trim().length > 0;
  }

  if (typeof value === "number") {
    return Number.isFinite(value);
  }

  if (Array.isArray(value)) {
    return value.length > 0;
  }

  return value != null;
}

/**
 * Every value the request names. Labelled values (`alignment: X`) are preferred over phrasing ("alignment X"), and a
 * quoted value is used for the alignment or surface name only when the request mentions that object type.
 */
function extractParams(request: string): RouteParams {
  const quotedValue = extractQuotedValue(request);
  const alignmentName = extractNamedValue(request, "alignment(?:name)?");
  const profileName = extractNamedValue(request, "profile(?:name)?");
  const assemblyName = extractNamedValue(request, "assembly(?:\\s*name)?") ?? extractObjectName(request, "assembly");
  const surfaceName = extractNamedValue(request, "surface(?:name)?");
  const networkName = extractSimpleNamedObject(request, "network");
  const pipeName = extractSimpleNamedObject(request, "pipe");
  const structureName = extractSimpleNamedObject(request, "structure");
  const fittingName = extractSimpleNamedObject(request, "fitting");
  const partName = extractNamedValue(request, "part(?:\\s*name)?");
  const partsList = extractNamedValue(request, "parts\\s*list");
  const targetType = extractNamedValue(request, "target\\s*type");
  const targetName = extractNamedValue(request, "target(?:name)?");
  const newPartName = extractNamedValue(request, "new\\s*part(?:name)?");
  const startPoint = extractPoint3D(request, "start\\s*point");
  const endPoint = extractPoint3D(request, "end\\s*point");
  const position = extractPoint3D(request, "position");
  const { baseSurface, comparisonSurface } = extractSurfacePair(request);
  const style = extractNamedValue(request, "style");
  const layer = extractNamedValue(request, "layer");
  const labelSet = extractNamedValue(request, "labelset");
  const filePath = extractPathValue(request, "file(?:path)?");
  const outputPath = extractPathValue(request, "output(?:path)?");
  const projectFolder = extractPathValue(request, "project\\s*folder");
  const templatePath = extractPathValue(request, "template(?:\\s*path)?");
  const saveAs = extractPathValue(request, "save\\s*as");
  const shortcutName = extractNamedValue(request, "shortcut(?:\\s*name)?");
  const shortcutType = extractNamedValue(request, "shortcut(?:\\s*type)?");
  const limit = extractNamedNumber(request, "limit");
  const layerPrefix = extractNamedValue(request, "layer\\s*prefix");
  const gridSpacing = extractNamedNumber(request, "grid\\s*spacing") ?? extractNamedNumber(request, "spacing");
  // A unit written after a number is kept: dropping it turned "45 mph" into 45 km/h.
  const speedWithUnit = /(\d+(?:\.\d+)?)\s*(mph|km\s*\/\s*h|kmh|kph)\b/i.exec(request);
  const speedUnits = speedWithUnit ? (speedWithUnit[2].toLowerCase() === "mph" ? "mph" as const : "kmh" as const) : undefined;
  const designSpeed = extractNamedNumber(request, "design\\s*speed")
    ?? extractNamedNumber(request, "design\\s*speed\\s+of")
    ?? speedWithUnit?.[1];
  const inflow = extractNamedNumber(request, "inflow");
  const outflow = extractNamedNumber(request, "outflow");
  const bottomElevation = extractNamedNumber(request, "bottom(?:\\s+elevation)?");
  const topElevation = extractNamedNumber(request, "top(?:\\s+elevation)?");
  const minCoverDepth = extractNamedNumber(request, "min\\s*cover(?:\\s*depth)?");
  const maxCoverDepth = extractNamedNumber(request, "max\\s*cover(?:\\s*depth)?");
  const namedSurface = extractObjectName(request, "surface");
  const namedAlignment = extractObjectName(request, "alignment");
  const namedProfile = extractObjectName(request, "profile");
  const namedCorridor = extractObjectName(request, "corridor");

  const createSurfaceName = /(?:create|make|add)\s+(?:a\s+|an\s+)?surface\s+(?!from\b)(?:named|called)?\s*([a-z0-9_\-]+)/i.exec(request)?.[1];
  const createSurfaceFromDemName = /(?:create|make|add)\s+(?:a\s+|an\s+)?surface\s+from\s+dem\s+(?:named|called)?\s*([a-z0-9_\-]+)/i.exec(request)?.[1];
  const createLayoutProfileName = /(?:create|make|add)\s+(?:a\s+)?(?:layout|design|proposed)\s+profile\s+(?:named|called)?\s*([a-z0-9_\-]+)(?=\s+(?:on|for|using)\b|$)/i.exec(request)?.[1];
  const profileFromSurfaceName = new RegExp(String.raw`(?:profile)\s+(?:named|called)?\s*${NAME_STOP_WORD_LOOKAHEAD}([a-z0-9_\-]+)`, "i").exec(request)?.[1];
  const normalizedRequest = normalize(request);
  const resolvedQuotedName = quotedValue ?? undefined;
  // A new corridor is never named after the alignment it runs along: without a name of its own, it is asked for.
  const makesCorridor = /\b(?:create|make|build|add)\s+(?:an?\s+|the\s+)?(?:new\s+)?corridor\b/i.test(request);
  const genericObjectName = makesCorridor ? namedCorridor : namedSurface ?? namedAlignment ?? namedCorridor ?? resolvedQuotedName;

  return {
    name: createSurfaceFromDemName
      ?? createSurfaceName
      ?? extractNamedValue(request, "name")
      ?? genericObjectName,
    alignmentName: alignmentName ?? namedAlignment ?? (normalizedRequest.includes("alignment") ? resolvedQuotedName : undefined),
    corridorName: namedCorridor ?? extractNamedValue(request, "corridor(?:name)?") ?? undefined,
    profileName: profileName ?? namedProfile ?? createLayoutProfileName ?? profileFromSurfaceName ?? undefined,
    assemblyName: assemblyName ?? undefined,
    surfaceName: surfaceName ?? namedSurface ?? (normalizedRequest.includes("surface") ? resolvedQuotedName : undefined),
    projectFolder: projectFolder ?? undefined,
    shortcutName: shortcutName ?? undefined,
    shortcutType: shortcutType ?? undefined,
    templatePath: templatePath ?? undefined,
    saveAs: saveAs ?? undefined,
    limit: limit ?? undefined,
    layerPrefix: layerPrefix ?? undefined,
    networkName: networkName ?? undefined,
    pipeName: pipeName ?? undefined,
    structureName: structureName ?? undefined,
    fittingName: fittingName ?? undefined,
    partName: partName ?? undefined,
    partsList: partsList ?? undefined,
    targetType: targetType ?? undefined,
    targetName: targetName ?? undefined,
    newPartName: newPartName ?? undefined,
    startPoint: startPoint ?? undefined,
    endPoint: endPoint ?? undefined,
    position: position ?? undefined,
    baseSurface: baseSurface ?? undefined,
    comparisonSurface: comparisonSurface ?? undefined,
    style: style ?? undefined,
    layer: layer ?? undefined,
    labelSet: labelSet ?? undefined,
    filePath: filePath ?? undefined,
    outputPath: outputPath ?? undefined,
    gridSpacing: gridSpacing ?? undefined,
    designSpeed: typeof designSpeed === "string" ? Number(designSpeed) : designSpeed,
    speedUnits,
    inflow: inflow ?? undefined,
    outflow: outflow ?? undefined,
    bottomElevation: bottomElevation ?? undefined,
    topElevation: topElevation ?? undefined,
    minCoverDepth: minCoverDepth ?? undefined,
    maxCoverDepth: maxCoverDepth ?? undefined,
  };
}

/**
 * A route's score for a request: the tool name (12+), the title (6), each keyword or plural found (4 for a phrase,
 * 2 for one word), small bonuses when the request names the route's domain, and 10 for an explicit route. The
 * routes chosen for typical requests are checked by tests/orchestration.test.ts; run it after changing them.
 */
function scoreRequest(normalizedRequest: string, entry: ToolCatalogEntry): number {
  let score = 0;
  const normalizedToolName = normalize(entry.toolName);
  const normalizedTitle = normalize(entry.title);

  if (normalizedRequest.includes(normalizedToolName)) {
    score += 12;
    score += normalizedToolName.length / 10;
  }

  if (normalizedTitle.length > 0 && normalizedRequest.includes(normalizedTitle)) {
    score += 6;
  }

  for (const keyword of entry.keywords) {
    const normalizedKeyword = normalize(keyword);
    for (const variant of buildKeywordVariants(normalizedKeyword)) {
      if (normalizedRequest.includes(variant)) {
        score += variant.split(" ").length > 1 ? 4 : 2;
        break;
      }
    }
  }

  if (entry.domain === "surface" && normalizedRequest.includes("surface")) {
    score += 2;
  }

  if (entry.domain === "alignment" && normalizedRequest.includes("alignment")) {
    score += 2;
  }

  if (entry.domain === "profile" && normalizedRequest.includes("profile")) {
    score += 2;
  }

  if (entry.domain === "corridor" && normalizedRequest.includes("corridor")) {
    score += 2;
  }

  if (entry.domain === "workflow" && normalizedRequest.includes("workflow")) {
    score += 6;
  }

  if (entry.domain === "sight_distance" && normalizedRequest.includes("sight distance")) {
    score += 2;
  }

  if (entry.domain === "detention" && normalizedRequest.includes("detention")) {
    score += 2;
  }

  if (entry.domain === "slope_analysis" && normalizedRequest.includes("slope")) {
    score += 2;
  }

  if (entry.domain === "cost_estimation" && (normalizedRequest.includes("cost") || normalizedRequest.includes("pay item") || normalizedRequest.includes("estimate"))) {
    score += 2;
  }

  if (entry.intent === "estimate_material_cost" && (normalizedRequest.includes("material cost") || normalizedRequest.includes("construction cost") || normalizedRequest.includes("cost estimate"))) {
    score += 3;
  }

  if (entry.intent === "export_pay_items" && normalizedRequest.includes("pay item")) {
    score += 2;
  }

  if (entry.domain === "docs" && normalizedRequest.includes("tool")) {
    score += 1;
  }

  if (entry.intent === "drawing_info" && (normalizedRequest.includes("drawing") || normalizedRequest.includes("project"))) {
    score += 2;
  }

  if (entry.source === "explicit") {
    score += EXPLICIT_ROUTE_BONUS;
  }

  return score;
}

/** The ranking bonus of a hand-written route (scoreRequest); not evidence that the request matched it. */
const EXPLICIT_ROUTE_BONUS = 10;

/** The share of the action's own words ("get_statistics": get, statistics) in the request, outside the tool's name. */
function actionWordsMatched(normalizedRequest: string, entry: ToolCatalogEntry): number {
  const rest = new Set(normalizedRequest.replace(normalize(entry.toolName), " ").split(/[\s_]+/));
  const actionWords = entry.action.toLowerCase().split("_");
  return actionWords.filter((word) => rest.has(word)).length / actionWords.length;
}

/**
 * Routes a request: the longest tool name found in the text wins outright; otherwise the highest-scoring route.
 * Returns the route with the parameters extracted from the text and the required fields they don't cover yet
 * (the orchestrator later fills more from the user's selection).
 */
export function routeIntent(request: string): RouteResult {
  const normalizedRequest = normalize(request);
  const extractedParams = extractParams(request);
  // Several routes share a tool's name, one per action: the words around the name pick between them ("civil3d_surface
  // delete EG" used to become its first route, list).
  const exactToolMatch = TOOL_CATALOG
    .filter((entry) => normalizedRequest.includes(normalize(entry.toolName)))
    .map((entry) => ({ entry, length: normalize(entry.toolName).length, score: actionWordsMatched(normalizedRequest, entry) }))
    .sort((left, right) => right.length - left.length || right.score - left.score)[0]?.entry;

  if (exactToolMatch) {
    const missingFields = exactToolMatch.requiredFields.filter((field) => {
      const value = extractedParams[field as keyof RouteParams];
      return !hasRequiredValue(value);
    });

    return {
      match: exactToolMatch,
      confidence: 1,
      missingFields,
      extractedParams,
      reasoning: `Matched exact tool name '${exactToolMatch.toolName}'.`,
    };
  }

  const ranked = TOOL_CATALOG.map((entry) => ({
    entry,
    score: scoreRequest(normalizedRequest, entry),
  })).sort((left, right) => right.score - left.score);

  const best = ranked[0]?.entry ?? TOOL_CATALOG[0];
  const bestScore = ranked[0]?.score ?? 0;
  const missingFields = best.requiredFields.filter((field) => {
    const value = extractedParams[field as keyof RouteParams];
    return !hasRequiredValue(value);
  });

  // The explicit-route bonus ranks routes but isn't counted in the confidence (2026-12-10, from the server audit): with
  // it every explicit route was at 1.00, so "hi" routed to civil3d_drawing info "certain".
  const matchScore = bestScore - (best.source === "explicit" ? EXPLICIT_ROUTE_BONUS : 0);
  const confidence = Math.min(1, Math.max(0, matchScore) / 8);
  const reasoning = `Matched intent '${best.intent}' in domain '${best.domain}' using ${best.source ?? "explicit"} keyword scoring.`;

  return {
    match: best,
    confidence,
    missingFields,
    extractedParams,
    reasoning,
  };
}
