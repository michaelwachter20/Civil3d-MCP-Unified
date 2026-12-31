/**
 * Progress while a long call runs. domainRuntime.ts used to report only the start, "executing" and the end, so a rebuild
 * of two minutes looked stuck, and some clients give up on a call that stays quiet. While an action runs, this asks the
 * plugin's health (answered beside the request queue, never waiting for Civil 3D) what it is doing and passes it on.
 * Only used when the client asked for progress. Idea from the review of other servers (docs/OTHER-MCP-SERVERS.md).
 */
import { withApplicationConnection } from "../utils/ConnectionManager.js";
import { runAside } from "../utils/requestContext.js";

const EVERY_MS = 5_000;

/** From 50 toward 95 as the seconds go by: how long a call takes isn't known, and progress may only go up. */
export function runningProgress(seconds: number): number {
  return Math.round((50 + 45 * (1 - Math.exp(-seconds / 60))) * 10) / 10;
}

/** What the plugin says it is doing ("running script"), or undefined when it doesn't answer or is idle. */
async function currentStage(): Promise<string | undefined> {
  try {
    const health = await withApplicationConnection(async (client) => await client.sendCommand("getCivil3DHealth", {})) as { currentStage?: unknown } | undefined;
    return typeof health?.currentStage === "string" ? health.currentStage : undefined;
  } catch {
    return undefined;
  }
}

/**
 * Runs `work`, calling `report` every five seconds until it ends. A slow or failed health call delays or empties a
 * message; it never touches the work or its result.
 */
export async function withHeartbeat<T>(
  work: () => Promise<T>,
  report: (progress: number, message: string) => Promise<void>,
  options: { everyMs?: number; stage?: () => Promise<string | undefined> } = {},
): Promise<T> {
  const startedAt = Date.now();
  let asking = false;
  let done = false;
  const timer = setInterval(() => {
    if (asking) return;
    asking = true;
    void (async () => {
      try {
        const stage = await runAside(options.stage ?? currentStage);
        if (done) return;
        const seconds = Math.round((Date.now() - startedAt) / 1000);
        await report(runningProgress(seconds), `still working, ${seconds} s${stage ? ` (${stage})` : ""}.`);
      } catch {
        // Progress is a courtesy: the call goes on without it.
      } finally {
        asking = false;
      }
    })();
  }, options.everyMs ?? EVERY_MS);
  timer.unref?.();
  try {
    return await work();
  } finally {
    done = true;
    clearInterval(timer);
  }
}
