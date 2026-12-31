/**
 * What became of a failed call, as far as this server can tell: whether Civil 3D started it at all. Every error result
 * from domainRuntime.ts carries one (`outcome`), so the AI knows whether it may simply fix and resend a call, or must
 * first look at the drawing because a change may already be in it.
 *
 *   not_started  nothing ran in Civil 3D: refused before sending (validation, approval), not connected, or refused by
 *                the plugin before any work (sandbox, compile error, busy host, path not allowed, the user said no).
 *   failed       Civil 3D ran the call and answered with an error. A single change runs in one transaction that is
 *                rolled back, so the drawing is as it was; steps of a multi-step workflow that finished before the
 *                failure stay.
 *   unknown      no answer came back (this server's wait ran out, the connection broke, the answer was too big, or the
 *                caller cancelled while it ran): the change may or may not be in the drawing.
 *
 * SocketClient.ts and ConnectionManager.ts mark the errors they raise themselves; a plugin answer is classified by its
 * domain code here. The idea of an explicit outcome comes from nezolder/civil3d-mcp-roslyn (MIT); the classification
 * follows this plugin's own codes.
 */
import { requestSent } from "./requestContext.js";
 type CallOutcome = "not_started" | "failed" | "unknown";

/** Plugin codes raised before any work starts, so nothing ran. Everything else the plugin answers counts as failed. */
const NOT_STARTED_PLUGIN_CODES = new Set([
  "CIVIL3D.SANDBOX_VIOLATION",
  "CIVIL3D.COMPILATION_ERROR",
  "CIVIL3D.NO_DRAWING",
  "CIVIL3D.HOST_BUSY",
  "CIVIL3D.METHOD_NOT_FOUND",
  "CIVIL3D.PATH_NOT_ALLOWED",
  "CIVIL3D.FILE_TYPE_NOT_ALLOWED",
  "CIVIL3D.INVALID_REQUEST",
  "CIVIL3D.INVALID_JSON",
  "CIVIL3D.USER_DECLINED",
  "CIVIL3D.POINT_CREATION_OFF",
  "CIVIL3D.AUTH_REQUIRED",
  "CIVIL3D.FORBIDDEN",
  "CIVIL3D.UNAVAILABLE",
  "CIVIL3D.INVALID_CONFIGURATION",
  "CIVIL3D.CONFLICT",
  "CIVIL3D.DRAWING_NOT_SAVED",
  "CIVIL3D.PASSWORD_REQUIRED",
  "CIVIL3D.PASSWORD_WRONG",
  "CIVIL3D.PASSWORD_LOCKED",
  "CIVIL3D.SESSION_REQUIRED",
  "CIVIL3D.APPROVAL_REQUIRED",
  "CIVIL3D.APPROVAL_INVALID",
]);

/** Marks an error with its outcome (unless it already has one) and returns it, for `throw withOutcome(...)`. */
export function withOutcome<T>(error: T, outcome: CallOutcome): T {
  if (error && typeof error === "object" && !("outcome" in error)) {
    Object.assign(error, { outcome });
  }
  return error;
}

/** The outcome an error was marked with, or undefined. */
export function outcomeOf(error: unknown): CallOutcome | undefined {
  if (!error || typeof error !== "object" || !("outcome" in error)) return undefined;
  const value = (error as { outcome: unknown }).outcome;
  return value === "not_started" || value === "failed" || value === "unknown" ? value : undefined;
}

/**
 * The outcome of an error thrown while an action's execute ran: its own mark if it has one, else a coded error
 * (a plugin answer, or a knowledge tool's error) by its code, else, for an uncoded error, not_started when the call
 * never sent anything to the plugin (an argument check in the server, `sent` false) and unknown otherwise (the
 * transport). 2026-12-04: a server-side refusal used to say "This call may still have run in Civil 3D".
 */
export function outcomeOfExecuteError(error: unknown, sent: boolean | undefined = requestSent()): CallOutcome {
  const marked = outcomeOf(error);
  if (marked) return marked;
  const code = error && typeof error === "object" && "code" in error && typeof error.code === "string"
    ? error.code
    : undefined;
  if (code === undefined) return sent === false ? "not_started" : "unknown";
  if (code === "CIVIL3D.CANCELLED") return "unknown";
  return NOT_STARTED_PLUGIN_CODES.has(code) ? "not_started" : "failed";
}

/**
 * For a workflow that makes several changes in one call: an error Civil 3D answered with (it has a code) and that has
 * no outcome yet becomes failed, never not_started, because the steps before the failing one may already be in the
 * drawing. Seen in review: project_startup made the template drawing, then its save was refused (CIVIL3D.CONFLICT,
 * file exists) and the AI was told nothing ran. Errors without a code after sending stay unknown, and errors raised
 * before anything was sent stay not_started. From the review of puran-water/autocad-mcp (MIT), 2026-12-10.
 */
export function markStepsMayHaveRun<T>(error: T, sent: boolean | undefined = requestSent()): T {
  if (sent !== true) return error;
  const code = error && typeof error === "object" && "code" in error ? (error as { code: unknown }).code : undefined;
  if (code === "CIVIL3D.CANCELLED") return error;
  // 2026-12-10, from the server audit: a later step that couldn't connect (ConnectionManager.ts) or was refused by the
  // session check (sessionRegistry.ts) is already marked not_started, which read "nothing ran" after earlier steps had
  // changed the drawing. Once something was sent, that mark becomes failed too. A cancel keeps its mark.
  if (outcomeOf(error) === "not_started") {
    Object.assign(error as object, { outcome: "failed" });
    return error;
  }
  if (outcomeOf(error) !== undefined || typeof code !== "string") return error;
  return withOutcome(error, "failed");
}

/**
 * The sentence added to an error message for an action that can change the drawing or files, saying what to do next.
 * Undefined for not_started (the message itself says why), so read-only calls aren't cluttered.
 */
export function outcomeAdvice(outcome: CallOutcome, code?: string, message = ""): string | undefined {
  if (outcome === "unknown") {
    return "Outcome unknown: Civil 3D gave no usable answer, so the change may or may not be in the drawing. Before doing " +
      "anything else, call civil3d_health (currentOperation: still running; finishedAfterCallerLeft: how a call that " +
      "outlived its wait ended) or check the drawing with a read-only query (civil3d_query), and never simply resend " +
      "this call.";
  }
  // A command isn't a transaction (seen live 2026-12-31: Create Grading ended with an error and its grading was there,
  // while the answer said it had been rolled back).
  if (outcome === "failed" && code === "CIVIL3D.COMMAND_FAILED") {
    // The tools that run a command inside an undo group of their own say how it ended.
    if (/Nothing was changed\.|taken back\.|put back\./.test(message)) return undefined;
    return "What the command had already done before it stopped stays in the drawing: check it with a read-only query " +
      "before running it again.";
  }
  if (outcome === "failed") {
    return "Civil 3D reported this failure: a single change was rolled back, so the drawing is as it was (steps of a " +
      "multi-step workflow that finished before the failure stay).";
  }
  return undefined;
}
