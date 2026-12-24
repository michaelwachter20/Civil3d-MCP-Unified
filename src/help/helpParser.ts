// Parses one Autodesk Offline Help page into a civil3d_help topic. Used by helpIndex.ts (and tests). Uses parse5 and
// css-select for HTML and helpDiscovery.ts's path guard. Read-only: it reads pages and image headers inside the help root, never
// runs the wrapped pages' JavaScript, and writes nothing. Details in the block below.
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { selectAll, selectOne } from "css-select";
import { isTag, type AnyNode, type Document, type Element } from "domhandler";
import { getChildren, nextElementSibling, removeElement, textContent } from "domutils";
import { parse } from "parse5";
import { adapter } from "parse5-htmlparser2-tree-adapter";
import { assertPathInsideHelpRoot } from "./helpDiscovery.js";
import type {
  HelpImageRef,
  HelpTopic,
  HelpTopicIndexEntry,
  HelpTopicType,
} from "./types.js";

/**
 * Turns one page of the Autodesk Offline Help installed with Civil 3D into a HelpTopic for `civil3d_help`: title,
 * summary, Markdown body, headings, images, guessed feature area and topic type, tags and a search text.
 * helpIndex.ts calls listHelpTopicFiles / sourceFingerprint / parseHelpTopic when it (re)builds the cached index.
 *
 * The help ships in one of two layouts: plain `files*` folders of `.htm` pages, or `wrapped-files*` folders where
 * each page is a `.htm.js` file holding the HTML as a JavaScript string (`var topic = "..."`), which
 * extractWrappedTopicHtml unpacks without running it. Every path read, pages and images alike, is checked to be
 * inside the help root (helpDiscovery.assertPathInsideHelpRoot).
 */

/** The elements under `node` (not itself) matching a CSS selector, in page order. */
function findAll(node: AnyNode, selector: string): Element[] {
  return selectAll<AnyNode, Element>(selector, getChildren(node));
}

/** The first of findAll, or undefined. */
function findFirst(node: AnyNode, selector: string): Element | undefined {
  return selectOne<AnyNode, Element>(selector, getChildren(node)) ?? undefined;
}

/** The text of a node and everything in it ("" for undefined), whitespace collapsed. */
function textOf(node: AnyNode | undefined): string {
  return node ? cleanText(textContent(node)) : "";
}

/** True when the element has the class. */
function hasClass(element: Element, name: string): boolean {
  return (element.attribs.class ?? "").split(/\s+/).includes(name);
}

/** The element itself or its nearest ancestor that passes `test`, or undefined. */
function closest(element: Element, test: (candidate: Element) => boolean): Element | undefined {
  for (let node: AnyNode | null = element; node; node = node.parent) {
    if (isTag(node) && test(node)) return node;
  }
  return undefined;
}

/** Pages whose body text is shorter than this (navigation stubs, empty shells) are skipped. */
const EMPTY_BODY_MINIMUM = 80;
/** Arrow and link icons the help uses as decoration: not worth listing as a topic's images. */
const DECORATIVE_IMAGE_NAMES = new Set([
  "ac.menuaro.gif",
  "cclink.png",
]);

/**
 * Every topic page under the help root, sorted: the `.htm.js` files under `wrapped-files*` folders when the install
 * has any, otherwise the `.htm` files under `files*` folders (never both, so a page isn't indexed twice).
 */
export function listHelpTopicFiles(root: string): string[] {
  const safeRoot = path.resolve(root);
  const directories = fs.readdirSync(safeRoot, { withFileTypes: true });
  const wrappedDirectories = directories
    .filter((entry) => entry.isDirectory() && /^wrapped-files/i.test(entry.name))
    .map((entry) => path.join(safeRoot, entry.name));
  const sourceDirectories = wrappedDirectories.length > 0
    ? wrappedDirectories
    : directories
      .filter((entry) => entry.isDirectory() && /^files/i.test(entry.name))
      .map((entry) => path.join(safeRoot, entry.name));
  const suffix = wrappedDirectories.length > 0 ? ".htm.js" : ".htm";
  const files: string[] = [];

  for (const directory of sourceDirectories) {
    const stack = [directory];
    while (stack.length > 0) {
      const current = stack.pop()!;
      for (const entry of fs.readdirSync(current, { withFileTypes: true })) {
        const fullPath = path.join(current, entry.name);
        if (entry.isDirectory()) stack.push(fullPath);
        else if (entry.name.toLowerCase().endsWith(suffix)) files.push(fullPath);
      }
    }
  }

  return files.sort((left, right) => left.localeCompare(right));
}

/**
 * A cheap fingerprint of the help pages ("count:latest mtime:total bytes"), stored with the cached index so a help
 * update or reinstall is noticed and the index rebuilt, without hashing every file.
 */
export function sourceFingerprint(files: string[]): string {
  let latestModified = 0;
  let totalBytes = 0;
  for (const file of files) {
    const stat = fs.statSync(file);
    latestModified = Math.max(latestModified, Math.trunc(stat.mtimeMs));
    totalBytes += stat.size;
  }
  return `${files.length}:${latestModified}:${totalBytes}`;
}

/**
 * The HTML inside a wrapped `.htm.js` page: the string literal assigned after `var topic`, read character by
 * character and unescaped by hand (never evaluated). Undefined when there is no such assignment.
 */
export function extractWrappedTopicHtml(jsText: string): string | undefined {
  const assignment = jsText.indexOf("var topic");
  if (assignment < 0) return undefined;
  const equals = jsText.indexOf("=", assignment);
  if (equals < 0) return undefined;
  let index = equals + 1;
  while (/\s/.test(jsText[index] ?? "")) index++;
  const quote = jsText[index];
  if (quote !== '"' && quote !== "'") return undefined;

  let escaped = false;
  let literal = quote;
  for (index += 1; index < jsText.length; index++) {
    const character = jsText[index];
    literal += character;
    if (escaped) {
      escaped = false;
      continue;
    }
    if (character === "\\") {
      escaped = true;
      continue;
    }
    if (character === quote) break;
  }
  return decodeJsStringLiteral(literal);
}

/**
 * One help page as a HelpTopic, or undefined for a page with no title or almost no text. `configuredVersion` (the
 * installation's version, which helpIndex.ts always passes) overrides the release read from the page. The topic's
 * `id` is a hash of version and
 * Autodesk topic id (the page's GUID), so it stays the same across rebuilds; `canonicalUrl` points at the same
 * topic on help.autodesk.com when the id is a GUID. Throws if `filePath` is outside `root`.
 */
export function parseHelpTopic(
  root: string,
  filePath: string,
  configuredVersion?: string,
): HelpTopic | undefined {
  const safePath = assertPathInsideHelpRoot(root, filePath);
  const raw = fs.readFileSync(safePath, "utf8");
  const html = safePath.toLowerCase().endsWith(".htm.js")
    ? extractWrappedTopicHtml(raw)
    : raw;
  if (!html) return undefined;

  const page = parse(html, { treeAdapter: adapter });
  for (const node of findAll(page, "script, style, noscript, .footer-block, .footer-license-block")) removeElement(node);
  const heading = findFirst(page, "h1");
  const title = cleanText((heading ? textContent(heading) : "") || textOf(findFirst(page, "title")));
  const contentRoot = findFirst(page, ".body_content, #body-content") ?? findFirst(page, "body");
  const plainBody = textOf(contentRoot);
  if (!contentRoot || !title || plainBody.length < EMPTY_BODY_MINIMUM) return undefined;

  const topicId = meta(page, "topicid") ?? guidFromPath(safePath) ?? stableHash(safePath, 20);
  const version = configuredVersion ?? meta(page, "release") ?? detectVersion(html) ?? "unknown";
  const productCode = meta(page, "product") ?? "CIV3D";
  const headings = findAll(page, "h1, h2, h3")
    .map((node) => textOf(node))
    .filter(Boolean)
    .slice(0, 12);
  const images = extractImages(contentRoot, root, safePath, version);
  const markdown = renderMarkdown(contentRoot, images, safePath);
  const summary = meta(page, "description") ?? firstSentence(plainBody) ?? title;
  const featureArea = inferFeatureArea(`${title}\n${headings.join("\n")}\n${plainBody}`);
  const topicType = inferTopicType(meta(page, "topic-type") ?? "", title, plainBody);
  const relatedTopicIds = extractRelatedTopicIds(page);
  const tags = inferTags(`${title}\n${plainBody}`, featureArea, topicType);
  const contentHash = `sha256:${crypto.createHash("sha256").update(markdown).digest("hex")}`;
  const id = stableHash(`${version}:${topicId}`, 16);
  const uri = `civil3d://help/topics/${encodeURIComponent(version)}/${id}`;
  const product = productCode.toUpperCase() === "CIV3D" ? "Civil 3D" : productCode;

  return {
    id,
    topicId,
    uri,
    title,
    summary,
    version,
    product,
    featureArea,
    topicType,
    headings: headings.length > 0 ? headings : [title],
    tags,
    relatedTopicIds,
    images,
    sourcePath: safePath,
    canonicalUrl: topicId.toUpperCase().startsWith("GUID-")
      ? `https://help.autodesk.com/view/CIV3D/${version}/ENG/?guid=${topicId}`
      : undefined,
    contentHash,
    markdown,
    searchText: cleanText(`${title}\n${summary}\n${headings.join("\n")}\n${plainBody}\n${tags.join(" ")}`).slice(0, 24000),
  };
}

/** The topic without its Markdown body, as kept in the index file (the body is re-read from the page when asked for). */
export function toIndexEntry(topic: HelpTopic): HelpTopicIndexEntry {
  const { markdown: _markdown, ...entry } = topic;
  return entry;
}

/** Unescapes a quoted JavaScript string literal (quotes included in `literal`): \n, \t, \xNN, \uNNNN and the rest. */
function decodeJsStringLiteral(literal: string): string | undefined {
  if (literal.length < 2) return undefined;
  let output = "";
  for (let index = 1; index < literal.length - 1; index++) {
    const character = literal[index];
    if (character !== "\\") {
      output += character;
      continue;
    }
    const next = literal[++index];
    if (next === undefined) break;
    if (next === "r") output += "\r";
    else if (next === "n") output += "\n";
    else if (next === "t") output += "\t";
    else if (next === "b") output += "\b";
    else if (next === "f") output += "\f";
    else if (next === "v") output += "\v";
    else if (next === "0") output += "\0";
    else if (next === "x") {
      const hex = literal.slice(index + 1, index + 3);
      if (/^[\da-f]{2}$/i.test(hex)) {
        output += String.fromCharCode(Number.parseInt(hex, 16));
        index += 2;
      } else output += next;
    } else if (next === "u") {
      const hex = literal.slice(index + 1, index + 5);
      if (/^[\da-f]{4}$/i.test(hex)) {
        output += String.fromCharCode(Number.parseInt(hex, 16));
        index += 4;
      } else output += next;
    } else output += next;
  }
  return output;
}

/**
 * The topic's local images (no web or data: URLs, no decorative icons, nothing outside the help root, only files
 * that exist), each with a `civil3d://help/images/...` URI that civil3d_help serves, its size and, for PNG and GIF,
 * its dimensions. A caption is taken from a following "Figure ..." paragraph, else the alt text.
 */
function extractImages(
  rootElement: Element,
  helpRoot: string,
  sourcePath: string,
  version: string,
): HelpImageRef[] {
  const images = new Map<string, HelpImageRef>();
  for (const element of findAll(rootElement, "img[src]")) {
    const source = element.attribs.src;
    if (!source || /^(?:https?:|data:)/i.test(source)) continue;
    if (hasClass(element, "adsk-glyph-arrow") || closest(element, (node) => hasClass(node, "uifinderbtn"))) continue;
    const assetPath = path.resolve(path.dirname(sourcePath), source);
    const fileName = path.basename(assetPath).toLowerCase();
    if (DECORATIVE_IMAGE_NAMES.has(fileName)) continue;

    let safeAssetPath: string;
    try {
      safeAssetPath = assertPathInsideHelpRoot(helpRoot, assetPath);
    } catch {
      continue;
    }
    if (!fs.existsSync(safeAssetPath) || !fs.statSync(safeAssetPath).isFile()) continue;

    const relativePath = path.relative(helpRoot, safeAssetPath).replace(/\\/g, "/");
    const id = stableHash(relativePath.toLowerCase(), 16);
    if (images.has(id)) continue;
    const size = fs.statSync(safeAssetPath).size;
    const dimensions = readImageDimensions(safeAssetPath);
    const alt = cleanText(element.attribs.alt || element.attribs.title || "");
    const block = closest(element, (node) => ["p", "div", "td"].includes(node.name));
    const following = block && nextElementSibling(block);
    const nearbyCaption = following && ["p", "div"].includes(following.name) ? textOf(following) : "";
    const caption = /^(?:figure|image|illustration)\b/i.test(nearbyCaption)
      ? nearbyCaption.slice(0, 240)
      : alt;
    images.set(id, {
      id,
      uri: `civil3d://help/images/${encodeURIComponent(version)}/${id}`,
      path: safeAssetPath,
      alt,
      caption,
      mimeType: mimeTypeFor(safeAssetPath),
      width: dimensions?.width,
      height: dimensions?.height,
      size,
    });
  }
  return [...images.values()];
}

/**
 * A simple Markdown version of the topic body: headings, paragraphs, numbered and bulleted lists, tables as pipe rows
 * (no header separator) and images as links to their help-image URIs. Anything else is walked for its children.
 */
function renderMarkdown(
  rootElement: Element,
  images: HelpImageRef[],
  sourcePath: string,
): string {
  const imageByPath = new Map(images.map((image) => [path.normalize(image.path), image]));
  const lines: string[] = [];
  for (const node of getChildren(rootElement)) renderNode(node, lines, imageByPath, sourcePath);
  return lines.join("\n").replace(/\n{3,}/g, "\n\n").trim();
}

/** Appends one element's Markdown lines to `lines` (recursing into elements it doesn't render itself). */
function renderNode(
  node: AnyNode,
  lines: string[],
  imageByPath: Map<string, HelpImageRef>,
  sourcePath: string,
): void {
  if (!isTag(node)) return;
  const tag = node.name.toLowerCase();
  const renderImages = (within: Element) => {
    for (const image of findAll(within, "img[src]")) renderImage(image, lines, imageByPath, sourcePath);
  };

  if (/^h[1-6]$/.test(tag)) {
    const text = textOf(node);
    if (text) lines.push(`${"#".repeat(Math.min(Number(tag.slice(1)), 6))} ${text}`, "");
    return;
  }
  if (tag === "p") {
    const text = textOf(node);
    if (text) lines.push(text, "");
    renderImages(node);
    return;
  }
  if (tag === "ol" || tag === "ul") {
    const items = getChildren(node).filter(isTag).filter((child) => child.name === "li");
    items.forEach((item, index) => {
      const text = textOf(item);
      if (text) lines.push(`${tag === "ol" ? `${index + 1}.` : "-"} ${text}`);
      renderImages(item);
    });
    lines.push("");
    return;
  }
  if (tag === "table") {
    const rows = findAll(node, "tr").map((row) =>
      findAll(row, "th, td").map((cell) => textOf(cell))
    ).filter((row) => row.some(Boolean));
    for (const row of rows) lines.push(`| ${row.join(" | ")} |`);
    if (rows.length > 0) lines.push("");
    renderImages(node);
    return;
  }
  if (tag === "img") {
    renderImage(node, lines, imageByPath, sourcePath);
    return;
  }
  if (tag === "br") {
    lines.push("");
    return;
  }
  for (const child of getChildren(node)) renderNode(child, lines, imageByPath, sourcePath);
}

/** A Markdown image link for an <img> that extractImages accepted; other images are left out. */
function renderImage(
  image: Element,
  lines: string[],
  imageByPath: Map<string, HelpImageRef>,
  sourcePath: string,
): void {
  const source = image.attribs.src;
  if (!source) return;
  const resolved = path.normalize(path.resolve(path.dirname(sourcePath), source));
  const accepted = imageByPath.get(resolved);
  if (!accepted) return;
  lines.push(`![${accepted.caption || accepted.alt || "Civil 3D help image"}](${accepted.uri})`, "");
}

/** Width and height from a PNG or GIF header (first 32 bytes only); undefined for other formats. */
function readImageDimensions(filePath: string): { width: number; height: number } | undefined {
  const buffer = Buffer.alloc(32);
  const descriptor = fs.openSync(filePath, "r");
  try {
    const bytesRead = fs.readSync(descriptor, buffer, 0, buffer.length, 0);
    if (bytesRead >= 24 && buffer.toString("ascii", 1, 4) === "PNG") {
      return { width: buffer.readUInt32BE(16), height: buffer.readUInt32BE(20) };
    }
    if (bytesRead >= 10 && ["GIF87a", "GIF89a"].includes(buffer.toString("ascii", 0, 6))) {
      return { width: buffer.readUInt16LE(6), height: buffer.readUInt16LE(8) };
    }
  } finally {
    fs.closeSync(descriptor);
  }
  return undefined;
}

/** The image MIME type from the file extension (application/octet-stream when unknown). */
function mimeTypeFor(filePath: string): string {
  const extension = path.extname(filePath).toLowerCase();
  if (extension === ".png") return "image/png";
  if (extension === ".gif") return "image/gif";
  if (extension === ".jpg" || extension === ".jpeg") return "image/jpeg";
  if (extension === ".svg") return "image/svg+xml";
  return "application/octet-stream";
}

/** The content of <meta name="..."> with whitespace collapsed, or undefined when missing or empty. */
function meta(page: Document, name: string): string | undefined {
  const value = findFirst(page, `meta[name="${name}"]`)?.attribs.content;
  const cleaned = cleanText(value ?? "");
  return cleaned || undefined;
}

/** Autodesk's topic GUID from the page's file name (GUID-....htm), upper case. */
function guidFromPath(filePath: string): string | undefined {
  return path.basename(filePath).match(/(GUID-[A-F0-9-]+)/i)?.[1]?.toUpperCase();
}

/** The release year written in the page ("Civil 3D 2027", or a release meta tag), when there is one. */
function detectVersion(html: string): string | undefined {
  return html.match(/Civil 3D\s+(\d{4})/i)?.[1]
    ?? html.match(/name=["']release["'][^>]+content=["'](\d{4})/i)?.[1];
}

/**
 * The Civil 3D feature a topic is mostly about: the area whose terms occur most often in its title, headings and
 * body ("General" when none do; ties go to the area listed first). Terms count as whole words (see occurrences), so
 * "tin" in "existing" doesn't pull a topic toward Surfaces. Exported for the tests.
 */
export function inferFeatureArea(text: string): string {
  const lower = text.toLowerCase();
  const areas: Array<[string, string[]]> = [
    ["Grading", ["grading", "grading object", "grading criteria"]],
    ["Feature Lines", ["feature line", "elevation editor"]],
    ["Surfaces", ["surface", "tin", "contour", "breakline"]],
    ["Corridors", ["corridor", "baseline", "region", "target"]],
    ["Alignments", ["alignment", "station", "offset"]],
    ["Profiles", ["profile", "vertical curve", "pvi"]],
    ["Pipe Networks", ["pipe network", "structure"]],
    ["Pressure Networks", ["pressure network"]],
    ["Parcels", ["parcel"]],
    ["Survey", ["survey"]],
    ["Data Shortcuts", ["data shortcut"]],
    ["Plan Production", ["plan production", "view frame", "sheet"]],
    ["Labels", ["label", "annotation"]],
  ];
  let best = { name: "General", count: 0 };
  for (const [name, terms] of areas) {
    const count = terms.reduce((sum, term) => sum + occurrences(lower, term), 0);
    if (count > best.count) best = { name, count };
  }
  return best.name;
}

/** The kind of page, from its `topic-type` meta, its title ("To create ..." is a procedure) and its opening text. */
function inferTopicType(raw: string, title: string, body: string): HelpTopicType {
  const text = `${raw} ${title} ${body.slice(0, 600)}`.toLowerCase();
  if (text.includes("troubleshoot") || /^why\b/i.test(title)) return "Troubleshooting";
  if (text.includes("dialog")) return "Dialog Reference";
  if (text.includes("command reference")) return "Command Reference";
  if (text.includes("tutorial")) return "Tutorial";
  if (raw.toLowerCase().includes("task") || /^to\s/i.test(title)) return "Procedure";
  if (raw.toLowerCase().includes("reference")) return "Reference";
  return "Concept";
}

/** Search tags such as `feature:surfaces`, `doc:procedure`, `object:feature_line`, `task:create`, sorted. */
function inferTags(text: string, featureArea: string, topicType: HelpTopicType): string[] {
  const lower = text.toLowerCase();
  const tags = new Set<string>([
    `feature:${slug(featureArea)}`,
    `doc:${slug(topicType)}`,
    "audience:civil_engineer",
  ]);
  const objects: Array<[string, string[]]> = [
    ["surface", ["surface"]],
    ["grading_object", ["grading object", "grading group"]],
    ["feature_line", ["feature line"]],
    ["alignment", ["alignment"]],
    ["profile", ["profile"]],
    ["corridor", ["corridor"]],
    ["pipe_network", ["pipe network"]],
    ["data_shortcut", ["data shortcut"]],
  ];
  for (const [name, terms] of objects) {
    if (terms.some((term) => lower.includes(term))) tags.add(`object:${name}`);
  }
  if (/\b(create|add|build|new)\b/.test(lower)) tags.add("task:create");
  if (/\b(edit|modify|change)\b/.test(lower)) tags.add("task:edit");
  if (/\b(troubleshoot|fix|not updating|wrong|missing)\b/.test(lower)) tags.add("task:troubleshoot");
  return [...tags].sort();
}

/** The GUIDs of the help topics this page links to (at most 80), for "related topics". */
function extractRelatedTopicIds(page: Document): string[] {
  const ids = new Set<string>();
  for (const link of findAll(page, "a[href]")) {
    const guid = (link.attribs.href ?? "").match(/GUID-[A-F0-9-]+/i)?.[0];
    if (guid) ids.add(guid.toUpperCase());
  }
  return [...ids].slice(0, 80);
}

/** The first sentence of 30-280 characters, else the first 240 characters (the summary when there is no description). */
function firstSentence(text: string): string | undefined {
  return cleanText(text.match(/^(.{30,280}?[.!?])(?:\s|$)/)?.[1] ?? text.slice(0, 240)) || undefined;
}

/** The first `length` hex characters of the SHA-1 of `value`: short ids that stay the same across rebuilds. */
function stableHash(value: string, length: number): string {
  return crypto.createHash("sha1").update(value).digest("hex").slice(0, length);
}

/** "Pipe Networks" -> "pipe_networks", for tag values. */
function slug(value: string): string {
  return value.toLowerCase().replace(/[^a-z0-9]+/g, "_").replace(/^_+|_+$/g, "");
}

/**
 * How often `term` occurs in `text` as whole words, plurals included ("surface" counts "surfaces" but not
 * "subsurface"; "tin" doesn't count "existing" or "setting"; "station" doesn't count "workstation").
 */
function occurrences(text: string, term: string): number {
  const escaped = term.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  return text.match(new RegExp(`\\b${escaped}(?:s|es)?\\b`, "g"))?.length ?? 0;
}

/** Collapses every run of whitespace (newlines included) to one space and trims. */
export function cleanText(value: string): string {
  return value.replace(/\s+/g, " ").trim();
}
