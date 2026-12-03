// Review fixes in the knowledge code (repo rules 1 and 2): practice topics go through the job-data check, a job name
// is found however its words are joined, an unsaved drawing never matches a job, a stray .json in projects\ is left
// alone, link wants a full path to a folder that exists, an archive member is found by its full path, a search row
// without its text is skipped, a lock is released only while it is still ours, and an absurd .xlsx cell reference
// is skipped. Works on copies of tests/fixtures (Project Analyzer's made-up job) in temp folders; names are made up.

import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { DatabaseSync as Database } from "node:sqlite";
import { deflateRawSync } from "node:zlib";
import { addPractice, updatePractice } from "../src/tools/practices.js";
import { jobDataProblems } from "../src/tools/generalKnowledge.js";
import { invalidateJobIndex, jobForPath, jobIndex, searchText } from "../src/tools/projectDb.js";
import {
  linkProjectFolder, projectFileDetails, setActiveDrawingResolverForTesting,
} from "../src/tools/projectNotes.js";
import { withFileLock } from "../src/utils/atomicFiles.js";
import { extractText } from "../src/tools/userKnowledge.js";

const FIXTURES = join(import.meta.dirname, "fixtures");
const ELM = "Elm Street Drainage";

let root: string;
const previous = process.env.PROJECT_KNOWLEDGE_DIR;
const projects = () => join(root, "projects");
const elmDb = () => join(projects(), "elm-street-drainage.db");

/** Runs SQL on the fixture copy, then forgets the cached job list. */
function sql(run: (db: Database) => void) {
  const db = new Database(elmDb());
  try { run(db); } finally { db.close(); }
  invalidateJobIndex();
}

beforeEach(() => {
  root = mkdtempSync(join(tmpdir(), "civil3d-review-core-"));
  process.env.PROJECT_KNOWLEDGE_DIR = root;
  mkdirSync(projects(), { recursive: true });
  copyFileSync(join(FIXTURES, "fixture.db"), elmDb());
  copyFileSync(join(FIXTURES, "fixture-practices.json"), join(root, "practices.json"));
  setActiveDrawingResolverForTesting(async () => undefined);
  invalidateJobIndex();
});

afterEach(() => {
  setActiveDrawingResolverForTesting(undefined);
  invalidateJobIndex();
  if (previous === undefined) delete process.env.PROJECT_KNOWLEDGE_DIR; else process.env.PROJECT_KNOWLEDGE_DIR = previous;
  rmSync(root, { recursive: true, force: true });
});

describe("practice topics", () => {
  it("refuses a topic that names a job, a path or a file, on add and on update", async () => {
    await expect(addPractice("Minimum cover over storm pipe is 2 ft.", ["storm", ELM])).rejects.toThrow(/topic/);
    await expect(addPractice("Minimum cover over storm pipe is 2 ft.", ["C:\\Jobs\\Elm Street"])).rejects.toThrow(/topic/);
    await expect(addPractice("Minimum cover over storm pipe is 2 ft.", ["C-104.dwg"])).rejects.toThrow(/topic/);
    await expect(updatePractice("practice-1", "Storm pipe minimum slope is 0.5%.", ["elm_street_drainage"])).rejects.toThrow(/topic/);
    expect(JSON.parse(readFileSync(join(root, "practices.json"), "utf8")).practices).toHaveLength(2);
    expect((await addPractice("Minimum cover over storm pipe is 2 ft.", ["storm", "cover"])).action).toBe("added");
  });
});

describe("job names in general know-how", () => {
  it("finds a job name written with underscores, hyphens or no spaces, in any case", () => {
    const names = [ELM];
    for (const text of ["Saved Elm_Street_Drainage notes", "see ElmStreetDrainage", "elm-street-drainage layers", "ELM STREET DRAINAGE"]) {
      expect(jobDataProblems(text, names), text).toContain(`the name of the job '${ELM}'`);
    }
    for (const text of ["Elm Streetcar", "Elm Street Drainages", "elm street"]) {
      expect(jobDataProblems(text, names), text).toEqual([]);
    }
  });
});

describe("finding the job of a drawing", () => {
  it("never matches an unsaved drawing's bare name against the working folder", () => {
    sql((db) => db.prepare("UPDATE meta SET value = ? WHERE key = 'source_root'").run(process.cwd()));
    expect(jobForPath(join(process.cwd(), "plan.dwg"))?.job.name).toBe(ELM);
    expect(jobForPath("Drawing1.dwg")).toBeUndefined();
    expect(jobForPath(".\\Drawing1.dwg")).toBeUndefined();
    expect(jobForPath("\\Drawing1.dwg")).toBeUndefined();
  });
});

describe("files in the projects folder", () => {
  it("leaves a .json that isn't an old notes file alone, and still imports one that is", () => {
    writeFileSync(join(projects(), "viewer-settings.json"), JSON.stringify({ theme: "dark" }));
    writeFileSync(join(projects(), "broken.json"), "{ not json");
    writeFileSync(join(projects(), "old-job.json"), JSON.stringify({ name: "Old Job", folders: [], notes: [{ id: "n1", note: "Use the county detail sheet." }] }));
    const listed = jobIndex(true);
    expect(existsSync(join(projects(), "viewer-settings.db"))).toBe(false);
    expect(existsSync(join(projects(), "broken.db"))).toBe(false);
    expect(existsSync(join(projects(), "viewer-settings.json"))).toBe(true);
    expect(listed.errors).toEqual([]);
    expect(listed.jobs.map((job) => job.name).sort()).toEqual([ELM, "Old Job"]);
    expect(existsSync(join(projects(), "old-job.json.imported"))).toBe(true);
  });
});

describe("linking a folder", () => {
  it("refuses a relative or missing folder and writes nothing", async () => {
    await expect(linkProjectFolder("Site B", "jobs\\site-b")).rejects.toThrow(/not a full path/);
    await expect(linkProjectFolder("Site B", join(root, "jobs", "missing"))).rejects.toThrow(/doesn't exist/);
    expect(existsSync(join(projects(), "site-b.db"))).toBe(false);
    mkdirSync(join(root, "jobs", "site-b"), { recursive: true });
    expect((await linkProjectFolder("Site B", join(root, "jobs", "site-b"))).action).toBe("created");
  });
});

describe("files inside an archive", () => {
  it("finds a member by its full path on this computer", async () => {
    const job = join(root, "Job");
    mkdirSync(job, { recursive: true });
    sql((db) => {
      db.prepare("UPDATE meta SET value = ? WHERE key = 'source_root'").run(job);
      const insert = db.prepare("INSERT INTO files(id, root_id, parent_id, depth, path, name, ext, kind, status) VALUES (?, ?, NULL, 0, ?, 'detail.txt', '.txt', 'text', 'done')");
      insert.run("7777777777777771", "7777777777777771", "Archive\\bundle.zip::inner/detail.txt");
      insert.run("7777777777777772", "7777777777777772", "Archive\\bundle.zip::other/detail.txt");
    });
    const details = await projectFileDetails(`${join(job, "Archive", "bundle.zip")}::inner/detail.txt`, ELM) as { file: { path: string } };
    expect(details.file.path).toBe("Archive\\bundle.zip::inner/detail.txt");
  });
});

describe("text search", () => {
  it("skips a search row whose text part is missing instead of failing the whole search", () => {
    const db = new Database(elmDb());
    try {
      const before = searchText(db, "MH-3");
      expect(before.length).toBeGreaterThan(0);
      db.prepare("INSERT INTO text_search(rowid, body) VALUES (?, ?)").run(987654, "MH-3 orphan row");
      const after = searchText(db, "MH-3");
      expect(after.map((hit) => hit.partId).sort()).toEqual(before.map((hit) => hit.partId).sort());
    } finally {
      db.close();
    }
  });
});

describe("file locks", () => {
  it("leaves a lock alone when another process took it over during the work", async () => {
    const target = join(root, "shared.json");
    await withFileLock(target, () => {
      writeFileSync(`${target}.lock`, "12345\n");
    });
    expect(readFileSync(`${target}.lock`, "utf8")).toBe("12345\n");
  });

  it("leaves a lock alone when another call of this process took it over during the work", async () => {
    const target = join(root, "shared.json");
    await withFileLock(target, () => {
      unlinkSync(`${target}.lock`);
      writeFileSync(`${target}.lock`, `${process.pid}\n`);
    });
    expect(existsSync(`${target}.lock`)).toBe(true);
  });

  it("still removes its own lock", async () => {
    const target = join(root, "shared.json");
    await withFileLock(target, () => undefined);
    expect(existsSync(`${target}.lock`)).toBe(false);
  });
});

// ---------------------------------------------------------------- a small .xlsx, built here (stored entries)

const CRC_TABLE = Array.from({ length: 256 }, (_, n) => {
  let c = n;
  for (let k = 0; k < 8; k += 1) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
  return c >>> 0;
});
const crc32 = (data: Buffer) => {
  let c = 0xffffffff;
  for (const byte of data) c = CRC_TABLE[(c ^ byte) & 0xff] ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
};

/** A zip file with deflated entries. */
function zip(entries: Record<string, string>): Buffer {
  const locals: Buffer[] = [];
  const centrals: Buffer[] = [];
  let offset = 0;
  for (const [name, content] of Object.entries(entries)) {
    const data = Buffer.from(content, "utf8");
    const packed = deflateRawSync(data);
    const nameBytes = Buffer.from(name, "utf8");
    const local = Buffer.alloc(30);
    local.writeUInt32LE(0x04034b50, 0); local.writeUInt16LE(20, 4); local.writeUInt16LE(0x800, 6); local.writeUInt16LE(8, 8);
    local.writeUInt32LE(crc32(data), 14); local.writeUInt32LE(packed.length, 18); local.writeUInt32LE(data.length, 22); local.writeUInt16LE(nameBytes.length, 26);
    const central = Buffer.alloc(46);
    central.writeUInt32LE(0x02014b50, 0); central.writeUInt16LE(20, 4); central.writeUInt16LE(20, 6); central.writeUInt16LE(0x800, 8); central.writeUInt16LE(8, 10);
    central.writeUInt32LE(crc32(data), 16); central.writeUInt32LE(packed.length, 20); central.writeUInt32LE(data.length, 24);
    central.writeUInt16LE(nameBytes.length, 28); central.writeUInt32LE(offset, 42);
    locals.push(local, nameBytes, packed);
    centrals.push(central, nameBytes);
    offset += 30 + nameBytes.length + packed.length;
  }
  const directory = Buffer.concat(centrals);
  const end = Buffer.alloc(22);
  const count = Object.keys(entries).length;
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(count, 8); end.writeUInt16LE(count, 10);
  end.writeUInt32LE(directory.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...locals, directory, end]);
}

describe("Excel cell references", () => {
  it("skips a cell past the last Excel column instead of filling billions of empty cells", () => {
    const R = 'xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"';
    const file = join(root, "table.xlsx");
    writeFileSync(file, zip({
      "xl/workbook.xml": `<workbook ${R}><sheets><sheet name="Sizes" sheetId="1" r:id="rId1"/></sheets></workbook>`,
      "xl/_rels/workbook.xml.rels": "<Relationships><Relationship Id=\"rId1\" Type=\"worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>",
      "xl/worksheets/sheet1.xml": "<worksheet><sheetData><row r=\"1\">" +
        "<c r=\"A1\" t=\"inlineStr\"><is><t>Pipe</t></is></c><c r=\"ZZZZZZZZ1\" t=\"inlineStr\"><is><t>junk</t></is></c>" +
        "<c r=\"B1\" t=\"inlineStr\"><is><t>12 in</t></is></c></row></sheetData></worksheet>",
    }));
    const started = Date.now();
    const parts = extractText(file);
    expect(Date.now() - started).toBeLessThan(2000);
    expect(parts).toEqual([{ label: "Sizes", text: "Pipe\t12 in" }]);
  });
});
