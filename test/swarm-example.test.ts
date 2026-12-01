import {
  type App,
  createApp,
  createHostInputQueue,
  type HostInputEvent,
  importPlugin,
  query,
  read,
  ScreenMessages,
  Transform,
} from "@icicle-engine/core";
import { nodeHost } from "@icicle-engine/host-node";
import { RenderViews } from "@icicle-engine/render";
import { expect, test } from "vitest";
import swarm, { Creature, School } from "../examples/swarm/src/game.ts";

/** The swarm of `count` creatures, 20 meters high in a Window of 1280 by 720 pixels. */
async function start(count: number) {
  const input = createHostInputQueue();
  let now = 0;
  const app = createApp({
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      // Each look at the clock comes 4 ms after the one before.
      now: () => {
        now += 4;
        return now;
      },
      input,
    },
    plugins: [swarm],
  });
  await app.start();
  app.world.insertResource(RenderViews, {
    views: [
      {
        window: "main",
        viewport: [0, 0, 1280, 720],
        projection: [0.1 * (720 / 1280), 0, 0, 0, 0, 0.1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
        transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
      },
    ],
    extract() {},
    frameRendered() {},
  } as unknown as RenderViews);
  app.world.spawn([School, { count }]);
  return {
    app,
    input,
    step(n: number) {
      for (let i = 0; i < n; i++) app.step(1 / 60);
    },
  };
}

const creatures = query([read(Creature), read(Transform)]);

/** How many creatures there are, and how far from a point they are on average. */
function crowd(app: App, x: number, y: number) {
  let [sum, count] = [0, 0];
  app.world.query(creatures).forEach((_, t) => {
    sum += Math.hypot(t.translation[0] - x, t.translation[1] - y);
    count++;
  });
  return { count, distance: sum / count };
}

const pointer = (x: number, y: number, buttons: number): HostInputEvent => ({
  kind: "pointer",
  window: "main",
  phase: "move",
  pointerId: 1,
  x,
  y,
  button: -1,
  buttons,
  modifiers: 0,
});

const key = (code: string): HostInputEvent => ({
  kind: "key",
  window: "main",
  phase: "down",
  code,
  key: code,
  repeat: false,
  modifiers: 0,
});

test("the school gathers around the pointer and scatters from it while it is pressed", async () => {
  const { app, input, step } = await start(1000);
  // A quarter of the Window from its left, and 0.15 of it above the middle.
  const at = [-20 * (1280 / 720) * 0.25, 3] as const;
  step(1);
  const scattered = crowd(app, ...at);
  input.push(pointer(320, 252, 0));
  step(300);
  const gathered = crowd(app, ...at);
  expect([scattered.count, gathered.count]).toEqual([1000, 1000]);
  expect(scattered.distance).toBeGreaterThan(9);
  expect(gathered.distance).toBeLessThan(4);
  // It stays with a pointer that is still.
  step(120);
  expect(crowd(app, ...at).distance).toBeLessThan(4);
  input.push(pointer(320, 252, 1));
  step(90);
  expect(crowd(app, ...at).distance).toBeGreaterThan(gathered.distance * 1.8);
});

test("Up and Down change how many creatures there are, and the screen says so with the frame and Step times", async () => {
  const { app, input, step } = await start(2500);
  step(2);
  expect(crowd(app, 0, 0).count).toBe(2500);
  const texts = () =>
    app.world
      .resource(ScreenMessages)
      ?.read()
      .map((m) => m.text);
  expect(texts()?.[0]).toMatch(/^2500 creatures \| frame \d+\.\d ms \| step \d+\.\d ms$/);
  input.push(key("ArrowUp"));
  step(2);
  expect(crowd(app, 0, 0).count).toBe(5000);
  expect(texts()?.[0]).toMatch(/^5000 creatures/);
  input.push(key("ArrowDown"), key("ArrowDown"), key("ArrowDown"), key("ArrowDown"));
  step(2);
  expect(crowd(app, 0, 0).count).toBe(1000);
});

test("the most creatures there may be come in one Step on a Task Pool", async () => {
  const module = new URL("../examples/swarm/src/game.ts", import.meta.url).href;
  const plugins = [await importPlugin({ module, export: "default" })];
  const app = createApp({ plugins, host: nodeHost(), executor: "parallel", workers: 1 });
  await app.start();
  try {
    app.world.spawn([School, { count: 50_000 }]);
    app.step(1 / 60);
    expect(crowd(app, 0, 0).count).toBe(50_000);
  } finally {
    await app.dispose();
  }
});

test("creatures swim on when their School is gone", async () => {
  const { app, step } = await start(1000);
  step(2);
  app.world.query(query([read(School)])).forEach((_, e) => void app.world.despawn(e));
  step(2);
  expect(crowd(app, 0, 0).distance).toBeLessThan(20);
});
