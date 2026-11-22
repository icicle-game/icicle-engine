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
