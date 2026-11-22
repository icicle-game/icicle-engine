import { rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { decode } from "fast-png";
import { _electron, type ElectronApplication, type Page } from "playwright";
import type { ViteDevServer } from "vite";
import { afterAll, beforeAll, expect, test } from "vitest";
import { serveProject } from "./server.ts";

/** A Project whose Game paints the left half of its View magenta. */
const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));

let server: ViteDevServer;
let base: string;
let editor: ElectronApplication;
let page: Page;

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

/** Waits until the page has announced the App `appId` to the Relay. */
async function untilAnnounced(appId: string): Promise<void> {
  for (let tries = 0; ; tries++) {
    const listed = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
    if (listed.some((l) => l.appId === appId)) return;
    if (tries === 300) throw new Error(`The Editor never announced "${appId}".`);
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
}

beforeAll(async () => {
  server = await serveProject(project);
  base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  editor = await _electron.launch({
    args: [...electronTestArgs(), main, `${base}/__icicle/editor/`],
  });
  page = await editor.firstWindow();
  await untilAnnounced("edit");
});

afterAll(async () => {
  await editor?.close();
  await server?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

test("the Editor page is cross-origin isolated", async () => {
  expect(await page.evaluate(() => crossOriginIsolated)).toBe(true);
});

test("the Editor opens the Project in an Edit App that agents see through the Relay", async () => {
  const apps = (await relayCall("/__icicle/rpc", "host.apps")) as object[];
  expect(apps).toContainEqual(expect.objectContaining({ appId: "edit", mode: "edit" }));
  const { total } = (await relayCall("/__icicle/rpc/edit", "world.query", {
    with: ["icicle.Camera"],
  })) as { total: number };
  expect(total).toBe(1);
});

test("the status bar shows the Edit App's app.info", async () => {
  await expect
    .poll(() => page.locator("[data-panel=status]").textContent())
    .toContain("edit · running");
});

// On a machine without a GPU, SwiftShader's WebGPU in an App Worker loses its device on the
// first readback, and the compositor never shows the canvas; the frame checks need a real GPU.
const realGpu = process.env.WEBGPU_ADAPTER !== "swiftshader";

test.skipIf(!realGpu)(
  "render.screenshot of the Edit App through the Relay is not blank",
  async () => {
    const shot = await relayCall("/__icicle/rpc/edit", "render.screenshot", {
      path: ".icicle/out/editor.png",
    });
    expect(shot).toMatchObject({ likelyBlank: false });
  },
);

test.skipIf(!realGpu)("the viewport shows the frame the Edit App presents", async () => {
  const leftQuarter = async () => {
    const shot = decode(await page.locator("[data-panel=viewport] canvas").screenshot());
    const at =
      shot.channels * (Math.floor(shot.height / 2) * shot.width + Math.floor(shot.width / 4));
    return [...shot.data.slice(at, at + 3)];
  };
  // The compositor may show the canvas a few frames after the App first presents to it.
  await expect.poll(leftQuarter, { timeout: 10_000 }).toEqual([255, 0, 255]);
});

/** An Entity's Components as an agent reads them through the Relay. */
const componentsOf = async (entity: string | number) =>
  (
    (await relayCall("/__icicle/rpc/edit", "world.get_components", { entity })) as {
      components: Record<string, Record<string, unknown>>;
    }
  ).components;

const treeRow = (name: string) =>
  page.locator("[data-panel=tree] li > button", { hasText: new RegExp(`^${name}$`) });
const inspected = (component: string) =>
  page.locator(`[data-panel=inspector] [data-component="${component}"]`);

test("an Entity an agent spawns through the Relay is in the entity tree a frame later", async () => {
  const shown = await page.evaluate(async () => {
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
    return document.querySelector(`[data-panel=tree] [data-entity="${result.entity}"]`) !== null;
  });
  expect(shown).toBe(true);
});

test("a Transform field changed in the inspector is what agents read through the Relay", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  await treeRow("crate").click();
  const x = inspected("icicle.Transform").getByLabel("translation[0]");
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
  await treeRow("spinner").click();
  const spin = inspected("fixture.Spin");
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

test("Components are added and removed in the inspector", async () => {
  await relayCall("/__icicle/rpc/edit", "world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "barrel",
  });
  await treeRow("barrel").click();
  await page.getByLabel("Add Component").selectOption("fixture.Spin");
  await expect
    .poll(async () => (await componentsOf("barrel"))["fixture.Spin"])
    .toEqual({ speed: 0, axis: [0, 0, 0], mode: "loop", label: "" });

  await inspected("fixture.Spin").getByRole("button", { name: "Remove fixture.Spin" }).click();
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
  await expect.poll(() => treeRow("Transform-1").count()).toBe(1);
  expect(Object.keys(await componentsOf("Transform-1"))).toContain("icicle.Transform");

  await treeRow("Transform-1").dragTo(treeRow("shelf"));
  const { entity: shelf } = (await relayCall("/__icicle/rpc/edit", "world.get_components", {
    entity: "shelf",
  })) as { entity: number };
  await expect
    .poll(async () => (await componentsOf("Transform-1"))["icicle.ChildOf"])
    .toEqual({ parent: shelf });

  await treeRow("shelf").click();
  await page.getByRole("button", { name: "Despawn Entity", exact: true }).click();
  await expect.poll(() => treeRow("shelf").count()).toBe(0);
  expect(await treeRow("Transform-1").count()).toBe(0);
  await expect(componentsOf("Transform-1")).rejects.toThrow("icicle.no_entity");
});

// Last: it reloads the page.
test("after its renderer crashes, the window reloads and the Editor opens the Project again", async () => {
  await editor.evaluate(({ webContents }) =>
    webContents.getAllWebContents()[0]?.forcefullyCrashRenderer(),
  );
  // Playwright gives up on a crashed page, so the main process reads the reloaded one.
  const status = () =>
    editor.evaluate(({ webContents }) =>
      webContents
        .getAllWebContents()[0]
        ?.executeJavaScript(`document.querySelector("[data-panel=status]")?.textContent`),
    );
  await expect.poll(status, { timeout: 20_000 }).toContain("edit · running");
  const apps = (await relayCall("/__icicle/rpc", "host.apps")) as object[];
  expect(apps).toContainEqual(expect.objectContaining({ appId: "edit", mode: "edit" }));
});

/**
 * Switches for a test run: no Chromium sandbox (it needs a setuid helper); the real GPU through
 * ANGLE on Vulkan, or with WEBGPU_ADAPTER=swiftshader Chromium's CPU fallback; and without a
 * display, headless with a real screen size (it is 1×1 otherwise).
 */
function electronTestArgs(): string[] {
  return [
    "--no-sandbox",
    ...(process.env.WEBGPU_ADAPTER === "swiftshader"
      ? ["--use-angle=swiftshader", "--enable-unsafe-webgpu"]
      : ["--use-angle=vulkan"]),
    ...(process.env.DISPLAY
      ? []
      : ["--ozone-platform=headless", "--ozone-override-screen-size=1280,800"]),
  ];
}
