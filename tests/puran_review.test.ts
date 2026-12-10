// Guards the fix from the review of puran-water/autocad-mcp (MIT; ideas taken, nothing copied): a workflow that makes
// several changes in one call reports a refused later step as failed (finished steps stay), never not_started
// ("nothing ran"). Found in review: project_startup made the template drawing, then its save was refused
// (CIVIL3D.CONFLICT) and the AI was told nothing ran, inviting a resend that would make a second drawing.

import { describe, expect, it } from "vitest";
import { markStepsMayHaveRun, outcomeOf, outcomeOfExecuteError } from "../src/utils/callOutcome.js";
import { WORKFLOW_DOMAIN_DEFINITION } from "../src/tools/domains/workflowDomain.js";

const coded = (code: string) => Object.assign(new Error("refused"), { code });

describe("markStepsMayHaveRun", () => {
  it("makes a coded answer from Civil 3D failed once something was sent, even a code that alone means nothing ran", () => {
    const error = markStepsMayHaveRun(coded("CIVIL3D.CONFLICT"), true);
    expect(outcomeOf(error)).toBe("failed");
    expect(outcomeOfExecuteError(error)).toBe("failed");
  });

  it("leaves errors from before sending, uncoded transport errors, cancellations and marked errors alone", () => {
    expect(outcomeOf(markStepsMayHaveRun(coded("CIVIL3D.CONFLICT"), false))).toBeUndefined();
    expect(outcomeOf(markStepsMayHaveRun(new Error("socket closed"), true))).toBeUndefined();
    expect(outcomeOf(markStepsMayHaveRun(coded("CIVIL3D.CANCELLED"), true))).toBeUndefined();
    const unknown = Object.assign(coded("CIVIL3D.TIMEOUT"), { outcome: "unknown" });
    expect(outcomeOf(markStepsMayHaveRun(unknown, true))).toBe("unknown");
  });
});

describe("workflows with several changes", () => {
  it("pass their errors through markStepsMayHaveRun", async () => {
    for (const name of ["project_startup", "project_reference_setup", "feature_line_to_grading", "survey_import_adjust_figures"]) {
      const action = WORKFLOW_DOMAIN_DEFINITION.actions[name];
      expect(action, name).toBeDefined();
      expect(action.execute.toString(), name).toContain("markStepsMayHaveRun");
    }
    // A read-only workflow is left as it was.
    expect(WORKFLOW_DOMAIN_DEFINITION.actions.drawing_readiness_audit.execute.toString()).not.toContain("markStepsMayHaveRun");
  });
});
