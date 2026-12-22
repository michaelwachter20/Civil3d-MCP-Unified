/**
 * The local HTTP bridge: the same tools as the MCP server, for HTTP clients that don't speak MCP (scripts, the
 * Copilot add-in, health checks). src/index.ts starts it next to the stdio transport.
 *
 * It has no tool logic of its own. `POST /execute` with `{ tool, parameters }` looks the tool up in
 * toolHandlerRegistry.ts (every handler captured at registration, aliases included even when MCP doesn't list them)
 * and calls the same handler, so validation, approval and idempotency are exactly those of an MCP call. Also:
 * `GET /tools`, `GET /health` (`?deep=1` asks the plugin), `/health/live`, `/health/ready`, `/health/plugin`,
 * `/health/queue`, `/health/version`.
 *
 * Safety: binds to 127.0.0.1:3000 by default; binding anywhere else needs both `MCP_HTTP_TOKEN` (Bearer or
 * X-MCP-Token header) and `MCP_HTTP_ALLOWED_HOSTS`. The Host header is always checked (against DNS rebinding), a
 * browser Origin must be in `MCP_HTTP_ALLOWED_ORIGINS`, and wildcards are refused. Each request gets an id (the
 * caller's `X-Request-Id` when it is well formed) and is cancelled if the client disconnects before the answer.
 * Tested by tests/http_bridge.test.ts; scripts/live-host-smoke.mjs drives a live server through it.
 */
import { createServer, IncomingMessage, ServerResponse } from "node:http";
import { timingSafeEqual } from "node:crypto";
import {
  hasToolHandler,
  executeRegisteredTool,
  listRegisteredToolNames,
} from "./tools/toolHandlerRegistry.js";
import { executeToolCallViaOrchestrator } from "./tools/civil3d_orchestrate.js";
import { createLogger } from "./utils/logger.js";
import { Civil3DRpcError } from "./utils/SocketClient.js";
import { createRequestId, runWithRequestId } from "./utils/requestContext.js";
import { dependencyVersions } from "./version.js";

const log = createLogger("HttpBridge");

/** Overrides for the bridge's settings; anything left out comes from the `MCP_HTTP_*` environment variables. */
export interface HttpBridgeOptions {
  host?: string;
  port?: number;
  authToken?: string | undefined;
  maxBodyBytes?: number;
  allowedOrigins?: string[];
  allowedHosts?: string[];
}

/** The settings after defaults and safety checks (resolveConfig); allowedHosts is never empty. */
interface ResolvedHttpBridgeConfig {
  host: string;
  port: number;
  authToken: string | undefined;
  maxBodyBytes: number;
  allowedOrigins: string[];
  allowedHosts: string[];
}

/** Whether a bind address is this machine only (localhost, 127.0.0.1, ::1); only those may run without a token. */
function isLoopbackHost(host: string): boolean {
  const normalized = host.trim().toLowerCase();
  return normalized === "localhost"
    || normalized === "127.0.0.1"
    || normalized === "::1"
    || normalized === "[::1]";
}

/** A comma-separated MCP_HTTP_ALLOWED_ORIGINS value as a list (exact origins, compared as given). */
function parseAllowedOrigins(value: string | undefined): string[] {
  return (value ?? "")
    .split(",")
    .map((origin) => origin.trim())
    .filter(Boolean);
}

/** A comma-separated MCP_HTTP_ALLOWED_HOSTS value as normalized host names (ports dropped). */
function parseAllowedHosts(value: string | undefined): string[] {
  return (value ?? "")
    .split(",")
    .map((host) => normalizeHost(host))
    .filter((host): host is string => Boolean(host));
}

/** The bare, lower-case host name of a Host header or "host:port" value (IPv6 brackets dropped); undefined if unparsable. */
function normalizeHost(authority: string | undefined): string | undefined {
  if (!authority?.trim()) return undefined;
  try {
    return new URL(`http://${authority.trim()}`).hostname
      .replace(/^\[|\]$/g, "")
      .toLowerCase();
  } catch {
    return undefined;
  }
}

/**
 * A whole number from the environment within [min, max], else `fallback` with a logged error. A value such as "1MB"
 * parsed to NaN, and a NaN body limit compared false against every size, which turned the limit off.
 */
function integerFromEnv(name: string, fallback: number, min: number, max: number): number {
  const raw = process.env[name]?.trim();
  if (!raw) return fallback;
  const value = Number(raw);
  if (Number.isInteger(value) && value >= min && value <= max) return value;
  log.error(`${name} must be a whole number from ${min} to ${max}; using ${fallback}`, { value: raw });
  return fallback;
}

/**
 * Settings from the options, else the environment, else the defaults (127.0.0.1, port 3000, 1 MiB bodies). Throws,
 * so the server doesn't start, when a non-loopback bind lacks a token or an allowed-hosts list, or when either list
 * holds "*". With no allowed hosts on loopback, only localhost names are accepted. Exported for tests.
 */
export function resolveConfig(options: HttpBridgeOptions = {}): ResolvedHttpBridgeConfig {
  const envPort = integerFromEnv("MCP_HTTP_PORT", 3000, 1, 65535);
  const envMaxBody = integerFromEnv("MCP_HTTP_MAX_BODY_BYTES", 1048576, 1, Number.MAX_SAFE_INTEGER);

  const config: ResolvedHttpBridgeConfig = {
    host: options.host ?? process.env.MCP_HTTP_HOST ?? "127.0.0.1",
    port: options.port ?? envPort,
    authToken:
      options.authToken !== undefined
        ? options.authToken || undefined
        : process.env.MCP_HTTP_TOKEN?.trim() || undefined,
    maxBodyBytes: options.maxBodyBytes ?? envMaxBody,
    allowedOrigins: options.allowedOrigins
      ?? parseAllowedOrigins(process.env.MCP_HTTP_ALLOWED_ORIGINS),
    allowedHosts: options.allowedHosts
      ? options.allowedHosts
        .map((host) => normalizeHost(host))
        .filter((host): host is string => Boolean(host))
      : parseAllowedHosts(process.env.MCP_HTTP_ALLOWED_HOSTS),
  };

  if (!isLoopbackHost(config.host) && !config.authToken) {
    throw new Error(
      `MCP_HTTP_TOKEN is required when the HTTP bridge binds to non-loopback host '${config.host}'.`,
    );
  }

  if (config.allowedHosts.length === 0) {
    if (!isLoopbackHost(config.host)) {
      throw new Error(
        `MCP_HTTP_ALLOWED_HOSTS is required when the HTTP bridge binds to non-loopback host '${config.host}'.`,
      );
    }
    config.allowedHosts = ["localhost", "127.0.0.1", "::1"];
  }

  if (config.allowedOrigins.includes("*") || config.allowedHosts.includes("*")) {
    throw new Error("Wildcard HTTP origins and hosts are not permitted.");
  }

  return config;
}

/** An error that already knows its HTTP status and domain code (`CIVIL3D.*`), sent as `{ error: { code, message } }`. */
class HttpBridgeError extends Error {
  constructor(
    public readonly statusCode: number,
    public readonly code: string,
    message: string,
  ) {
    super(message);
  }
}

/**
 * Reads the request body as JSON, stopping with 413 once it passes `maxBodyBytes`; an empty body is `{}`. Any JSON
 * value comes back; handleExecute checks it is the `{ tool, parameters }` object `POST /execute` expects.
 */
async function readJsonBody(request: IncomingMessage, maxBodyBytes: number): Promise<unknown> {
  const chunks: Buffer[] = [];
  let total = 0;

  // destroyOnReturn: false keeps the connection when the loop stops early, so the 413 reaches a client that is still
  // sending; the default closed it and the client saw a reset connection.
  for await (const chunk of request.iterator({ destroyOnReturn: false })) {
    const buf = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
    total += buf.length;
    if (total > maxBodyBytes) {
      throw new HttpBridgeError(
        413,
        "CIVIL3D.REQUEST_TOO_LARGE",
        `Request body exceeds ${maxBodyBytes} bytes.`,
      );
    }
    chunks.push(buf);
  }

  const raw = Buffer.concat(chunks).toString("utf8").trim();
  if (!raw) {
    return {};
  }

  try {
    return JSON.parse(raw) as unknown;
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    throw new HttpBridgeError(400, "CIVIL3D.INVALID_JSON", `Invalid JSON body: ${message}`);
  }
}

/**
 * True when no token is configured, or the request carries it as `Authorization: Bearer ...` or `X-MCP-Token`.
 * Either valid credential is enough: a client (or a proxy in front of it) may send an unrelated Authorization header
 * along with the right X-MCP-Token, which used to be refused because only the Bearer value was checked.
 */
function isAuthorized(request: IncomingMessage, authToken: string | undefined): boolean {
  if (!authToken) {
    return true; // auth disabled when MCP_HTTP_TOKEN is unset
  }

  const header = request.headers["authorization"];
  const bearerValid = typeof header === "string" && header.startsWith("Bearer ")
    && tokensEqual(header.slice("Bearer ".length).trim(), authToken);

  const altHeader = request.headers["x-mcp-token"];
  const altValid = typeof altHeader === "string" && tokensEqual(altHeader.trim(), authToken);

  return bearerValid || altValid;
}

/** Constant-time token comparison, so response timing doesn't reveal how much of a guessed token was right. */
function tokensEqual(candidate: string, expected: string): boolean {
  const candidateBytes = Buffer.from(candidate, "utf8");
  const expectedBytes = Buffer.from(expected, "utf8");
  return candidateBytes.length === expectedBytes.length
    && timingSafeEqual(candidateBytes, expectedBytes);
}

/** Requests without an Origin header (curl, scripts) pass; a browser's Origin must be listed exactly. */
function isOriginAllowed(request: IncomingMessage, allowedOrigins: string[]): boolean {
  const origin = request.headers.origin;
  return typeof origin !== "string" || allowedOrigins.includes(origin);
}

/** The Host header must name an allowed host: a web page that rebinds its own DNS name to 127.0.0.1 is refused. */
function isHostAllowed(request: IncomingMessage, allowedHosts: string[]): boolean {
  const host = normalizeHost(request.headers.host);
  return typeof host === "string" && allowedHosts.includes(host);
}

/** Echoes the Origin back in Access-Control-Allow-Origin only when it is listed (never "*"). */
function applyCorsHeaders(
  request: IncomingMessage,
  response: ServerResponse,
  allowedOrigins: string[],
): void {
  const origin = request.headers.origin;
  if (typeof origin === "string" && allowedOrigins.includes(origin)) {
    response.setHeader("Access-Control-Allow-Origin", origin);
    response.setHeader("Vary", "Origin");
  }
}

/** Sends `payload` as JSON with the status and the CORS method/header lists, and ends the response. */
function writeJson(response: ServerResponse, statusCode: number, payload: unknown): void {
  response.statusCode = statusCode;
  response.setHeader("Content-Type", "application/json; charset=utf-8");
  response.setHeader("Access-Control-Allow-Methods", "GET,POST,OPTIONS");
  response.setHeader("Access-Control-Allow-Headers", "Content-Type,Authorization,X-MCP-Token,X-Request-Id");
  response.end(JSON.stringify(payload));
}

/** A JSON object: not null, not an array. */
function isPlainObject(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** The value if it is an object, else `{}` (health answers are read field by field). */
function objectResult(value: unknown): Record<string, unknown> {
  return value && typeof value === "object" ? value as Record<string, unknown> : {};
}

/** Sends the bridge's error shape `{ error: { code, message } }`. */
function writeError(
  response: ServerResponse,
  statusCode: number,
  code: string,
  message: string,
): void {
  writeJson(response, statusCode, { error: { code, message } });
}

/**
 * The HTTP status for a plugin domain code, or the server's own approval and session codes (409, like a conflict);
 * 401 for a session password still needed, wrong or locked; 403 when the user's AI permissions refuse the call; 423
 * (Locked) while the user has paused the AI connection; 499 for a cancelled request, as nginx uses it; 500 for
 * anything unknown. These used to fall through to 500, which reads as a server bug, not as the user's decision.
 */
export function statusForDomainCode(code: string): number {
  if (code === "CIVIL3D.INVALID_JSON" || code === "CIVIL3D.INVALID_REQUEST" || code === "CIVIL3D.INVALID_INPUT") return 400;
  if (code === "CIVIL3D.AUTH_REQUIRED" || code.startsWith("CIVIL3D.PASSWORD_")) return 401;
  if (code === "CIVIL3D.FORBIDDEN" || code === "CIVIL3D.PATH_NOT_ALLOWED" || code === "CIVIL3D.FILE_TYPE_NOT_ALLOWED"
    || code === "CIVIL3D.PERMISSION_DENIED") return 403;
  if (code === "CIVIL3D.PAUSED") return 423;
  if (code === "CIVIL3D.OBJECT_NOT_FOUND" || code === "CIVIL3D.METHOD_NOT_FOUND") return 404;
  if (code === "CIVIL3D.CONFLICT" || code === "CIVIL3D.APPROVAL_REQUIRED" || code === "CIVIL3D.APPROVAL_INVALID"
    || code === "CIVIL3D.SESSION_REQUIRED") return 409;
  if (code === "CIVIL3D.CANCELLED") return 499;
  if (code === "CIVIL3D.REQUEST_TOO_LARGE") return 413;
  if (code === "CIVIL3D.TIMEOUT") return 504;
  if (code === "CIVIL3D.NO_DRAWING" || code === "CIVIL3D.UNAVAILABLE" || code === "CIVIL3D.HOST_BUSY") return 503;
  return 500;
}

/**
 * Any thrown error as an HttpBridgeError: plugin errors keep their domain code; plain errors (connection, timeout,
 * a failed tool result rethrown by executeRegisteredTool) get one guessed from the message text, so the wording of
 * those messages matters here.
 */
function mapHttpError(error: unknown): HttpBridgeError {
  if (error instanceof HttpBridgeError) return error;
  if (error instanceof Civil3DRpcError) {
    return new HttpBridgeError(statusForDomainCode(error.code), error.code, error.message);
  }

  const message = error instanceof Error ? error.message : String(error);
  if (/timed out|timeout/i.test(message)) {
    return new HttpBridgeError(504, "CIVIL3D.TIMEOUT", message);
  }
  if (/failed to connect|connection (?:failed|closed)|plugin not running/i.test(message)) {
    return new HttpBridgeError(503, "CIVIL3D.UNAVAILABLE", message);
  }
  if (/approval required|already exists|conflict/i.test(message)) {
    return new HttpBridgeError(409, "CIVIL3D.CONFLICT", message);
  }
  if (/not found|not registered|does not exist/i.test(message)) {
    return new HttpBridgeError(404, "CIVIL3D.OBJECT_NOT_FOUND", message);
  }
  if (/missing required|required fields?|invalid (?:input|parameter)|validation/i.test(message)) {
    return new HttpBridgeError(400, "CIVIL3D.INVALID_INPUT", message);
  }
  if (error instanceof Error && error.name === "ZodError") {
    return new HttpBridgeError(400, "CIVIL3D.INVALID_INPUT", message);
  }
  return new HttpBridgeError(500, "CIVIL3D.INTERNAL_ERROR", message);
}

/**
 * Legacy convenience endpoints used by the Copilot's McpClient.cs for
 * drawing-context queries. These tool names do NOT correspond to registered
 * MCP tools — they are synthetic shortcuts that map directly to C# plugin commands.
 */
const LEGACY_TOOL_NAMES = new Set([
  "civil3d_list_alignments",
  "civil3d_list_surfaces",
  "civil3d_list_profiles",
  "civil3d_list_assemblies",
  "civil3d_list_corridors",
  "civil3d_surface_report",
]);

/** Runs one of LEGACY_TOOL_NAMES as the equivalent canonical tool call, through the orchestrator. */
async function executeLegacyTool(toolName: string, parameters: Record<string, unknown>): Promise<unknown> {
  switch (toolName) {
    case "civil3d_list_alignments":
      return await executeToolCallViaOrchestrator("civil3d_alignment", { action: "list" });
    case "civil3d_list_surfaces":
      return await executeToolCallViaOrchestrator("civil3d_surface", { action: "list" });
    case "civil3d_list_profiles":
      return await executeToolCallViaOrchestrator("civil3d_profile", {
        action: "list",
        alignmentName: parameters.alignmentName,
      });
    case "civil3d_list_assemblies":
      return await executeToolCallViaOrchestrator("civil3d_assembly", { action: "list" });
    case "civil3d_list_corridors":
      return await executeToolCallViaOrchestrator("civil3d_corridor", { action: "list" });
    case "civil3d_surface_report":
      return await executeToolCallViaOrchestrator("civil3d_surface", {
        action: "get",
        name: parameters.surfaceName,
      });
    default:
      throw new Error(`Unknown legacy tool '${toolName}'.`);
  }
}

/**
 * Execute a tool by name. Resolution order:
 *   1. Registered MCP tool handlers (every registered tool, aliases included)
 *   2. Legacy synthetic endpoints (drawing-context convenience queries)
 *   3. Error
 */
async function executeBridgeTool(toolName: string, parameters: Record<string, unknown>): Promise<unknown> {
  // 1. Check the global tool handler registry (populated during registerTools)
  if (hasToolHandler(toolName)) {
    // The registered handler is the authoritative MCP path: it resolves the
    // exposure action, validates its schema, enforces approval, and dispatches
    // to the host. Re-running exact HTTP calls through the intent catalog can
    // misclassify valid parameters (for example point delete uses pointNumbers,
    // while a generic catalog heuristic expects name).
    return await executeRegisteredTool(toolName, parameters);
  }

  // 2. Legacy convenience endpoints for Copilot drawing-context queries
  if (LEGACY_TOOL_NAMES.has(toolName)) {
    return await executeLegacyTool(toolName, parameters);
  }

  // 3. Not found
  const registeredCount = listRegisteredToolNames().length;
  throw new HttpBridgeError(
    404,
    "CIVIL3D.METHOD_NOT_FOUND",
    `Tool '${toolName}' is not registered (${registeredCount} tools available) ` +
    `and is not a legacy bridge endpoint. Check the tool name.`
  );
}

/** `GET /health` and `/health/live`: the bridge alone, or with `?deep=1` the plugin's `civil3d_health` answer (503 when it fails). */
async function handleHealth(request: IncomingMessage, response: ServerResponse): Promise<void> {
  // Cheap liveness by default — only probe the plugin when ?deep=1 is set.
  const url = new URL(request.url ?? "/health", "http://localhost");
  const deep = url.searchParams.get("deep") === "1";

  if (!deep) {
    writeJson(response, 200, {
      bridge: "ok",
      registeredTools: listRegisteredToolNames().length,
    });
    return;
  }

  try {
    // civil3d_health is a registered MCP tool — route through the main dispatcher
    const result = await executeBridgeTool("civil3d_health", {});
    writeJson(response, 200, result);
  } catch (error) {
    const mapped = mapHttpError(error);
    writeJson(response, 503, {
      connected: false,
      error: { code: "CIVIL3D.UNAVAILABLE", message: mapped.message },
    });
  }
}

/** Calls the civil3d_health tool (a read-only plugin call); throws when the plugin is unreachable. */
async function probePlugin(): Promise<Record<string, unknown>> {
  return objectResult(await executeBridgeTool("civil3d_health", {}));
}

/** The plugin's host-queue part of a health answer; healthy unless the queue is full (or the plugin doesn't report it). */
function queueHealth(result: Record<string, unknown>) {
  const queueDepth = typeof result.queueDepth === "number" ? result.queueDepth : undefined;
  const queueCapacity = typeof result.queueCapacity === "number" ? result.queueCapacity : undefined;
  const healthy = queueDepth === undefined || queueCapacity === undefined || queueDepth < queueCapacity;
  return { healthy, queueDepth, queueCapacity, jobs: result.jobs };
}

/**
 * The probe endpoints for monitors: `/health/version` (no plugin call), `/health/plugin` (the plugin's raw health),
 * `/health/queue` (503 when the host queue is full) and `/health/ready` (200 only when the plugin answers, its
 * listener is running and the queue has room).
 */
async function handleOperationalHealth(path: string, response: ServerResponse): Promise<void> {
  if (path === "/health/version") {
    writeJson(response, 200, { bridge: "ok", versions: dependencyVersions() });
    return;
  }

  try {
    const plugin = await probePlugin();
    const queue = queueHealth(plugin);
    if (path === "/health/plugin") {
      writeJson(response, 200, plugin);
      return;
    }
    if (path === "/health/queue") {
      writeJson(response, queue.healthy ? 200 : 503, queue);
      return;
    }

    const connected = plugin.connected !== false && plugin.pluginRunning !== false;
    const ready = connected && queue.healthy;
    writeJson(response, ready ? 200 : 503, {
      ready,
      bridge: "ok",
      plugin,
      queue,
      versions: dependencyVersions(),
    });
  } catch (error) {
    const mapped = mapHttpError(error);
    writeJson(response, 503, {
      ready: false,
      bridge: "ok",
      connected: false,
      error: { code: mapped.code, message: mapped.message },
      versions: dependencyVersions(),
    });
  }
}

/** `POST /execute`: body `{ tool, parameters }`; answers the tool's result with 200, or `{ error }` with a mapped status. */
async function handleExecute(
  request: IncomingMessage,
  response: ServerResponse,
  maxBodyBytes: number,
): Promise<void> {
  try {
    const body: unknown = await readJsonBody(request, maxBodyBytes);
    // A JSON `null`, array or scalar body used to throw a TypeError here (500); it is the caller's mistake.
    if (!isPlainObject(body)) {
      writeError(response, 400, "CIVIL3D.INVALID_INPUT", "Request body must be a JSON object: { \"tool\": ..., \"parameters\": { ... } }.");
      return;
    }
    if (!body.tool || typeof body.tool !== "string") {
      writeError(response, 400, "CIVIL3D.INVALID_INPUT", "Request body must include a string 'tool' property.");
      return;
    }

    // Absent (or null) parameters mean none; anything else must be an object. An array used to pass as "an object"
    // and reach the tool as { "0": ... }.
    if (body.parameters !== undefined && body.parameters !== null && !isPlainObject(body.parameters)) {
      writeError(response, 400, "CIVIL3D.INVALID_INPUT", "'parameters' must be a JSON object of the tool's arguments.");
      return;
    }
    const parameters = isPlainObject(body.parameters) ? body.parameters : {};

    const result = await executeBridgeTool(body.tool, parameters);
    writeJson(response, 200, result);
  } catch (error) {
    const mapped = mapHttpError(error);
    writeError(response, mapped.statusCode, mapped.code, mapped.message);
  }
}

/** Answers a CORS preflight (OPTIONS) with 204; reached only after the Host and Origin checks passed. */
function writePreflight(
  request: IncomingMessage,
  response: ServerResponse,
  allowedOrigins: string[],
): void {
  response.statusCode = 204;
  applyCorsHeaders(request, response, allowedOrigins);
  response.setHeader("Access-Control-Allow-Methods", "GET,POST,OPTIONS");
  response.setHeader("Access-Control-Allow-Headers", "Content-Type,Authorization,X-MCP-Token,X-Request-Id");
  response.end();
}

/**
 * Starts the bridge and returns the Node `http.Server` (index.ts closes it on shutdown). Throws before listening when
 * the settings are unsafe (see resolveConfig). Each request is checked in this order: Host, Origin, CORS preflight,
 * token, then routed. A failure to listen (port taken) is only logged, so the MCP server over stdio keeps working.
 */
export function startHttpBridge(options: HttpBridgeOptions = {}) {
  const config = resolveConfig(options);

  const server = createServer(async (request, response) => {
    const suppliedRequestId = request.headers["x-request-id"];
    const requestId = typeof suppliedRequestId === "string" && /^[\w.-]{1,128}$/.test(suppliedRequestId)
      ? suppliedRequestId
      : createRequestId();
    const requestCancellation = new AbortController();
    const requestSocket = request.socket;
    const cancelOnDisconnect = () => {
      if (!response.writableEnded) requestCancellation.abort();
    };
    requestSocket.once("close", cancelOnDisconnect);
    response.setHeader("X-Request-Id", requestId);
    const startedAt = performance.now();
    await runWithRequestId(requestId, async () => {
      try {
      const method = request.method ?? "GET";
      const rawUrl = request.url ?? "/";
      const path = rawUrl.split("?", 1)[0];

      if (!isHostAllowed(request, config.allowedHosts)) {
        writeError(response, 403, "CIVIL3D.FORBIDDEN", "Host is not allowed");
        return;
      }

      if (!isOriginAllowed(request, config.allowedOrigins)) {
        writeError(response, 403, "CIVIL3D.FORBIDDEN", "Origin is not allowed");
        return;
      }

      applyCorsHeaders(request, response, config.allowedOrigins);

      if (method === "OPTIONS") {
        writePreflight(request, response, config.allowedOrigins);
        return;
      }

      // Auth applies to every non-preflight route when MCP_HTTP_TOKEN is set.
      if (!isAuthorized(request, config.authToken)) {
        writeError(response, 401, "CIVIL3D.AUTH_REQUIRED", "Unauthorized");
        return;
      }

      if (method === "GET" && (path === "/health" || path === "/health/live")) {
        await handleHealth(request, response);
        return;
      }

      if (method === "GET" && ["/health/ready", "/health/plugin", "/health/queue", "/health/version"].includes(path)) {
        await handleOperationalHealth(path, response);
        return;
      }

      if (method === "GET" && path === "/tools") {
        const tools = listRegisteredToolNames();
        writeJson(response, 200, { count: tools.length, tools });
        return;
      }

      if (method === "POST" && path === "/execute") {
        await handleExecute(request, response, config.maxBodyBytes);
        return;
      }

      writeError(response, 404, "CIVIL3D.OBJECT_NOT_FOUND", "Not found");
      } catch (error) {
        const mapped = mapHttpError(error);
        writeError(response, mapped.statusCode, mapped.code, mapped.message);
      } finally {
        requestSocket.removeListener("close", cancelOnDisconnect);
        log.info("HTTP request completed", {
          requestId,
          method: request.method ?? "GET",
          path: (request.url ?? "/").split("?", 1)[0],
          statusCode: response.statusCode,
          durationMs: Math.round(performance.now() - startedAt),
        });
      }
    }, requestCancellation.signal);
  });

  server.listen(config.port, config.host, () => {
    log.info("HTTP MCP bridge started", {
      host: config.host,
      port: config.port,
      authEnabled: Boolean(config.authToken),
      allowedOrigins: config.allowedOrigins,
      allowedHosts: config.allowedHosts,
      maxBodyBytes: config.maxBodyBytes,
    });
  });

  server.on("error", (error) => {
    log.error("HTTP MCP bridge failed", { error: String(error) });
  });

  return server;
}
