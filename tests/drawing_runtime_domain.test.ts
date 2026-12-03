// Guards the response schemas of src/tools/domains/drawingRuntimeDomain.ts against what a real drawing can return
// (no project, unnamed selected objects). Pure schema test: no Civil 3D.

import { describe, expect, it } from "vitest";
import { DRAWING_RUNTIME_DOMAIN_DEFINITION } from "../src/tools/domains/drawingRuntimeDomain.js";

describe("drawing runtime response contracts", () => {
  it("accepts a standalone drawing with no Civil 3D project", () => {
    const responseSchema = DRAWING_RUNTIME_DOMAIN_DEFINITION.actions.info.responseSchema;

    expect(responseSchema.safeParse({
      drawingName: "Drawing1.dwg",
      projectName: null,
      units: "feet",
    }).success).toBe(true);
  });

  it("accepts selected objects that have no name or description", () => {
    const responseSchema = DRAWING_RUNTIME_DOMAIN_DEFINITION.actions.selected_objects_info.responseSchema;

    expect(responseSchema.safeParse({
      objects: [
        { handle: "51ED3", objectType: "MLeader", name: null, description: null, layer: "0" },
        { handle: "4AEBB", objectType: "StationOffsetLabel", name: null, description: null, layer: null },
        { handle: "1F2", objectType: "Alignment", name: "Centerline", description: "" },
      ],
      total: 3,
      returned: 3,
      truncated: false,
    }).success).toBe(true);
  });

  it("says how many are selected when the list is cut (500 selected no longer read as 100)", () => {
    const responseSchema = DRAWING_RUNTIME_DOMAIN_DEFINITION.actions.selected_objects_info.responseSchema;
    const parsed = responseSchema.parse({ objects: [{ handle: "1", objectType: "Line", layer: "0" }], total: 500, returned: 1, truncated: true });
    expect(parsed).toMatchObject({ total: 500, truncated: true });
    expect(responseSchema.safeParse([{ handle: "1", objectType: "Line" }]).success).toBe(false);
  });
});
