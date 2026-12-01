import {
  type App,
  createApp,
  createHostInputQueue,
  type HostInputEvent,
  query,
  read,
  ScreenMessages,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { Collider, RigidBody, Velocity } from "@icicle-engine/physics";
import { RenderViews } from "@icicle-engine/render";
import { expect, test } from "vitest";
import game, { Ball, Block, Pile } from "../examples/physics-pile/src/game.ts";

/** The pile of `count` blocks, seen from 10 meters up and 20 back in a Window of 200 by 100 pixels. */
async function start(count: number) {
  const input = createHostInputQueue();
  const app = createApp({
    host: { sharedMemory: false, threads: false, canBlock: false, coreBudget: 1, input },
    plugins: [game],
  });
  await app.start();
  app.world.insertResource(RenderViews, {
    views: [
      {
        window: "main",
        viewport: [0, 0, 200, 100],
        // 45 degrees up and down, 63.4 to either side.
        projection: [0.5, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0.1, 0],
        transform: [1, 0, 0, 0, 0, 1, 0, 10, 0, 0, 1, 20],
      },
    ],
    extract() {},
    frameRendered() {},
  } as unknown as RenderViews);
  app.world.spawn(
    [Transform, { translation: [0, -0.5, 0] }],
    [RigidBody, { kind: "static" }],
    [Collider, { shape: "cylinder", radius: 15, halfHeight: 0.5 }],
  );
  app.world.spawn([Pile, { count }]);
  return {
    app,
    input,
    step(n: number) {
      for (let i = 0; i < n; i++) app.step(1 / 60);
    },
  };
}

const blockTerms = query([read(Transform)], { with: [Block] });
const ballTerms = query([read(Transform), read(Velocity), read(Ball)]);

const blocks = (app: App): (readonly number[])[] => {
  const all: (readonly number[])[] = [];
  app.world.query(blockTerms).forEach((t) => void all.push(t.translation));
  return all;
};
const balls = (app: App) => {
  const all: { serial: number; at: readonly number[]; velocity: readonly number[] }[] = [];
  app.world.query(ballTerms).forEach((t, v, { serial }) => {
    all.push({ serial, at: t.translation, velocity: v.linear });
  });
  return all;
};

const click = (x: number, y: number): HostInputEvent => ({
  kind: "pointer",
  window: "main",
  phase: "down",
  pointerId: 1,
  x,
  y,
  button: 0,
  buttons: 1,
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

test.each([250, 1000, 2000])(
  "a pile of %i blocks stands by itself",
  async (count) => {
    const { app, step } = await start(count);
    step(2);
    const built = blocks(app);
    expect(built).toHaveLength(count);
    step(120);
    const still = blocks(app);
    const moved = still.map((at, i) => Math.hypot(...at.map((c, k) => c - (built[i]?.[k] ?? NaN))));
    // A tall stack settles into its joints, by less than half a cube.
    expect(Math.max(...moved)).toBeLessThan(0.25);
  },
  60_000,
);

test("a click launches a ball from the Camera at what is under the pointer, and it knocks blocks over", async () => {
  const { app, input, step } = await start(250);
  step(2);
  const built = blocks(app);
  // 0.4 of the way from the middle of the Window to its bottom: 0.4 down for each meter ahead.
  input.push(click(100, 70));
  step(2);
  const [ball] = balls(app) as [ReturnType<typeof balls>[number]];
  const [x, y, z] = ball.velocity as [number, number, number];
  expect([x, y / -z]).toEqual([0, expect.closeTo(-0.4, 1)]);
  expect(ball.at[2]).toBeLessThan(20);
  expect(ball.at[2]).toBeGreaterThan(18);
  step(90);
  const struck = blocks(app).filter(
    (at, i) => Math.hypot(...at.map((c, k) => c - (built[i]?.[k] ?? NaN))) > 0.5,
  );
  expect(struck.length).toBeGreaterThan(20);
});

test("no more than twenty balls stay, the oldest going first", async () => {
  const { app, input, step } = await start(100);
  step(1);
  for (let i = 0; i < 24; i++) {
    input.push(click(100, 40));
    step(2);
  }
  const serials = balls(app).map((b) => b.serial);
  expect(serials.sort((a, b) => a - b)).toEqual(Array.from({ length: 20 }, (_, i) => i + 4));
});

test("R builds the pile anew without balls; Up and Down change its count, and the screen says so", async () => {
  const { app, input, step } = await start(250);
  step(2);
  const built = blocks(app);
  input.push(click(100, 70));
  step(60);
  input.push(key("KeyR"));
  step(1);
  expect(balls(app)).toEqual([]);
  expect(blocks(app)).toHaveLength(250);
  const anew = blocks(app);
  for (const [i, at] of anew.entries()) {
    for (const [k, c] of at.entries()) expect(c).toBeCloseTo(built[i]?.[k] ?? NaN, 1);
  }
  const text = () => app.world.resource(ScreenMessages)?.read()[0]?.text;
  input.push(key("ArrowUp"));
  step(2);
  expect([blocks(app).length, text()]).toEqual([500, "500 blocks"]);
  input.push(key("ArrowDown"), key("ArrowDown"));
  step(2);
  expect([blocks(app).length, text()]).toEqual([100, "100 blocks"]);
});

test("the same clicks at the same Steps end in the same World", async () => {
  const run = async () => {
    const { app, input, step } = await start(250);
    step(5);
    input.push(click(100, 70));
    step(20);
    input.push(click(80, 65));
    step(40);
    return worldHash(app.world);
  };
  expect(await run()).toEqual(await run());
});
