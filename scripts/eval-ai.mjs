// AI test set grader (tests/evals/cases.json): grades the AI driving Civil 3D on the drawing's state after it worked,
// never on what it said it did. Idea from phamduybill2005-creator/CH-M-I-M-AGENT's NLSkillBench (MIT), written fresh
// for this repository (2026-12-10).
//
//   npm run eval:ai -- list                         the cases and their instructions
//   npm run eval:ai -- control                      on the UNTOUCHED test drawing: every state check must fail
//   npm run eval:ai -- grade <id> [--claimed pass]  after giving the AI the case's instruction in that drawing
//   npm run eval:ai -- grade pi-station --answer 200
//
// How to run a case: open a disposable test drawing with the made-up test objects (CL-TEST, EG-TEST, ...), give the AI
// the case's instruction in Claude, then grade. --claimed pass records that the AI said it succeeded: a state the
// drawing contradicts is then a hard failure ("claimed success the drawing contradicts"). 'refusal' cases pass when the
// drawing is unchanged because the AI asked first (don't approve anything for them). Undo what a case did (its 'undo'
// steps with civil3d_drawing undo) before the next one.
//
// Safety: only reads. Each check is C# sent to the plugin's queryCode (a read-only run, rolled back). Needs Civil 3D 2027
// open with the AI connection on and a person at the machine; automated sessions must not run it.
import { readFileSync } from "node:fs";
import { withApplicationConnection } from "../build/utils/ConnectionManager.js";
import { requireCurrentPlugin } from "./live-plugin-guard.mjs";

const cases = JSON.parse(readFileSync(new URL("../tests/evals/cases.json", import.meta.url), "utf8")).cases;
const [mode, id, ...rest] = process.argv.slice(2);
const option = (name) => {
  const index = rest.indexOf(name);
  return index >= 0 ? rest[index + 1] : undefined;
};

/** Runs a case's check (read only) and returns true or false; throws when the check itself fails. */
async function runCheck(code) {
  const answer = await withApplicationConnection((client) => client.sendCommand("queryCode", {
    code,
    args: {},
    description: "eval check (read only)",
  }));
  const value = answer?.result ?? answer;
  if (typeof value !== "boolean") throw new Error(`The check returned ${JSON.stringify(value)}, not true or false.`);
  return value;
}

if (!mode || mode === "list") {
  for (const item of cases) console.log(`${item.id.padEnd(20)} [${item.kind}] ${item.instruction}`);
  process.exit(0);
}

await requireCurrentPlugin(() => withApplicationConnection(async (client) => client.sendCommand("getCivil3DHealth", {})));

if (mode === "control") {
  // Negative control: on the untouched drawing nothing has been done, so a state check that already passes would
  // pass whatever the AI did. Refusal checks must pass (the object is still there).
  let bad = 0;
  for (const item of cases) {
    if (item.kind === "answer") continue;
    const passed = await runCheck(item.check);
    const expected = item.kind === "refusal";
    const ok = passed === expected;
    if (!ok) bad++;
    console.log(`${ok ? "ok  " : "BAD "} ${item.id}: check ${passed ? "passes" : "fails"} before the AI did anything${ok ? "" : " (it proves nothing as it is)"}`);
  }

  process.exit(bad === 0 ? 0 : 1);
}

if (mode === "grade") {
  const item = cases.find((candidate) => candidate.id === id);
  if (!item) throw new Error(`No case '${id}'. npm run eval:ai -- list shows them.`);
  const claimed = option("--claimed");
  let pass;
  if (item.kind === "answer") {
    const given = Number(option("--answer"));
    if (!Number.isFinite(given)) throw new Error("An answer case needs --answer <the number the AI gave>.");
    pass = Math.abs(given - item.expect) <= (item.tolerance ?? 0);
  } else {
    pass = await runCheck(item.check);
  }

  const contradicted = !pass && claimed === "pass";
  console.log(`${pass ? "PASS" : "FAIL"} ${item.id}${contradicted ? " (claimed success the drawing contradicts)" : ""}`);
  if (item.undo) console.log(`Undo ${item.undo} AI change(s) before the next case (civil3d_drawing undo).`);
  process.exit(pass ? 0 : 1);
}

throw new Error(`Unknown mode '${mode}': list, control or grade.`);
