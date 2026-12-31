/**
 * The runtime every manifest tool goes through: it turns a DomainToolDefinition (one file per domain in domains/)
 * into MCP tools and gives each call the same path:
 *
 *   resolveAction (exposure) -> inputSchema.parse -> (refusal of an `unsupported` action) -> approvalPolicy.enforce
 *     -> action.execute -> responseSchema.parse -> MCP result (text + structuredContent + resource link for big reports,
 *        naming any arguments the action's schema or an alias's resolveAction dropped as `ignoredArguments`)
 *
 * plus a request id for the logs, MCP progress notifications, optional idempotency keys, and one error shape
 * (buildToolErrorResult) for everything a handler throws. toolManifest.ts calls captureDomainToolHandlers (for
 * the HTTP bridge and civil3d_orchestrate) and registerSelectedDomainTools (for the MCP client) for each domain.
 * Safety: no action runs before its schema and the approval check pass, and the HTTP bridge and the orchestrator call
 * these same handlers, so they get the same checks (a composite workflow's inner steps are checked once, on the
 * workflow action). Nothing here touches a drawing; `execute` does, through the plugin.
 */
import { z, type ZodRawShape, type ZodTypeAny } from "zod";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { approvalPolicy, getActiveDrawingFingerprint, hasApprovalRisk, type ApprovalTarget } from "./approvalPolicy.js";
import { captureToolHandler } from "./toolHandlerRegistry.js";
import { adviseOnFailure } from "./failureAdvice.js";
import { fitAnswer } from "./largeAnswer.js";
import { argumentNames, suggestArguments } from "./argumentHints.js";
import { withHeartbeat } from "./progressHeartbeat.js";
import { maybeStoreReportResource, noteDrawingChange } from "./reportResourceStore.js";
import { idempotencyStore } from "./idempotencyStore.js";
import { createLogger } from "../utils/logger.js";
import { createRequestId, runAside, runWithRequestId } from "../utils/requestContext.js";
import { outcomeAdvice, outcomeOf, outcomeOfExecuteError, withOutcome } from "../utils/callOutcome.js";
import type { ToolCapability, ToolCatalogEntry, ToolDomain } from "./toolMetadata.js";

type JsonObject = Record<string, unknown>;

/** The parts of the MCP SDK's handler `extra` this file uses: the progress token, abort signal and notifier. */
interface ToolProgressExtra {
  _meta?: { progressToken?: string | number };
  signal?: AbortSignal;
  sendNotification?: (notification: {
    method: "notifications/progress";
    params: {
      progressToken: string | number;
      progress: number;
      total?: number;
      message?: string;
    };
  }) => Promise<void>;
}

/**
 * Capabilities that change something; a tool whose actions have none of them is annotated readOnlyHint. Wider than
 * approvalPolicy.ts's set (it adds "generate" and "register"), so a report or knowledge tool is not hinted read-only
 * even though it may need no approval.
 */
const MUTATING_CAPABILITIES = new Set<ToolCapability>([
  "create",
  "edit",
  "delete",
  "manage",
  "generate",
  "register",
  "export",
  "import",
]);
const log = createLogger("DomainRuntime");

/**
 * One action of a domain. `capabilities` and `safeForRetry` decide approval (approvalPolicy.ts) and the MCP hints;
 * `requiresActiveDrawing` decides whether the drawing fingerprint is needed; `pluginMethods` names the C# methods
 * `execute` calls (checked against CommandDispatcher.cs by a test, and listed in docs/tools.generated.md).
 */
export interface DomainActionDefinition<TArgs = JsonObject> {
  action: string;
  inputSchema: z.ZodType<TArgs>;
  execute: (args: TArgs) => Promise<unknown>;
  responseSchema?: ZodTypeAny;
  capabilities: ToolCapability[];
  requiresActiveDrawing: boolean;
  safeForRetry: boolean;
  pluginMethods?: string[];
  /**
   * True when these validated arguments make the call change nothing: no drawing change and no file written (a
   * `dryRun`, `applyChanges` off, no `outputPath`). Then the call needs no approval (approvalTargetFor). Declare it
   * only for arguments the plugin really honours that way; every other call keeps the action's normal approval.
   */
  readOnlyWhen?: (args: TArgs) => boolean;
  /**
   * Set when Civil 3D can't do this action at all (its plugin method always refuses with CIVIL3D.API_ERROR): the
   * runtime then answers CIVIL3D.API_ERROR with this text after validating the arguments, asks no approval and never
   * calls the plugin. Remove it (and the action's approval applies again) once the plugin can do it.
   */
  unsupported?: string;
}

/**
 * One MCP tool that reaches some of a domain's actions. `inputShape` is the schema the client sees;
 * `resolveAction` maps the raw arguments to an action and that action's arguments (an alias fixes the action and
 * may rename fields). The optional catalog fields override what buildDomainToolCatalogEntries would derive.
 */
export interface DomainToolExposure {
  toolName: string;
  displayName: string;
  description: string;
  inputShape: ZodRawShape;
  supportedActions: string[];
  resolveAction: (rawArgs: JsonObject) => { action: string; args: JsonObject };
  capabilities?: ToolCapability[];
  operations?: string[];
  pluginMethods?: string[];
  requiresActiveDrawing?: boolean;
  safeForRetry?: boolean;
  status?: "implemented" | "planned";
}

/** A domain: its actions and its exposures; exposures[0] is the canonical tool shown in compact mode. */
export interface DomainToolDefinition {
  domain: ToolDomain;
  actions: Record<string, DomainActionDefinition>;
  exposures: DomainToolExposure[];
}

/** Distinct non-empty strings in first-seen order, or undefined when there are none (keeps catalog entries lean). */
function uniqueStrings(values: Iterable<string | undefined>): string[] | undefined {
  const unique = [...new Set([...values].filter((value): value is string => Boolean(value)))];
  return unique.length > 0 ? unique : undefined;
}

function uniqueCapabilities(values: Iterable<ToolCapability | undefined>): ToolCapability[] {
  return [...new Set([...values].filter((value): value is ToolCapability => Boolean(value)))];
}

/**
 * The MCP error result for anything a handler threw: `isError`, the message prefixed with the tool and action, and
 * `errorCode` / `rpcCode` taken from the error when it carries them (Civil3DRpcError, knowledgeError, the approval
 * errors' CIVIL3D.APPROVAL_REQUIRED / APPROVAL_INVALID), otherwise inferred from the message. The HTTP bridge reads
 * errorCode to choose the status.
 */
function buildToolErrorResult(toolName: string, actionName: string | undefined, error: unknown) {
  const message = error instanceof Error ? error.message : String(error);
  const typedErrorCode = error && typeof error === "object" && "code" in error
    && typeof error.code === "string"
    ? error.code
    : undefined;
  const errorCode = typedErrorCode ?? inferDomainErrorCode(message);
  const typedRpcCode = error && typeof error === "object" && "rpcCode" in error
    && typeof error.rpcCode === "number"
    ? error.rpcCode
    : undefined;
  const rpcCode = typedRpcCode ?? inferRpcErrorCode(errorCode);
  const scopedName = actionName ? `${toolName} action '${actionName}'` : toolName;
  // Errors from inside execute were marked there (markExecuteFailure); anything else failed before execute ran.
  const outcome = outcomeOf(error) ?? "not_started";
  const changesDrawing = Boolean(error && typeof error === "object" && "changesDrawing" in error && error.changesDrawing);
  const advice = changesDrawing ? outcomeAdvice(outcome, errorCode, message) : undefined;

  console.error(`Error in ${scopedName}:`, error);

  return {
    content: [
      {
        type: "text" as const,
        text: `${scopedName} failed: ${message}${advice ? ` ${advice}` : ""}`,
      },
    ],
    isError: true,
    errorCode,
    rpcCode,
    outcome,
  };
}

/**
 * Marks an error thrown by an action's execute with its outcome (callOutcome.ts) and, for an action that can change
 * the drawing, `changesDrawing`, so buildToolErrorResult adds what to do next. A thrown non-Error becomes an Error.
 */
function markExecuteFailure(error: unknown, actionDefinition: DomainActionDefinition): Error {
  const marked = error instanceof Error ? error : new Error(String(error));
  withOutcome(marked, outcomeOfExecuteError(error));
  const changesDrawing = actionDefinition.requiresActiveDrawing
    && actionDefinition.capabilities.some((capability) => DRAWING_CHANGING_CAPABILITIES.has(capability));
  return Object.assign(marked, { changesDrawing });
}

/** An image an action returned: base64 data and its type (image/png or image/jpeg). */
interface ResultImage { data: string; mimeType: string }

/**
 * Takes the pictures out of an action's answer: an object answer's `mcpImages` array (ViewImageCommands.cs on the
 * plugin side) is removed from the JSON and returned as image blocks, so megabytes of base64 never end up in the text,
 * the report store or the size check. Only PNG and JPEG with non-empty data are kept; anything else is left out.
 */
export function takeImages(response: unknown): { result: unknown; images: ResultImage[] } {
  if (!response || typeof response !== "object" || Array.isArray(response) || !("mcpImages" in response)) {
    return { result: response, images: [] };
  }

  const { mcpImages, ...rest } = response as Record<string, unknown>;
  const images = Array.isArray(mcpImages)
    ? mcpImages.filter((image): image is ResultImage =>
      Boolean(image) && typeof image === "object"
      && typeof (image as ResultImage).data === "string" && (image as ResultImage).data.length > 0
      && ((image as ResultImage).mimeType === "image/png" || (image as ResultImage).mimeType === "image/jpeg"))
    : [];
  return { result: { ...rest, imageCount: images.length }, images };
}

/** Arguments the runtime itself reads, not the action's schema. */
const RUNTIME_ARGUMENTS = new Set(["action", "approvalToken", "idempotencyKey"]);

/**
 * The names of arguments the caller sent that the action's schema doesn't take. Zod drops unknown keys without a word,
 * and a canonical tool's input lists every action's fields, so a name meant for one action reaches another unnoticed:
 * `structureName` sent to add_structure (which takes `name`) made a structure with Civil 3D's default name. The
 * answer names them (see withIgnoredArguments) so the caller can see what had no effect.
 */
export function ignoredArgumentNames(sent: unknown, parsed: unknown): string[] {
  if (!isRecord(sent) || !isRecord(parsed)) return [];
  return Object.keys(sent).filter((key) => !RUNTIME_ARGUMENTS.has(key) && sent[key] !== undefined && !(key in parsed));
}

/**
 * Raw arguments the exposure doesn't list and that didn't reach the validated arguments. An alias's resolveAction
 * builds the action's arguments itself and may leave a misnamed optional argument out, so comparing only the
 * resolved and parsed arguments never saw it. A key the exposure doesn't list but that still reached the action
 * (passed through and accepted) had an effect and isn't reported. `action` is checked too: an alias that fixes its
 * action and drops the one sent should say so. Exported for tests.
 */
export function droppedByExposure(exposure: DomainToolExposure, rawArgs: unknown, parsed: unknown): string[] {
  if (!isRecord(rawArgs)) return [];
  const listed = new Set(Object.keys(exposure.inputShape));
  const reached = isRecord(parsed) ? parsed : {};
  return Object.keys(rawArgs).filter((key) =>
    key !== "approvalToken" && key !== "idempotencyKey" && rawArgs[key] !== undefined
    && !listed.has(key) && !(key in reached));
}

/** An object answer with `ignoredArguments` added when any were ignored, with the names they were probably meant to
 * be; other answers are returned unchanged. */
export function withIgnoredArguments(result: unknown, ignored: string[], didYouMean?: Record<string, string>): unknown {
  if (ignored.length === 0 || !isRecord(result)) return result;
  return {
    ...result,
    ignoredArguments: {
      names: ignored,
      ...(didYouMean ? { didYouMean } : {}),
      note: "These arguments are not used by this action and had no effect; check the action's inputs (civil3d_tools describe) for the right names.",
    },
  };
}

/**
 * The plugin's post-commit verification (`verified`, `verificationWarning`; PostCommitVerification.cs) and what Civil 3D
 * logged during the call (`civil3dWarnings`; EventWindow.cs) kept on an answer whose response schema doesn't list them:
 * a strict schema would otherwise drop the fields saying the drawing doesn't hold what was asked, or why.
 */
export function keepVerification(raw: unknown, validated: unknown): unknown {
  if (!isRecord(raw) || !isRecord(validated)) return validated;
  const kept = { ...validated };
  for (const key of ["verified", "verificationWarning", "civil3dWarnings"]) {
    if (key in raw && !(key in kept)) kept[key] = raw[key];
  }
  return kept;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return Boolean(value) && typeof value === "object" && !Array.isArray(value);
}

/** Capabilities of an action that can change the drawing or write files from it (for the outcome advice). */
const DRAWING_CHANGING_CAPABILITIES = new Set<ToolCapability>([
  "create", "edit", "delete", "manage", "generate", "export", "import",
]);

/** The ones among them that change what is in the drawing, so an answer kept from before may be out of date. */
const CONTENT_CHANGING_CAPABILITIES = new Set<ToolCapability>(["create", "edit", "delete", "generate", "import"]);

/**
 * The call's arguments as the approval token is hashed: through the tool's own input shape, as
 * civil3d_request_approval hashes them (defaults filled, unknown keys such as idempotencyKey left out), plus the
 * token. MCP calls arrive with defaults already filled, but the HTTP bridge, civil3d_tools_call and the orchestrator
 * pass raw arguments, so hashing those as sent refused every action with a default (a point's z) and every call with
 * an idempotencyKey. Exported for tests.
 */
export function approvalArguments(exposure: DomainToolExposure, rawArgs: JsonObject): JsonObject {
  const parsed = z.object(exposure.inputShape).safeParse(rawArgs);
  const normalized = (parsed.success ? parsed.data : rawArgs) as JsonObject;
  return rawArgs.approvalToken === undefined ? normalized : { ...normalized, approvalToken: rawArgs.approvalToken };
}

/**
 * What approvalPolicy.ts needs to decide on one call of an action: its declaration, plus `readOnlyCall` when the
 * action is unsupported (never sent to the plugin) or its readOnlyWhen says these validated arguments change nothing.
 * Used for the real call (executeExposure) and by civil3d_preview_action / civil3d_request_approval, so all three
 * decide the same way.
 */
export function approvalTargetFor(
  toolName: string,
  actionDefinition: DomainActionDefinition,
  parsedArgs: JsonObject,
): ApprovalTarget {
  return {
    toolName,
    action: actionDefinition.action,
    capabilities: actionDefinition.capabilities,
    safeForRetry: actionDefinition.safeForRetry,
    requiresActiveDrawing: actionDefinition.requiresActiveDrawing,
    readOnlyCall: actionDefinition.unsupported !== undefined || actionDefinition.readOnlyWhen?.(parsedArgs) === true,
  };
}

/** The CIVIL3D.API_ERROR for an action declared `unsupported`: nothing was sent to Civil 3D, nothing changed. */
function unsupportedActionError(actionDefinition: DomainActionDefinition): Error {
  return Object.assign(
    new Error(`Civil 3D can't do '${actionDefinition.action}' from here, so nothing was changed. ${actionDefinition.unsupported}`),
    { code: "CIVIL3D.API_ERROR", rpcCode: -32050 },
  );
}

/**
 * Runs a schema step and turns a zod failure into CIVIL3D.INVALID_INPUT with a readable message ("path: problem; ..."),
 * so the AI gets an input error it can act on instead of CIVIL3D.INTERNAL_ERROR wrapping raw zod JSON.
 */
export function asInvalidInput<T>(step: () => T): T {
  try {
    return step();
  } catch (error) {
    if (!(error instanceof z.ZodError)) throw error;
    const problems = error.issues.map((issue) =>
      issue.path.length > 0 ? `${issue.path.join(".")}: ${issue.message}` : issue.message);
    throw Object.assign(new Error(`Invalid input: ${problems.join("; ")}`), { code: "CIVIL3D.INVALID_INPUT" });
  }
}

/**
 * The error for an answer that doesn't fit the action's response schema. The bare zod error was coded INVALID_INPUT, so
 * the AI "corrected" its arguments and sent a change that had already run.
 */
function unexpectedAnswerError(actionName: string, error: unknown): Error {
  const problems = error instanceof z.ZodError
    ? error.issues.slice(0, 5).map((issue) => `${issue.path.join(".") || "answer"}: ${issue.message}`).join("; ")
    : String(error);
  return Object.assign(new Error(
    `'${actionName}' ran and Civil 3D answered, but not in the form this server expects (${problems}). The arguments weren't the problem.`,
  ), { code: "CIVIL3D.API_ERROR" });
}

/** A CIVIL3D.* code guessed from an untyped error's message (timeouts, connection failures, not found, ...). */
function inferDomainErrorCode(message: string): string {
  if (/timed out|timeout/i.test(message)) return "CIVIL3D.TIMEOUT";
  if (/failed to connect|connection (?:failed|closed)|plugin not running/i.test(message)) return "CIVIL3D.UNAVAILABLE";
  if (/approval required|already exists|conflict/i.test(message)) return "CIVIL3D.CONFLICT";
  if (/not found|does not exist/i.test(message)) return "CIVIL3D.OBJECT_NOT_FOUND";
  if (/not registered|unknown tool/i.test(message)) return "CIVIL3D.METHOD_NOT_FOUND";
  if (/missing required|required fields?|invalid (?:input|parameter)|validation/i.test(message)) return "CIVIL3D.INVALID_INPUT";
  return "CIVIL3D.INTERNAL_ERROR";
}

/** The JSON-RPC number for a CIVIL3D.* code, matching JsonRpcProtocol.NumericErrorCode on the plugin side. */
function inferRpcErrorCode(domainCode: string): number {
  if (domainCode === "CIVIL3D.METHOD_NOT_FOUND") return -32601;
  if (domainCode === "CIVIL3D.INVALID_INPUT") return -32602;
  if (domainCode === "CIVIL3D.UNAVAILABLE") return -32001;
  if (domainCode === "CIVIL3D.OBJECT_NOT_FOUND") return -32004;
  if (domainCode === "CIVIL3D.TIMEOUT") return -32008;
  if (domainCode === "CIVIL3D.CONFLICT") return -32009;
  if (domainCode === "CIVIL3D.CANCELLED") return -32010;
  if (domainCode === "CIVIL3D.API_ERROR") return -32050;
  return -32000;
}

/**
 * Runs one call: resolve and validate the action, refuse an `unsupported` action (CIVIL3D.API_ERROR, no plugin call),
 * refuse an idempotencyKey on a non-retryable action, enforce approval (decided on the validated arguments, see
 * approvalTargetFor; the token is bound to exactly the raw arguments the client sent), execute, validate the
 * response, keep a large or report-like answer as an MCP resource, and cut an answer too big to send to its shape
 * (largeAnswer.ts). With an idempotencyKey the result is shared
 * between identical calls on the same drawing (idempotencyStore.ts); approvalToken and the key itself are left out
 * of the signature.
 */
async function executeExposure(
  definition: DomainToolDefinition,
  exposure: DomainToolExposure,
  rawArgs: JsonObject,
  progressExtra?: ToolProgressExtra,
) {
  const resolved = asInvalidInput(() => exposure.resolveAction(rawArgs));
  const actionName = resolved.action;

  if (!exposure.supportedActions.includes(actionName)) {
    throw Object.assign(new Error(
      `Unsupported action '${actionName}' for tool '${exposure.toolName}'. ` +
      `Supported actions: ${(exposure.operations ?? exposure.supportedActions).join(", ")}.`,
    ), { code: "CIVIL3D.INVALID_INPUT" });
  }

  const actionDefinition = definition.actions[actionName];
  if (!actionDefinition) {
    throw new Error(`Action '${actionName}' is not defined for domain '${definition.domain}'.`);
  }

  // What the action takes by the names this tool uses; an alias that renames its arguments goes by its own list.
  const known = exposure.inputShape.action
    ? argumentNames(actionDefinition.inputSchema)
    : Object.keys(exposure.inputShape);
  const suggest = (names: string[]) => suggestArguments(names, known, Object.keys(rawArgs));
  let parsedArgs: JsonObject;
  try {
    parsedArgs = asInvalidInput(() => actionDefinition.inputSchema.parse(resolved.args));
  } catch (error) {
    // A required argument is often missing because it was sent under another name.
    const meant = suggest(Object.keys(rawArgs).filter((name) => !RUNTIME_ARGUMENTS.has(name) && !known.includes(name)));
    if (meant && error instanceof Error) {
      error.message += Object.entries(meant)
        .map(([sent, right]) => `; '${sent}' isn't an argument of '${actionName}': did you mean '${right}'?`).join("");
    }
    throw error;
  }
  const ignoredArguments = [...new Set([
    ...ignoredArgumentNames(resolved.args, parsedArgs),
    ...droppedByExposure(exposure, rawArgs, parsedArgs),
  ])];
  if (actionDefinition.unsupported !== undefined) {
    throw unsupportedActionError(actionDefinition);
  }
  const idempotencyKey = typeof rawArgs.idempotencyKey === "string"
    ? rawArgs.idempotencyKey
    : undefined;
  if (idempotencyKey && !actionDefinition.safeForRetry) {
    const error = new Error(`Action '${actionName}' does not support idempotent retries.`) as Error & { code: string };
    error.code = "CIVIL3D.INVALID_INPUT";
    throw error;
  }

  const executeOnce = async () => {
    // The decision uses the validated arguments (what execute will get); the token hash uses the raw ones.
    await runAside(() => approvalPolicy.enforce(approvalTargetFor(exposure.toolName, actionDefinition, parsedArgs as JsonObject), approvalArguments(exposure, rawArgs)));
    await emitProgress(
      progressExtra,
      50,
      100,
      `${exposure.displayName}: validated and executing '${actionName}'.`,
    );
    let response: unknown;
    let validatedResponse: unknown;
    try {
      const run = () => actionDefinition.execute(parsedArgs);
      response = progressExtra?._meta?.progressToken === undefined
        ? await run()
        : await withHeartbeat(run, (progress, message) => emitProgress(progressExtra, progress, 100, `${exposure.displayName}: ${message}`));
    } catch (error) {
      throw markExecuteFailure(error, actionDefinition);
    } finally {
      // Answers kept from before this may no longer be true (reportResourceStore.ts); a failed change can have begun.
      if (actionDefinition.requiresActiveDrawing && actionDefinition.readOnlyWhen?.(parsedArgs) !== true
        && actionDefinition.capabilities.some((capability) => CONTENT_CHANGING_CAPABILITIES.has(capability))) noteDrawingChange();
    }
    try {
      validatedResponse = keepVerification(response, actionDefinition.responseSchema
        ? actionDefinition.responseSchema.parse(response)
        : response);
    } catch (error) {
      // The action ran and answered, but not in the declared shape: what it did is not known from here.
      throw markExecuteFailure(withOutcome(unexpectedAnswerError(actionName, error), "unknown"), actionDefinition);
    }
    // Pictures (civil3d_drawing view_image) travel as MCP image blocks, never inside the JSON text.
    const { result: imageless, images } = takeImages(validatedResponse);
    const textResponse = withIgnoredArguments(imageless, ignoredArguments, suggest(ignoredArguments));
    const serializedResponse = JSON.stringify(textResponse, null, 2);
    const reportResource = maybeStoreReportResource(actionName, serializedResponse);
    const answer = fitAnswer(textResponse, serializedResponse, reportResource?.uri);

    return {
      content: [
        { type: "text" as const, text: answer.text },
        ...images.map((image) => ({ type: "image" as const, data: image.data, mimeType: image.mimeType })),
        ...(reportResource ? [{
          type: "resource_link" as const,
          uri: reportResource.uri,
          name: reportResource.name,
          description: "Structured Civil 3D result retained for MCP resource retrieval.",
          mimeType: "application/json",
          size: reportResource.size,
        }] : []),
      ],
      structuredContent: { action: actionName, result: answer.result },
    };
  };

  // A keyed call shares the first identical call's promise, so approval is enforced (and its token used) only once.
  if (!idempotencyKey) return executeOnce();
  const signature = { ...rawArgs };
  delete signature.approvalToken;
  delete signature.idempotencyKey;
  const drawingScope = actionDefinition.requiresActiveDrawing
    ? await runAside(getActiveDrawingFingerprint)
    : "drawing-independent";
  return idempotencyStore.execute(
    `${exposure.toolName}:${actionName}:${drawingScope}`,
    idempotencyKey,
    signature,
    executeOnce,
  );
}

/** Sends an MCP progress notification when the client asked for progress; a failed send is logged, never fatal. */
async function emitProgress(
  extra: ToolProgressExtra | undefined,
  progress: number,
  total: number,
  message: string,
): Promise<void> {
  const progressToken = extra?._meta?.progressToken;
  if (progressToken === undefined || typeof extra?.sendNotification !== "function") {
    return;
  }

  try {
    await extra.sendNotification({
      method: "notifications/progress",
      params: { progressToken, progress, total, message },
    });
  } catch (error) {
    console.warn(`Failed to send MCP progress notification for '${message}':`, error);
  }
}

/** The MCP output schema: { action, result } with the union of the supported actions' response schemas. */
export function buildExposureOutputSchema(
  definition: DomainToolDefinition,
  exposure: DomainToolExposure,
): ZodTypeAny {
  const actionNames = exposure.supportedActions;
  const actionSchema = actionNames.length > 0
    ? z.enum(actionNames as [string, ...string[]])
    : z.string();
  const responseSchemas = actionNames.map((actionName) =>
    definition.actions[actionName]?.responseSchema ?? z.unknown()
  );
  // An answer over the inline budget comes back shortened (largeAnswer.ts fitAnswer: { truncated: true, ... }), which
  // a strict response schema with required fields would refuse after the action had already run (2026-12-03 review):
  // the shortened shape is always allowed too.
  const shortenedAnswer = z.object({ truncated: z.literal(true) }).passthrough();
  const resultSchema = responseSchemas.length === 0
    ? z.unknown()
    : z.union([...responseSchemas, shortenedAnswer] as unknown as [ZodTypeAny, ZodTypeAny, ...ZodTypeAny[]]);

  return z.object({ action: actionSchema, result: resultSchema });
}

/**
 * MCP tool annotations derived from the actions: readOnlyHint when none mutates, destructiveHint when any needs
 * approval, idempotentHint when all are safe to retry. openWorldHint is false: the tools act on the local drawing.
 */
export function buildExposureAnnotations(
  definition: DomainToolDefinition,
  exposure: DomainToolExposure,
) {
  const actions = exposure.supportedActions
    .map((actionName) => definition.actions[actionName])
    .filter((action): action is DomainActionDefinition => Boolean(action));
  const isReadOnly = actions.every((action) =>
    action.capabilities.every((capability) => !MUTATING_CAPABILITIES.has(capability))
  );
  const isDestructive = actions.some((action) => hasApprovalRisk({
    toolName: exposure.toolName,
    action: action.action,
    capabilities: action.capabilities,
    safeForRetry: action.safeForRetry,
  }));

  return {
    title: exposure.displayName,
    readOnlyHint: isReadOnly,
    destructiveHint: isDestructive,
    idempotentHint: actions.length > 0 && actions.every((action) => action.safeForRetry),
    openWorldHint: false,
  };
}

/**
 * The handler for one exposure: gives the call a request id (carried with the abort signal through
 * requestContext.ts, so the plugin call can be cancelled and logs line up), sends progress, logs start and end, and
 * turns any error into buildToolErrorResult. It never throws; the request id is returned in `_meta`.
 */
function createExposureHandler(
  definition: DomainToolDefinition,
  exposure: DomainToolExposure,
) {
  return async (rawArgs: JsonObject, extra?: unknown) => {
    const progressExtra = extra && typeof extra === "object"
      ? extra as ToolProgressExtra
      : undefined;
    const requestId = createRequestId();
    const startedAt = performance.now();
    return runWithRequestId(requestId, async () => {
      try {
        log.info("Tool request started", { requestId, tool: exposure.toolName });
        await emitProgress(progressExtra, 0, 100, `${exposure.displayName}: request received.`);
        const result = await executeExposure(definition, exposure, rawArgs, progressExtra);
        await emitProgress(progressExtra, 100, 100, `${exposure.displayName}: completed.`);
        log.info("Tool request completed", {
          requestId,
          tool: exposure.toolName,
          durationMs: Math.round(performance.now() - startedAt),
        });
        return { ...result, _meta: { requestId } };
      } catch (error) {
      const actionName =
        typeof rawArgs.action === "string"
          ? String(rawArgs.action)
          : exposure.supportedActions.length === 1
            ? exposure.supportedActions[0]
            : undefined;

        await emitProgress(progressExtra, 100, 100, `${exposure.displayName}: failed.`);
        log.error("Tool request failed", {
          requestId,
          tool: exposure.toolName,
          durationMs: Math.round(performance.now() - startedAt),
          error: error instanceof Error ? error.message : String(error),
        });
        const failed = buildToolErrorResult(exposure.toolName, actionName, error);
        const actionDefinition = actionName ? definition.actions[actionName] : undefined;
        const advice = await adviseOnFailure(exposure.toolName, actionName, rawArgs, failed.errorCode,
          error instanceof Error ? error.message : String(error), outcomeOf(failed),
          !actionDefinition || actionDefinition.capabilities.some((capability) => DRAWING_CHANGING_CAPABILITIES.has(capability)));
        if (advice.note || advice.relatedLessons) {
          failed.content.push({ type: "text" as const, text: JSON.stringify(advice, null, 2) });
        }
        return { ...failed, ...(advice.repeatCount ? { repeatCount: advice.repeatCount } : {}), _meta: { requestId } };
      }
    }, progressExtra?.signal);
  };
}

/**
 * Stores a handler for every exposure, aliases included, in toolHandlerRegistry.ts, so the HTTP bridge and
 * civil3d_orchestrate can call any tool even when compact mode doesn't list it to MCP clients.
 */
export function captureDomainToolHandlers(definition: DomainToolDefinition) {
  for (const exposure of definition.exposures) {
    captureToolHandler(exposure.toolName, createExposureHandler(definition, exposure));
  }
}

/**
 * Registers the given exposures with the MCP server, adding the arguments every tool accepts (`approvalToken`,
 * `idempotencyKey`), the output schema and the annotations.
 */
export function registerSelectedDomainTools(
  server: McpServer,
  definition: DomainToolDefinition,
  exposures: DomainToolExposure[],
) {
  for (const exposure of exposures) {
    server.registerTool(
      exposure.toolName,
      {
        title: exposure.displayName,
        description: exposure.description,
        // Passthrough: the MCP library parses each call against this schema and would silently drop an argument it
        // doesn't list; let it through instead, so executeExposure names it in `ignoredArguments` (seen live: an
        // unknown argument vanished before the runtime could report it).
        inputSchema: z.object({
          ...exposure.inputShape,
          approvalToken: z.string().min(1).optional(),
          idempotencyKey: z.string().min(1).max(128).optional(),
        }).passthrough(),
        outputSchema: buildExposureOutputSchema(definition, exposure),
        annotations: buildExposureAnnotations(definition, exposure),
      },
      createExposureHandler(definition, exposure),
    );
  }
}

/**
 * Catalog entries (tool_catalog.ts, docs/tools.generated.md, civil3d://catalog/tools) for a domain's exposures:
 * capabilities and plugin methods merged from the supported actions, `operations` when there is more than one,
 * requiresActiveDrawing if any action needs it, safeForRetry only if every action is.
 */
export function buildDomainToolCatalogEntries(definition: DomainToolDefinition): ToolCatalogEntry[] {
  return definition.exposures.map((exposure) => {
    const supportedActionDefinitions = exposure.supportedActions
      .map((actionName) => definition.actions[actionName])
      .filter((action): action is DomainActionDefinition => Boolean(action));

    return {
      toolName: exposure.toolName,
      displayName: exposure.displayName,
      description: exposure.description,
      domain: definition.domain,
      capabilities: exposure.capabilities ?? uniqueCapabilities(
        supportedActionDefinitions.flatMap((action) => action.capabilities),
      ),
      operations: exposure.operations ?? (exposure.supportedActions.length > 1
        ? exposure.supportedActions
        : undefined),
      pluginMethods: exposure.pluginMethods ?? uniqueStrings(
        supportedActionDefinitions.flatMap((action) => action.pluginMethods ?? []),
      ),
      requiresActiveDrawing: exposure.requiresActiveDrawing
        ?? supportedActionDefinitions.some((action) => action.requiresActiveDrawing),
      safeForRetry: exposure.safeForRetry
        ?? supportedActionDefinitions.every((action) => action.safeForRetry),
      status: exposure.status ?? "implemented",
    };
  });
}
