import {
  createInspectionClient,
  type Optional,
  startScenePath,
} from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

/** What the page's Apps report: the Play App's after its Steps, the Edit App's log. */
export interface ProjectRun {
  readonly worldHash: string;
  /** The drifter's x after the Steps. */
  readonly x: number;
  /** The Edit App's log records at `warn` and above. */
  readonly warnings: readonly string[];
}

// What an Editor page does on load, then a Play App on the start Scene, stepped a few times.
try {
  const startScene = startScenePath(await openProject());
  const host = createInspectionClient(connect());
  await host.call("host.create_app", { appId: "edit", mode: "edit", scene: startScene });
  await host.call("host.create_app", {
    appId: "play",
    mode: "play",
    scene: startScene,
    paused: true,
  });
  const play = createInspectionClient(connect("play"));
  const { worldHash = "" } = await play.call("app.step", { frames: 30, hash: true });
  const { entities } = await play.call("world.query", {
    with: ["icicle.SceneId", "icicle.Transform"],
  });
  const drifter = entities.find((e) => e.sceneId === "drifter")?.components["icicle.Transform"];
  const { records } = await createInspectionClient(connect("edit")).call("log.read", {
    level: "warn",
  });
  const run: ProjectRun = {
    worldHash,
    x: (drifter as Optional<{ translation: number[] }>)?.translation[0] ?? Number.NaN,
    warnings: records.map((r) => r.msg),
  };
  Object.assign(globalThis, { projectRun: run });
} catch (e) {
  Object.assign(globalThis, { projectRun: { error: String(e) } });
}
