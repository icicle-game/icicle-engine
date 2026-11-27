import { execFile } from "node:child_process";
import { mkdir, readFile, rm, rmdir, utimes, writeFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { type Nullable, type Optional, parseToml } from "@icicle-engine/core";
import type { HostApp } from "@icicle-engine/core/protocol-client";
import { enUS } from "@icicle-engine/editor/messages";
import { decode } from "fast-png";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, describe, expect, onTestFinished, test } from "vitest";
import { type EditorUi, editorUi, editorUiByScript } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

/** A Project whose Game paints the left half of its View magenta. */
const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const run = promisify(execFile);

let base: string;
let editor: ElectronApplication;
let page: Page;
let ui: EditorUi;

/** POSTs one JSON-RPC call to the Relay, the way an agent outside the Editor would. */
async function relayCall(path: string, method: string, params: object = {}): Promise<unknown> {
  const response = await fetch(`${base}${path}`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  const { result, error } = (await response.json()) as { result?: unknown; error?: unknown };
  if (error) throw new Error(JSON.stringify(error));
  return result;
}

/** Waits, for as long as the hook may take, until the page has announced the App `appId` to the Relay. */
async function untilAnnounced(appId: string): Promise<void> {
  for (;;) {
    const listed = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
    if (listed.some((l) => l.appId === appId)) return;
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
}

beforeAll(async () => {
  // From the default layout, with nothing left of an earlier run.
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  ({ editor, page, base } = await launchEditor({ project, pageQuery: "record&locale=en-US" }));
  ui = editorUi(page);
  await untilAnnounced("edit");
});

/** Rewrites the Game's `version.ts`, as a developer would while the Editor runs. */
const writeVersion = (source: string) => writeFile(`${project}/src/version.ts`, source);

afterAll(async () => {
  await editor?.close();
  await writeVersion("export const version = 1;\n");
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

test("the Editor page is cross-origin isolated", async () => {
  expect(await page.evaluate(() => crossOriginIsolated)).toBe(true);
});

test("a menu opened and closed 20 times leaves the GPU process, and with it the Apps' devices, running", async () => {
  await editor.evaluate(({ app }) => {
    const counted = globalThis as { gpuGone?: number };
    counted.gpuGone = 0;
    app.on("child-process-gone", (_event, { type }) => {
      if (type === "GPU") counted.gpuGone = (counted.gpuGone ?? 0) + 1;
    });
  });
  // A menu is a rounded panel with a blurred shadow, drawn by the GPU process.
  for (let i = 0; i < 20; i++) await ui.command("Undo").isEnabled();
  // A crash is reported to the main process a moment after the frame that caused it.
  await new Promise((resolve) => setTimeout(resolve, 1000));
  expect(await editor.evaluate(() => (globalThis as { gpuGone?: number }).gpuGone)).toBe(0);
});

test("the Editor opens the Project in an Edit App that agents see through the Relay", async () => {
  const apps = (await relayCall("/__icicle/rpc", "host.apps")) as object[];
  expect(apps).toContainEqual(expect.objectContaining({ appId: "edit", mode: "edit" }));
  const { total } = (await relayCall("/__icicle/rpc/edit", "world.query", {
    with: ["icicle.Camera"],
  })) as { total: number };
  expect(total).toBe(1);
});

const cli = fileURLToPath(new URL("../../cli/src/bin.ts", import.meta.url));

test("an agent finds the Editor by the Project's Endpoint File: icicle rpc --url auto reaches its Apps", async () => {
  const rpc = async (url: string, method: string) => {
    const args = [cli, "rpc", "--url", url, "--project", project, method];
    return JSON.parse((await run(process.execPath, args)).stdout);
  };
  expect(await rpc("auto/edit", "app.info")).toMatchObject({ mode: "edit" });
  expect(await rpc("auto", "host.apps")).toContainEqual(
    expect.objectContaining({ appId: "edit", mode: "edit" }),
  );
});

test("the status bar shows the mode and status of the App shown", async () => {
  await expect.poll(ui.appShown).toEqual({ mode: "edit", status: "running" });
});

test("render.screenshot of the Edit App through the Relay is not blank", async () => {
  const shot = await relayCall("/__icicle/rpc/edit", "render.screenshot", {
    path: ".icicle/out/editor.png",
  });
  expect(shot).toMatchObject({ likelyBlank: false });
});

/** The color in the middle of the left quarter of the viewport, which the Game paints magenta. */
const leftQuarter = async () => {
  const shot = decode(await ui.viewportCanvas().screenshot());
  const at =
    shot.channels * (Math.floor(shot.height / 2) * shot.width + Math.floor(shot.width / 4));
  return [...shot.data.slice(at, at + 3)];
};

test("the viewport shows the frame the Edit App presents", async () => {
  // The compositor may show the canvas a few frames after the App first presents to it.
  await expect.poll(leftQuarter).toEqual([255, 0, 255]);
});

/** An Entity's Components as an agent reads them through the Relay. */
const componentsOf = async (entity: string | number) =>
  (
    (await relayCall("/__icicle/rpc/edit", "world.get_components", { entity })) as {
      components: Record<string, Record<string, unknown>>;
    }
  ).components;

test("an Entity an agent spawns through the Relay is in the entity tree a frame later", async () => {
  const entity = await page.evaluate(async () => {
    const response = await fetch("/__icicle/rpc/edit", {
      method: "POST",
      body: JSON.stringify({
        jsonrpc: "2.0",
        id: 1,
        method: "world.spawn_entity",
        params: { components: { "icicle.Transform": {} } },
      }),
    });
    const { result } = (await response.json()) as { result: { entity: number } };
    await new Promise(requestAnimationFrame);
    return result.entity;
  });
  expect(await ui.treeEntity(entity).count()).toBe(1);
});

test("a Transform field changed in the inspector is what agents read through the Relay", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  await ui.treeRow("crate").click();
  const x = ui.inspected("icicle.Transform").getByLabel("translation[0]");
  await x.fill("3");
  await x.press("Enter");
  await expect
    .poll(async () => (await componentsOf("crate"))["icicle.Transform"]?.translation)
    .toEqual([3, 0, 0]);
});

test("a third-party Component is edited with no UI code of its own", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "fixture.Spin": {} },
    sceneId: "spinner",
  });
  await ui.treeRow("spinner").click();
  const spin = ui.inspected("fixture.Spin");
  await spin.getByLabel("speed").fill("2.5");
  await spin.getByLabel("speed").press("Enter");
  await spin.getByLabel("axis[1]").fill("1");
  await spin.getByLabel("axis[1]").press("Enter");
  await spin.getByLabel("mode").selectOption("once");
  await spin.getByLabel("label").fill("wheel");
  await spin.getByLabel("label").press("Enter");
  await expect
    .poll(async () => (await componentsOf("spinner"))["fixture.Spin"])
    .toEqual({ speed: 2.5, axis: [0, 1, 0], mode: "once", label: "wheel" });
});

test("an Entity field shows and takes a Scene Id, with the tree's Scene Ids to pick from", async () => {
  for (const sceneId of ["dock", "pier"]) {
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: { "icicle.Transform": {} },
      sceneId,
    });
  }
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {}, "icicle.ChildOf": { parent: "dock" } },
    sceneId: "boat",
  });
  await ui.treeRow("boat").click();
  const parent = ui.inspected("icicle.ChildOf").getByLabel("parent");
  await expect.poll(() => parent.inputValue()).toBe("dock");
  const options = await parent.evaluate((input: HTMLInputElement) =>
    [...(input.list?.options ?? [])].map((o) => o.value),
  );
  expect(options).toEqual(expect.arrayContaining(["dock", "pier", "boat"]));

  await parent.fill("pier");
  await parent.press("Enter");
  const { entity: pier } = (await relayCall("/__icicle/rpc/edit", "world.get_components", {
    entity: "pier",
  })) as { entity: number };
  await expect
    .poll(async () => (await componentsOf("boat"))["icicle.ChildOf"])
    .toEqual({ parent: pier });
});

test("Components are added and removed in the inspector", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "barrel",
  });
  await ui.treeRow("barrel").click();
  // Selecting is a read away; adding before it lands would add to the Entity selected before.
  await expect.poll(ui.selection).toBe("barrel");
  await ui.addComponent("fixture.Spin");
  await expect
    .poll(async () => (await componentsOf("barrel"))["fixture.Spin"])
    .toEqual({ speed: 0, axis: [0, 0, 0], mode: "loop", label: "" });

  await ui.componentMenu(
    "fixture.Spin",
    enUS.inspector.removeComponent({ component: "fixture.Spin" }),
  );
  await expect
    .poll(async () => Object.keys(await componentsOf("barrel")))
    .not.toContain("fixture.Spin");
});

test("Entities are spawned, reparented by drag and drop, and despawned in the entity tree", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "shelf",
  });
  await page.getByRole("button", { name: "Spawn Entity", exact: true }).click();
  // The Editor names what it spawns after its first Component.
  await expect.poll(() => ui.treeRow("Transform-1").count()).toBe(1);
  expect(Object.keys(await componentsOf("Transform-1"))).toContain("icicle.Transform");

  await ui.treeRow("Transform-1").dragTo(ui.treeRow("shelf"));
  const { entity: shelf } = (await relayCall("/__icicle/rpc/edit", "world.get_components", {
    entity: "shelf",
  })) as { entity: number };
  await expect
    .poll(async () => (await componentsOf("Transform-1"))["icicle.ChildOf"])
    .toEqual({ parent: shelf });

  await ui.treeRow("shelf").click();
  await page.getByRole("button", { name: "Despawn Entity", exact: true }).click();
  await expect.poll(() => ui.treeRow("shelf").count()).toBe(0);
  expect(await ui.treeRow("Transform-1").count()).toBe(0);
  await expect(componentsOf("Transform-1")).rejects.toThrow("icicle.no_entity");
});

const worldHash = async () =>
  ((await relayCall("/__icicle/rpc/edit", "world.hash")) as { hash: string }).hash;

test("dragging a number for 30 frames makes one Undo Group: one undo takes it all back", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "slider",
  });
  await ui.select("slider");
  const before = await worldHash();
  const box = await ui.inspected("icicle.Transform").getByLabel("translation[0]").boundingBox();
  if (!box) throw new Error("The translation[0] field is not shown.");
  const [x, y] = [box.x + box.width / 2, box.y + box.height / 2];
  await page.mouse.move(x, y);
  await page.mouse.down();
  for (let frame = 1; frame <= 30; frame++) {
    await page.mouse.move(x + frame * 4, y);
    await page.evaluate(() => new Promise(requestAnimationFrame));
  }
  await page.mouse.up();
  await expect
    .poll(async () => (await componentsOf("slider"))["icicle.Transform"]?.translation)
    .not.toEqual([0, 0, 0]);
  const after = await worldHash();

  await ui.command("Undo").click();
  await expect.poll(worldHash).toBe(before);
  await ui.command("Redo").click();
  await expect.poll(worldHash).toBe(after);
});

test("undoing a field another client has changed since asks; Force sets the undo target anyway", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "post",
  });
  await ui.select("post");
  const x = ui.inspected("icicle.Transform").getByLabel("translation[0]");
  await x.fill("4");
  await x.press("Enter");
  await expect
    .poll(async () => (await componentsOf("post"))["icicle.Transform"]?.translation)
    .toEqual([4, 0, 0]);
  await relayCall("/__icicle/rpc/edit", "world.mutate_components", {
    entity: "post",
    components: { "icicle.Transform": { translation: [9, 0, 0] } },
  });

  await ui.command("Undo").click();
  await expect
    .poll(() => page.getByRole("alertdialog").textContent())
    .toContain("post's icicle.Transform was changed by another client.");
  await page.getByRole("button", { name: "Force", exact: true }).click();
  await expect
    .poll(async () => (await componentsOf("post"))["icicle.Transform"]?.translation)
    .toEqual([0, 0, 0]);
});

test("a reloaded Scene Instance's subtree keeps the Selection, inspector and tree on the same Scene Id; undo and redo act on its new Entity", async () => {
  const file = `${project}/assets/scenes/bulb.iscene`;
  const writeScene = (components: object) =>
    writeFile(
      file,
      JSON.stringify({
        format: "icicle.scene@1",
        components: { "icicle.Transform": 1, "fixture.Spin": 1 },
        entities: [{ id: "bulb", components }],
      }),
    );
  const { cursor } = (await relayCall(editRpc, "asset.file_changes")) as { cursor: number };
  await writeScene({ "icicle.Transform": { translation: [1, 0, 0] } });
  onTestFinished(() => rm(file, { force: true }));
  // Once the App has heard of the new file, no later report of it reloads the spawned Scene.
  await expect
    .poll(async () => {
      const changes = await relayCall(editRpc, "asset.file_changes", { since: cursor });
      return (changes as { paths: string[] }).paths;
    })
    .toContain("scenes/bulb.iscene");
  const { entity: instance } = (await relayCall(editRpc, "world.spawn_entity", {
    components: { "icicle.SceneInstance": { scene: "icicle.scene:scenes/bulb.iscene" } },
    sceneId: "fixtures",
  })) as { entity: number };
  onTestFinished(async () => {
    await relayCall(editRpc, "world.despawn_entity", { entity: "fixtures" });
  });
  await expect.poll(() => ui.treeRow("bulb").count()).toBe(1);
  await ui.select("bulb");
  const x = ui.inspected("icicle.Transform").getByLabel("translation[0]");
  await x.fill("4");
  await x.press("Enter");
  const bulb = () =>
    relayCall(editRpc, "world.get_components", { entity: "fixtures/bulb" }) as Promise<{
      entity: number;
      components: Record<string, Record<string, unknown>>;
    }>;
  await expect
    .poll(async () => (await bulb()).components["icicle.Transform"]?.translation)
    .toEqual([4, 0, 0]);
  const before = (await bulb()).entity;

  // The edit goes into the Scene file, with a Component more, and the rewritten file takes effect anew.
  await writeScene({ "icicle.Transform": { translation: [4, 0, 0] }, "fixture.Spin": {} });
  await expect.poll(async () => (await bulb()).components["fixture.Spin"]).toBeDefined();
  const { entity } = await bulb();
  expect(entity).not.toBe(before);
  await expect.poll(() => ui.inspected("fixture.Spin").count()).toBe(1);
  expect(await ui.selection()).toBe("bulb");
  const current = ui.selectedTreeRow();
  expect(await current.textContent()).toBe("bulb");
  // Still a row under its Scene Instance's row.
  expect(
    await current.evaluate(
      (row, [instance, entity]) =>
        row.closest(`[data-entity="${instance}"] [data-entity="${entity}"]`) !== null,
      [instance, entity],
    ),
  ).toBe(true);

  await ui.command("Undo").click();
  await expect
    .poll(async () => (await bulb()).components["icicle.Transform"]?.translation)
    .toEqual([1, 0, 0]);
  await ui.command("Redo").click();
  await expect
    .poll(async () => (await bulb()).components["icicle.Transform"]?.translation)
    .toEqual([4, 0, 0]);
  expect(await page.getByRole("alertdialog").count()).toBe(0);
});

describe("the viewport", () => {
  interface View {
    window: Nullable<string>;
    override: boolean;
    mode: string;
    viewport: number[];
    view: number[];
    projection: number[];
  }
  /** The View on the window an editor camera overrides: the lowest-order one. */
  const windowView = async () =>
    ((await relayCall("/__icicle/rpc/edit", "render.view_info")) as { views: View[] }).views.find(
      (v) => v.window === "main",
    ) as View;
  /** Where a world point lands in a View: its window pixel and its normalized device coordinates. */
  function land({ view, projection, viewport: [, , w = 0, h = 0] }: View, point: number[]) {
    const times = (m: number[], v: number[]) =>
      [0, 1, 2, 3].map((r) => v.reduce((s, x, c) => s + (m[4 * c + r] as number) * x, 0));
    const [x = 0, y = 0, , clipW = 1] = times(projection, times(view, [...point, 1]));
    const ndc = [x / clipW, y / clipW];
    return { ndc, pixel: [((ndc[0] as number) + 1) * (w / 2), (1 - (ndc[1] as number)) * (h / 2)] };
  }
  const canvas = () => ui.viewportCanvas();
  /** The page position of a window pixel of the viewport. */
  async function onPage([x = 0, y = 0]: number[]): Promise<[number, number]> {
    const box = await canvas().boundingBox();
    const [, , w = 1, h = 1] = (await windowView()).viewport;
    if (!box) throw new Error("The viewport is not shown.");
    return [box.x + (x * box.width) / w, box.y + (y * box.height) / h];
  }
  const nextFrame = () => page.evaluate(() => new Promise(requestAnimationFrame));

  // A 2 m square Sprite 2 m right of the origin, under a 2D Camera at the origin.
  beforeAll(async () => {
    await relayCall("/__icicle/rpc/edit", "world.mutate_components", {
      entity: "camera",
      components: { "icicle.Camera": { path: "icicle.2d" } },
    });
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: {
        "icicle.Transform": { translation: [2, 0, 0] },
        "icicle.Sprite": { color: [0.5, 0.5, 0.5, 1], size: [2, 2] },
      },
      sceneId: "tile",
    });
    // The pixels these tests count are the scene's, the Highlight's and the Gizmo's alone: the
    // ground grid's x axis is the Gizmo's red.
    await ui.command(enUS.commands.viewGrid).click();
  });

  /** The pixels of the default Highlight color, orange, in a screenshot. */
  const outline = async () => {
    await relayCall("/__icicle/rpc/edit", "render.screenshot", {
      path: ".icicle/out/pick.png",
    });
    const shot = decode(await readFile(`${project}/.icicle/out/pick.png`));
    const pixels: number[][] = [];
    for (let i = 0; i < shot.width * shot.height; i++) {
      const [r, g, b] = shot.data.subarray(shot.channels * i, shot.channels * i + 3);
      if (r === 255 && Math.abs((g as number) - 128) <= 2 && b === 0) {
        pixels.push([i % shot.width, Math.floor(i / shot.width)]);
      }
    }
    return pixels;
  };

  test("clicking a Sprite in the viewport selects it, and render.screenshot shows it outlined", async () => {
    expect(await outline()).toEqual([]);

    const view = await windowView();
    await page.mouse.click(...(await onPage(land(view, [2, 0, 0]).pixel)));
    await expect.poll(ui.selection).toBe("tile");

    await expect.poll(async () => (await outline()).length).toBeGreaterThan(100);
    // Every outline pixel is just outside the Sprite's edge.
    const [left = 0, top = 0] = land(view, [1, 1, 0]).pixel;
    const [right = 0, bottom = 0] = land(view, [3, -1, 0]).pixel;
    for (const [x = 0, y = 0] of await outline()) {
      const inside = x >= left + 1 && x < right - 1 && y >= top + 1 && y < bottom - 1;
      const near = x >= left - 4 && x < right + 4 && y >= top - 4 && y < bottom + 4;
      expect({ x, y, inside, near }).toEqual({ x, y, inside: false, near: true });
    }
  });

  test("Shift+click on a second Sprite adds it to the Selection as its Active Entity, and both are outlined", async () => {
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: {
        "icicle.Transform": { translation: [-2, 0, 0] },
        "icicle.Sprite": { color: [0.5, 0.5, 0.5, 1], size: [2, 2] },
      },
      sceneId: "left-tile",
    });
    onTestFinished(async () => {
      await relayCall("/__icicle/rpc/edit", "world.despawn_entity", { entity: "left-tile" });
    });
    await ui.select("tile");
    const view = await windowView();
    await page.keyboard.down("Shift");
    await page.mouse.click(...(await onPage(land(view, [-2, 0, 0]).pixel)));
    await page.keyboard.up("Shift");

    await expect.poll(ui.selection).toBe("left-tile");
    await expect.poll(() => ui.selectedTreeRow().count()).toBe(2);
    const [middle = 0] = land(view, [0, 0, 0]).pixel;
    await expect
      .poll(async () => {
        const pixels = await outline();
        return [pixels.some(([x = 0]) => x < middle), pixels.some(([x = 0]) => x > middle)];
      })
      .toEqual([true, true]);
  });

  test("dragging the Gizmo's x handle changes only translation[0], and one undo takes the drag back", async () => {
    await ui.select("tile");
    const before = (await componentsOf("tile"))["icicle.Transform"];
    const hash = await worldHash();
    const view = await windowView();
    // 40 window pixels along the x handle, which starts at the Sprite's center.
    const [x, y] = land(view, [2, 0, 0]).pixel as [number, number];
    const [fromX, fromY] = await onPage([x + 40, y]);
    const [toX] = await onPage([x + 140, y]);
    await page.mouse.move(fromX, fromY);
    await page.mouse.down();
    for (let frame = 1; frame <= 30; frame++) {
      // Drifting off the axis too: only the part along it counts.
      await page.mouse.move(fromX + ((toX - fromX) * frame) / 30, fromY + frame);
      await nextFrame();
    }
    await page.mouse.up();

    // 100 window pixels at the View's scale.
    const moved = 100 / (((view.projection[0] as number) * (view.viewport[2] as number)) / 2);
    await expect
      .poll(
        async () =>
          (
            (await componentsOf("tile"))["icicle.Transform"]?.translation as Optional<number[]>
          )?.[0],
      )
      .toBeCloseTo(2 + moved, 1);
    const after = (await componentsOf("tile"))["icicle.Transform"] as { translation: number[] };
    expect(after).toEqual({ ...before, translation: [after.translation[0], 0, 0] });

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  /** An Entity's world position, from its GlobalTransform as agents read it through the Relay. */
  const worldPosition = async (entity: string) => {
    const global = (await componentsOf(entity))["icicle.GlobalTransform"] as { matrix: number[] };
    return [3, 7, 11].map((i) => global.matrix[i] as number);
  };
  /** Drags with the left button from one window pixel to another over 10 frames. */
  async function drag(from: number[], to: number[]): Promise<void> {
    const [fromX, fromY] = await onPage(from);
    const [toX, toY] = await onPage(to);
    await page.mouse.move(fromX, fromY);
    await page.mouse.down();
    for (let frame = 1; frame <= 10; frame++) {
      await page.mouse.move(
        fromX + ((toX - fromX) * frame) / 10,
        fromY + ((toY - fromY) * frame) / 10,
      );
      await nextFrame();
    }
    await page.mouse.up();
  }
  /** How far 100 window pixels reach in a 2D View, in meters. */
  const hundredPixels = (view: View) =>
    100 / (((view.projection[0] as number) * (view.viewport[2] as number)) / 2);
  /** A quarter turn about +Z, as a quaternion. */
  const quarterTurn = [0, 0, Math.SQRT1_2, Math.SQRT1_2];

  test("under a turned, stretched parent, dragging the x handle moves the child along world x as far as the pointer went; one undo takes it back", async () => {
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: {
        "icicle.Transform": { translation: [-2, 0, 0], rotation: quarterTurn, scale: [2, 0.5, 1] },
      },
      sceneId: "frame",
    });
    // Half a meter along the parent's x, which is 1 m up world y: at (-2, 1, 0).
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: {
        "icicle.Transform": { translation: [0.5, 0, 0], rotation: quarterTurn },
        "icicle.ChildOf": { parent: "frame" },
      },
      sceneId: "rider",
    });
    await expect
      .poll(async () => (await worldPosition("rider")).map((v) => v.toFixed(3)))
      .toEqual(["-2.000", "1.000", "0.000"]);
    await ui.select("rider");
    const hash = await worldHash();
    const view = await windowView();
    const [x, y] = land(view, [-2, 1, 0]).pixel as [number, number];
    // 100 window pixels along the x handle, drifting off it too.
    await drag([x + 40, y], [x + 140, y + 10]);

    await expect
      .poll(async () => (await worldPosition("rider"))[0])
      .toBeCloseTo(-2 + hundredPixels(view), 1);
    const [, worldY, worldZ] = await worldPosition("rider");
    expect(worldY).toBeCloseTo(1, 4);
    expect(worldZ).toBeCloseTo(0, 4);

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  test("on local axes, the child's handles run along its own axes, and dragging one moves it along that axis", async () => {
    await ui.select("rider");
    await ui.command("Local Gizmo Axes").click();
    const view = await windowView();
    // The rider's own x, a quarter turn on from its parent's, points along world -x: its handle runs left.
    const [x, y] = land(view, [-2, 1, 0]).pixel as [number, number];
    await drag([x - 40, y], [x - 140, y]);

    await expect
      .poll(async () => (await worldPosition("rider"))[0])
      .toBeCloseTo(-2 - hundredPixels(view), 1);
    const [, worldY, worldZ] = await worldPosition("rider");
    expect(worldY).toBeCloseTo(1, 4);
    expect(worldZ).toBeCloseTo(0, 4);
  });

  test("with two Entities selected, the Gizmo sits midway between them, and dragging its x handle moves both as far; one undo takes both back", async () => {
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: {
        "icicle.Transform": { translation: [-2, 0, 0] },
        "icicle.Sprite": { color: [0.5, 0.5, 0.5, 1], size: [2, 2] },
      },
      sceneId: "left-tile",
    });
    onTestFinished(async () => {
      await relayCall("/__icicle/rpc/edit", "world.despawn_entity", { entity: "left-tile" });
    });
    await ui.select("tile");
    const view = await windowView();
    await page.keyboard.down("Shift");
    await page.mouse.click(...(await onPage(land(view, [-2, 0, 0]).pixel)));
    await page.keyboard.up("Shift");
    await expect.poll(() => ui.selectedTreeRow().count()).toBe(2);
    const hash = await worldHash();
    const [x, y] = land(view, [0, 0, 0]).pixel as [number, number];
    await drag([x + 40, y], [x + 140, y]);

    const across = async (entity: string) =>
      ((await componentsOf(entity))["icicle.Transform"] as { translation: number[] }).translation;
    await expect
      .poll(async () => (await across("tile"))[0])
      .toBeCloseTo(2 + hundredPixels(view), 1);
    expect((await across("left-tile"))[0]).toBeCloseTo(-2 + hundredPixels(view), 1);
    expect([(await across("tile"))[1], (await across("left-tile"))[1]]).toEqual([0, 0]);

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  test("with a parent and its child both selected, the Gizmo sits at the mean of every selected Entity's position, and the drag moves the parent alone, which carries its child", async () => {
    const sprite = { color: [0.5, 0.5, 0.5, 1], size: [2, 2] };
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: { "icicle.Transform": { translation: [-2.5, 0, 0] }, "icicle.Sprite": sprite },
      sceneId: "outer-tile",
    });
    await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
      components: {
        "icicle.Transform": { translation: [0.5, 0, 0] },
        "icicle.ChildOf": { parent: "outer-tile" },
        "icicle.Sprite": sprite,
      },
      sceneId: "inner-tile",
    });
    onTestFinished(async () => {
      await relayCall("/__icicle/rpc/edit", "world.despawn_entity", { entity: "outer-tile" });
    });
    await expect
      .poll(async () => (await worldPosition("inner-tile")).map((v) => v.toFixed(3)))
      .toEqual(["-2.000", "0.000", "0.000"]);
    await ui.select("tile");
    const view = await windowView();
    // outer-tile is 2.5 m left of the origin and inner-tile, in its parent, 2 m left. Each is
    // clicked where the other does not cover it, once both have rendered.
    const picked = async (at: number[]) => {
      const [x, y] = land(view, at).pixel as [number, number];
      return (
        (await relayCall("/__icicle/rpc/edit", "render.pick", {
          x: Math.round(x),
          y: Math.round(y),
        })) as {
          sceneId?: string;
        }
      ).sceneId;
    };
    await expect.poll(async () => await picked([-3.25, 0, 0])).toBe("outer-tile");
    await expect.poll(() => ui.treeRow("outer-tile").count()).toBe(1);
    await page.keyboard.down("Shift");
    await page.mouse.click(...(await onPage(land(view, [-3.25, 0, 0]).pixel)));
    await expect.poll(() => ui.selectedTreeRow().count()).toBe(2);
    await page.mouse.click(...(await onPage(land(view, [-1.25, 0, 0]).pixel)));
    await expect.poll(() => ui.selectedTreeRow().count()).toBe(3);
    await page.keyboard.up("Shift");
    const hash = await worldHash();
    // The mean of 2, -2.5 and -2: not the mean of the two the drag moves, which is 0.25 m left of
    // the origin. The handle is taken near its origin, where that other Gizmo's does not reach.
    const [x, y] = land(view, [-5 / 6, 0, 0]).pixel as [number, number];
    await drag([x + 10, y], [x + 110, y]);

    const translation = async (entity: string) =>
      ((await componentsOf(entity))["icicle.Transform"] as { translation: number[] }).translation;
    const worldX = async (entity: string) =>
      ((await componentsOf(entity))["icicle.GlobalTransform"] as { matrix: number[] }).matrix[3];
    await expect
      .poll(async () => (await translation("tile"))[0])
      .toBeCloseTo(2 + hundredPixels(view), 1);
    expect((await translation("outer-tile"))[0]).toBeCloseTo(-2.5 + hundredPixels(view), 1);
    // The drag leaves the child's own Transform alone: its parent carries it.
    expect((await translation("inner-tile"))[0]).toBeCloseTo(0.5, 6);
    await expect.poll(() => worldX("inner-tile")).toBeCloseTo(-2 + hundredPixels(view), 1);

    // One Undo Group for the three: the tile is left where the tests after this take it to be.
    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  test("the Gizmo starts on Move; Q, Select, hides it, where a click still picks; W brings it back", async () => {
    /** The pixels of the x handle's color, red, in a screenshot. */
    const red = async () => {
      await relayCall("/__icicle/rpc/edit", "render.screenshot", { path: ".icicle/out/gizmo.png" });
      const shot = decode(await readFile(`${project}/.icicle/out/gizmo.png`));
      let count = 0;
      for (let i = 0; i < shot.width * shot.height; i++) {
        const [r = 0, g = 0, b = 0] = shot.data.subarray(shot.channels * i, shot.channels * i + 3);
        if (Math.abs(r - 0xff) + Math.abs(g - 0x5a) + Math.abs(b - 0x5f) <= 6) count++;
      }
      return count;
    };
    expect(await ui.command("Move").pressed()).toBe("true");
    await ui.select("tile");
    // Away from the handles, so none shows lighter under the pointer.
    const box = await canvas().boundingBox();
    if (!box) throw new Error("The viewport is not shown.");
    await page.mouse.move(box.x + 2, box.y + box.height - 2);
    await expect.poll(red).toBeGreaterThan(20);

    await canvas().focus();
    await page.keyboard.press("q");
    expect(await ui.command("Select").pressed()).toBe("true");
    await expect.poll(red).toBe(0);
    await ui.select("camera");
    await page.mouse.click(...(await onPage(land(await windowView(), [2, 0, 0]).pixel)));
    await expect.poll(ui.selection).toBe("tile");

    await page.keyboard.press("w");
    expect(await ui.command("Move").pressed()).toBe("true");
    await expect.poll(red).toBeGreaterThan(20);
  });

  /** The tile's Transform as agents read it through the Relay. */
  const tileTransform = async () =>
    (await componentsOf("tile"))["icicle.Transform"] as {
      translation: number[];
      rotation: number[];
      scale: number[];
    };
  /** The window pixel `degrees` counterclockwise round `center`, 80 pixels out: on the Gizmo's rings. */
  const onRing = ([x = 0, y = 0]: number[], degrees: number) => [
    x + 80 * Math.cos((degrees * Math.PI) / 180),
    y - 80 * Math.sin((degrees * Math.PI) / 180),
  ];

  test("on E, dragging the z ring a quarter turn counterclockwise turns the tile a quarter turn about z; one undo takes it back", async () => {
    await ui.select("tile");
    await canvas().focus();
    await page.keyboard.press("e");
    expect(await ui.command("Rotate").pressed()).toBe("true");
    const before = await tileTransform();
    const hash = await worldHash();
    const center = land(await windowView(), [2, 0, 0]).pixel;
    await drag(onRing(center, 45), onRing(center, 135));

    await expect.poll(async () => (await tileTransform()).rotation[3]).toBeCloseTo(Math.SQRT1_2, 1);
    const after = await tileTransform();
    expect(after).toEqual({ ...before, rotation: after.rotation });
    const [qx = 0, qy = 0, qz = 0] = after.rotation;
    expect([qx, qy]).toEqual([0, 0]);
    expect(qz).toBeCloseTo(Math.SQRT1_2, 1);

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  test("with Ctrl held, dragging the z ring 62° turns the tile by whole 15° steps: 60°; one undo takes it back", async () => {
    await ui.select("tile");
    await canvas().focus();
    await page.keyboard.press("e");
    const hash = await worldHash();
    const center = land(await windowView(), [2, 0, 0]).pixel;
    await page.keyboard.down("Control");
    try {
      await drag(onRing(center, 45), onRing(center, 107));
    } finally {
      await page.keyboard.up("Control");
    }

    const degrees = async () => {
      const [, , qz = 0, qw = 1] = (await tileTransform()).rotation;
      return (2 * Math.atan2(qz, qw) * 180) / Math.PI;
    };
    await expect.poll(degrees).toBeCloseTo(60, 3);

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  test("on R, dragging the x tip a handle's length further doubles scale[0] alone", async () => {
    await ui.select("tile");
    await canvas().focus();
    await page.keyboard.press("r");
    expect(await ui.command("Scale").pressed()).toBe("true");
    const before = await tileTransform();
    const hash = await worldHash();
    const [x = 0, y = 0] = land(await windowView(), [2, 0, 0]).pixel;
    await drag([x + 80, y], [x + 160, y]);

    await expect.poll(async () => (await tileTransform()).scale[0]).toBeCloseTo(2, 1);
    const after = await tileTransform();
    expect(after).toEqual({ ...before, scale: [after.scale[0], 1, 1] });

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  test("on W, dragging the xy square moves the tile in that plane alone; one undo takes it back", async () => {
    await ui.select("tile");
    await ui.command("Move").click();
    const before = await tileTransform();
    const hash = await worldHash();
    const view = await windowView();
    const [x = 0, y = 0] = land(view, [2, 0, 0]).pixel;
    // The square is 16 to 36 pixels right of and above the center.
    await drag([x + 26, y - 26], [x + 126, y - 76]);

    const meters = hundredPixels(view);
    await expect
      .poll(async () => (await tileTransform()).translation[0])
      .toBeCloseTo(2 + meters, 1);
    const after = await tileTransform();
    expect(after).toEqual({ ...before, translation: after.translation });
    expect(after.translation[1]).toBeCloseTo(meters / 2, 1);
    expect(after.translation[2]).toBe(0);

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(hash);
  });

  test("moving the editor camera changes the View it looks through, not the World Hash", async () => {
    const hash = await worldHash();
    const start = await windowView();
    const box = await canvas().boundingBox();
    if (!box) throw new Error("The viewport is not shown.");
    const [cx, cy] = [box.x + box.width / 2, box.y + box.height / 2];
    // Orbit with the right button, pan with the middle one, then zoom with the wheel.
    for (const button of ["right", "middle"] as const) {
      await page.mouse.move(cx, cy);
      await page.mouse.down({ button });
      for (let frame = 1; frame <= 10; frame++) {
        await page.mouse.move(cx + frame * 5, cy + frame * 3);
        await nextFrame();
      }
      await page.mouse.up({ button });
    }
    await page.mouse.wheel(0, 200);
    await expect
      .poll(async () => {
        const v = await windowView();
        return v.override && v.view.some((x, i) => Math.abs(x - (start.view[i] as number)) > 1e-3);
      })
      .toBe(true);
    expect(await worldHash()).toBe(hash);

    // F focuses on the Selection: its center comes to the middle of the View.
    await ui.select("tile");
    await canvas().focus();
    await page.keyboard.press("f");
    await expect
      .poll(async () => land(await windowView(), [2, 0, 0]).ndc.map((v) => Math.abs(v) < 1e-3))
      .toEqual([true, true]);
    expect(await worldHash()).toBe(hash);
  });

  test("the viewport sizes the window to its panel", async () => {
    /** The canvas's size in device pixels, and the window size the View has. */
    const sizes = async () => ({
      panel: await canvas().evaluate((c) =>
        [c.clientWidth, c.clientHeight].map((v) => Math.round(v * devicePixelRatio)),
      ),
      window: (await windowView()).viewport.slice(2),
    });
    const before = await sizes();
    await editor.evaluate(({ BrowserWindow }) => {
      const [window] = BrowserWindow.getAllWindows();
      const [width = 0, height = 0] = window?.getSize() ?? [];
      window?.setSize(width - 200, height - 100);
    });
    await expect.poll(async () => (await sizes()).panel).not.toEqual(before.panel);
    const { panel } = await sizes();
    // The resize waits for the panel to settle, then takes a Step.
    await expect.poll(async () => (await sizes()).window).toEqual(panel);
  });

  test("a View Mode picked in the header's menu is the mode render.view_info reports, and the picture changes; Alt+1 brings Lit back", async () => {
    /** A pixel of the Sprite off the Gizmo's handles, as render.screenshot has it. */
    const sprite = async () => {
      await relayCall("/__icicle/rpc/edit", "render.screenshot", { path: ".icicle/out/mode.png" });
      const shot = decode(await readFile(`${project}/.icicle/out/mode.png`));
      const [x = 0, y = 0] = land(await windowView(), [2.5, 0.5, 0]).pixel.map(Math.floor);
      const i = shot.channels * (y * shot.width + x);
      return [...shot.data.subarray(i, i + 3)];
    };
    expect((await windowView()).mode).toBe("lit");
    const lit = await sprite();

    await ui.viewMode(enUS.commands.viewModeInstances);
    await expect.poll(async () => (await windowView()).mode).toBe("instances");
    await expect.poll(sprite).not.toEqual(lit);

    await canvas().focus();
    await page.keyboard.press("Alt+1");
    await expect.poll(async () => (await windowView()).mode).toBe("lit");
    await expect.poll(sprite).toEqual(lit);
  });

  test("a row's eye hides its Entity in the viewport alone, where a click then picks nothing; H, Shift+H and Alt+H in the tree work it too; the World, Scene and Undo stay as they were", async () => {
    await ui.select("tile");
    const { translation } = (await componentsOf("tile"))["icicle.Transform"] as {
      translation: number[];
    };
    const [hash, unsaved, undoable] = [
      await worldHash(),
      await ui.unsaved(),
      await ui.command("Undo").isEnabled(),
    ];
    /** The Entity `render.pick` finds at the tile's center, if any. */
    const picked = async () => {
      const [x = 0, y = 0] = land(await windowView(), translation).pixel;
      const hit = (await relayCall("/__icicle/rpc/edit", "render.pick", {
        x: Math.floor(x),
        y: Math.floor(y),
      })) as Nullable<{ entity: number }>;
      return hit?.entity ?? null;
    };
    const { entity: tile } = (await relayCall("/__icicle/rpc/edit", "world.get_components", {
      entity: "tile",
    })) as { entity: number };
    const isolate = ui.command(enUS.commands.viewToggleIsolate);
    expect(await picked()).toBe(tile);

    await ui.treeEye("tile").click();
    await expect.poll(picked).toBe(null);
    await expect.poll(ui.selection).toBe("tile");
    await page.mouse.click(...(await onPage(land(await windowView(), translation).pixel)));
    await expect.poll(() => ui.selectedTreeRow().count()).toBe(0);

    await ui.select("tile");
    await page.keyboard.press("h");
    await expect.poll(picked).toBe(tile);
    await page.keyboard.press("Shift+H");
    await expect.poll(isolate.pressed).toBe("true");
    await page.keyboard.press("h");
    await expect.poll(picked).toBe(null);
    await page.keyboard.press("Alt+H");
    await expect.poll(isolate.pressed).toBe("false");
    await expect.poll(picked).toBe(tile);

    expect(await worldHash()).toBe(hash);
    expect(await ui.unsaved()).toBe(unsaved);
    expect(await ui.command("Undo").isEnabled()).toBe(undoable);
  });
});

const saved = ".icicle/test/saved.iscene";

/** The title of the Editor's window, as the OS shows it. */
const windowTitle = () =>
  editor.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0]?.getTitle());

test("a Scene saved as a file runs headless to the same World Hash, and undoing to the save point leaves nothing unsaved; the window's title follows its name and changes", async () => {
  await editor.evaluate(({ dialog }, filePath) => {
    dialog.showSaveDialog = (async (_: unknown, options: { filters?: unknown }) => {
      (globalThis as { filters?: unknown }).filters = options.filters;
      return { canceled: false, filePath };
    }) as typeof dialog.showSaveDialog;
  }, `${project}/${saved}`);
  await expect.poll(ui.unsaved).toBe("true");
  await ui.command("Save As…").click();
  await expect.poll(ui.unsaved).toBe("false");
  expect(await editor.evaluate(() => (globalThis as { filters?: unknown }).filters)).toEqual([
    { name: "Scene", extensions: ["iscene"] },
  ]);
  await expect.poll(windowTitle).toBe("saved.iscene — icicle editor");
  const { stdout } = await run(process.execPath, [
    ...[cli, "run", project, "--scene", `${project}/${saved}`, "--frames", "0"],
  ]);
  expect(JSON.parse(stdout).worldHash).toBe(await worldHash());

  await ui.select("post");
  const x = ui.inspected("icicle.Transform").getByLabel("translation[0]");
  await x.fill("2");
  await x.press("Enter");
  await expect.poll(ui.unsaved).toBe("true");
  await expect.poll(windowTitle).toBe("saved.iscene • — icicle editor");
  await ui.command("Undo").click();
  await expect.poll(ui.unsaved).toBe("false");
});

test("a command that fails shows its error in the status bar, which opens the Console on the same message", async () => {
  const outside = "/elsewhere/lost.iscene";
  await editor.evaluate(({ dialog }, filePath) => {
    dialog.showSaveDialog = async () => ({ canceled: false, filePath });
  }, outside);
  onTestFinished(async () => {
    await editor.evaluate(({ dialog }, filePath) => {
      dialog.showSaveDialog = async () => ({ canceled: false, filePath });
    }, `${project}/${saved}`);
    await ui.tab("Assets").click();
  });
  await ui.command("Save As…").click();
  const error = ui.statusError();
  const message = enUS.shell.outsideProjectError({ path: outside });
  await expect.poll(() => error.textContent()).toBe(message);
  expect(await error.getAttribute("title")).toBe(message);

  await error.click();
  await expect.poll(() => ui.consoleMessage(message).count()).toBe(1);
  await expect.poll(ui.focusedPanel).toBe("console");
});

test("during Play, File › Save saves the Edit World, not the Play World", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "edit-only",
  });
  await expect.poll(ui.unsaved).toBe("true");
  const edited = await worldHash();
  await ui.command("Run").click();
  await expect.poll(ui.appShown).toEqual({ mode: "play", status: "running" });
  await relayCall("/__icicle/rpc/play", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "play-only",
  });

  await ui.menu(enUS.shell.menuFile, enUS.commands.sceneSave);
  await expect.poll(ui.unsaved).toBe("false");
  const file = await readFile(`${project}/${saved}`, "utf8");
  expect(file).toContain("edit-only");
  expect(file).not.toContain("play-only");
  const { stdout } = await run(process.execPath, [
    ...[cli, "run", project, "--scene", `${project}/${saved}`, "--frames", "0"],
  ]);
  expect(JSON.parse(stdout).worldHash).toBe(edited);

  await ui.command("Stop").click();
  await expect.poll(ui.appShown).toMatchObject({ mode: "edit" });
});

test("the Command Palette runs a command typed into it: save, then Enter saves the Scene", async () => {
  await ui.select("post");
  await ui.enter(ui.inspected("icicle.Transform").getByLabel("translation[0]"), "3");
  await expect.poll(ui.unsaved).toBe("true");
  await page.keyboard.press("Control+Shift+P");
  await page.keyboard.type("save");
  await page.keyboard.press("Enter");
  await expect.poll(ui.unsaved).toBe("false");
});

test("one edit by the keyboard alone: an Entity picked in the tree, a field changed in the inspector, saved from the menu bar, then Run and Stop", async () => {
  const focused = () =>
    page.evaluate(() => {
      const at = document.activeElement;
      return at?.getAttribute("aria-label") ?? at?.textContent ?? "";
    });
  /** Presses `key` until the focus is on `name`. */
  const pressTo = async (key: string, name: string) => {
    for (let i = 0; i < 40 && (await focused()) !== name; i++) await page.keyboard.press(key);
    expect(await focused()).toBe(name);
  };
  await page.keyboard.press("Control+1");
  // Past the filter, its type menu and the isolate button to the row that takes the Tab, then up
  // to the first row.
  await pressTo("Tab", enUS.commands.viewToggleIsolate);
  await page.keyboard.press("Tab");
  await page.keyboard.press("Home");
  await pressTo("ArrowDown", "post");
  await page.keyboard.press("Enter");
  await expect.poll(ui.selection).toBe("post");

  await page.keyboard.press("Control+3");
  await pressTo("Tab", "translation[0]");
  await page.keyboard.type("5");
  await page.keyboard.press("Enter");
  await expect.poll(ui.unsaved).toBe("true");

  await page.keyboard.press("F10");
  expect(await focused()).toBe(enUS.shell.menuFile);
  await page.keyboard.press("ArrowDown");
  await pressTo("ArrowDown", enUS.commands.sceneSave);
  await page.keyboard.press("Enter");
  await expect.poll(ui.unsaved).toBe("false");
  // Back where the edit was made.
  expect(await focused()).toBe("translation[0]");

  await page.keyboard.press("F5");
  await expect.poll(ui.appShown).toEqual({ mode: "play", status: "running" });
  await page.keyboard.press("F5");
  await expect.poll(ui.appShown).toMatchObject({ mode: "edit" });
});

test("the tree's type menu filters it to the Cameras, then back to every Entity", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "lamp",
  });
  await expect.poll(() => ui.treeRow("lamp").count()).toBe(1);
  await ui.filterTreeByType(enUS.tree.kindCamera);
  await expect.poll(() => ui.treeRow("lamp").count()).toBe(0);
  expect(await ui.treeRow("camera").getAttribute("aria-description")).toBe(enUS.tree.kindCamera);
  await ui.filterTreeByType(enUS.tree.kindCamera);
  await expect.poll(() => ui.treeRow("lamp").count()).toBe(1);
  await relayCall("/__icicle/rpc/edit", "world.despawn_entity", { entity: "lamp" });
});

test("a tree row's context menu duplicates its Entity, which one undo takes back", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": { translation: [1, 2, 3] } },
    sceneId: "lantern",
  });
  await expect.poll(() => ui.treeRow("lantern").count()).toBe(1);
  await ui.treeMenu("lantern", enUS.commands.entityDuplicate);
  await expect.poll(ui.selection).toBe("lantern-1");
  expect((await componentsOf("lantern-1"))["icicle.Transform"]?.translation).toEqual([1, 2, 3]);
  // The menu gave the focus back to the row, where the chord undoes in the World.
  await page.keyboard.press("Control+Z");
  await expect.poll(() => ui.treeRow("lantern-1").count()).toBe(0);
  // From the keyboard too, at the row.
  await ui.treeRow("lantern").focus();
  await page.keyboard.press("Shift+F10");
  await expect.poll(() => ui.openMenu().getAttribute("aria-label")).toBe(enUS.tree.actionsLabel);
  await page.keyboard.press("Escape");
  await expect.poll(() => ui.openMenu().count()).toBe(0);
});

test("an image dragged from the asset browser onto a Sprite's texture is the reference agents read", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Sprite": {} },
    sceneId: "crate-sprite",
  });
  await ui.treeRow("crate-sprite").click();
  await ui
    .assetRow("sprites/crate.png")
    .dragTo(ui.inspected("icicle.Sprite").getByLabel("texture"));
  await expect
    .poll(async () => (await componentsOf("crate-sprite"))["icicle.Sprite"]?.texture)
    .toBe("icicle.texture:sprites/crate.png");
});

test("the asset browser shows a file's Thumbnail as agents get it from render.thumbnail, and the new one after its Asset reloads", async () => {
  const edit = "/__icicle/rpc/edit";
  const file = `${project}/assets/sprites/crate.png`;
  const ref = "icicle.texture:sprites/crate.png";
  const original = await readFile(file);
  onTestFinished(async () => {
    await writeFile(file, original);
    await relayCall(edit, "asset.reload", { ref });
  });
  // Waits until the Thumbnail is shown; the test's timeout, or a poll's, ends the wait.
  const shown = () =>
    ui
      .assetRow("sprites/crate.png")
      .locator("img[data-thumbnail]")
      .getAttribute("src", { timeout: 0 });
  const drawn = async () => {
    const thumbnail = await relayCall(edit, "render.thumbnail", {
      ref,
      size: 64,
      inline: "preview",
    });
    return `data:image/png;base64,${(thumbnail as { preview: { base64: string } }).preview.base64}`;
  };
  const before = await shown();
  expect(before).toBe(await drawn());

  // A green 4×4 image in place of the crate, which an agent reloads.
  const green =
    "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAFUlEQVR4nGNkOMHwnwEJMDGgAcICAHSkAc9F1b7+AAAAAElFTkSuQmCC";
  await writeFile(file, Buffer.from(green, "base64"));
  await relayCall(edit, "asset.reload", { ref });
  await expect.poll(shown).not.toBe(before);
  expect(await shown()).toBe(await drawn());
});

test("a Material row in view shows its new Thumbnail once the Texture it draws reloads", async () => {
  const edit = "/__icicle/rpc/edit";
  const path = "models/painted.gltf";
  const file = `${project}/assets/${path}`;
  const material = `icicle.material:${path}#material/Paint`;
  const texture = `icicle.texture:${path}#texture/0`;
  const refresh = ui.command(enUS.commands.assetsRefresh);
  onTestFinished(async () => {
    await rm(file, { force: true });
    await refresh.click();
    // The row's Assets are released as it goes, before the next test reads the residency. When the
    // file watch reloads them first, they fail instead, and the failed Material no longer lists
    // the Texture for the row's release to reach: either way neither holds any data.
    for (const ref of [material, texture]) {
      await expect
        .poll(async () => {
          const { state, pending } = (await relayCall(edit, "asset.info", { ref })) as {
            state: string;
            pending: boolean;
          };
          return !pending && (state === "released" || state === "failed");
        })
        .toBe(true);
    }
  });
  /** A glTF of one Material whose base color is the PNG `image`. */
  const gltf = (image: Buffer) =>
    JSON.stringify({
      asset: { version: "2.0" },
      materials: [{ name: "Paint", pbrMetallicRoughness: { baseColorTexture: { index: 0 } } }],
      textures: [{ source: 0 }],
      images: [{ uri: `data:image/png;base64,${image.toString("base64")}` }],
    });
  await writeFile(file, gltf(await readFile(`${project}/assets/sprites/crate.png`)));
  await refresh.click();
  await ui.assetRow(path).scrollIntoViewIfNeeded();
  const shown = () =>
    ui.assetRow(path).locator("img[data-thumbnail]").getAttribute("src", { timeout: 0 });
  const drawn = async () => {
    const thumbnail = await relayCall(edit, "render.thumbnail", {
      ref: material,
      size: 64,
      inline: "preview",
    });
    return `data:image/png;base64,${(thumbnail as { preview: { base64: string } }).preview.base64}`;
  };
  // The first drawing may come before the Texture loads; the row shows the Texture once it does.
  await expect
    .poll(() => relayCall(edit, "asset.info", { ref: texture }))
    .toMatchObject({ state: "ready", pending: false });
  await expect.poll(async () => (await shown()) === (await drawn())).toBe(true);
  const before = await shown();

  // An agent reloads the Texture alone after its image turned green; the Material is not reloaded.
  const green =
    "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAFUlEQVR4nGNkOMHwnwEJMDGgAcICAHSkAc9F1b7+AAAAAElFTkSuQmCC";
  await writeFile(file, gltf(Buffer.from(green, "base64")));
  await relayCall(edit, "asset.reload", { ref: texture });
  await expect.poll(shown).not.toBe(before);
  expect(await shown()).toBe(await drawn());
});

test("New Material from a folder's context menu writes a Material file whose row shows it drawn as a ball, with no Thumbnail file written", async () => {
  const edit = "/__icicle/rpc/edit";
  const path = "models/New Material.imaterial";
  const file = `${project}/assets/${path}`;
  const ref = `icicle.material:${path}`;
  onTestFinished(async () => {
    await rm(file, { force: true });
    await ui.command(enUS.commands.assetsRefresh).click();
  });
  await ui.fileList().locator('li[data-folder="models"] > button').click({ button: "right" });
  await page.getByRole("menuitem", { name: enUS.commands.assetsNewMaterial, exact: true }).click();
  // The new row edits its name; Esc keeps the one it has.
  await page
    .getByRole("textbox", { name: enUS.assets.renameLabel({ name: "New Material.imaterial" }) })
    .press("Escape");
  const models = (await relayCall(edit, "render.shading_models")) as { default: string };
  expect(models.default).toMatch(/^icicle\.pbr@/);
  await expect
    .poll(async () => parseToml(await readFile(file, "utf8").catch(() => "")))
    .toEqual({ shadingModel: models.default });

  const row = ui.assetRow(path);
  await row.scrollIntoViewIfNeeded();
  const shown = () => row.locator("img[data-thumbnail]").getAttribute("src", { timeout: 0 });
  const drawn = async () => {
    const thumbnail = await relayCall(edit, "render.thumbnail", {
      ref,
      size: 64,
      inline: "preview",
      file: false,
    });
    return `data:image/png;base64,${(thumbnail as { preview: { base64: string } }).preview.base64}`;
  };
  await expect.poll(async () => (await shown()) === (await drawn())).toBe(true);
  await expect(
    readFile(`${project}/.icicle/thumbnails/icicle.material/${path}.64.png`),
  ).rejects.toThrow();
});

test("a file dragged with the pointer onto a folder row moves there on disk, and the list shows it there", async () => {
  const assets = `${project}/assets`;
  // Files no Importer claims: their rows request no Asset, so nothing stays resident after.
  const text = "rock\n";
  // Listed first, so both rows show with no scrolling under the pointer.
  await mkdir(`${assets}/drag-from`, { recursive: true });
  await mkdir(`${assets}/drag-to`, { recursive: true });
  await writeFile(`${assets}/drag-from/rock.txt`, text);
  await writeFile(`${assets}/drag-to/keep.txt`, text);
  const refresh = ui.command(enUS.commands.assetsRefresh);
  onTestFinished(async () => {
    // Only what the test wrote: a fixture dropped by mistake stays, and the folder with it.
    for (const file of ["drag-from/rock.txt", "drag-to/keep.txt", "drag-to/rock.txt"]) {
      await rm(`${assets}/${file}`, { force: true });
    }
    await rmdir(`${assets}/drag-from`).catch(() => undefined);
    await rmdir(`${assets}/drag-to`);
    await refresh.click();
  });
  await refresh.click();
  // Once listed, so no row moves under the pointer.
  await ui.assetRow("drag-to/keep.txt").waitFor();
  await ui
    .assetRow("drag-from/rock.txt")
    .dragTo(ui.fileList().locator('li[data-folder="drag-to"] > button'));
  await ui.assetRow("drag-to/rock.txt").waitFor();
  expect(await ui.assetRow("drag-from/rock.txt").count()).toBe(0);
  await expect(readFile(`${assets}/drag-to/rock.txt`, "utf8")).resolves.toBe(text);
  await expect(readFile(`${assets}/drag-from/rock.txt`)).rejects.toThrow();
});

test("the asset browser requests the Assets of the rows in view only, and releases those scrolled out of it", async () => {
  const edit = "/__icicle/rpc/edit";
  const tiles = Array.from({ length: 30 }, (_, i) => `tiles/${String(i).padStart(2, "0")}.png`);
  const image = await readFile(`${project}/assets/sprites/crate.png`);
  await mkdir(`${project}/assets/tiles`, { recursive: true });
  await Promise.all(tiles.map((tile) => writeFile(`${project}/assets/${tile}`, image)));
  const refresh = ui.command(enUS.commands.assetsRefresh);
  onTestFinished(async () => {
    await rm(`${project}/assets/tiles`, { recursive: true, force: true });
    await refresh.click();
  });
  await refresh.click();
  const list = ui.fileList();
  const rows = ui.assetRows("tiles/");
  await expect.poll(() => rows.count()).toBe(tiles.length);

  /** The tiles whose rows the list shows now. */
  const inView = () => ui.assetRowsInView("tiles/");
  const residency = async () =>
    (await relayCall(edit, "render.residency")) as {
      groups: { bytes: { used: number } }[];
      geometry: { bytes: { used: number } };
      assets: { ref: string; placement: string }[];
    };
  /** The tiles the Edit App ever placed, and those resident now. */
  const placed = async () => {
    const { assets } = await residency();
    const of = (all: typeof assets) =>
      all.filter((a) => a.ref.startsWith("icicle.texture:tiles/")).map((a) => a.ref.slice(15));
    return { ever: of(assets), resident: of(assets.filter((a) => a.placement === "resident")) };
  };
  const used = async () => {
    const { groups, geometry } = await residency();
    return groups.reduce((sum, g) => sum + g.bytes.used, geometry.bytes.used);
  };

  const atTop = await inView();
  await expect.poll(async () => (await placed()).resident).toEqual(atTop);
  const usedAtTop = await used();

  await list.evaluate((element) => {
    element.scrollTop = element.scrollHeight;
  });
  const atBottom = await inView();
  expect(atBottom).toContain(tiles.at(-1));
  await expect.poll(async () => (await placed()).resident).toEqual(atBottom);
  // The rows scrolled past never came into view, so their Assets were never requested.
  const { ever } = await placed();
  expect(ever.filter((tile) => !atTop.includes(tile) && !atBottom.includes(tile))).toEqual([]);
  expect(ever.length).toBeLessThan(tiles.length);

  // Back at the top, the tiles that left view are released and their pages are free again.
  await list.evaluate((element) => {
    element.scrollTop = 0;
  });
  await expect.poll(async () => (await placed()).resident).toEqual(atTop);
  await expect.poll(used).toBe(usedAtTop);
});

test("an Import Setting changed in the asset browser is what asset.info reports", async () => {
  onTestFinished(() => rm(`${project}/assets/sprites/crate.png.iimport`, { force: true }));
  await ui.assetRow("sprites/crate.png").click();
  const settings = ui.settings();
  await settings.getByLabel("pixelsPerUnit").fill("32");
  await settings.getByLabel("pixelsPerUnit").press("Enter");
  await settings.getByLabel("colorSpace").selectOption("linear");
  await settings.getByRole("button", { name: enUS.assets.apply, exact: true }).click();
  const info = () =>
    relayCall("/__icicle/rpc/edit", "asset.info", { ref: "icicle.texture:sprites/crate.png" });
  await expect
    .poll(info)
    .toMatchObject({ state: "ready", settings: { pixelsPerUnit: 32, colorSpace: "linear" } });
  // The browser shows the import that took the new settings.
  await expect.poll(() => settings.getByLabel("colorSpace").inputValue()).toBe("linear");
});

test("a source file rewritten with the same size and modification time is read afresh", async () => {
  const file = `${project}/assets/sprites/crate.png.iimport`;
  onTestFinished(() => rm(file, { force: true }));
  // Two writes within one tick of the file system clock look like this.
  const at = new Date(2026, 0, 1);
  const rewrite = async (pixelsPerUnit: number) => {
    await writeFile(file, `pixelsPerUnit = ${pixelsPerUnit}\n`);
    await utimes(file, at, at);
  };
  const settings = async () =>
    (
      (await relayCall("/__icicle/rpc/edit", "asset.file", { path: "sprites/crate.png" })) as {
        settings: object;
      }
    ).settings;
  await rewrite(10);
  expect(await settings()).toMatchObject({ pixelsPerUnit: 10 });
  await rewrite(20);
  expect(await settings()).toMatchObject({ pixelsPerUnit: 20 });
});

test("array Import Settings gain, change and lose items in the form; edits of different items at once all land", async () => {
  const file = `${project}/assets/sprites/crate.png.iimport`;
  onTestFinished(() => rm(file, { force: true }));
  const written = async () => parseToml(await readFile(file, "utf8").catch(() => ""));
  await ui.assetRow("sprites/crate.png").click();
  const settings = ui.settings();
  const button = (name: string) => settings.getByRole("button", { name, exact: true });
  const field = (label: string) => settings.getByLabel(label, { exact: true });
  /** Enters each value in its field in one go, before any of them is read back. */
  const enterAtOnce = (values: Record<string, string>) => ui.enterAtOnce(settings, values);

  // An optional array of numbers, and an optional array of objects.
  await button("Add nineSlice").click();
  await field("nineSlice[3]").waitFor();
  await enterAtOnce({ "nineSlice[0]": "1", "nineSlice[1]": "1", "nineSlice[2]": "2" });
  await button("Add slices").click();
  await button("Append to slices").click();
  await field("slices[0].name").waitFor();
  await button("Append to slices").click();
  await field("slices[1].name").waitFor();
  await enterAtOnce({
    "slices[0].name": "left",
    "slices[0].rect[2]": "2",
    "slices[0].rect[3]": "4",
    "slices[1].name": "right",
    "slices[1].rect[0]": "2",
    "slices[1].rect[2]": "2",
    "slices[1].rect[3]": "4",
  });
  // Nothing is written until Apply, which writes every change at once.
  expect(await written()).toEqual({});
  await button(enUS.assets.apply).click();
  await expect.poll(written).toEqual({
    colorSpace: "srgb",
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    nineSlice: [1, 1, 2, 0],
    slices: [
      { name: "left", rect: [0, 0, 2, 4] },
      { name: "right", rect: [2, 0, 2, 4] },
    ],
  });
  // The browser shows the import of the new settings.
  await expect.poll(() => ui.assetFile("sprites/crate.png#frame/right").count()).toBe(1);

  await button("Remove slices[0]").click();
  await button(enUS.assets.apply).click();
  await expect
    .poll(async () => (await written()).slices)
    .toEqual([{ name: "right", rect: [2, 0, 2, 4] }]);
  await button("Remove nineSlice").click();
  await button(enUS.assets.apply).click();
  await expect.poll(async () => "nineSlice" in (await written())).toBe(false);
});

test("a glTF shows its Import Settings and Assets; one dragged onto a field loads, and a setting changed imports it again", async () => {
  onTestFinished(() => rm(`${project}/assets/models/tri.glb.iimport`, { force: true }));
  const edit = "/__icicle/rpc/edit";
  const mesh = "icicle.mesh:models/tri.glb#mesh/Tri";
  await relayCall(edit, "world.spawn_entity", {
    components: { "fixture.Model": {} },
    sceneId: "tri-model",
  });
  await ui.assetRow("models/tri.glb").click();
  await expect
    .poll(() =>
      ui.assetFile().evaluateAll((rows) => rows.map((row) => row.getAttribute("data-asset"))),
    )
    .toEqual([
      "models/tri.glb#scene",
      "models/tri.glb#material/default",
      "models/tri.glb#mesh/Tri",
    ]);
  // Selecting the file requested none of its Assets; only its row's Thumbnail requested its Scene.
  const requested = await page.evaluate(() =>
    (
      window as unknown as { icicleEditorCalls: { method: string; params?: { ref?: string } }[] }
    ).icicleEditorCalls.flatMap(({ method, params }) =>
      method === "asset.load" && params?.ref?.includes("models/tri.glb") ? [params.ref] : [],
    ),
  );
  expect(requested.filter((ref) => ref !== "icicle.scene:models/tri.glb#scene")).toEqual([]);

  await ui.treeRow("tri-model").click();
  await ui
    .assetFile("models/tri.glb#mesh/Tri")
    .locator("button")
    .dragTo(ui.inspected("fixture.Model").getByLabel("mesh"));
  await expect
    .poll(async () => (await componentsOf("tri-model"))["fixture.Model"]?.mesh)
    .toBe(mesh);
  await expect
    .poll(() => ui.assetFile("models/tri.glb#mesh/Tri").locator("[data-state]").textContent())
    .toBe("ready");

  // An optional setting left out is added first, then changed, and applied: that imports it again.
  const { generation } = (await relayCall(edit, "asset.info", { ref: mesh })) as {
    generation: number;
  };
  const settings = ui.settings();
  await settings.getByRole("button", { name: "Add outlineNormals", exact: true }).click();
  await settings.getByLabel("outlineNormals", { exact: true }).click();
  await settings.getByRole("button", { name: enUS.assets.apply, exact: true }).click();
  await expect
    .poll(() => relayCall(edit, "asset.info", { ref: mesh }))
    .toMatchObject({ state: "ready", settings: { outlineNormals: true } });
  // Writing the settings file reloads it.
  expect(
    ((await relayCall(edit, "asset.info", { ref: mesh })) as { generation: number }).generation,
  ).toBeGreaterThan(generation);
  expect(parseToml(await readFile(`${project}/assets/models/tri.glb.iimport`, "utf8"))).toEqual({
    outlineNormals: true,
  });
});

test("a newly imported glTF Mesh shows its Thumbnail when its pending Material takes effect", async () => {
  const path = "models/thumbnail.glb";
  const file = `${project}/assets/${path}`;
  const ref = `icicle.mesh:${path}#mesh/Tri`;
  const material = `icicle.material:${path}#material/default`;
  const edit = "/__icicle/rpc/edit";
  const refresh = ui.command(enUS.commands.assetsRefresh);
  onTestFinished(async () => {
    await relayCall(edit, "fixture.finish_thumbnail_material");
    await rm(file, { force: true });
    await refresh.click();
  });
  await writeFile(file, await readFile(`${project}/assets/models/tri.glb`));
  await refresh.click();
  const row = ui.assetRow(path);
  await row.scrollIntoViewIfNeeded();
  // The first draw already got its reply while the Material was still pending.
  await expect
    .poll(() =>
      page.evaluate((ref) => {
        const { icicleEditorCalls } = window as unknown as {
          icicleEditorCalls: {
            method: string;
            params?: { ref?: string };
            failed?: true;
          }[];
        };
        return icicleEditorCalls.some(
          (call) => call.method === "render.thumbnail" && call.params?.ref === ref && call.failed,
        );
      }, ref),
    )
    .toBe(true);
  expect(await relayCall(edit, "asset.info", { ref: material })).toMatchObject({
    state: "loading",
    pending: true,
  });
  expect(await row.locator("img[data-thumbnail]").count()).toBe(0);

  await relayCall(edit, "fixture.finish_thumbnail_material");
  const image = row.locator("img[data-thumbnail]");
  await expect.poll(() => image.count()).toBe(1);
  const thumbnail = (await relayCall(edit, "render.thumbnail", {
    ref,
    size: 64,
    inline: "preview",
  })) as { preview: { base64: string } };
  expect(await image.getAttribute("src")).toBe(`data:image/png;base64,${thumbnail.preview.base64}`);
});

const editRpc = "/__icicle/rpc/edit";
const playRpc = "/__icicle/rpc/play";
const hostApps = async () => (await relayCall("/__icicle/rpc", "host.apps")) as HostApp[];
const editApp = async () => (await hostApps()).find((a) => a.appId === "edit") as HostApp;
const frameOfPlay = async () =>
  ((await relayCall(playRpc, "world.hash")) as { frame: number }).frame;
/** How many frames the Edit App has rendered. */
const framesOfEdit = async () =>
  (
    (await relayCall(editRpc, "perf.read", { names: ["icicle.render.frames"] })) as {
      counters: Record<string, number>;
    }
  ).counters["icicle.render.frames"];
/** The window's View as an agent reads it: where the editor camera, if any, looks from. */
const windowView = async () =>
  (
    (await relayCall(editRpc, "render.view_info")) as {
      views: { window: Nullable<string>; override: boolean; mode: string; view: number[] }[];
    }
  ).views.find((v) => v.window === "main");
/** Whether the viewport shows a frame: a canvas no App presents to stays one flat color. */
const presenting = async () => {
  const shot = decode(await ui.viewportCanvas().screenshot());
  const first = shot.data.slice(0, 3).join();
  for (let i = 0; i < shot.width * shot.height; i++) {
    if (shot.data.slice(shot.channels * i, shot.channels * i + 3).join() !== first) return true;
  }
  return false;
};
const untilStopped = () =>
  expect
    .poll(async () => (await hostApps()).map((a) => a.appId), { interval: 20 })
    .toEqual(["edit"]);

test("Run plays the Edit World in a Play App where a rigid body falls while the hidden Edit App renders nothing; after Stop the Edit App renders again, its World Hash as before", async () => {
  await relayCall(editRpc, "world.spawn_entity", {
    components: {
      "icicle.Transform": { translation: [0, 3, 0] },
      "icicle.RigidBody": { kind: "dynamic" },
      "icicle.Collider": {},
    },
    sceneId: "box",
  });
  const before = await relayCall(editRpc, "world.hash");

  await ui.command("Run").click();
  await expect.poll(frameOfPlay).toBeGreaterThanOrEqual(30);
  const rendered = await framesOfEdit();
  await expect.poll(frameOfPlay).toBeGreaterThanOrEqual(60);
  expect(await framesOfEdit()).toBe(rendered);
  const { components } = (await relayCall(playRpc, "world.get_components", { entity: "box" })) as {
    components: Record<string, { translation: number[] }>;
  };
  expect(components["icicle.Transform"]?.translation[1]).toBeLessThan(3);
  await expect.poll(ui.appShown).toEqual({ mode: "play", status: "running" });

  await ui.command("Stop").click();
  await untilStopped();
  await expect.poll(framesOfEdit).toBeGreaterThan(rendered as number);
  expect(await relayCall(editRpc, "world.hash")).toEqual(before);
});

test("Pause, then Step: one Step advances the Play App by one frame", async () => {
  await ui.command("Run").click();
  await ui.command("Pause").click();
  await expect.poll(() => ui.command("Step").isEnabled()).toBe(true);
  const frame = await frameOfPlay();
  await ui.command("Step").click();
  await expect.poll(frameOfPlay).toBe(frame + 1);
  await ui.command("Stop").click();
  await untilStopped();
});

test("a Transform copied in the Play App's inspector goes through the system clipboard and pastes into the Edit World after Stop", async () => {
  await relayCall(editRpc, "world.apply", {
    ops: ["tuned", "untuned"].map((sceneId) => ({
      op: "spawn",
      components: { "icicle.Transform": {} },
      sceneId,
    })),
  });
  await ui.command("Run").click();
  await expect.poll(ui.appShown).toEqual({ mode: "play", status: "running" });
  await relayCall(playRpc, "world.apply", {
    ops: [
      {
        op: "mutate",
        entity: "tuned",
        components: { "icicle.Transform": { translation: [4, 5, 6] } },
      },
    ],
  });
  await ui.select("tuned");
  const transform = { component: "icicle.Transform" };
  await ui.componentMenu("icicle.Transform", enUS.inspector.copyComponent(transform));
  await expect
    .poll(() => editor.evaluate(({ clipboard }) => clipboard.readText()))
    .toContain('[components."icicle.Transform"]');

  await ui.command("Stop").click();
  await untilStopped();
  await ui.select("untuned");
  await ui.componentMenu("icicle.Transform", enUS.inspector.pasteComponentValues(transform));
  await expect
    .poll(async () => {
      const { components } = (await relayCall(editRpc, "world.get_components", {
        entity: "untuned",
      })) as { components: Record<string, { translation: number[] }> };
      return components["icicle.Transform"]?.translation;
    })
    .toEqual([4, 5, 6]);
});

test("the viewport's statistics show render.frame_stats of the App shown, through Play, and stop asking once off", async () => {
  /** The Apps the Editor has asked for Frame Stats, one entry per call. */
  const asked = () =>
    page.evaluate(() =>
      (
        window as unknown as { icicleEditorCalls: { appId?: string; method: string }[] }
      ).icicleEditorCalls.flatMap(({ appId, method }) =>
        method === "render.frame_stats" ? [appId] : [],
      ),
    );
  /** A row's first number; NaN for a dash. */
  const number = async (label: string) =>
    Number.parseFloat((await ui.stat(label).textContent())?.replaceAll(",", "") ?? "");
  const before = (await asked()).length;
  await ui.menu(enUS.shell.menuView, enUS.commands.viewStats);
  await expect.poll(() => number("FPS"), { timeout: 5000 }).toBeGreaterThan(0);
  expect((await asked()).slice(before)).toContain("edit");
  const { gpuUnavailable } = (await relayCall(editRpc, "render.frame_stats")) as {
    gpuUnavailable?: string;
  };
  if (gpuUnavailable === "unsupported") expect(await ui.stat("GPU").textContent()).toBe("—");
  else await expect.poll(() => ui.stat("GPU").textContent()).toMatch(/ms$/);
  await expect.poll(() => number("Entities")).toBeGreaterThan(0);

  await ui.command("Run").click();
  await expect.poll(async () => (await asked()).slice(before)).toContain("play");
  // Run brought the Game view forward; the statistics are the viewport's.
  await ui.tab(enUS.viewport.title).click();
  await expect.poll(() => ui.stats().isVisible()).toBe(true);
  await ui.command("Stop").click();
  await untilStopped();

  await ui.menu(enUS.shell.menuView, enUS.commands.viewStats);
  await expect.poll(() => ui.stats().count()).toBe(0);
  const off = (await asked()).length;
  await new Promise((resolve) => setTimeout(resolve, 1200));
  expect((await asked()).length).toBe(off);
});

test("during Play the viewport and the Game view have a frame in the Play color, solid while running and dashed while paused, and the viewport a badge saying which; Stop brings back Edit", async () => {
  const play = "rgb(183, 140, 255)";
  await ui.command("Run").click();
  await expect.poll(ui.mode).toEqual({
    mode: "play",
    status: "running",
    frame: `solid ${play}`,
    gameFrame: `solid ${play}`,
  });
  await ui.tab(enUS.viewport.title).click();
  expect(await ui.modeBadge().textContent()).toBe("Playing");
  await ui.command("Pause").click();
  await expect.poll(ui.mode).toEqual({
    mode: "play",
    status: "paused",
    frame: `dashed ${play}`,
    gameFrame: `dashed ${play}`,
  });
  expect(await ui.modeBadge().textContent()).toBe("Paused");
  await ui.command("Stop").click();
  await untilStopped();
  const none = "solid rgba(0, 0, 0, 0)";
  await expect
    .poll(ui.mode)
    .toEqual({ mode: "edit", status: undefined, frame: none, gameFrame: none });
  expect(await ui.modeBadge().count()).toBe(0);
});

test("during Play the Play App's main window follows the Game view's size, so its picture is not stretched", async () => {
  /** The Game view canvas's size in device pixels, and the size of the Play App's window. */
  const sizes = async () => ({
    panel: await ui
      .gameCanvas()
      .evaluate((c) =>
        [c.clientWidth, c.clientHeight].map((v) => Math.round(v * devicePixelRatio)),
      ),
    window: (
      (await relayCall(playRpc, "render.view_info")) as {
        views: { window: Nullable<string>; size: number[] }[];
      }
    ).views.find((v) => v.window === "main")?.size,
  });
  const resizeBy = (dw: number, dh: number) =>
    editor.evaluate(
      ({ BrowserWindow }, [dw, dh]) => {
        const [window] = BrowserWindow.getAllWindows();
        const [width = 0, height = 0] = window?.getSize() ?? [];
        window?.setSize(width + dw, height + dh);
      },
      [dw, dh] as const,
    );
  await ui.command("Run").click();
  try {
    await expect
      .poll(async () => {
        const { panel, window } = await sizes().catch(() => ({ panel: [], window: undefined }));
        return panel.length > 0 && panel.join() === window?.join();
      })
      .toBe(true);
    const before = (await sizes()).panel;

    await resizeBy(-200, -100);
    try {
      await expect.poll(async () => (await sizes()).panel).not.toEqual(before);
      const { panel } = await sizes();
      await expect.poll(async () => (await sizes()).window).toEqual(panel);
    } finally {
      await resizeBy(200, 100);
    }
  } finally {
    await ui.command("Stop").click();
    await untilStopped();
  }
});

test("Stop ends a Play App stuck in a Step within 2 s", async () => {
  await relayCall(editRpc, "world.spawn_entity", {
    components: { "fixture.Hang": {} },
    sceneId: "hang",
  });
  await ui.command("Run").click();
  // Stuck: a call to the Play App goes unanswered (and fails once it is disposed).
  const unanswered = () =>
    Promise.race([
      relayCall(playRpc, "app.info").then(
        () => false,
        () => false,
      ),
      new Promise((resolve) => setTimeout(resolve, 1_000, true)),
    ]);
  await expect.poll(unanswered).toBe(true);
  const start = Date.now();
  await ui.command("Stop").click();
  await untilStopped();
  expect(Date.now() - start).toBeLessThan(2_000);
  await relayCall(editRpc, "world.despawn_entity", { entity: "hang" });
});

test("a change to the Game's code rebuilds the Edit App: generation +1, the World, Selection and editor camera carry over, the viewport still shows it", async () => {
  await relayCall(editRpc, "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "lamp",
  });
  await ui.treeRow("lamp").click();
  const before = await relayCall(editRpc, "world.hash");
  await ui.viewMode(enUS.commands.viewModeInstances);
  await expect.poll(async () => (await windowView())?.mode).toBe("instances");
  // The viewport tests above left an editor camera on.
  const camera = await windowView();
  expect(camera?.override).toBe(true);
  const { generation } = await editApp();

  await writeVersion("export const version = 2;\n");
  await expect.poll(async () => (await editApp()).generation).toBe(generation + 1);
  expect(await relayCall(editRpc, "fixture.version")).toBe(2);
  expect(await relayCall(editRpc, "world.hash")).toEqual(before);
  // The Editor shows the new build's Change Feed, and the Selection is the same Scene Id there.
  await relayCall(editRpc, "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "lamp-2",
  });
  await expect.poll(() => ui.treeRow("lamp-2").count()).toBe(1);
  expect(await ui.selectedTreeRow().textContent()).toBe("lamp");
  expect(await ui.inspected("icicle.Transform").count()).toBe(1);
  // The Editor sends its render-side state, View Mode included, to the new build.
  await expect.poll(windowView).toEqual(camera);
  await expect.poll(presenting).toBe(true);
  await ui.viewMode(enUS.commands.viewModeLit);
  await expect.poll(async () => (await windowView())?.mode).toBe("lit");
});

test("when the changed Game throws, the old Edit App runs on and the viewport and the Console show the error", async () => {
  const { generation } = await editApp();
  const error = ui.appError();

  await writeVersion('export const version = 0;\nthrow new Error("broken build");\n');
  await expect.poll(() => error.textContent()).toContain("broken build");
  await ui.consoleCounts().click();
  await expect.poll(() => ui.consoleMessage("broken build").count()).toBeGreaterThan(0);
  await ui.tab("Assets").click();
  expect(await editApp()).toMatchObject({ generation, status: "running" });
  expect(await relayCall(editRpc, "fixture.version")).toBe(2);
  expect(await presenting()).toBe(true);

  await writeVersion("export const version = 3;\n");
  await expect.poll(() => error.count()).toBe(0);
  expect(await editApp()).toMatchObject({ generation: generation + 1 });
});

describe("the timeline's Pose Preview", () => {
  const model = "models/dancer.glb";
  const sway = `icicle.animationClip:${model}#animation/Sway`;
  const hop = `icicle.animationClip:${model}#animation/Hop`;
  const shownTime = () => ui.shownTime().textContent();
  /** The time the ruler shows, a number. */
  const rulerTime = async () => Number(await ui.timeline().getAttribute("aria-valuenow"));
  const rulerDisabled = async () => (await ui.timeline().getAttribute("aria-disabled")) === "true";
  /** The time of the Edit App's preview, as an agent reads it. */
  const previewTime = async () =>
    (
      (await relayCall(editRpc, "animation.preview_state")) as {
        updates: { preview: Nullable<{ time: number }> }[];
      }
    ).updates[0]?.preview?.time;
  const showTimeline = () => ui.tab(enUS.timeline.title).click();
  /**
   * The dancer's Spine rotation once the Edit App's preview is at `time`: the time shown is the
   * Editor's input, which the App's pose follows a reply later.
   */
  async function poseAt(time: number): Promise<unknown> {
    await expect.poll(previewTime).toBe(Math.fround(time));
    return spine();
  }
  /** The dancer's Spine rotation, as an agent reads it. */
  const spine = async () =>
    (await componentsOf("dancer/Rig/Hips/Spine"))["icicle.Transform"]?.rotation;
  /** The id of the View the test's Camera renders to an image, the only one that does. */
  let view: string;
  /** The dancer as the test's Camera sees it, as a base64 PNG. */
  const shot = async () =>
    (
      (await relayCall(editRpc, "render.screenshot", {
        view,
        path: ".icicle/out/dancer.png",
        inline: "preview",
      })) as { preview: { base64: string } }
    ).preview.base64;
  let rest: unknown;
  /** What `read` gives once it gives something, trying again every 100 ms. */
  async function until<T>(read: () => Promise<Optional<T>>): Promise<T> {
    for (;;) {
      const value = await read().catch(() => undefined);
      if (value !== undefined) return value;
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  }

  /** Picks Sway in the timeline and steps it to its first lean, half a second in. */
  async function poseSway(): Promise<void> {
    await showTimeline();
    await ui.clipPicker().selectOption(sway);
    await expect.poll(rulerDisabled).toBe(false);
    await ui.timeline().focus();
    for (let i = 0; i < 15; i++) await page.keyboard.press("ArrowRight");
    await expect.poll(shownTime).toBe("0.50 s / 2.00 s");
    await expect.poll(spine).not.toEqual(rest);
  }

  beforeAll(async () => {
    await mkdir(`${project}/assets/models`, { recursive: true });
    await writeFile(
      `${project}/assets/${model}`,
      await readFile(
        new URL("../../../examples/showcase/assets/models/dancer.glb", import.meta.url),
      ),
    );
    await relayCall(editRpc, "world.apply", {
      ops: [
        {
          op: "spawn",
          sceneId: "dancer",
          components: {
            "icicle.SceneInstance": { scene: `icicle.scene:${model}#scene` },
            "icicle.Transform": {},
          },
        },
        {
          op: "spawn",
          sceneId: "dancer-camera",
          components: {
            "icicle.Camera": {
              path: "icicle.forwardPlus",
              target: "image",
              image: 9,
              clearColor: [0.42, 0.6, 0.85, 1],
            },
            "icicle.Projection": { kind: "perspective" },
            "icicle.Transform": { translation: [0, 0.8, 3.2] },
          },
        },
      ],
    });
    // Hooks cannot poll with expect; the subtree spawns in a later Edit Step.
    rest = await until(spine);
    await relayCall(editRpc, "render.ready");
    view = await until(async () => {
      const { views } = (await relayCall(editRpc, "render.view_info")) as {
        views: { id: string; target: string }[];
      };
      return views.find((v) => v.target === "image")?.id;
    });
  });

  afterAll(async () => {
    await relayCall(editRpc, "world.apply", {
      ops: [
        { op: "despawn", entity: "dancer" },
        { op: "despawn", entity: "dancer-camera" },
      ],
    }).catch(() => undefined);
    await rm(`${project}/assets/${model}`, { force: true });
  });

  test("an imported character's Clip, picked in the timeline, poses it and its picture at each time set; a rapid drag ends on the last time; the World Hash, Save and Undo are untouched", async () => {
    await ui.select("dancer");
    // An edit of the Editor's own before the preview, for Undo to take back.
    const before = await worldHash();
    const unedited = await shot();
    const z = ui.inspected("icicle.Transform").getByLabel("translation[2]");
    await z.fill("-0.5");
    await z.press("Enter");
    await expect.poll(worldHash).not.toBe(before);
    const edited = await worldHash();
    // A screenshot is of the last frame drawn, which may be from before the last change.
    await expect.poll(shot).not.toBe(unedited);
    const atRest = await shot();
    const unsavedBefore = await ui.unsaved();

    await showTimeline();
    await expect
      .poll(() => ui.clipPicker().locator("option").allTextContents())
      .toEqual([enUS.timeline.pickClip, "animation/Sway", "animation/Hop"]);
    expect(await rulerDisabled()).toBe(true);
    await ui.clipPicker().selectOption(sway);
    await expect.poll(rulerDisabled).toBe(false);
    await expect.poll(shownTime).toBe("0.00 s / 2.00 s");

    // The timeline's keys: End and Home, a frame either way with the arrows, `,` and `.`.
    await ui.timeline().focus();
    await page.keyboard.press("End");
    await expect.poll(shownTime).toBe("2.00 s / 2.00 s");
    await page.keyboard.press("Home");
    await expect.poll(shownTime).toBe("0.00 s / 2.00 s");
    for (let i = 0; i < 6; i++) await page.keyboard.press("ArrowRight");
    await expect.poll(shownTime).toBe("0.20 s / 2.00 s");
    const leaning = await poseAt(6 / 30);
    expect(leaning).not.toEqual(rest);
    await expect.poll(shot).not.toBe(atRest);
    const shotLeaning = await shot();
    await page.keyboard.press(".");
    await page.keyboard.press("ArrowRight");
    await expect.poll(shownTime).toBe("0.27 s / 2.00 s");
    expect(await poseAt(8 / 30)).not.toEqual(leaning);
    await expect.poll(shot).not.toBe(shotLeaning);
    await page.keyboard.press("ArrowLeft");
    await page.keyboard.press(",");
    await expect.poll(shownTime).toBe("0.20 s / 2.00 s");
    expect(await poseAt(6 / 30)).toEqual(leaning);
    await expect.poll(shot).toBe(shotLeaning);

    // A drag across the ruler, one move per frame and no waiting on the App.
    const box = await ui.timeline().boundingBox();
    if (!box) throw new Error("The timeline is not shown.");
    const y = box.y + box.height / 2;
    await page.mouse.move(box.x + 2, y);
    await page.mouse.down();
    for (let i = 1; i <= 30; i++) {
      await page.mouse.move(box.x + 2 + ((box.width - 4) * ((i * 7) % 31)) / 31, y);
      await page.evaluate(() => new Promise(requestAnimationFrame));
    }
    await page.mouse.up();
    // The last time dragged to, once the App has it and the ruler shows it.
    const last = await until(async () => {
      const time = await previewTime();
      return time !== undefined && time === (await rulerTime()) ? time : undefined;
    });
    // 24/31 of the way along, give or take the 2 px each end.
    expect(last).toBeCloseTo((24 / 31) * 2, 1);
    await expect.poll(shownTime).toBe(`${last.toFixed(2)} s / 2.00 s`);
    const dragged = await spine();
    // An agent's own preview at the last time gives the same pose.
    await relayCall(editRpc, "animation.preview", { entity: "dancer", clip: sway, time: last });
    await expect.poll(spine).toEqual(dragged);

    expect(await worldHash()).toBe(edited);
    expect(await ui.unsaved()).toBe(unsavedBefore);
    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(before);
    await expect.poll(spine).toEqual(dragged);
    await ui.command("Redo").click();
    await expect.poll(worldHash).toBe(edited);

    // Another Clip of the same character.
    await ui.clipPicker().selectOption(hop);
    await expect.poll(shownTime).toMatch(/^0\.00 s \/ /);
    await ui
      .timelinePanel()
      .getByRole("button", { name: enUS.timeline.clear, exact: true })
      .click();
    await expect.poll(spine).toEqual(rest);
    await expect.poll(shot).toBe(atRest);
    expect(await ui.clipPicker().inputValue()).toBe("");
  });

  test("Play moves the pose on from frame to frame until Pause; the World Hash is untouched", async () => {
    await ui.select("dancer");
    const hash = await worldHash();
    await poseSway();
    const play = ui
      .timelinePanel()
      .getByRole("button", { name: enUS.commands.timelinePlayPause, exact: true });
    await play.click();
    await expect.poll(() => play.getAttribute("aria-pressed")).toBe("true");
    const first = await spine();
    await expect.poll(spine).not.toEqual(first);
    const second = await spine();
    await expect.poll(spine).not.toEqual(second);

    await play.click();
    await expect.poll(() => play.getAttribute("aria-pressed")).toBe("false");
    // A sample still in flight lands; after it, the pose stays.
    const paused = await until(async () => {
      const a = await spine();
      await new Promise((resolve) => setTimeout(resolve, 300));
      return JSON.stringify(a) === JSON.stringify(await spine()) ? a : undefined;
    });
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(await spine()).toEqual(paused);
    expect(await worldHash()).toBe(hash);
    await ui
      .timelinePanel()
      .getByRole("button", { name: enUS.timeline.clear, exact: true })
      .click();
    await expect.poll(spine).toEqual(rest);
  });

  test("the timeline follows another client's sampling, clearing, Scene replacement and reload", async () => {
    const scene = `icicle.scene:${model}#scene`;
    const otherModel = "models/second-dancer.glb";
    const otherClip = `icicle.animationClip:${otherModel}#animation/Sway`;
    await writeFile(
      `${project}/assets/${otherModel}`,
      await readFile(`${project}/assets/${model}`),
    );
    onTestFinished(() => rm(`${project}/assets/${otherModel}`, { force: true }));
    await ui.select("dancer");
    await poseSway();

    const sample = (clip: string, time: number) =>
      relayCall(editRpc, "animation.preview", { entity: "dancer", clip, time });
    const expectTime = async (time: number) => {
      await expect.poll(shownTime).toBe(`${time.toFixed(2)} s / 2.00 s`);
      expect(await rulerTime()).toBe(time);
    };
    await sample(sway, 1);
    await expectTime(1);

    await relayCall(editRpc, "asset.load", { ref: otherClip });
    await expect
      .poll(() => relayCall(editRpc, "asset.info", { ref: otherClip }))
      .toMatchObject({ state: "ready" });
    await sample(otherClip, 0.75);
    await expect.poll(() => ui.clipPicker().inputValue()).toBe(otherClip);
    await expectTime(0.75);

    const expectClear = async () => {
      await expect.poll(() => ui.clipPicker().inputValue()).toBe("");
      expect(await rulerDisabled()).toBe(true);
      expect(await ui.shownTime().count()).toBe(0);
    };
    await relayCall(editRpc, "animation.clear_preview");
    await expectClear();

    const { scene: savedScene } = (await relayCall(editRpc, "scene.save")) as { scene: object };
    const entityOf = async (entity: string) =>
      ((await relayCall(editRpc, "world.get_components", { entity })) as { entity: number }).entity;
    const before = await entityOf("dancer");
    await sample(sway, 0.25);
    await expectTime(0.25);
    await relayCall(editRpc, "scene.load", { scene: savedScene, mode: "replace" });
    expect(await entityOf("dancer")).not.toBe(before);
    await expect.poll(ui.selection).toBe("dancer");
    await expectClear();
    await expect.poll(spine).toEqual(rest);
    await sample(sway, 0.5);
    await expectTime(0.5);

    const child = "dancer/Rig/Hips/Spine";
    const beforeReload = await entityOf(child);
    await relayCall(editRpc, "asset.reload", { ref: scene });
    await expect.poll(() => entityOf(child)).not.toBe(beforeReload);
    await expectClear();
    await expect.poll(spine).toEqual(rest);
  });

  test("a Scene Instance with no Clips says so in the timeline, and its inspector still edits it", async () => {
    await relayCall(editRpc, "world.spawn_entity", {
      components: {
        "icicle.SceneInstance": { scene: "icicle.scene:models/tri.glb#scene" },
        "icicle.Transform": {},
      },
      sceneId: "still",
    });
    onTestFinished(async () => {
      await relayCall(editRpc, "world.despawn_entity", { entity: "still" });
    });
    await expect.poll(() => ui.treeRow("still").count()).toBe(1);
    await ui.select("still");
    await showTimeline();
    await expect
      .poll(() => ui.clipPicker().locator("option").allTextContents())
      .toEqual([enUS.timeline.noClips]);
    expect(await ui.clipPicker().isDisabled()).toBe(true);
    const x = ui.inspected("icicle.Transform").getByLabel("translation[0]");
    await x.fill("3");
    await x.press("Enter");
    await expect
      .poll(async () => (await componentsOf("still"))["icicle.Transform"]?.translation)
      .toEqual([3, 0, 0]);
  });

  test("creating a Play App externally clears a pose outside the Inspector's Selection", async () => {
    await ui.select("camera");
    await relayCall(editRpc, "asset.load", { ref: sway });
    await expect
      .poll(() => relayCall(editRpc, "asset.info", { ref: sway }))
      .toMatchObject({ state: "ready" });
    await relayCall(editRpc, "animation.preview", { entity: "dancer", clip: sway, time: 0.5 });
    await expect.poll(spine).not.toEqual(rest);
    await relayCall("/__icicle/rpc", "host.create_app", { appId: "play", mode: "play" });
    try {
      await expect.poll(spine).toEqual(rest);
    } finally {
      await relayCall("/__icicle/rpc", "host.dispose_app", { appId: "play" });
      await untilStopped();
    }
  });

  test("the preview ends when the Selection leaves the instance, another Scene opens, Run starts or the Edit App is rebuilt", async () => {
    await ui.select("dancer");
    await poseSway();
    await ui.select("camera");
    await expect.poll(spine).toEqual(rest);

    // Saved with the dancer and opened again: the Selection follows its Scene Id.
    await editor.evaluate(({ dialog }, filePath) => {
      dialog.showSaveDialog = async () => ({ canceled: false, filePath });
      dialog.showOpenDialog = async () => ({ canceled: false, filePaths: [filePath] });
    }, `${project}/${saved}`);
    await ui.select("dancer");
    await ui.command("Save As…").click();
    await expect.poll(ui.unsaved).toBe("false");
    await poseSway();
    const dancerBefore = (await relayCall(editRpc, "world.get_components", {
      entity: "dancer",
    })) as {
      entity: number;
    };
    await ui.command("Open…").click();
    await expect
      .poll(
        async () =>
          (
            (await relayCall(editRpc, "world.get_components", { entity: "dancer" })) as {
              entity: number;
            }
          ).entity,
      )
      .not.toBe(dancerBefore.entity);
    await expect.poll(spine).toEqual(rest);
    await expect.poll(() => ui.clipPicker().inputValue()).toBe("");
    expect(await ui.selection()).toBe("dancer");

    await poseSway();
    await ui.command("Run").click();
    await expect.poll(spine).toEqual(rest);
    // Play's timeline follows the Game read only: picking a Clip is Edit Mode's.
    await expect.poll(() => ui.clipPicker().count()).toBe(0);
    await ui.command("Stop").click();
    await untilStopped();
    await expect.poll(() => ui.clipPicker().inputValue()).toBe("");

    await poseSway();
    const { generation } = await editApp();
    await writeVersion("export const version = 4;\n");
    await expect.poll(async () => (await editApp()).generation).toBe(generation + 1);
    await expect.poll(spine).toEqual(rest);
    await expect.poll(() => ui.clipPicker().inputValue()).toBe("");
    // The new build poses too.
    await poseSway();
    await ui
      .timelinePanel()
      .getByRole("button", { name: enUS.timeline.clear, exact: true })
      .click();
    await expect.poll(spine).toEqual(rest);
  });
});

describe("the inspector's Expressions", () => {
  const model = "models/face.vrm";
  /** A VRM root of the face, by Scene Id. */
  const face = (sceneId: string) => ({
    op: "spawn",
    sceneId,
    components: {
      "icicle.SceneInstance": { scene: `icicle.scene:${model}#scene` },
      "icicle.vrm.Model": { vrm: `icicle.vrm:${model}#vrm` },
      "icicle.Transform": {},
    },
  });
  /** The Morph weight blink binds in instance `id`'s Face, as an agent finds it by world.query. */
  const blinkMorph = async (id: string) => {
    const { entities } = (await relayCall(editRpc, "world.query", {
      with: ["icicle.MorphWeights"],
    })) as {
      entities: {
        sceneId?: string;
        components: { "icicle.MorphWeights": { weights: number[] } };
      }[];
    };
    return entities.find((e) => e.sceneId === `${id}/Face`)?.components["icicle.MorphWeights"]
      .weights[0];
  };

  beforeAll(async () => {
    const blink = { morphTargetBinds: [{ node: 0, index: 0, weight: 1 }] };
    // By URL: the engine's own test fixtures are outside this package's sources.
    const { faceVrm } = (await import(
      new URL("../../../test/vrm-face.ts", import.meta.url).href
    )) as {
      faceVrm: (preset: object) => Promise<Uint8Array>;
    };
    await mkdir(`${project}/assets/models`, { recursive: true });
    await writeFile(`${project}/assets/${model}`, await faceVrm({ blink }));
    await relayCall(editRpc, "world.apply", { ops: [face("face-a"), face("face-b")] });
    // Hooks cannot poll with expect; the subtrees spawn in a later Edit Step.
    while ((await blinkMorph("face-b").catch(() => undefined)) === undefined) {
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  });

  afterAll(async () => {
    await relayCall(editRpc, "world.apply", {
      ops: [
        { op: "despawn", entity: "face-a" },
        { op: "despawn", entity: "face-b" },
      ],
    }).catch(() => undefined);
    await rm(`${project}/assets/${model}`, { force: true });
  });

  test("an Expression slid to 1 in Edit Mode sets the Morph weight it binds in that instance alone, which the saved Scene leaves out and Undo never holds; selecting another instance puts it back", async () => {
    await ui.select("face-a");
    // An edit of the Editor's own before the preview, for Undo to take back.
    const before = await worldHash();
    await ui.enter(ui.inspected("icicle.Transform").getByLabel("translation[2]"), "-0.5");
    await expect.poll(worldHash).not.toBe(before);
    const edited = await worldHash();
    const unsaved = await ui.unsaved();

    const blink = page
      .getByRole("group", { name: enUS.inspector.expressions, exact: true })
      .getByRole("slider", { name: "blink", exact: true });
    await blink.focus();
    await page.keyboard.press("End");
    await expect.poll(() => blinkMorph("face-a")).toBe(1);
    expect(await blinkMorph("face-b")).toBe(0);
    expect(await blink.getAttribute("aria-valuetext")).toBe("100%");

    expect(await worldHash()).toBe(edited);
    expect(await ui.unsaved()).toBe(unsaved);
    const { scene } = (await relayCall(editRpc, "scene.save")) as { scene: object };
    const saved = JSON.stringify(scene);
    expect(saved).toContain("face-a");
    expect(saved).not.toContain("icicle.MorphWeights");
    expect(saved).not.toContain("icicle.vrm.ExpressionPreview");
    expect(saved).not.toMatch(/"weights":\[[^\]]*1/);

    await ui.command("Undo").click();
    await expect.poll(worldHash).toBe(before);
    expect(await blinkMorph("face-a")).toBe(1);
    await ui.command("Redo").click();
    await expect.poll(worldHash).toBe(edited);

    await ui.select("face-b");
    await expect.poll(() => blinkMorph("face-a")).toBe(0);
  });
});

// Last: it reloads the page.
test("after its renderer crashes, the window reloads and the Editor recovers the World it had", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "survivor",
  });
  const before = await worldHash();
  // The Scene saved last was the file saved as, so its recovery Scene is named after that file.
  await expect
    .poll(() => readFile(`${project}/.icicle/editor/recovery/saved.iscene`, "utf8").catch(() => ""))
    .toContain("survivor");

  // Killed: a crash dumps core first, and where a pipe such as systemd-coredump takes the dump it
  // reads all of the renderer's memory, 15–20 s on CI, before the window hears it is gone.
  await editor.evaluate(({ webContents }) => {
    const pid = webContents.getAllWebContents()[0]?.getOSProcessId();
    if (pid) process.kill(pid, "SIGKILL");
  });
  // Playwright gives up on a crashed page, so the main process reads the reloaded one.
  const reloaded = editorUiByScript((script) =>
    editor.evaluate(
      ({ webContents }, script) => webContents.getAllWebContents()[0]?.executeJavaScript(script),
      script,
    ),
  );
  await expect.poll(reloaded.appShown).toMatchObject({ appMode: "edit", appStatus: "running" });
  const apps = (await relayCall("/__icicle/rpc", "host.apps")) as object[];
  expect(apps).toContainEqual(expect.objectContaining({ appId: "edit", mode: "edit" }));

  expect(await worldHash()).toBe(before);
  // Recovered, so unsaved: the file holds the World from before. The status shows the Edit App
  // once the Host lists it; its Session, and so the Scene bar, comes after.
  await expect.poll(reloaded.unsaved).toBe("true");
  await expect.poll(reloaded.prompts).toContain("The Editor closed unexpectedly");
});
