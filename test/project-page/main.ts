import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

/** What the page's Edit App reports after its Steps. */
export interface ProjectRun {
  readonly worldHash: string;
  /** The drifter's x after the Steps. */
  readonly x: number;
  /** The App's log records at `warn` and above. */
  readonly warnings: readonly string[];
}

// What an Editor page does on load, then a few Steps of its paused Edit App.
try {
  const { startScene } = await openProject();
  await createInspectionClient(connect()).call("host.create_app", {
    appId: "edit",
    mode: "edit",
    scene: startScene,
    paused: true,
  });
  const edit = createInspectionClient(connect("edit"));
  const { worldHash = "" } = await edit.call("app.step", { frames: 30, hash: true });
  const { entities } = await edit.call("world.query", {
    with: ["icicle.SceneId", "icicle.Transform"],
  });
  const drifter = entities.find((e) => e.sceneId === "drifter")?.components["icicle.Transform"];
  const { records } = await edit.call("log.read", { level: "warn" });
  const run: ProjectRun = {
    worldHash,
    x: (drifter as { translation: number[] } | undefined)?.translation[0] ?? Number.NaN,
    warnings: records.map((r) => r.msg),
  };
  Object.assign(globalThis, { projectRun: run });
} catch (e) {
  Object.assign(globalThis, { projectRun: { error: String(e) } });
}
