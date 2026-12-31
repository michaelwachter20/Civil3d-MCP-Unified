/**
 * Civil 3D's event window (Panorama) must not pop up over the user's work during an AI change, and what it would have
 * said must reach the AI (EventWindow.cs, PluginRuntime.WithCivilWarnings, keepVerification). The window itself can only
 * be tried in Civil 3D; these keep the wiring in place.
 */
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { keepVerification } from "../src/tools/domainRuntime.js";

const plugin = (file: string) => readFileSync(new URL(`../Civil3D-MCP-Plugin/${file}`, import.meta.url), "utf8").replace(/\r\n/g, "\n");

describe("Civil 3D's event window during an AI change", () => {
  it("is watched from before every AI run until after it, when Civil 3D has added its rows", () => {
    const execution = plugin("CivilExecution.cs");
    expect(execution).toContain("if (PluginRuntime.InAiRequest && _mainThreadContext != null) events = EventWindow.Start(document);");
    expect(execution).toMatch(/return await completion\.Task;\s*\}\s*finally\s*\{\s*if \(events != null\) await FinishEventsAsync\(events, drawing\);/);
    expect(execution).toMatch(/while \(await OnMainThreadAsync\(events\.RowsStillComing, patience\)\)[\s\S]*events\.End\(/);
  });

  it("closes only a window the run opened for a new event", () => {
    expect(plugin("EventWindow.cs")).toContain("if (logged && !_wasOpen && window != IntPtr.Zero && IsWindowVisible(window) && !IsDocked(window))");
  });

  it("reads the event page's own list, also when the user has the window docked", () => {
    const window = plugin("EventWindow.cs");
    expect(window).toContain("ChildOf(App.MainWindow.Handle, DockedClass, Title)");
    expect(window).toContain("ChildOf(ChildOf(window, DialogClass, EventsPage), ListClass, null)");
  });

  it("names what was logged in the message of a call that failed", () => {
    const runtime = plugin("PluginRuntime.cs");
    for (const message of ["WithCivilWarnings(ex.Message)", "WithCivilWarnings($\"Civil 3D refused this", "WithCivilWarnings($\"The Civil 3D plugin encountered"]) {
      expect(runtime).toContain(message);
    }
  });

  it("reports what a background job logged on the job, whose request has answered long before", () => {
    const runtime = plugin("PluginRuntime.cs");
    const job = runtime.slice(runtime.indexOf("Task<T> RunWithRequestContextAsync<T>("));
    expect(job.indexOf("CurrentCivilWarnings.Value = new CivilWarnings();")).toBeLessThan(job.indexOf("return await action();"));
    expect(job).toContain("WithCivilWarnings(exception.Message)");
    for (const file of ["JobCommands.cs", "CorridorCommands.cs"]) {
      expect(plugin(file)).toContain("JobRegistry.Complete(job.JobId, PluginRuntime.WithCivilWarnings(result)");
    }
  });

  it("says so when another drawing came in front, and doesn't close that one's window", () => {
    const end = plugin("EventWindow.cs").split("public List<CivilEvent> End(")[1].split("public void Dispose()")[0];
    expect(end).toMatch(/if \(!read\)\s*\{\s*if \(_openedByRun\.Contains\(window\)\)\s*events\.Add\([^;]*;\s*return events;\s*\}/);
    expect(end.indexOf("return events;")).toBeLessThan(end.indexOf("CloseMessage"));
  });

  it("leaves the drawing's own Show Event Viewer setting alone", () => {
    expect(plugin("EventWindow.cs")).not.toContain("ShowEventViewer");
  });

  it("puts what was logged on the answer, also past a strict response schema", () => {
    expect(plugin("PluginRuntime.cs")).toMatch(/result = WithCivilWarnings\(result\);[\s\S]{0,600}SerializeResult\(id, result\)/);
    const civil3dWarnings = { events: [{ type: "Warning", text: "Too tall" }], more: null, note: "..." };
    expect(keepVerification({ added: true, extra: 1, civil3dWarnings }, { added: true })).toEqual({ added: true, civil3dWarnings });
  });
});