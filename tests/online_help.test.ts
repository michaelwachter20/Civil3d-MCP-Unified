// Guards the online half of civil3d_help (search, search_online; src/help/onlineHelp.ts): what is sent to Autodesk's public help server, what
// is refused before anything is sent, how its answers and failures are reported, and that one connection serves many
// searches. The server here is made up (in memory, or a stand-in for fetch); no test touches the internet.

import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { afterEach, describe, expect, it, vi } from "vitest";
import { z } from "zod";
import { MAX_BODY_CHARS, searchOnlineHelp } from "../src/help/onlineHelp.js";

type Asked = Record<string, unknown>;

/** A stand-in for Autodesk's server: records what it is asked and answers with `reply`. */
function madeUpServer(reply: (asked: Asked) => { text: string; isError?: boolean }) {
  const asked: Asked[] = [];
  const open = () => {
    const server = new McpServer({ name: "made-up-help", version: "1.0.0" });
    server.registerTool("search_help_content", { inputSchema: z.object({}).passthrough() }, async (args) => {
      asked.push(args as Asked);
      const { text, isError } = reply(args as Asked);
      return { content: [{ type: "text" as const, text }], isError };
    });
    const [clientSide, serverSide] = InMemoryTransport.createLinkedPair();
    void server.connect(serverSide);
    return clientSide;
  };
  return { asked, open };
}

const article = (body: string) => JSON.stringify({
  results: [{ document_id: "1", title: "Labels are missing", url: "https://www.autodesk.com/support/a", body, source: "SFDC_ARTICLES" }],
  total_results: 1,
});

describe("online Autodesk help", () => {
  afterEach(() => {
    vi.unstubAllEnvs();
    vi.unstubAllGlobals();
  });

  it("connects once for several searches, and says to wait when Autodesk refuses for too many", async () => {
    const sent: string[] = [];
    let refuse = false;
    vi.stubGlobal("fetch", async (_url: unknown, init: { method?: string; body?: string }) => {
      if (init.method !== "POST") return new Response(null, { status: 405 });
      const message = JSON.parse(init.body ?? "{}") as { id?: number; method: string; params?: { protocolVersion?: string } };
      sent.push(message.method);
      if (refuse) return new Response("null", { status: 429, headers: { "content-type": "application/json" } });
      if (message.id === undefined) return new Response(null, { status: 202 });
      const result = message.method === "initialize"
        ? { protocolVersion: message.params?.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: "made-up", version: "1" } }
        : { content: [{ type: "text", text: article("x") }] };
      return new Response(JSON.stringify({ jsonrpc: "2.0", id: message.id, result }), { headers: { "content-type": "application/json" } });
    });

    await searchOnlineHelp({ query: "corridor" });
    await searchOnlineHelp({ query: "surface" });
    expect(sent).toEqual(["initialize", "notifications/initialized", "tools/call", "tools/call"]);

    refuse = true;
    await expect(searchOnlineHelp({ query: "pipe" }))
      .rejects.toMatchObject({ code: "CIVIL3D.ONLINE_HELP_UNAVAILABLE", message: expect.stringContaining("wait a minute") });
    expect(sent).toHaveLength(5); // not retried

    refuse = false;
    expect((await searchOnlineHelp({ query: "pipe" })).results).toHaveLength(1);
  });

  it("sends only the search words, language, product and release", async () => {
    const server = madeUpServer(() => ({ text: article("Turn the labels on.") }));
    const answer = await searchOnlineHelp({ query: " band labels missing ", version: "2027", limit: 3 }, server.open);
    expect(server.asked).toEqual([
      { query: "band labels missing", locale: "en_US", product_code: "CIV3D", release_code: "2027", max_results: 3 },
    ]);
    expect(answer).toMatchObject({
      product: "civil3d",
      version: "2027",
      results: [{ title: "Labels are missing", kind: "support article", text: "Turn the labels on.", cut: false }],
    });
  });

  it("searches every release when Autodesk doesn't list the one asked for, and says so", async () => {
    const server = madeUpServer((asked) => asked.release_code
      ? { text: "INVALID_RELEASE_CODE: release_code is not supported", isError: true }
      : { text: article("x") });
    const answer = await searchOnlineHelp({ query: "corridor", version: "2099" }, server.open);
    expect(server.asked).toHaveLength(2);
    expect(answer.version).toBeNull();
    expect(answer.note).toContain("no help listed for release 2099");
  });

  it("sends nothing when the query names a file or folder, or when it is turned off", async () => {
    const server = madeUpServer(() => ({ text: article("x") }));
    await expect(searchOnlineHelp({ query: "why won't D:\\Jobs\\Elm Street\\C-104.dwg open" }, server.open))
      .rejects.toMatchObject({ code: "CIVIL3D.INVALID_INPUT", message: expect.stringContaining("Nothing was sent") });
    vi.stubEnv("CIVIL3D_ONLINE_HELP", "false");
    await expect(searchOnlineHelp({ query: "corridor" }, server.open)).rejects.toMatchObject({ code: "CIVIL3D.CONFLICT" });
    expect(server.asked).toEqual([]);
  });

  it("cuts a long article and marks it", async () => {
    const server = madeUpServer(() => ({ text: article("a".repeat(MAX_BODY_CHARS + 1)) }));
    const [result] = (await searchOnlineHelp({ query: "corridor" }, server.open)).results;
    expect(result.text).toHaveLength(MAX_BODY_CHARS);
    expect(result.cut).toBe(true);
  });

  it("reports a refusal, a changed answer and no connection as failures, not as nothing found", async () => {
    await expect(searchOnlineHelp({ query: "corridor" }, madeUpServer(() => ({ text: "BAD_LOCALE", isError: true })).open))
      .rejects.toMatchObject({ code: "CIVIL3D.INVALID_INPUT", message: expect.stringContaining("BAD_LOCALE") });
    await expect(searchOnlineHelp({ query: "corridor" }, madeUpServer(() => ({ text: "{\"hits\":[]}" })).open))
      .rejects.toMatchObject({ code: "CIVIL3D.ONLINE_HELP_UNAVAILABLE", message: expect.stringContaining("changed shape") });
    await expect(searchOnlineHelp({ query: "corridor" }, () => { throw new Error("no network"); }))
      .rejects.toMatchObject({ code: "CIVIL3D.ONLINE_HELP_UNAVAILABLE", message: expect.stringContaining("installed help") });
  });
});
