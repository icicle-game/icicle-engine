import {
  type App,
  createApp,
  InspectionPlugin,
  type JsonValue,
  type Send,
  serveInspection,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { createAppSession } from "./app-session.ts";
import { NO_SELECTION } from "./selection/selection.ts";
import { createStatusFeed } from "./status-feed.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(): Promise<App> {
  const app = createApp({ plugins: [InspectionPlugin] });
  apps.push(app);
  await app.start();
  return app;
}

/** A session of the App behind `send`. */
const sessionOf = (send: Send) =>
  createAppSession({
    id: "main",
    connect: () => send,
    selection: { current: NO_SELECTION, set() {} },
    now: () => 0,
  });

/** `send`, but the methods in `answers` are answered with the given results. */
function answering(send: Send, answers: Record<string, JsonValue>): Send {
  return async (message, signal) => {
    const { id, method } = JSON.parse(message);
    if (!(method in answers)) return send(message, signal);
    return JSON.stringify({ jsonrpc: "2.0", id, result: answers[method] });
  };
}

test("the status feed counts the App's errors and warnings and keeps the newest of them", async () => {
  const main = await started();
  const feed = createStatusFeed(sessionOf(serveInspection(main)));
  main.log.write("warn", "test", "first warning");
  main.log.write("error", "test", "an error");
  main.log.write("info", "test", "not a problem");
  main.log.write("warn", "test", "second warning");
  await feed.pull();
  expect([feed.errors, feed.warnings, feed.problem]).toEqual([1, 2, "second warning"]);

  main.log.write("error", "test", "another error");
  await feed.pull();
  expect([feed.errors, feed.warnings, feed.problem]).toEqual([2, 2, "another error"]);
});

test("the status feed starts counting again when another App takes the appId", async () => {
  const first = await started();
  let send = serveInspection(first);
  const app = sessionOf((m, s) => send(m, s));
  const feed = createStatusFeed(app);
  await app.cache.pull();
  first.log.write("error", "test", "gone with the App");
  await feed.pull();
  expect(feed.errors).toBe(1);

  const next = await started();
  next.log.write("warn", "test", "fresh");
  send = serveInspection(next);
  await app.cache.pull();
  await feed.pull();
  expect([feed.errors, feed.warnings, feed.problem]).toEqual([0, 1, "fresh"]);
});

test("the status feed reads no jobs, frame rate, GPU or upscaler from an App with nothing to tell", async () => {
  const feed = createStatusFeed(sessionOf(serveInspection(await started())));
  await feed.pull();
  expect([feed.jobs, feed.fps, feed.gpu, feed.upscaler]).toEqual([
    undefined,
    undefined,
    undefined,
    undefined,
  ]);
});

test("the status feed reads the background jobs, the frame rate, the GPU with its tier and the main Window's upscaler", async () => {
  const main = await started();
  const feed = createStatusFeed(
    sessionOf(
      answering(serveInspection(main), {
        "asset.jobs": { importing: 2, baking: 7, done: 3, failed: [] },
        "render.frame_stats": { completedFps: 59.6, tier: "T1" },
        "render.device_info": {
          adapter: {
            vendor: "intel",
            architecture: "xe-2hpg",
            device: "intel-r-arc-tm-b580-graphics-bmg-g21-",
            description: "Intel open-source Mesa driver: Mesa 26.0.8-1ubuntu0.3",
            fallback: false,
          },
          backend: "vulkan",
          tier: "T2",
        },
        "render.view_info": {
          views: [
            { window: "other", upscaler: { backend: "dlss", renderScale: 0.5 } },
            { window: "main", upscaler: { backend: "fsr3", renderScale: 0.67 } },
          ],
          windows: [],
        },
      }),
    ),
  );
  await feed.pull();
  expect(feed.jobs).toEqual({ done: 3, total: 12 });
  expect(feed.fps).toBe(59.6);
  expect(feed.gpu).toEqual({ name: "Intel Arc B580", tier: "T1", software: false });
  expect(feed.upscaler).toEqual({ backend: "fsr3", renderScale: 0.67 });
  expect(feed.missingUpscaler).toBeUndefined();
});

test("the status feed tells of an upscaler asked for that the View renders without", async () => {
  const main = await started();
  const missing = async (enabled: boolean, backend?: string) => {
    const info = {
      views: [{ window: "main", ...(backend && { upscaler: { backend, renderScale: 1 } }) }],
      windows: [{ id: "main", upscaling: { enabled, backend: "fsr3" } }],
    };
    const feed = createStatusFeed(
      sessionOf(answering(serveInspection(main), { "render.view_info": info })),
    );
    await feed.pull();
    return feed.missingUpscaler;
  };
  expect(await missing(true, "none")).toBe("fsr3");
  expect(await missing(true)).toBe("fsr3");
  expect(await missing(true, "fsr3")).toBeUndefined();
  expect(await missing(false, "none")).toBeUndefined();
});

test("a GPU name keeps its vendor's spelling: NVIDIA GeForce RTX, AMD Radeon RX XT", async () => {
  const main = await started();
  const nameOf = async (vendor: string, device: string) => {
    const feed = createStatusFeed(
      sessionOf(
        answering(serveInspection(main), {
          "render.device_info": {
            adapter: { vendor, architecture: "", device, description: "", fallback: false },
            backend: "vulkan",
            tier: "T2",
          },
        }),
      ),
    );
    await feed.pull();
    return feed.gpu?.name;
  };
  expect(await nameOf("nvidia", "nvidia-geforce-rtx-4070-ti")).toBe("NVIDIA GeForce RTX 4070 Ti");
  expect(await nameOf("amd", "amd-radeon-rx-7800-xt")).toBe("AMD Radeon RX 7800 XT");
  expect(await nameOf("nvidia", "nvidia-geforce-gtx-1660")).toBe("NVIDIA GeForce GTX 1660");
  expect(await nameOf("intel", "intel-r-uhd-graphics-770")).toBe("Intel UHD");
});

test("a software adapter is named by its driver and marked as software", async () => {
  const main = await started();
  const feed = createStatusFeed(
    sessionOf(
      answering(serveInspection(main), {
        "render.device_info": {
          adapter: {
            vendor: "mesa",
            architecture: "",
            device: "llvmpipe-llvm-20-1-2-256-bits",
            description: "llvmpipe: Mesa 26.0.8-1ubuntu0.3",
            fallback: true,
          },
          backend: "vulkan",
          tier: "T0",
        },
      }),
    ),
  );
  await feed.pull();
  expect(feed.gpu).toEqual({ name: "llvmpipe", tier: "T0", software: true });
});
