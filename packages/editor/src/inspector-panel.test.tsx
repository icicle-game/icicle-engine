// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  bounds,
  ComponentKind,
  color,
  component,
  createApp,
  createInspectionClient,
  definePlugin,
  entity,
  enumOf,
  f32,
  fixedString,
  InspectionPlugin,
  serveInspection,
  slider,
  Transform,
  TransformPlugin,
  vec3f,
  vec4f,
} from "@icicle-engine/core";
import type { JsonObject } from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { componentClipboard } from "./component-clipboard.ts";
import { entityTree } from "./entity-tree.ts";
import { MIXED } from "./field-editor.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { inspector } from "./inspector.ts";
import { InspectorPanel } from "./inspector-panel.tsx";
import type { CommandUi } from "./menu.tsx";
import { Field } from "./panels.tsx";
import { undoStack } from "./undo-stack.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

/** The inspector's menus run no Editor Command. */
const noCommands = { mac: false } as CommandUi;

/** A Component Snippet clipboard on a stand-in for the system clipboard. */
function stubClipboard() {
  const system = {
    text: "",
    writeText: async (text: string) => {
      system.text = text;
    },
    readText: async () => system.text,
  };
  const warn = vi.fn();
  return { system, warn, clipboard: componentClipboard(system, warn) };
}

/**
 * The inspector on an Entity `wheel` with the Components `wheel`: by default a Transform and a
 * `game.Spin` of speed 1; beside it Entities `a`, `b` and `c` with a `game.Spin` of speed 2.
 * Plugin `game` also has `game.Aim`, and `game.Follow`, which requires a Transform.
 */
async function inspectWheel(
  wheel: Record<string, JsonObject> = { "icicle.Transform": {}, "game.Spin": { speed: 1 } },
) {
  const game = definePlugin({
    name: "game",
    build: (app) =>
      void app
        .add(ComponentKind, component("game.Spin", 1, { speed: f32 }))
        .add(ComponentKind, component("game.Aim", 1, { target: entity }))
        .add(ComponentKind, component("game.Follow", 1, {}, { requires: [Transform] })),
  });
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { components: schemas } = await client.call("registry.schema");
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: wheel, sceneId: "wheel" },
      ...["a", "b", "c"].map((sceneId) => ({
        op: "spawn" as const,
        components: { "game.Spin": { speed: 2 } },
        sceneId,
      })),
    ],
  });
  const report = vi.fn();
  const session = {
    client,
    schemas,
    tree: entityTree(client),
    inspect: inspector(client),
    undo: undoStack(client),
    report,
  } as unknown as Session;
  await session.inspect.select("wheel");
  const clip = stubClipboard();
  const { container } = render(() => (
    <InspectorPanel session={session} ui={noCommands} clipboard={clip.clipboard} />
  ));
  const components = async (entity = "wheel") =>
    (await client.call("world.get_components", { entity })).components;
  const speed = async (entity = "wheel") =>
    ((await components(entity))["game.Spin"] as { speed: number }).speed;
  return { client, session, container, components, speed, report, ...clip };
}

/** Opens the menu of the button named `label` and returns its item named `item`. */
function menuItem(label: string, item: string): HTMLElement {
  fireEvent.click(screen.getByRole("button", { name: label }));
  flush();
  return screen.getByRole("menuitem", { name: item });
}

/** Drags from `target` by `dx` pixels, in steps of 5 then the rest, holding `keys` all the way. */
function drag(target: Element, dx: number, keys: { shiftKey?: boolean; ctrlKey?: boolean } = {}) {
  fireEvent.pointerDown(target, { clientX: 0 });
  for (const x of [...Array.from({ length: Math.floor(dx / 5) }, (_, i) => (i + 1) * 5), dx]) {
    dispatchEvent(new PointerEvent("pointermove", { clientX: x, ...keys }));
  }
}
const release = () => dispatchEvent(new PointerEvent("pointerup"));

/**
 * The inspector on an Entity `ball` whose `game.Ball` has `friction` 0.2 (at least 0, slid from 0
 * to 1), `restitution` 0 (from 0 to 1) and `tint`, a linear premultiplied RGBA color that is sRGB
 * pure red at half alpha.
 */
async function inspectBall() {
  const game = definePlugin({
    name: "game",
    build: (app) =>
      void app.add(
        ComponentKind,
        component("game.Ball", 1, {
          friction: slider(bounds(f32, { min: 0 }), { min: 0, max: 1 }),
          restitution: slider(bounds(f32, { min: 0, max: 1 }), { min: 0, max: 1 }),
          tint: color(vec4f, { premultiplied: true }),
        }),
      ),
  });
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { components: schemas } = await client.call("registry.schema");
  await client.call("world.spawn_entity", {
    components: {
      "game.Ball": { friction: 0.2, restitution: 0, tint: [0.5, 0, 0, 0.5] },
    },
    sceneId: "ball",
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
  await session.inspect.select("ball");
  const { container } = render(() => (
    <InspectorPanel session={session} ui={noCommands} clipboard={stubClipboard().clipboard} />
  ));
  const ball = async () =>
    (await client.call("world.get_components", { entity: "ball" })).components["game.Ball"] as {
      friction: number;
      restitution: number;
      tint: number[];
    };
  return { session, container, ball };
}

const swatchOf = (field: string) =>
  screen.getByRole("button", { name: enUS.inspector.colorLabel({ field }) });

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
  expect(document.activeElement).toBe(screen.getAllByRole("menuitem")[0]);
  fireEvent.click(remove);
  flush();
  expect(document.querySelector("[role=menu]")).toBeNull();
  await vi.waitFor(async () => expect(Object.keys(await components())).not.toContain("game.Spin"));
});

/** Opens the Add Component list; what typing into it and pressing a key there does. */
function openAddComponent() {
  const button = screen.getByRole("button", { name: enUS.inspector.addComponent });
  fireEvent.click(button);
  flush();
  const input = screen.getByRole("combobox", { name: enUS.inspector.searchComponents });
  const key = (k: string) => {
    fireEvent.keyDown(input, { key: k });
    flush();
  };
  const type = (text: string) => {
    fireEvent.input(input, { target: { value: text } });
    flush();
  };
  const options = () =>
    [...(screen.queryByRole("listbox")?.querySelectorAll("[role=option]") ?? [])].map(
      (o) => (o as HTMLElement).dataset.choice,
    );
  const open = () => screen.queryByRole("listbox") !== null;
  return { button, input, key, type, options, open };
}

test("Add Component lists by Plugin what the Entity lacks, and Enter adds the one picked as one Undo Group", async () => {
  const { session, components } = await inspectWheel();
  const { button, input, key, type, options, open } = openAddComponent();
  expect(document.activeElement).toBe(input);
  const game = screen.getByRole("group", { name: "game" });
  expect([...game.querySelectorAll("[role=option]")].map((o) => o.textContent)).toEqual([
    "Aimgame.Aim",
    "Followgame.Follow",
  ]);
  // On the Entity already, derived, or an Object Component: none is offered.
  expect(options()).not.toContain("game.Spin");
  expect(options()).not.toContain("icicle.Transform");
  expect(options()).not.toContain("icicle.GlobalTransform");

  type("ow ga");
  expect(options()).toEqual(["game.Follow"]);
  expect(input.getAttribute("aria-activedescendant")).toBe(screen.getByRole("option").id);
  key("Enter");
  expect(open()).toBe(false);
  expect(document.activeElement).toBe(button);
  await vi.waitFor(async () => expect(Object.keys(await components())).toContain("game.Follow"));
  await session.undo.undo();
  expect(Object.keys(await components())).not.toContain("game.Follow");
});

test("Add Component moves by arrows, says when nothing matches, and closes on Esc or when the focus leaves", async () => {
  const { components } = await inspectWheel({});
  let list = openAddComponent();
  const first = list.options()[0];
  list.key("ArrowDown");
  list.key("ArrowUp");
  list.key("ArrowUp");
  // Up from the first wraps round to the last.
  expect(list.input.getAttribute("aria-activedescendant")).toBe(
    screen.getAllByRole("option").at(-1)?.id,
  );
  list.key("ArrowDown");
  list.key("Enter");
  await vi.waitFor(async () => expect(Object.keys(await components())).toContain(first));

  list = openAddComponent();
  list.type("zzz");
  expect(screen.getByText(enUS.inspector.noMatchingComponents)).toBeTruthy();
  list.key("Escape");
  expect(list.open()).toBe(false);
  expect(document.activeElement).toBe(list.button);

  list = openAddComponent();
  fireEvent.focusOut(list.input, { relatedTarget: document.body });
  flush();
  expect(list.open()).toBe(false);
});

test("Add Component names what a Component requires that the Entity lacks", async () => {
  await inspectWheel({ "game.Spin": { speed: 1 } });
  const { type } = openAddComponent();
  type("follow");
  expect(screen.getByRole("option").textContent).toContain(
    enUS.inspector.alsoAdds({ components: ["Transform", "GlobalTransform"] }),
  );
});

test("a Component another on the Entity requires cannot be removed, and its menu says by which", async () => {
  const { components } = await inspectWheel({ "icicle.Transform": {}, "game.Follow": {} });
  fireEvent.click(
    screen.getByRole("button", {
      name: enUS.inspector.componentMenu({ component: "icicle.Transform" }),
    }),
  );
  flush();
  const remove = screen.getByRole("menuitem", {
    name: enUS.inspector.removeComponentRequired({
      component: "icicle.Transform",
      by: ["game.Follow"],
    }),
  });
  expect(remove.getAttribute("aria-disabled")).toBe("true");
  fireEvent.click(remove);
  flush();
  await Promise.resolve();
  expect(Object.keys(await components())).toContain("icicle.Transform");
});

test("a Component's menu copies it alone, and pastes its values, while the snippet last copied holds it, into every selected Entity as one Undo Group", async () => {
  const { client, session, system, speed, components, report } = await inspectWheel();
  const spinMenu = enUS.inspector.componentMenu({ component: "game.Spin" });
  const pasteSpin = enUS.inspector.pasteComponentValues({ component: "game.Spin" });
  expect(menuItem(spinMenu, pasteSpin).getAttribute("aria-disabled")).toBe("true");
  fireEvent.keyDown(screen.getByRole("menu"), { key: "Escape" });
  flush();

  fireEvent.click(menuItem(spinMenu, enUS.inspector.copyComponent({ component: "game.Spin" })));
  await vi.waitFor(() => expect(system.text).toContain('[components."game.Spin"]'));
  expect(system.text).not.toContain("icicle.Transform");
  flush();
  const transformMenu = enUS.inspector.componentMenu({ component: "icicle.Transform" });
  const pasteTransform = enUS.inspector.pasteComponentValues({ component: "icicle.Transform" });
  expect(menuItem(transformMenu, pasteTransform).getAttribute("aria-disabled")).toBe("true");
  fireEvent.click(screen.getByRole("menuitem", { name: pasteTransform }));
  fireEvent.keyDown(screen.getByRole("menu"), { key: "Escape" });
  flush();

  await session.inspect.select(["a", "b", "c"]);
  flush();
  const before = await client.call("world.hash");
  const paste = menuItem(spinMenu, pasteSpin);
  expect(paste.getAttribute("aria-disabled")).toBeNull();
  fireEvent.click(paste);
  await vi.waitFor(async () => expect(await speed("c")).toBe(1));
  expect([await speed("a"), await speed("b")]).toEqual([1, 1]);
  // Only the Component named is pasted.
  expect(Object.keys(await components("a"))).not.toContain("icicle.Transform");

  await session.undo.undo();
  expect(await client.call("world.hash")).toEqual(before);
  expect(session.undo.undoable()).toBe(false);
  expect(report).not.toHaveBeenCalled();
});

test("the inspector's header menu copies every Component of the Entity, and pastes the snippet's all", async () => {
  const { session, system, speed, components, report } = await inspectWheel();
  const header = enUS.inspector.selectionMenu;
  fireEvent.click(menuItem(header, enUS.inspector.copyAllComponents));
  await vi.waitFor(() => expect(system.text).toContain('[components."icicle.Transform"]'));
  expect(system.text).toContain('[components."game.Spin"]');

  await session.inspect.select(["a", "b"]);
  flush();
  fireEvent.click(menuItem(header, enUS.inspector.pasteComponents));
  await vi.waitFor(async () => expect(await speed("b")).toBe(1));
  expect(await speed("a")).toBe(1);
  expect(Object.keys(await components("a"))).toContain("icicle.Transform");
  expect(report).not.toHaveBeenCalled();
});

test("pasting what is no Component Snippet reports the engine's error and leaves the World as it was", async () => {
  const { client, system, report } = await inspectWheel();
  const before = await client.call("world.hash");
  system.text = "hello";
  fireEvent.click(menuItem(enUS.inspector.selectionMenu, enUS.inspector.pasteComponents));
  await vi.waitFor(() =>
    expect(report).toHaveBeenCalledWith(expect.objectContaining({ kind: "icicle.invalid_params" })),
  );
  expect(await client.call("world.hash")).toEqual(before);
});

test("a pasted Entity reference with no target here is cleared, and a warning names it", async () => {
  const { system, warn, components, report } = await inspectWheel();
  system.text =
    'format = "icicle.components@1"\n[versions]\n"game.Aim" = 1\n[components."game.Aim"]\ntarget = "nobody"\n';
  fireEvent.click(menuItem(enUS.inspector.selectionMenu, enUS.inspector.pasteComponents));
  await vi.waitFor(() =>
    expect(warn).toHaveBeenCalledWith(
      enUS.inspector.pasteUnresolved({ paths: "components.game.Aim.target" }),
    ),
  );
  expect(Object.keys(await components())).toContain("game.Aim");
  expect(report).not.toHaveBeenCalled();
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
  const { container } = render(() => (
    <InspectorPanel session={session} ui={noCommands} clipboard={stubClipboard().clipboard} />
  ));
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

test("a slider beside a field's number moves it, one slide one Undo Group", async () => {
  const { session, ball } = await inspectBall();
  const range = screen.getByRole("slider", {
    name: enUS.inspector.sliderLabel({ field: "friction" }),
  }) as HTMLInputElement;
  for (const value of ["0.3", "0.6"]) {
    range.value = value;
    fireEvent.input(range);
  }
  fireEvent.change(range);
  await vi.waitFor(async () => expect((await ball()).friction).toBeCloseTo(0.6));
  await session.undo.undo();
  expect((await ball()).friction).toBeCloseTo(0.2);
  expect(session.undo.undoable()).toBe(false);
});

test("the number beside a slider goes past its end, where the slider stops; a hard range clamps it", async () => {
  const { session, ball } = await inspectBall();
  const type = (label: string, text: string) => {
    const input = screen.getByLabelText(label) as HTMLInputElement;
    input.value = text;
    fireEvent.change(input);
  };
  type("friction", "1.5");
  await vi.waitFor(async () => expect((await ball()).friction).toBeCloseTo(1.5));
  await session.inspect.select("ball");
  flush();
  const range = screen.getByRole("slider", {
    name: enUS.inspector.sliderLabel({ field: "friction" }),
  }) as HTMLInputElement;
  expect(range.valueAsNumber).toBe(1);
  type("restitution", "2");
  await vi.waitFor(async () => expect((await ball()).restitution).toBe(1));
  type("friction", "-1");
  await vi.waitFor(async () => expect((await ball()).friction).toBe(0));
});

test("a color shows as a swatch and its hex; its picker edits it in sRGB and writes it back as stored", async () => {
  const { ball } = await inspectBall();
  expect((screen.getByLabelText("tint") as HTMLInputElement).value).toBe("#FF000080");
  fireEvent.click(swatchOf("tint"));
  flush();
  // The channels as stored: linear, premultiplied.
  expect((screen.getByLabelText("tint[0]") as HTMLInputElement).value).toBe("0.5");
  expect(screen.getByText(enUS.inspector.linear)).toBeTruthy();
  expect(screen.getByText(enUS.inspector.premultiplied)).toBeTruthy();
  const square = screen.getByRole("slider", { name: enUS.inspector.saturationValue });
  expect(square.getAttribute("aria-valuetext")).toBe(
    enUS.inspector.saturationValueText({ saturation: 1, value: 1 }),
  );
  fireEvent.keyDown(square, { key: "ArrowDown" });
  // sRGB 0.99, made linear and premultiplied by the half alpha.
  await vi.waitFor(async () => expect((await ball()).tint[0]).toBeCloseTo(0.488701, 5));
  expect((await ball()).tint[3]).toBe(0.5);
  expect(screen.getByRole("slider", { name: enUS.inspector.hue })).toBeTruthy();
  expect(screen.getByRole("slider", { name: enUS.inspector.alpha })).toBeTruthy();
  // The picker lies outside the panel, over the whole window.
  await setLocale("en-XA");
  flush();
  expect(untranslated(document.body)).toEqual([]);
  await setLocale("en-US");
  flush();

  const hex = screen.getByLabelText(enUS.inspector.hexSrgb) as HTMLInputElement;
  hex.value = "#FF0000FF";
  fireEvent.change(hex);
  await vi.waitFor(async () => expect((await ball()).tint).toEqual([1, 0, 0, 1]));
});

test("Esc closes the color picker and gives the focus back to its swatch", async () => {
  await inspectBall();
  fireEvent.click(swatchOf("tint"));
  flush();
  const square = screen.getByRole("slider", { name: enUS.inspector.saturationValue });
  expect(document.activeElement).toBe(square);
  fireEvent.keyDown(square, { key: "Escape" });
  flush();
  expect(screen.queryByRole("dialog")).toBeNull();
  expect(document.activeElement).toBe(swatchOf("tint"));
});

test("the color picker picks from the screen only where the browser can", async () => {
  await inspectBall();
  fireEvent.click(swatchOf("tint"));
  flush();
  expect(screen.queryByRole("button", { name: enUS.inspector.pickFromScreen })).toBeNull();
  fireEvent.click(swatchOf("tint"));
  flush();
  vi.stubGlobal("EyeDropper", class {});
  try {
    fireEvent.click(swatchOf("tint"));
    flush();
    expect(screen.getByRole("button", { name: enUS.inspector.pickFromScreen })).toBeTruthy();
  } finally {
    vi.unstubAllGlobals();
  }
});

/**
 * The inspector on Entities `a`, `b` and `c`, selected in that order, so `c` is the Active Entity:
 * each with a Transform at x 1 and y 2, 3 and 4, and a `game.Look` whose `speed`, `mode`,
 * `name`, `fade` (slid from 0 to 1) and `tint` (sRGB) are the same on `a` and `b` and differ on
 * `c`; only `c` has a `game.Spin`.
 */
async function inspectThree() {
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app.add(ComponentKind, component("game.Spin", 1, { speed: f32 }));
      app.add(
        ComponentKind,
        component("game.Look", 1, {
          speed: f32,
          mode: enumOf("calm", "angry"),
          name: fixedString(8),
          fade: slider(f32, { min: 0, max: 1 }),
          tint: color(vec3f, { space: "srgb" }),
        }),
      );
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { components: schemas } = await client.call("registry.schema");
  const look = { speed: 1, mode: "calm", name: "ab", fade: 0.2, tint: [1, 0, 0] };
  for (const [sceneId, y] of [
    ["a", 2],
    ["b", 3],
    ["c", 4],
  ] as const) {
    await client.call("world.spawn_entity", {
      sceneId,
      components: {
        "icicle.Transform": { translation: [1, y, 0] },
        "game.Look":
          sceneId === "c"
            ? { speed: 3, mode: "angry", name: "c", fade: 0.6, tint: [0, 1, 0] }
            : look,
        ...(sceneId === "c" && { "game.Spin": { speed: 1 } }),
      },
    });
  }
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
  const all = ["a", "b", "c"];
  await session.inspect.select(all);
  const call = vi.spyOn(client, "call");
  const { container } = render(() => (
    <InspectorPanel session={session} ui={noCommands} clipboard={stubClipboard().clipboard} />
  ));
  const components = (entity: string) =>
    client.call("world.get_components", { entity }).then((r) => r.components);
  const translations = () =>
    Promise.all(
      all.map(
        async (e) =>
          ((await components(e))["icicle.Transform"] as { translation: number[] }).translation,
      ),
    );
  const applied = () =>
    call.mock.calls.flatMap(([method, params]) =>
      method === "world.apply" ? [(params as { ops: unknown[] }).ops] : [],
    );
  return { session, container, components, translations, applied, all };
}

const mixed = (label: string) => enUS.inspector.mixedLabel({ label });

test("several selected show the Components they all have, under their count and the Active Entity's name", async () => {
  const { container } = await inspectThree();
  expect(screen.getByRole("heading").textContent).toBe(enUS.inspector.selectionCount({ count: 3 }));
  expect(container.querySelector("p[data-selection]")?.textContent).toBe("c");
  const shown = [...container.querySelectorAll("[data-component]")].map(
    (e) => (e as HTMLElement).dataset.component,
  );
  expect(shown).toContain("game.Look");
  expect(shown).toContain("icicle.Transform");
  // On the Active Entity alone.
  expect(shown).not.toContain("game.Spin");
});

test("a field the selected Entities differ in shows mixed, and an edit of another writes only that item to each, one Undo Group", async () => {
  const { session, translations, applied } = await inspectThree();
  const y = screen.getByLabelText(mixed("translation[1]")) as HTMLInputElement;
  expect(y.value).toBe("");
  expect(y.placeholder).toBe("—");
  const x = screen.getByLabelText("translation[0]") as HTMLInputElement;
  x.value = "5";
  fireEvent.change(x);
  await vi.waitFor(async () =>
    expect(await translations()).toEqual([
      [5, 2, 0],
      [5, 3, 0],
      [5, 4, 0],
    ]),
  );
  expect(applied()).toEqual([
    ["a", "b", "c"].map((entity) => ({
      op: "mutate",
      entity,
      components: { "icicle.Transform": { translation: { 0: 5 } } },
    })),
  ]);
  await session.undo.undo();
  expect(await translations()).toEqual([
    [1, 2, 0],
    [1, 3, 0],
    [1, 4, 0],
  ]);
});

test("dragging a mixed number starts from the Active Entity's and writes it to every one, one drag one Undo Group", async () => {
  const { session, components, all } = await inspectThree();
  const speeds = () =>
    Promise.all(
      all.map(async (e) => ((await components(e))["game.Look"] as { speed: number }).speed),
    );
  const name = screen
    .getAllByText("speed")
    .find((e) => e.closest("[data-component='game.Look']")) as Element;
  drag(name, 20);
  release();
  await vi.waitFor(async () => {
    const [a, b, c] = await speeds();
    expect(a).toBeCloseTo(5);
    expect(b).toBeCloseTo(5);
    expect(c).toBeCloseTo(5);
  });
  await session.undo.undo();
  expect(await speeds()).toEqual([1, 1, 3]);
  expect(session.undo.undoable()).toBe(false);
});

test("mixed choices, texts, sliders and colors show it, named as mixed", async () => {
  const { container } = await inspectThree();
  expect((screen.getByLabelText(mixed("mode")) as HTMLSelectElement).value).toBe("");
  expect((screen.getByLabelText(mixed("name")) as HTMLInputElement).placeholder).toBe("—");
  expect(screen.getByLabelText(mixed("fade"))).toBeTruthy();
  const range = screen.getByRole("slider", {
    name: mixed(enUS.inspector.sliderLabel({ field: "fade" })),
  }) as HTMLInputElement;
  // At the Active Entity's value.
  expect(range.valueAsNumber).toBeCloseTo(0.6);
  const swatch = screen.getByRole("button", {
    name: mixed(enUS.inspector.colorLabel({ field: "tint" })),
  });
  expect(swatch.dataset.mixed).toBe("");
  expect((screen.getByLabelText(mixed("tint")) as HTMLInputElement).placeholder).toBe("—");
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([]);
});

test("a mixed boolean is an indeterminate checkbox, which sets every one", () => {
  const commit = vi.fn();
  render(() => (
    <Field
      path="on"
      entities={new Map()}
      editor={{ kind: "boolean" }}
      value={MIXED}
      active={false}
      commit={commit}
    />
  ));
  const box = screen.getByLabelText(mixed("on")) as HTMLInputElement;
  expect(box.indeterminate).toBe(true);
  fireEvent.click(box);
  expect(commit).toHaveBeenCalledWith(true);
});

test("a mixed field set to the Active Entity's value is written to every one", async () => {
  const { components, all } = await inspectThree();
  const mode = screen.getByLabelText(mixed("mode")) as HTMLSelectElement;
  mode.value = "angry";
  fireEvent.change(mode);
  await vi.waitFor(async () => {
    for (const e of all) {
      expect(((await components(e))["game.Look"] as { mode: string }).mode).toBe("angry");
    }
  });
});

test("with several selected, Add Component inserts only where it is missing and Remove takes it off every one, each one Undo Group", async () => {
  const { session, components, applied, all } = await inspectThree();
  const { type, key, options } = openAddComponent();
  type("spin");
  expect(options()).toEqual(["game.Spin"]);
  key("Enter");
  await vi.waitFor(async () => expect(Object.keys(await components("a"))).toContain("game.Spin"));
  expect(applied().at(-1)).toEqual([
    { op: "insert", entity: "a", components: { "game.Spin": {} } },
    { op: "insert", entity: "b", components: { "game.Spin": {} } },
  ]);
  await session.inspect.select(all);
  flush();
  fireEvent.click(
    screen.getByRole("button", { name: enUS.inspector.componentMenu({ component: "game.Spin" }) }),
  );
  flush();
  fireEvent.click(
    screen.getByRole("menuitem", {
      name: enUS.inspector.removeComponent({ component: "game.Spin" }),
    }),
  );
  await vi.waitFor(async () => {
    for (const e of all) expect(Object.keys(await components(e))).not.toContain("game.Spin");
  });
  await session.undo.undo();
  for (const e of all) expect(Object.keys(await components(e))).toContain("game.Spin");
});

test("in the pseudo locale every text of the inspector comes from its messages", async () => {
  const { container, session } = await inspectWheel();
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([]);
  fireEvent.click(container.querySelector("[aria-haspopup=dialog]") as Element);
  flush();
  expect(untranslated(container)).toEqual([]);
  fireEvent.input(screen.getByRole("combobox"), { target: { value: "follow" } });
  flush();
  expect(untranslated(container)).toEqual([]);
  fireEvent.input(screen.getByRole("combobox"), { target: { value: "zzz" } });
  flush();
  expect(untranslated(container)).toEqual([]);
  await session.inspect.select(undefined);
  flush();
  expect(untranslated(container)).toEqual([]);
});
