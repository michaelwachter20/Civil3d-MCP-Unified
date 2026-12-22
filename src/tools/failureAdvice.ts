/**
 * Advice added to a failed tool call (idea from Jjo37/new-acad's project memory and block policy, written for this
 * repo): the lessons whose topics the failure mentions (they were only attached to C# runs before), and, when the very
 * same call has failed the same way before, how many times and that sending it unchanged again won't help. A busy or
 * unreachable Civil 3D is said to be fine to retry, but never a call whose outcome is unknown (timed out or cancelled
 * while it may have run); the approval steps are normal flow and get no advice.
 * Used by domainRuntime.ts's error path. Kept in memory for 30 minutes; nothing is written.
 */
import { createHash } from "node:crypto";
import { cachedRelease, lessonsRelevantTo } from "./knowledgeBase.js";
import { APP_VERSION } from "../version.js";

const REMEMBER_MS = 30 * 60 * 1000;
const MAX_REMEMBERED = 500;
/** Normal flow, not failures to advise on. */
const NO_ADVICE = new Set(["CIVIL3D.APPROVAL_REQUIRED", "CIVIL3D.APPROVAL_INVALID", "CIVIL3D.PERMISSION_DENIED", "CIVIL3D.PAUSED"]);
/** Failures that say nothing about the call itself: trying again later can work. */
const TRANSIENT = new Set(["CIVIL3D.HOST_BUSY", "CIVIL3D.CANCELLED", "CIVIL3D.TIMEOUT", "CIVIL3D.NO_DRAWING"]);
/**
 * Nothing in Civil 3D is listening: it is closed, or its AI connection is off. Retrying can't help until the user acts;
 * the note used to say "trying again once Civil 3D is free can work" (review of hmertkaramann/aec-pilot-mcp, 2026-12-10).
 */
export const NOT_LISTENING_NOTE = "Civil 3D isn't listening: it is closed, or its AI connection is off. Ask the user to open " +
  "Civil 3D and turn the AI connection on (Civil 3D MCP ribbon tab, or the C3DMCPSTART command); don't keep retrying until they have.";

/** Whether a failure means no Civil 3D is listening (as opposed to one that is busy). */
export function isNotListening(message: string): boolean {
  return /failed to connect|connection to civil 3d plugin .*(timed out|closed before it was made)/i.test(message);
}

const failures = new Map<string, { count: number; last: number }>();

/** The same arguments in any key order, without the one-time fields, as a short hash. */
function fingerprint(tool: string, action: string | undefined, args: unknown, code: string): string {
  const stable = (value: unknown): unknown => {
    if (Array.isArray(value)) return value.map(stable);
    if (value && typeof value === "object") {
      return Object.fromEntries(Object.keys(value).sort()
        .filter((key) => key !== "approvalToken" && key !== "idempotencyKey")
        .map((key) => [key, stable((value as Record<string, unknown>)[key])]));
    }
    return value;
  };
  return createHash("sha256").update(JSON.stringify([tool, action ?? "", code, stable(args)])).digest("hex").slice(0, 24);
}

/** How many times this exact call has now failed this way (1 the first time). */
export function countFailure(tool: string, action: string | undefined, args: unknown, code: string, now = Date.now()): number {
  for (const [key, entry] of failures) {
    if (now - entry.last > REMEMBER_MS) failures.delete(key);
  }
  while (failures.size >= MAX_REMEMBERED) {
    failures.delete(failures.keys().next().value as string);
  }

  const key = fingerprint(tool, action, args, code);
  const count = (failures.get(key)?.count ?? 0) + 1;
  failures.delete(key);
  failures.set(key, { count, last: now });
  return count;
}

/** For tests. */
export function clearFailuresForTesting(): void {
  failures.clear();
}

export interface FailureAdvice {
  relatedLessons?: unknown[];
  repeatCount?: number;
  note?: string;
}

/**
 * The advice for one failure: matching lessons (at most three) and the repeat note. Never throws: advice is extra,
 * and a failure to give it must not hide the real error. `mayChange`: whether the action can change the drawing or
 * files; a read that got no answer is safe to send again.
 */
export async function adviseOnFailure(
  tool: string,
  action: string | undefined,
  args: unknown,
  code: string,
  message: string,
  outcome?: string,
  mayChange = true,
): Promise<FailureAdvice> {
  if (NO_ADVICE.has(code)) return {};
  if (outcome === "unknown" && mayChange) {
    // A timed-out or cancelled call may still have run in Civil 3D: "try again" here could apply a change twice
    // (it used to say exactly that, next to the outcome advice saying never to resend).
    return { note: "This call may still have run in Civil 3D: check the drawing before sending it again." };
  }
  if (isNotListening(message)) {
    return { note: NOT_LISTENING_NOTE };
  }
  if (TRANSIENT.has(code)) {
    // About Civil 3D's state, not the call: no lessons.
    return { note: "This failure is about Civil 3D's state, not the call: trying again once Civil 3D is free can work." };
  }

  // The plugin in Civil 3D doesn't know a request this server sends: it is an older release (the manifest parity test
  // keeps every request this server sends in the dispatcher of its own release).
  if (code === "CIVIL3D.METHOD_NOT_FOUND" && /^Plugin method '/.test(message)) {
    return {
      note: `This MCP server is ${APP_VERSION}; the plugin in Civil 3D is older and doesn't know this request. Install the plugin ` +
        "that came with this server (close Civil 3D first), then start Civil 3D again. civil3d_health shows both versions.",
    };
  }

  const advice: FailureAdvice = {};
  try {
    // The message only: tool, action and method names ("addLabel") matched every lesson about labels (seen live).
    // Two topics at least: one plain word of a message ("surface", "pipe") matched lessons about something else.
    const lessons = lessonsRelevantTo(message, cachedRelease(), 3, 2);
    if (lessons.length > 0) advice.relatedLessons = lessons;
  } catch {
    // No lessons is fine.
  }

  const count = countFailure(tool, action, args, code);
  if (count >= 2) {
    advice.repeatCount = count;
    advice.note = `This exact call has now failed ${count} times with ${code}: sending it unchanged again won't help. `
      + "Change what the message points at, look the object up first, or ask the user.";
  }

  return advice;
}
