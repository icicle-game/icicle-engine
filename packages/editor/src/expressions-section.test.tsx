// The test stands in for the Host: it builds an App with VRM roots and serves it to the Editor's client.
import {
  type AppMode,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  TransformPlugin,
  VrmPlugin,
} from "@icicle-engine/core";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, onTestFinished, test } from "vitest";
import type { Session } from "./app-sessions.ts";
import { componentClipboard } from "./component-clipboard.ts";
import { entityTree } from "./entity-tree.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { inspector } from "./inspector.ts";
import { InspectorPanel } from "./inspector-panel.tsx";
import type { CommandUi } from "./menu.tsx";
import type { Timeline } from "./timeline.ts";
import { undoStack } from "./undo-stack.ts";

afterEach(() => cleanup());

const noCommands = { mac: false } as CommandUi;

/** happy blocks blink; surprised is binary; the eyes look by Expressions. */
const faceVrm = JSON.stringify({
  VRMC_vrm: {
    specVersion: "1.0",
    humanoid: { humanBones: { head: { node: 0 } } },
    lookAt: { type: "expression" },
    expressions: {
      preset: {
        happy: { morphTargetBinds: [{ node: 0, index: 1, weight: 1 }], overrideBlink: "block" },
        blink: { morphTargetBinds: [{ node: 0, index: 2, weight: 1 }] },
        surprised: { isBinary: true, morphTargetBinds: [{ node: 0, index: 3, weight: 1 }] },
      },
    },
  },
  nodes: ["Face"],
});

const faceScene = {
  format: "icicle.scene@1",
  components: { "icicle.Transform": 1 },
  entities: [{ id: "Face", components: { "icicle.Transform": {} } }],
};

const root = (vrm: string, more: object = {}) => ({
  "icicle.SceneInstance": { scene: "icicle.scene:face.scene.json" },
  "icicle.Transform": {},
  "icicle.vrm.Model": { vrm: `icicle.vrm:${vrm}` },
  ...more,
});

/**
 * The inspector of an App in `mode` with VRM roots "face" and "twin", whose eyes look at a point,
 * and "broken", whose VRM file is missing; Steps run until the test ends.
 */
async function inspectFaces(mode: AppMode) {
  const source = memoryAssetSource("game.files", {
    "face.vrm": faceVrm,
    "face.scene.json": JSON.stringify(faceScene),
  });
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(AssetSourceKind, source),
  });
  const app = createApp({ plugins: [VrmPlugin, TransformPlugin, InspectionPlugin, game], mode });
  await app.start();
  const listeners = new Map<number, (result: unknown) => void>();
  const client = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        const { subscription, result } = JSON.parse(message).params;
        listeners.get(subscription)?.(result);
      },
    }),
  );
  const look = { "icicle.vrm.LookAt": { mode: "point", point: [0, 0, 1] } };
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "face", components: root("face.vrm", look) },
      { op: "spawn", sceneId: "twin", components: root("face.vrm") },
      { op: "spawn", sceneId: "broken", components: root("missing.vrm") },
    ],
  });
  await app.assets.settled();
  app.step(0);
  const timer = setInterval(() => app.step(0), 5);
  onTestFinished(() => clearInterval(timer));
  const subscribe: Session["subscribe"] = async (method, listener, params) => {
    const { subscription, result } = await client.call("rpc.subscribe", { method, params });
    listeners.set(subscription, listener as (result: unknown) => void);
    (listener as (result: unknown) => void)(result);
    return () => listeners.delete(subscription);
  };
  const session = {
    client,
    subscribe,
    schemas: (await client.call("registry.schema")).components,
    tree: entityTree(client),
    inspect: inspector(client),
    undo: undoStack(client),
    // Only the Edit App's Session has a timeline.
    timeline: mode === "edit" ? ({} as Timeline) : undefined,
    report: (e: Error) => {
      throw e;
    },
  } as unknown as Session;
  const clipboard = componentClipboard(
    { readText: async () => "", writeText: async () => {} },
    () => {},
  );
  render(() => <InspectorPanel session={session} ui={noCommands} clipboard={clipboard} />);
  const inputs = async (entity: string) =>
    Object.fromEntries(
      (await client.call("vrm.expression_state", { entity })).updates[0]?.expressions.map((e) => [
        e.name,
        e.input,
      ]) ?? [],
    );
  return { client, session, inputs };
}

const section = () => {
  flush();
  return screen.queryByRole("group", { name: enUS.inspector.expressions });
};
const row = (name: string) => {
  const found = document.querySelector<HTMLElement>(`[data-expression="${name}"]`);
  if (!found) throw new Error(`No row for ${name}.`);
  return found;
};
const slider = (name: string) =>
  within(row(name)).getByRole("slider", { name }) as HTMLInputElement;
const slide = (name: string, value: number) => {
  const range = slider(name);
  range.value = String(value);
  fireEvent.input(range);
  fireEvent.change(range);
};

test("in Edit Mode each Expression has its name and a 0–1 slider read as a percentage, binary ones a text badge; the section is badged a preview", async () => {
  const { session, inputs } = await inspectFaces("edit");
  await session.inspect.select("face");
  await expect.poll(section).not.toBeNull();
  flush();

  expect(within(row("happy")).getByText("happy").getAttribute("translate")).toBe("no");
  const happy = slider("happy");
  expect([happy.min, happy.max, happy.getAttribute("aria-valuetext")]).toEqual(["0", "1", "0%"]);
  expect(within(row("surprised")).getByText(enUS.inspector.binary)).toBeTruthy();
  expect(within(row("happy")).queryByText(enUS.inspector.binary)).toBeNull();
  expect(within(row("happy")).getByText(enUS.inspector.overrides).title).toBe(
    enUS.inspector.overrideBlock({ kind: enUS.inspector.overrideBlink }),
  );
  const badge = within(section() as HTMLElement).getByText(enUS.inspector.expressionsPreview);
  expect(badge.title).toBe(enUS.inspector.expressionsPreviewTooltip);

  slide("happy", 0.4);
  await expect.poll(() => inputs("face")).toMatchObject({ happy: expect.closeTo(0.4, 6) });
  flush();
  expect(slider("happy").getAttribute("aria-valuetext")).toBe("40%");
  expect(session.undo.undoable()).toBe(false);
});

test("an Expression whose effective weight is not its input says it is overridden, in words, and why", async () => {
  const { session, inputs } = await inspectFaces("edit");
  await session.inspect.select("face");
  await expect.poll(section).not.toBeNull();
  flush();
  expect(within(row("blink")).queryByText(enUS.inspector.overridden)).toBeNull();

  slide("blink", 1);
  await expect.poll(() => inputs("face")).toMatchObject({ blink: 1 });
  slide("happy", 1);
  await expect.poll(() => inputs("face")).toMatchObject({ happy: 1, blink: 1 });
  await expect
    .poll(() => {
      flush();
      return within(row("blink")).queryByText(enUS.inspector.overridden)?.title;
    })
    .toBe(enUS.inspector.overriddenBy({ names: "happy" }));
  expect(within(row("happy")).queryByText(enUS.inspector.overridden)).toBeNull();

  // Zero All ends the preview's Expression layer.
  fireEvent.click(screen.getByRole("button", { name: enUS.inspector.expressionsMenu }));
  flush();
  fireEvent.click(screen.getByRole("menuitem", { name: enUS.inspector.zeroExpressions }));
  await expect.poll(() => inputs("face")).toMatchObject({ happy: 0, blink: 0 });
});

test("in Play Mode, while an Expression Look At looks, the four look rows are disabled and say Look At drives them; there is no preview badge", async () => {
  const { session, client } = await inspectFaces("play");
  await session.inspect.select("face");
  await expect
    .poll(() => {
      flush();
      return slider("lookUp").disabled;
    })
    .toBe(true);
  for (const name of ["lookUp", "lookDown", "lookLeft", "lookRight"]) {
    expect(slider(name).disabled).toBe(true);
    expect(within(row(name)).getByText(enUS.inspector.drivenByLookAt)).toBeTruthy();
  }
  expect(slider("happy").disabled).toBe(false);
  expect(within(row("happy")).queryByText(enUS.inspector.drivenByLookAt)).toBeNull();
  expect(screen.queryByText(enUS.inspector.expressionsPreview)).toBeNull();

  await client.call("world.mutate_components", {
    entity: "face",
    components: { "icicle.vrm.LookAt": { mode: "off" } },
  });
  // As the Change Feed would have it read again.
  await session.inspect.select("face");
  flush();
  expect(slider("lookUp").disabled).toBe(false);
});

test("the section is not there for a VRM root whose VRM is not ready, nor with several Entities selected", async () => {
  const { session, client } = await inspectFaces("edit");
  await session.inspect.select("face");
  await expect.poll(section).not.toBeNull();

  await session.inspect.select("broken");
  expect((await client.call("vrm.expression_state", { entity: "broken" })).updates).toEqual([null]);
  await new Promise((resolve) => setTimeout(resolve, 50));
  flush();
  expect(screen.getByRole("group", { name: "icicle.vrm.Model" })).toBeTruthy();
  expect(section()).toBeNull();

  await session.inspect.select(["face", "twin"]);
  await new Promise((resolve) => setTimeout(resolve, 50));
  flush();
  expect(screen.getByRole("group", { name: "icicle.vrm.Model" })).toBeTruthy();
  expect(section()).toBeNull();
});
