// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  ComponentKind,
  component,
  createApp,
  createInspectionClient,
  definePlugin,
  f32,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { entityTree } from "./entity-tree.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { inspector } from "./inspector.ts";
import { InspectorPanel } from "./inspector-panel.tsx";
import type { CommandUi } from "./menu.tsx";
import { undoStack } from "./undo-stack.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

/** The inspector's menus run no Editor Command. */
const noCommands = { mac: false } as CommandUi;

/** The inspector on an Entity `wheel` with a Transform and a `game.Spin` of speed 1. */
async function inspectWheel() {
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(ComponentKind, component("game.Spin", 1, { speed: f32 })),
  });
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { components: schemas } = await client.call("registry.schema");
  await client.call("world.spawn_entity", {
    components: { "icicle.Transform": {}, "game.Spin": { speed: 1 } },
    sceneId: "wheel",
  });
  const session = {
    client,
    schemas,
    tree: entityTree(client),
    inspect: inspector(client),
    undo: undoStack(client),
    report: (e: Error) => {
      throw e;
    },
  } as unknown as Session;
  await session.inspect.select("wheel");
  const { container } = render(() => <InspectorPanel session={session} ui={noCommands} />);
  const components = async () =>
    (await client.call("world.get_components", { entity: "wheel" })).components;
  const speed = async () => ((await components())["game.Spin"] as { speed: number }).speed;
  return { session, container, components, speed };
}

/** Drags from `target` by `dx` pixels, in steps of 5 then the rest, holding `keys` all the way. */
function drag(target: Element, dx: number, keys: { shiftKey?: boolean; ctrlKey?: boolean } = {}) {
  fireEvent.pointerDown(target, { clientX: 0 });
  for (const x of [...Array.from({ length: Math.floor(dx / 5) }, (_, i) => (i + 1) * 5), dx]) {
    dispatchEvent(new PointerEvent("pointermove", { clientX: x, ...keys }));
  }
}
const release = () => dispatchEvent(new PointerEvent("pointerup"));

test("dragging a number's name sideways changes it, ten times finer with Shift", async () => {
  const { session, speed } = await inspectWheel();
  drag(screen.getByText("speed"), 20);
  release();
  await vi.waitFor(async () => expect(await speed()).toBeCloseTo(3));
  // As the Change Feed would have it read again.
  await session.inspect.select("wheel");
  drag(screen.getByText("speed"), 20, { shiftKey: true });
  release();
  await vi.waitFor(async () => expect(await speed()).toBeCloseTo(3.2));
});

test("Ctrl snaps a dragged number to whole steps", async () => {
  const { speed } = await inspectWheel();
  drag(screen.getByText("speed"), 17, { shiftKey: true, ctrlKey: true });
  release();
  // 1 + 17 × 0.01, snapped to tenths.
  await vi.waitFor(async () => expect(await speed()).toBeCloseTo(1.2));
});

test("one drag is one Undo Group, and Esc puts back the number it began from", async () => {
  const { session, speed } = await inspectWheel();
  drag(screen.getByText("speed"), 30);
  await vi.waitFor(async () => expect(await speed()).toBeCloseTo(4));
  dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
  await vi.waitFor(async () => expect(await speed()).toBeCloseTo(1));

  drag(screen.getByText("speed"), 30);
  release();
  await vi.waitFor(async () => expect(await speed()).toBeCloseTo(4));
  await session.undo.undo();
  expect(await speed()).toBeCloseTo(1);
  await session.undo.undo();
  expect(session.undo.undoable()).toBe(false);
});

test("a click on a number's name, never dragged, starts editing its field", async () => {
  await inspectWheel();
  fireEvent.pointerDown(screen.getByText("speed"), { clientX: 0 });
  release();
  expect(document.activeElement).toBe(screen.getByLabelText("speed"));
});

test("a Component folds away under its header, which names it, and opens again", async () => {
  await inspectWheel();
  expect(screen.getByRole("group", { name: "game.Spin" }).dataset.component).toBe("game.Spin");
  const header = screen.getByRole("button", { name: "game.Spin" });
  expect(header.getAttribute("aria-expanded")).toBe("true");
  fireEvent.click(header);
  flush();
  expect(header.getAttribute("aria-expanded")).toBe("false");
  expect(screen.queryByLabelText("speed")).toBeNull();
  expect(screen.getByLabelText("translation[0]")).toBeTruthy();
  fireEvent.click(header);
  flush();
  expect(screen.getByLabelText("speed")).toBeTruthy();
});

test("a Component's menu is there only while open, and removes it", async () => {
  const { components } = await inspectWheel();
  expect(document.querySelector("[role=menu]")).toBeNull();
  fireEvent.click(
    screen.getByRole("button", { name: enUS.inspector.componentMenu({ component: "game.Spin" }) }),
  );
  flush();
  const remove = screen.getByRole("menuitem", {
    name: enUS.inspector.removeComponent({ component: "game.Spin" }),
  });
  expect(document.activeElement).toBe(remove);
  fireEvent.click(remove);
  flush();
  expect(document.querySelector("[role=menu]")).toBeNull();
  await vi.waitFor(async () => expect(Object.keys(await components())).not.toContain("game.Spin"));
});

test("the inspector names the Entity it shows, and asks for one when there is none", async () => {
  const { session } = await inspectWheel();
  expect(screen.getByRole("heading").textContent).toBe("wheel");
  await session.inspect.select(undefined);
  flush();
  expect(screen.queryByRole("heading")).toBeNull();
  expect(screen.getByText(enUS.inspector.empty)).toBeTruthy();
});

test("the Pose Preview shows for a Scene Instance selected alone, not for several selected", async () => {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: ["left", "right"].map((sceneId) => ({
      op: "spawn" as const,
      components: { "icicle.SceneInstance": {} },
      sceneId,
    })),
  });
  const target = vi.fn(async () => {});
  const preview = {
    clips: () => [],
    clip: () => undefined,
    duration: () => undefined,
    time: () => undefined,
    sliderTime: () => undefined,
    ready: () => false,
    supported: () => true,
    status: () => undefined,
    target,
  };
  const session = {
    client,
    schemas: (await client.call("registry.schema")).components,
    tree: entityTree(client),
    inspect: inspector(client),
    undo: undoStack(client),
    preview,
    report: (e: Error) => {
      throw e;
    },
  } as unknown as Session;
  const { container } = render(() => <InspectorPanel session={session} ui={noCommands} />);
  const shown = () => container.querySelector("[data-pose-preview]") !== null;

  await session.inspect.select("left");
  flush();
  expect(shown()).toBe(true);
  const { entity: right } = await client.call("world.get_components", { entity: "right" });
  await session.inspect.select(["left", "right"]);
  flush();
  expect(shown()).toBe(false);
  expect(target).toHaveBeenLastCalledWith(undefined, undefined);
  await session.inspect.select("right");
  flush();
  expect(target).toHaveBeenLastCalledWith(right, undefined);
});

test("in the pseudo locale every text of the inspector comes from its messages", async () => {
  const { container, session } = await inspectWheel();
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([]);
  await session.inspect.select(undefined);
  flush();
  expect(untranslated(container)).toEqual([]);
});
