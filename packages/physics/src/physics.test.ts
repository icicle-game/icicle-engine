import {
  AppBuildError,
  createApp,
  definePlugin,
  FixedUpdate,
  SystemKind,
  system,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { PhysicsPlugin, PhysicsSet } from "./index.ts";

test("an App with the physics contract but no Backend fails to build with missing-provider", () => {
  const build = () => createApp({ plugins: [PhysicsPlugin] });
  expect(build).toThrow(AppBuildError);
  try {
    build();
  } catch (e) {
    expect((e as AppBuildError).issues.map((i) => [i.code, i.id])).toEqual([
      ["plugin/missing-provider", "icicle.physics"],
    ]);
  }
});

test("a Backend fills the prepare, step and writeback slots, which run in that order each fixed update", async () => {
  const runs: string[] = [];
  const stamp = (id: string) => system(id, {}, () => runs.push(id));
  const backend = definePlugin({
    name: "acme.physics",
    provides: "icicle.physics",
    requires: [PhysicsPlugin],
    build(app) {
      for (const slot of ["prepare", "step", "writeback"])
        app.replace(SystemKind, `icicle.physics.${slot}`, stamp(`acme.physics.${slot}`));
    },
  });
  const game = definePlugin({
    name: "game",
    requires: [backend],
    build(app) {
      // Registered after the physics slots, so only the anchor puts it first.
      app.addSystems(FixedUpdate, [stamp("game.jump")], { before: [PhysicsSet] });
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.step(2 / 60);
  const iteration = [
    "game.jump",
    "acme.physics.prepare",
    "acme.physics.step",
    "acme.physics.writeback",
  ];
  expect(runs).toEqual([...iteration, ...iteration]);
});
