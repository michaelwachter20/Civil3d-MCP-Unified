// The civil3d_help tool and the civil3d://help/... resources. Registered by register.ts (outside the domain
// manifest); its handler is also captured for the HTTP bridge (toolHandlerRegistry.ts). Uses src/help/ for the work.
// Reads the Autodesk Offline Help files installed with Civil 3D (read-only) and the bundled video catalog; the only
// files written are the search index cache, by helpIndex.ts, under %LOCALAPPDATA%. Only search and search_online use the
// internet (Autodesk's public help server, onlineHelp.ts). Never calls the plugin and holds no job data. Local file paths stay out of answers unless CIVIL3D_DEBUG_PATHS=true. More in the block below.
import fs from "node:fs";
import { McpServer, ResourceTemplate } from "@modelcontextprotocol/sdk/server/mcp.js";
import type { CallToolResult, ContentBlock } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import {
  Civil3DHelpManager,
  selectRenderableImages,
  type HelpIndexProgress,
} from "../help/helpIndex.js";
import { searchOnlineHelp, type OnlineHelpProduct } from "../help/onlineHelp.js";
import type { HelpIndexStatus, HelpTopic, HelpVideoRef } from "../help/types.js";
import {
  getAutodeskVideoCatalog,
  renderVideoPlayerHtml,
} from "../help/videoCatalog.js";
import { captureToolHandler } from "./toolHandlerRegistry.js";

/**
 * `civil3d_help`: search Autodesk's online help and support articles (the default since 2026-12-29, the user's choice), or the
 * Autodesk Offline Help installed with Civil 3D when the online help can't be used; search the tutorial video catalog, read
 * an installed topic (Markdown, with its images inline and as resource links), report the index status, or rebuild the index. It never calls the plugin, so it works with Civil 3D closed.
 *
 * Registered directly by register.ts (not through the domain manifest), so it has its own small error shape and
 * progress reporting here instead of domainRuntime.ts's. The work is in src/help/: helpIndex.ts (the cached search
 * index), helpParser.ts (pages), helpDiscovery.ts (where the help is installed), videoCatalog.ts (videos),
 * onlineHelp.ts (Autodesk's server).
 * registerHelpResources adds the `civil3d://help/topics|images|videos/...` resources the results link to.
 */

/** The MCP request extras this file uses: the client's progress token and the notification sender. */
interface ProgressExtra {
  _meta?: { progressToken?: string | number };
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

/** civil3d_help arguments after zod parsing (defaults filled in by the schema below). */
interface HelpToolInput {
  action: "search" | "search_online" | "search_installed" | "search_videos" | "get_topic" | "status" | "reindex";
  query?: string;
  id?: string;
  uri?: string;
  version?: string;
  featureArea?: string;
  topicType?: string;
  tags?: string[];
  limit?: number;
  includeImages?: boolean;
  maxImages?: number;
  includeVideos?: boolean;
  maxVideos?: number;
  product?: OnlineHelpProduct;
  locale?: string;
}

let defaultManager: Civil3DHelpManager | undefined;

/** The process-wide help manager, made on first use (finding the installed help then, not at import time). */
export function getCivil3DHelpManager(): Civil3DHelpManager {
  defaultManager ??= new Civil3DHelpManager();
  return defaultManager;
}

/**
 * Registers `civil3d_help` with the MCP server and captures its handler for the HTTP bridge. Actions:
 * - `search` (needs `query`): search_online, plus by default one matching video. When that gives nothing (off, no internet,
 *   too many searches, a query with job data, no hits) it does search_installed instead and its `note` says why;
 *   featureArea, topicType and tags are filters only the installed help has, so with one of them it goes there at once;
 * - `search_online` (needs `query`): Autodesk's online help and support articles, for `product` and release `version`
 *   (default CIVIL3D_HELP_VERSION or 2027), at most 10; off with CIVIL3D_ONLINE_HELP=false;
 * - `search_installed` (needs `query`): ranked topics of the installed help with a confidence, plus the video;
 * - `search_videos` (needs `query`): videos only;
 * - `get_topic` (`id` or `uri`): the topic's Markdown and metadata, up to `maxImages` images as resource links and,
 *   unless `includeImages: false`, inline base64 within CIVIL3D_HELP_MAX_IMAGE_BYTES (6 MiB) in total;
 * - `status`: installations found and the index state;
 * - `reindex`: rebuilds the index, refused unless CIVIL3D_ENABLE_HELP_REINDEX=true (it can take minutes).
 * The first search of a process may build the index, which is why progress notifications are sent. File paths
 * appear in answers only with CIVIL3D_DEBUG_PATHS=true. `manager`, `videoCatalog` and `searchOnline` are parameters
 * for tests.
 */
export function registerHelpTool(
  server: McpServer,
  manager = getCivil3DHelpManager(),
  videoCatalog = getAutodeskVideoCatalog(),
  searchOnline = searchOnlineHelp,
): void {
  const online = (input: HelpToolInput) => searchOnline({
    query: input.query!,
    product: input.product,
    version: input.version ?? (process.env.CIVIL3D_HELP_VERSION?.trim() || "2027"),
    locale: input.locale,
    limit: Math.min(input.limit ?? 5, 10),
  });

  /** The online answer for `search`, or why the installed help has to answer instead. */
  const tryOnline = async (input: HelpToolInput) => {
    if (input.featureArea || input.topicType || input.tags?.length) return { why: "featureArea, topicType and tags only work there." };
    try {
      const answer = await online(input);
      return answer.results.length > 0 ? { answer } : { why: "the online help found nothing." };
    } catch (error) {
      return { why: sentence(error instanceof Error ? error.message : String(error)), error };
    }
  };

  const handler = async (
    input: HelpToolInput,
    extra?: unknown,
  ): Promise<CallToolResult> => {
    try {
      const progress = createProgressReporter(extra as ProgressExtra | undefined);
      await progress(0, 100, `Civil 3D help: starting '${input.action}'.`);
      if (input.action === "search_videos") {
        if (!input.query?.trim()) throw invalidInput("The search_videos action requires a non-empty query.");
        const videos = videoCatalog.search(input.query, input.maxVideos ?? 3);
        const result = { query: input.query, videos: videos.map(publicVideo) };
        await progress(100, 100, `Civil 3D help: found ${videos.length} video(s).`);
        return jsonResult(input.action, result, videoContentBlocks(videos));
      }

      if (input.action === "search_online") {
        if (!input.query?.trim()) throw invalidInput("The search_online action requires a non-empty query.");
        const result = await online(input);
        await progress(100, 100, `Civil 3D help: found ${result.results.length} online article(s).`);
        return jsonResult(input.action, result);
      }

      if (input.action === "search" || input.action === "search_installed") {
        if (!input.query?.trim()) throw invalidInput(`The ${input.action} action requires a non-empty query.`);
        const videos = input.includeVideos === false
          ? []
          : videoCatalog.search(input.query, input.maxVideos ?? 1);
        const first = input.action === "search" ? await tryOnline(input) : undefined;
        if (first?.answer) {
          await progress(100, 100, `Civil 3D help: found ${first.answer.results.length} online article(s) and ${videos.length} video(s).`);
          return jsonResult(input.action, { ...first.answer, videos: videos.map(publicVideo) }, videoContentBlocks(videos));
        }

        const result = await manager.search({
          query: input.query,
          version: input.version,
          featureArea: input.featureArea,
          topicType: input.topicType,
          tags: input.tags,
          limit: input.limit,
        }, indexProgress(progress)).catch((error: unknown) => {
          // Neither help could answer: the online reason is the one worth reading, so it leads.
          if (!first) throw error;
          const installed = error instanceof Error ? error.message : String(error);
          throw Object.assign(new Error(`${first.why} The installed help couldn't be searched either: ${installed}`),
            { code: errorCode(first.error ?? error) });
        });
        const response = {
          ...result,
          source: "Autodesk Offline Help (installed)",
          ...(first ? { note: `Searched the installed help instead of the online help: ${first.why}` } : {}),
          videos: videos.map(publicVideo),
        };
        await progress(100, 100, `Civil 3D help: found ${result.results.length} topic(s) and ${videos.length} video(s).`);
        return jsonResult(input.action, response, videoContentBlocks(videos));
      }

      if (input.action === "get_topic") {
        const idOrUri = input.uri ?? input.id;
        if (!idOrUri) throw invalidInput("The get_topic action requires id or uri.");
        const version = input.version ?? versionFromTopicUri(input.uri);
        const topic = await manager.getTopic(version, idOrUri);
        if (!topic) return toolError("CIVIL3D.OBJECT_NOT_FOUND", "Civil 3D help topic was not found.", -32004);
        const videos = input.includeVideos === false
          ? []
          : videoCatalog.search(topic.title, input.maxVideos ?? 1);
        const result = { ...topicResult(topic), videos: videos.map(publicVideo) };
        const selectedImages = selectRenderableImages(topic, input.maxImages ?? 3);
        const content: ContentBlock[] = [
          { type: "text", text: JSON.stringify(result, null, 2) },
          ...selectedImages.map<ContentBlock>((image) => ({
            type: "resource_link",
            uri: image.uri,
            name: image.caption || image.alt || `${topic.title} image`,
            description: image.caption || `Image from Autodesk Civil 3D ${topic.version} offline help.`,
            mimeType: image.mimeType,
            size: image.size,
          })),
        ];
        if (input.includeImages !== false) {
          let totalBytes = 0;
          const maxTotalBytes = Number(process.env.CIVIL3D_HELP_MAX_IMAGE_BYTES ?? 6 * 1024 * 1024);
          for (const image of selectedImages) {
            if (totalBytes + image.size > maxTotalBytes) continue;
            content.push({
              type: "image",
              data: fs.readFileSync(image.path).toString("base64"),
              mimeType: image.mimeType,
            });
            totalBytes += image.size;
          }
        }
        content.push(...videoContentBlocks(videos));
        await progress(100, 100, `Civil 3D help: loaded '${topic.title}'.`);
        return {
          content,
          structuredContent: { action: input.action, result },
        };
      }

      if (input.action === "status") {
        const result = {
          ...await manager.status(input.version),
          videoCatalog: videoCatalog.status(),
        };
        await progress(100, 100, "Civil 3D help: status ready.");
        return jsonResult(input.action, result);
      }

      if (process.env.CIVIL3D_ENABLE_HELP_REINDEX !== "true") {
        return toolError(
          "CIVIL3D.CONFLICT",
          "Civil 3D help reindex is disabled. Set CIVIL3D_ENABLE_HELP_REINDEX=true to enable it.",
          -32009,
        );
      }
      const status = await manager.reindex(input.version, indexProgress(progress));
      const result = safeIndexStatus(status);
      await progress(100, 100, `Civil 3D help: reindexed ${status.topicCount} topic(s).`);
      return jsonResult(input.action, result);
    } catch (error) {
      const code = errorCode(error);
      return toolError(code, error instanceof Error ? error.message : String(error), code === "CIVIL3D.INVALID_INPUT" ? -32602 : -32000);
    }
  };

  captureToolHandler(
    "civil3d_help",
    (args, extra) => handler(args as unknown as HelpToolInput, extra),
  );
  server.registerTool(
    "civil3d_help",
    {
      title: "Civil 3D Help",
      description: "Autodesk Civil 3D help. search asks Autodesk's own public help server, which has the product documentation and the support articles (error messages, known problems), and by itself uses the help installed on this computer when the online help can't answer: use it first. The query goes to Autodesk over the internet, so ask in general words, never with job, client, file or people's names. product: civil3d (default) or autocad (commands, plotting, .NET/ObjectARX). search_online asks only the online help; search_installed only the installed one (get_topic reads one of its hits, with images and playable Autodesk videos). status inspects the local index, reindex rebuilds it.",
      inputSchema: {
        action: z.enum(["search", "search_online", "search_installed", "search_videos", "get_topic", "status", "reindex"]),
        query: z.string().max(1500).optional(),
        id: z.string().optional(),
        uri: z.string().optional(),
        version: z.string().regex(/^\d{4}$/).optional(),
        featureArea: z.string().optional(),
        topicType: z.string().optional(),
        tags: z.array(z.string()).optional(),
        limit: z.number().int().min(1).max(20).optional().describe("Most results: default 5 online (at most 10), 8 installed"),
        includeImages: z.boolean().default(true),
        maxImages: z.number().int().min(0).max(5).default(3),
        includeVideos: z.boolean().default(true),
        maxVideos: z.number().int().min(0).max(5).default(1),
        product: z.enum(["civil3d", "autocad"]).optional().describe("search, search_online: which product's help (default civil3d)"),
        locale: z.string().regex(/^[a-z]{2}_[A-Z]{2}$/).optional().describe("search, search_online: language of the query and the articles, e.g. de_DE (default en_US)"),
      },
      outputSchema: z.object({ action: z.string(), result: z.unknown() }),
      annotations: {
        readOnlyHint: false,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: true, // search and search_online ask Autodesk's server
      },
    },
    handler,
  );
}

/**
 * The MCP resources that help answers link to: a topic as Markdown, an image as base64, and a video as a small HTML
 * player page. Not listable (templates only); an unknown id throws.
 */
export function registerHelpResources(
  server: McpServer,
  manager = getCivil3DHelpManager(),
  videoCatalog = getAutodeskVideoCatalog(),
): void {
  server.registerResource(
    "civil3d-help-topic",
    new ResourceTemplate("civil3d://help/topics/{version}/{topicId}", { list: undefined }),
    {
      title: "Civil 3D Offline Help Topic",
      description: "Cleaned, version-matched topic from locally installed Autodesk Civil 3D offline help.",
      mimeType: "text/markdown",
    },
    async (uri, variables) => {
      const version = String(variables.version ?? "");
      const topicId = String(variables.topicId ?? "");
      const topic = await manager.getTopic(version, topicId);
      if (!topic) throw new Error("Civil 3D help topic was not found.");
      return {
        contents: [{ uri: uri.href, mimeType: "text/markdown", text: topic.markdown }],
      };
    },
  );

  server.registerResource(
    "civil3d-help-image",
    new ResourceTemplate("civil3d://help/images/{version}/{imageId}", { list: undefined }),
    {
      title: "Civil 3D Offline Help Image",
      description: "Screenshot or diagram referenced by a locally installed Autodesk Civil 3D help topic.",
      mimeType: "image/png",
    },
    async (uri, variables) => {
      const version = String(variables.version ?? "");
      const imageId = String(variables.imageId ?? "");
      const image = await manager.getImage(version, imageId);
      if (!image) throw new Error("Civil 3D help image was not found.");
      return {
        contents: [{
          uri: uri.href,
          mimeType: image.mimeType,
          blob: fs.readFileSync(image.path).toString("base64"),
        }],
      };
    },
  );

  server.registerResource(
    "civil3d-help-video",
    new ResourceTemplate("civil3d://help/videos/{version}/{videoId}", { list: undefined }),
    {
      title: "Civil 3D Autodesk Help Video",
      description: "Playable Autodesk Civil 3D help video with a direct MP4 fallback.",
      mimeType: "text/html",
    },
    async (uri, variables) => {
      const version = String(variables.version ?? "");
      const videoId = String(variables.videoId ?? "");
      const video = videoCatalog.get(videoId);
      if (!video || video.sourceVersion !== version) {
        throw new Error("Civil 3D help video was not found.");
      }
      return {
        contents: [{
          uri: uri.href,
          mimeType: "text/html",
          text: renderVideoPlayerHtml(video),
        }],
      };
    },
  );
}

/** A topic as returned to the AI: Markdown, metadata, related ids, and images without their file paths. */
function topicResult(topic: HelpTopic) {
  const debugPaths = process.env.CIVIL3D_DEBUG_PATHS === "true";
  return {
    markdown: topic.markdown,
    metadata: {
      id: topic.id,
      topicId: topic.topicId,
      uri: topic.uri,
      product: topic.product,
      version: topic.version,
      featureArea: topic.featureArea,
      topicType: topic.topicType,
      title: topic.title,
      headings: topic.headings,
      summary: topic.summary,
      tags: topic.tags,
      canonicalUrl: topic.canonicalUrl,
      contentHash: topic.contentHash,
      ...(debugPaths ? { sourcePath: topic.sourcePath } : {}),
    },
    relatedTopicIds: topic.relatedTopicIds,
    images: topic.images.map(({ path: _path, ...image }) => image),
  };
}

/** The text with a full stop at its end. */
const sentence = (text: string) => /[.!?]$/.test(text.trim()) ? text.trim() : `${text.trim()}.`;

/** An MCP result in the manifest tools' shape: the JSON as text plus `structuredContent: { action, result }`. */
function jsonResult(action: string, result: unknown, additionalContent: ContentBlock[] = []) {
  return {
    content: [
      { type: "text" as const, text: JSON.stringify(result, null, 2) },
      ...additionalContent,
    ],
    structuredContent: { action, result },
  };
}

/** The fields of a video the AI needs (ids, title, page and media links). */
function publicVideo(video: HelpVideoRef) {
  return {
    id: video.id,
    uri: video.uri,
    title: video.title,
    sourceVersion: video.sourceVersion,
    pageUrl: video.pageUrl,
    mp4Url: video.mp4Url,
    webmUrl: video.webmUrl,
  };
}

/** For each video, an embedded HTML player resource and a link to the MP4, so a client can show one or the other. */
function videoContentBlocks(videos: HelpVideoRef[]): ContentBlock[] {
  return videos.flatMap<ContentBlock>((video) => [
    {
      type: "resource",
      resource: {
        uri: video.uri,
        mimeType: "text/html",
        text: renderVideoPlayerHtml(video),
      },
    },
    {
      type: "resource_link",
      uri: video.mp4Url,
      name: `${video.title} (MP4)`,
      description: `Autodesk Civil 3D ${video.sourceVersion} help video.`,
      mimeType: "video/mp4",
    },
  ]);
}

/** An MCP error result with the same `errorCode` / `rpcCode` fields domainRuntime.ts puts on manifest tools' errors. */
function toolError(code: string, message: string, rpcCode: number) {
  return {
    content: [{ type: "text" as const, text: message }],
    isError: true,
    errorCode: code,
    rpcCode,
  };
}

/** An Error with code CIVIL3D.INVALID_INPUT (reported with rpcCode -32602). */
function invalidInput(message: string): Error & { code: string } {
  const error = new Error(message) as Error & { code: string };
  error.code = "CIVIL3D.INVALID_INPUT";
  return error;
}

/** The error's own code, else OBJECT_NOT_FOUND for "not found / not installed" messages, else INTERNAL_ERROR. */
function errorCode(error: unknown): string {
  if (error && typeof error === "object" && "code" in error && typeof error.code === "string") return error.code;
  if (/not found|not installed/i.test(error instanceof Error ? error.message : String(error))) return "CIVIL3D.OBJECT_NOT_FOUND";
  return "CIVIL3D.INTERNAL_ERROR";
}

/** Sends MCP progress notifications when the client gave a progress token; otherwise does nothing. Send failures are ignored. */
function createProgressReporter(extra?: ProgressExtra) {
  return async (progress: number, total: number, message: string) => {
    const progressToken = extra?._meta?.progressToken;
    if (progressToken === undefined || !extra?.sendNotification) return;
    await extra.sendNotification({
      method: "notifications/progress",
      params: { progressToken, progress, total, message },
    }).catch(() => undefined);
  };
}

/** Index-building progress scaled to 0-95 of 100, leaving the last step for the action's own "done" message. */
function indexProgress(
  emit: ReturnType<typeof createProgressReporter>,
): HelpIndexProgress {
  return async (completed, total, message) => {
    const scaled = total > 0 ? Math.round((completed / total) * 95) : 0;
    await emit(scaled, 100, message);
  };
}

/** The version in a `civil3d://help/topics/<version>/<id>` URI, so get_topic opens the right help without `version`. */
function versionFromTopicUri(uri?: string): string | undefined {
  if (!uri) return undefined;
  try {
    const segments = new URL(uri).pathname.split("/").filter(Boolean);
    return segments[0] === "topics" ? segments[1] : undefined;
  } catch {
    return undefined;
  }
}

/** The index status without its local paths (help root, cache file) unless CIVIL3D_DEBUG_PATHS=true. */
function safeIndexStatus(status: HelpIndexStatus) {
  const { root, cachePath, ...safe } = status;
  return process.env.CIVIL3D_DEBUG_PATHS === "true"
    ? { ...safe, root, cachePath }
    : safe;
}
