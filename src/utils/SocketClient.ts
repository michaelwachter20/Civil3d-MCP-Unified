/**
 * The TCP client for the Civil 3D plugin: one JSON-RPC 2.0 request over one connection to the plugin's loopback
 * listener (RpcTcpServer.cs, port 8080 by default), then the plugin's single JSON answer. ConnectionManager.ts makes
 * one ApplicationClientConnection per call (`withApplicationConnection`), wires the caller's abort signal to
 * `cancel`, and disconnects afterwards; domain actions only ever see `sendCommand`.
 *
 * A JSON-RPC error answer becomes a Civil3DRpcError carrying the plugin's domain code (`error.data.code`, such as
 * CIVIL3D.OBJECT_NOT_FOUND) and the numeric code; domainRuntime.ts and the HTTP bridge read both. Connection
 * failures, timeouts and malformed answers are plain Errors. This file only moves bytes: what a method may do to the
 * drawing is decided by the plugin (CivilExecution) and, before the call, by approvalPolicy.ts.
 */
import * as net from "net";
import { StringDecoder } from "string_decoder";
import { createLogger } from "./logger.js";
import { createRpcRequestId } from "./requestContext.js";
import { withOutcome } from "./callOutcome.js";

const log = createLogger("SocketClient");
/** How long one command may take before it is rejected (CIVIL3D_COMMAND_TIMEOUT, ms; default two minutes). */
const COMMAND_TIMEOUT_MS = parseInt(process.env.CIVIL3D_COMMAND_TIMEOUT ?? "120000", 10);
/**
 * How long a method that waits for the user to close one of Civil 3D's dialogs may take (CIVIL3D_DIALOG_TIMEOUT, ms;
 * default 30 minutes, never less than COMMAND_TIMEOUT_MS): the plugin answers only when the dialog is closed.
 */
const DIALOG_TIMEOUT_MS = Math.max(parseInt(process.env.CIVIL3D_DIALOG_TIMEOUT ?? "1800000", 10), COMMAND_TIMEOUT_MS);
/**
 * Plugin methods that hold the request open while the user works in a Civil 3D dialog: the STM export/import and the
 * gravity network analysis (StmCommands.cs), and data shortcut synchronization, alone or inside a workflow.
 */
const USER_DIALOG_METHODS = new Set([
  "exportStm",
  "importStm",
  "openStormSanitaryAnalysis",
  "syncDataShortcuts",
  "dataShortcutPublishSyncWorkflow",
  "dataShortcutReferenceSyncWorkflow",
  "projectReferenceSetupWorkflow",
]);

/**
 * How much longer than a call's own script limit (`timeoutSeconds`) this server waits: the plugin's clock starts only
 * when the script runs, after the wait for Civil 3D to be idle (CIVIL3D_IDLE_WAIT_SECONDS, default 30 s) and compiling,
 * and it still has to send the answer. Waiting longer than the plugin means the caller gets the plugin's definite
 * "rolled back" answer instead of an unknown outcome.
 */
export const SCRIPT_REPLY_MARGIN_MS = 45_000;

/**
 * The timeout for one plugin method: DIALOG_TIMEOUT_MS for those that wait on a dialog, else COMMAND_TIMEOUT_MS. A call
 * that sets its own script limit (`timeoutSeconds` in params: executeCode, queryCode, scriptRun) is waited on at least
 * that long plus SCRIPT_REPLY_MARGIN_MS.
 */
export function commandTimeoutMs(command: string, params?: unknown): number {
  const base = USER_DIALOG_METHODS.has(command) ? DIALOG_TIMEOUT_MS : COMMAND_TIMEOUT_MS;
  const seconds = params && typeof params === "object" && "timeoutSeconds" in params
    ? (params as { timeoutSeconds?: unknown }).timeoutSeconds
    : undefined;
  return typeof seconds === "number" && Number.isFinite(seconds) && seconds > 0
    ? Math.max(base, seconds * 1000 + SCRIPT_REPLY_MARGIN_MS)
    : base;
}
/** Largest answer accepted before the connection is dropped (CIVIL3D_MAX_RESPONSE_BYTES; default 8 MiB). */
const MAX_RESPONSE_BYTES = parseInt(process.env.CIVIL3D_MAX_RESPONSE_BYTES ?? "8388608", 10);

/** A request waiting for its answer: settled by the answer, the timeout, or the connection failing. */
interface PendingRequest {
  resolve: (response: string) => void;
  reject: (error: Error) => void;
  timeout: NodeJS.Timeout;
}

/**
 * An error the plugin answered with: `code` is the domain code (e.g. "CIVIL3D.INVALID_INPUT") and `rpcCode` the
 * JSON-RPC number (e.g. -32602). Also thrown by ConnectionManager.ts for cancellation and by toolHandlerRegistry.ts
 * for a failed tool result that carries an errorCode, so callers can treat every coded failure the same way.
 */
export class Civil3DRpcError extends Error {
  constructor(
    message: string,
    public readonly code: string,
    public readonly rpcCode: number,
  ) {
    super(message);
    this.name = "Civil3DRpcError";
  }
}

/**
 * One connection to the plugin. The plugin reads one request per connection, so although the class keeps a map of
 * pending requests, it is used for a single `sendCommand` and then disconnected (ConnectionManager.ts).
 */
export class ApplicationClientConnection {
  host: string;
  port: number;
  socket: net.Socket;
  isConnected: boolean = false;
  responseCallbacks: Map<string, PendingRequest> = new Map();
  buffer: string = "";
  /** Bytes received so far; the limit is checked on this, not by re-measuring the text after every chunk. */
  receivedBytes: number = 0;
  // Holds back the first bytes of a character split across two chunks until the rest arrives, so "±" or "Höhe"
  // in a large answer isn't turned into replacement characters.
  private decoder = new StringDecoder("utf8");

  /** This session's key (sessionRegistry.ts), sent as the request's `auth` member; undefined for an older plugin. */
  key?: string;

  /** The grant from unlocking a password-protected session, sent as the request's `grant` member. */
  grant?: string;

  constructor(host: string, port: number, key?: string, grant?: string) {
    this.host = host;
    this.port = port;
    this.key = key;
    this.grant = grant;
    this.socket = new net.Socket();
    this.setupSocketListeners();
  }

  /**
   * Wires the socket events: counts and decodes incoming bytes (dropping the connection past MAX_RESPONSE_BYTES), and
   * rejects whatever is pending when the socket closes or fails.
   */
  private setupSocketListeners(): void {
    this.socket.on("connect", () => {
      this.isConnected = true;
      log.info("Connected", { host: this.host, port: this.port });
    });

    this.socket.on("data", (data: Buffer) => {
      this.receivedBytes += data.length;
      if (this.receivedBytes > MAX_RESPONSE_BYTES) {
        const error = new Error(`Civil 3D's answer is over ${MAX_RESPONSE_BYTES} bytes, too big to take: ask for less (a limit, a wider interval, one object).`);
        this.rejectPendingRequests(error);
        this.buffer = "";
        this.receivedBytes = 0;
        this.decoder = new StringDecoder("utf8");
        this.socket.destroy(error);
        return;
      }
      this.buffer += this.decoder.write(data);
      this.processBuffer();
    });

    this.socket.on("close", () => {
      this.isConnected = false;
      this.rejectPendingRequests(new Error("Civil 3D plugin connection closed before the command completed."));
      log.debug("Connection closed");
    });

    this.socket.on("error", (error) => {
      log.error("Connection error", { error: String(error) });
      this.isConnected = false;
      this.rejectPendingRequests(new Error(`Civil 3D plugin connection failed: ${error.message}`));
    });
  }

  /** Rejects every waiting request with `error` and clears their timers. */
  private rejectPendingRequests(error: Error): void {
    for (const pending of this.responseCallbacks.values()) {
      clearTimeout(pending.timeout);
      pending.reject(error);
    }
    this.responseCallbacks.clear();
  }

  /**
   * The plugin sends one JSON object and no delimiter, so the answer is complete once the buffer parses. Each chunk
   * re-parses the whole buffer, which is fine for the sizes MAX_RESPONSE_BYTES allows.
   */
  private processBuffer(): void {
    try {
      JSON.parse(this.buffer);
      this.handleResponse(this.buffer);
      this.buffer = "";
      this.receivedBytes = 0;
    } catch {
      // Incomplete JSON — wait for more data
    }
  }

  /**
   * Starts connecting and returns at once: true means the attempt began, not that it succeeded. A refused
   * connection arrives later as the socket's "error" event, which rejects the pending request.
   */
  public connect(): boolean {
    if (this.isConnected) {
      return true;
    }

    try {
      this.socket.connect(this.port, this.host);
      return true;
    } catch (error) {
      log.error("Failed to connect", { host: this.host, port: this.port, error: String(error) });
      return false;
    }
  }

  /** Closes the connection politely (FIN); anything still waiting is rejected first. */
  public disconnect(): void {
    this.rejectPendingRequests(new Error("Civil 3D plugin connection was closed by the client."));
    this.socket.end();
    this.isConnected = false;
  }

  /**
   * Abandons the request: rejects it with CIVIL3D.CANCELLED (or the given error) and destroys the socket. The plugin
   * notices the client went away and cancels the request on its side.
   */
  public cancel(error = new Civil3DRpcError(
    "Civil 3D request was cancelled by the caller.",
    "CIVIL3D.CANCELLED",
    -32010,
  )): void {
    this.rejectPendingRequests(error);
    this.socket.destroy();
    this.isConnected = false;
  }

  private generateRequestId(): string {
    return createRpcRequestId();
  }

  /**
   * Hands a complete answer to the request with the same id. An answer whose id matches nothing (for example one that
   * arrives after its timeout) is dropped; envelope checks happen in sendCommand's resolver.
   */
  private handleResponse(responseData: string): void {
    try {
      const response = JSON.parse(responseData);
      // The plugin answers id:null when it couldn't read the request at all (invalid JSON, no id). Such an answer
      // matched nothing, so the caller waited out the whole command timeout; with one request in flight (one request
      // per connection) it is that request's answer, rejected with the plugin's own error.
      if ((response.id === null || response.id === undefined) && response.error && this.responseCallbacks.size === 1) {
        const [onlyId, onlyPending] = [...this.responseCallbacks.entries()][0];
        clearTimeout(onlyPending.timeout);
        this.responseCallbacks.delete(onlyId);
        onlyPending.reject(withOutcome(new Civil3DRpcError(
          typeof response.error.message === "string" ? response.error.message : "Civil 3D couldn't read the request.",
          typeof response.error.data?.code === "string" ? response.error.data.code : "CIVIL3D.INVALID_REQUEST",
          typeof response.error.code === "number" ? response.error.code : -32600,
        ), "not_started"));
        return;
      }

      const requestId = response.id || "default";

      const pending = this.responseCallbacks.get(requestId);
      if (pending) {
        clearTimeout(pending.timeout);
        this.responseCallbacks.delete(requestId);
        pending.resolve(responseData);
      }
    } catch (error) {
      log.error("Error parsing response", { error: String(error) });
    }
  }

  /**
   * Sends plugin method `command` (a CommandDispatcher.cs name such as "listAlignments") with `params` and resolves
   * with the JSON-RPC `result`. Rejects with Civil3DRpcError for an error answer, and with a plain Error when the
   * connection fails, the answer is not a valid JSON-RPC 2.0 envelope for this request id, or commandTimeoutMs(command)
   * passes. A timeout only rejects; it doesn't close the socket (the caller's disconnect does).
   */
  public sendCommand(command: string, params: any = {}): Promise<any> {
    return new Promise((resolve, reject) => {
      if (!this.isConnected && !this.connect()) {
        reject(withOutcome(new Error(`Failed to connect to Civil 3D plugin at ${this.host}:${this.port}.`), "not_started"));
        return;
      }

      const requestId = this.generateRequestId();

      const commandObj = {
        jsonrpc: "2.0",
        method: command,
        params,
        id: requestId,
        // The session key (SessionAccess.cs): without it the plugin refuses everything but a limited health answer.
        ...(this.key ? { auth: this.key } : {}),
        // With a password set on the ribbon (SessionPassword.cs): the grant a right password earned.
        ...(this.grant ? { grant: this.grant } : {}),
      };

      const timeoutMs = commandTimeoutMs(command, params);
      const timeout = setTimeout(() => {
        const pending = this.responseCallbacks.get(requestId);
        if (pending) {
          this.responseCallbacks.delete(requestId);
          log.warn("Command timed out", { method: command, requestId, timeoutMs });
          pending.reject(withOutcome(new Error(`Command timed out after ${timeoutMs}ms: ${command}. Civil 3D may still be working on it and show as Not Responding until it finishes: wait, and don't run it again or end Civil 3D.`), "unknown"));
        }
      }, timeoutMs);

      this.responseCallbacks.set(requestId, {
        timeout,
        reject,
        resolve: (responseData) => {
          try {
            const response = JSON.parse(responseData);
            if (response.jsonrpc !== "2.0" || response.id !== requestId) {
              reject(new Error("Invalid JSON-RPC 2.0 response envelope from Civil 3D plugin."));
              return;
            }

            const hasResult = Object.prototype.hasOwnProperty.call(response, "result");
            const hasError = Object.prototype.hasOwnProperty.call(response, "error");
            if (hasResult === hasError) {
              reject(new Error("Invalid JSON-RPC 2.0 response: expected exactly one of result or error."));
              return;
            }

            if (response.error) {
              if (typeof response.error.code !== "number"
                || typeof response.error.message !== "string"
                || typeof response.error.data?.code !== "string") {
                reject(new Error("Invalid JSON-RPC 2.0 error response from Civil 3D plugin."));
                return;
              }
              const domainCode = typeof response.error.data?.code === "string"
                ? response.error.data.code
                : "CIVIL3D.UNKNOWN_ERROR";
              const rpcCode = typeof response.error.code === "number"
                ? response.error.code
                : -32000;
              reject(new Civil3DRpcError(
                response.error.message || "Unknown error from Civil 3D plugin",
                domainCode,
                rpcCode,
              ));
            } else {
              resolve(response.result);
            }
          } catch (error) {
            if (error instanceof Error) {
              reject(new Error(`Failed to parse response: ${error.message}`));
            } else {
              reject(new Error(`Failed to parse response: ${String(error)}`));
            }
          }
        },
      });

      try {
        const commandString = JSON.stringify(commandObj);
        log.debug("Sending command", { method: command, requestId });
        this.socket.write(commandString);
      } catch (error) {
        clearTimeout(timeout);
        this.responseCallbacks.delete(requestId);
        reject(error);
      }
    });
  }
}
