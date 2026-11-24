// The inspector laid out by Chromium and driven by its pointer: its vector rows follow its width,
// and its sliders and color picker are dragged for real.
import {
  bounds,
  ComponentKind,
  color,
  component,
  createApp,
  createInspectionClient,
  definePlugin,
  f32,
  InspectionPlugin,
  serveInspection,
  slider,
  TransformPlugin,
  vec4f,
} from "@icicle-engine/core";
import { cleanup, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { commands } from "vitest/browser";
import type { Session } from "./app-sessions.ts";
import { componentClipboard } from "./component-clipboard.ts";
import { entityTree } from "./entity-tree.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { inspector } from "./inspector.ts";
import { InspectorPanel } from "./inspector-panel.tsx";
import type { CommandUi } from "./menu.tsx";
import { undoStack } from "./undo-stack.ts";

declare module "vitest/browser" {
  interface BrowserCommands {
    mouseDrag(
      selector: string,
      from: [number, number],
      to: [number, number],
      steps?: number,
    ): Promise<void>;
  }
}

afterEach(cleanup);

/** The inspector, `width` pixels wide, on an Entity with a Transform. */
async function inspectAt(width: number) {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { components: schemas } = await client.call("registry.schema");
  await client.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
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
  await session.inspect.select("crate");
  render(() => (
    <div style={{ width: `${width}px` }}>
      <InspectorPanel
        session={session}
        ui={{ mac: false } as CommandUi}
        clipboard={componentClipboard(navigator.clipboard, () => {})}
      />
    </div>
  ));
  const name = screen.getByText("rotation").getBoundingClientRect();
  const fields = ["rotation[0]", "rotation[3]"].map((label) =>
    screen.getByLabelText(label).getBoundingClientRect(),
  );
  return { name, fields };
}

test("in a narrow inspector a vector's numbers go under its name, each wide enough to read", async () => {
  const { name, fields } = await inspectAt(320);
  for (const field of fields) {
    expect(field.top).toBeGreaterThanOrEqual(name.bottom);
    expect(field.width).toBeGreaterThan(56);
  }
});

test("in a wide inspector a vector's numbers sit beside its name", async () => {
  const { name, fields } = await inspectAt(480);
  for (const field of fields) {
    expect(field.left).toBeGreaterThanOrEqual(name.right);
    expect(field.top).toBeLessThan(name.bottom);
  }
});

/**
 * The inspector in a panel 200 pixels high that clips all inside it, fixed or not, on an Entity whose
 * `game.Ball` has `friction` 0.2, slid from 0 to 1, and `tint`, a linear premultiplied color.
 */
async function inspectBall() {
  const game = definePlugin({
    name: "game",
    build: (app) =>
      void app.add(
        ComponentKind,
        component("game.Ball", 1, {
          friction: slider(bounds(f32, { min: 0 }), { min: 0, max: 1 }),
          tint: color(vec4f, { premultiplied: true }),
        }),
      ),
  });
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { components: schemas } = await client.call("registry.schema");
  await client.call("world.spawn_entity", {
    components: { "game.Ball": { friction: 0.2, tint: [0.5, 0, 0, 0.5] } },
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
  let panel!: HTMLDivElement;
  render(() => (
    <div
      ref={panel}
      style={{ width: "320px", height: "200px", overflow: "auto", contain: "paint" }}
    >
      <InspectorPanel
        session={session}
        ui={{ mac: false } as CommandUi}
        clipboard={componentClipboard(navigator.clipboard, () => {})}
      />
    </div>
  ));
  const ball = async () =>
    (await client.call("world.get_components", { entity: "ball" })).components["game.Ball"] as {
      friction: number;
      tint: number[];
    };
  return { session, panel, ball };
}

test("a slider dragged by the pointer moves its number, one drag one Undo Group", async () => {
  const { session, ball } = await inspectBall();
  const label = enUS.inspector.sliderLabel({ field: "friction" });
  await commands.mouseDrag(`[aria-label="${label}"]`, [0.2, 0.5], [0.9, 0.5]);
  await expect.poll(async () => (await ball()).friction).toBeGreaterThan(0.7);
  await session.undo.undo();
  expect((await ball()).friction).toBeCloseTo(0.2);
  expect(session.undo.undoable()).toBe(false);
});

test("the color picker opens whole over a panel too small for it, and a drag of its square is one Undo Group", async () => {
  const { session, panel, ball } = await inspectBall();
  screen.getByRole("button", { name: enUS.inspector.colorLabel({ field: "tint" }) }).click();
  flush();
  const dialog = screen.getByRole("dialog");
  const picker = dialog.getBoundingClientRect();
  expect(picker.bottom).toBeGreaterThan(panel.getBoundingClientRect().bottom);
  // Its lowest row is what the pointer meets there: the panel does not clip it.
  expect(dialog.contains(document.elementFromPoint(picker.left + 20, picker.bottom - 12))).toBe(
    true,
  );

  const square = enUS.inspector.saturationValue;
  await commands.mouseDrag(`[aria-label="${square}"]`, [0.5, 0.5], [0.9, 0.1]);
  await expect.poll(async () => (await ball()).tint[1]).toBeGreaterThan(0);
  expect((await ball()).tint[3]).toBe(0.5);
  await session.undo.undo();
  expect((await ball()).tint).toEqual([0.5, 0, 0, 0.5]);
  expect(session.undo.undoable()).toBe(false);
});
