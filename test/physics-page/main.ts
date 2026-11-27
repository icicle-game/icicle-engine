import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, mount } from "@icicle-engine/host-browser";

/** What one paused run of a Game reports after its frames. */
export interface PhysicsRun {
  readonly worldHash: string;
  readonly executor: string;
  readonly build: string;
  readonly activeBodies: number;
  /** Jolt worker threads running, each with the contact collector it imported. */
  readonly workerThreads: number;
  readonly entities: readonly { entity: number; sceneId?: string; translation: number[] }[];
  /** A raycast straight down the y axis from y = 10. */
  readonly ray: {
    readonly hits: readonly { readonly entity: number; readonly distance: number }[];
  };
}

/** Two runs of each Game, on Task Pools of one and two Workers when the App has one. */
export interface PhysicsPageRuns {
  readonly fall: readonly PhysicsRun[];
  readonly stack: readonly PhysicsRun[];
}

async function run(game: URL, appId: string, workers: number): Promise<PhysicsRun> {
  const app = await mount(game, { appId, inspect: true, paused: true, workers });
  const client = createInspectionClient(connect(appId));
  const { worldHash = "" } = await client.call("app.step", { frames: 180, hash: true });
  const { executor } = await client.call("registry.report");
  type Stats = Pick<PhysicsRun, "build" | "activeBodies" | "workerThreads">;
  let stats = (await client.call("physics.stats")) as Stats;
  // Jolt worker threads start on their own time; give a slow machine 10 s for the first one.
  for (
    let tries = 0;
    stats.build === "multithread" && !stats.workerThreads && tries < 200;
    tries++
  ) {
    await new Promise((resolve) => setTimeout(resolve, 50));
    stats = (await client.call("physics.stats")) as Stats;
  }
  const { entities } = await client.call("world.query", {
    with: ["icicle.SceneId", "icicle.Transform"],
  });
  const ray = (await client.call("physics.raycast", {
    origin: [0, 10, 0],
    direction: [0, -1, 0],
    maxDistance: 20,
  })) as PhysicsRun["ray"];
  app.dispose();
  return {
    worldHash,
    executor: executor.kind,
    build: stats.build,
    activeBodies: stats.activeBodies,
    workerThreads: stats.workerThreads,
    entities: entities.map(({ entity, sceneId, components }) => ({
      entity,
      ...(sceneId !== undefined && { sceneId }),
      translation: (components["icicle.Transform"] as { translation: number[] }).translation,
    })),
    ray,
  };
}

// Literal URLs, so a production build makes each Game a chunk of its own.
const fall = new URL("./game-fall.ts", import.meta.url);
const stack = new URL("./game-stack.ts", import.meta.url);
try {
  const runs: PhysicsPageRuns = {
    fall: [await run(fall, "fall-1", 1), await run(fall, "fall-2", 2)],
    stack: [await run(stack, "stack-1", 1), await run(stack, "stack-2", 2)],
  };
  Object.assign(globalThis, { physicsRuns: runs });
} catch (e) {
  Object.assign(globalThis, { physicsRuns: { error: String(e) } });
}
