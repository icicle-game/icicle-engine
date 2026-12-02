import { playwright } from "@vitest/browser-playwright";
import type { Plugin } from "vite";
import { defineConfig, type ViteUserConfig } from "vitest/config";
import type { BrowserCommand } from "vitest/node";
import { assetIdScanner } from "./packages/node-io/src/index.ts";
import { runPhysicsPage } from "./test/physics-commands.ts";
import { runProjectPage } from "./test/project-commands.ts";
import {
  closeRelayPage,
  openRelayPage,
  relayApps,
  relayCall,
  relayMcp,
  relayPageWrite,
  relayWriteFile,
  takeRelayFile,
} from "./test/relay-commands.ts";
import { driveShowcaseDev, runShowcaseBuild } from "./test/showcase-commands.ts";

// Default: the real GPU through ANGLE on Vulkan. WEBGPU_ADAPTER=swiftshader: Chromium's CPU fallback.
// ANGLE must be on Vulkan or SwiftShader too: on its default GL backend, presenting a WebGPU canvas
// destroys the device. With SwiftShader, Chromium's own Vulkan must be SwiftShader as well: on the
// system driver (lavapipe on a machine without a GPU) the page shows WebGPU canvases blank. On the
// real GPU the page's content is rasterized on the CPU: on ANGLE Vulkan, rasterizing a rounded box
// with a blurred shadow can crash the GPU process (Intel's Mesa driver does), and every WebGPU device
// with it. WebGPU and compositing stay on the GPU.
const webgpuFlags = [
  "--enable-unsafe-webgpu",
  "--enable-features=Vulkan",
  ...(process.env.WEBGPU_ADAPTER === "swiftshader"
    ? ["--use-angle=swiftshader", "--use-vulkan=swiftshader"]
    : ["--use-angle=vulkan", "--disable-gpu-rasterization"]),
];

/** Emulates the OS's preferred color scheme for the page; null puts the real one back. */
const emulateColorScheme: BrowserCommand<["light" | "dark" | null]> = ({ page }, colorScheme) =>
  page.emulateMedia({ colorScheme });

/**
 * Drags the real mouse over the element `selector` finds in the test's frame, from one point to
 * another, each given as fractions of its box, in `steps` moves.
 */
const mouseDrag: BrowserCommand<
  [string, [number, number], [number, number], number?, ("middle" | "right")?]
> = async (context, selector, from, to, steps = 10, clicked) => {
  const box = await (await context.frame()).locator(selector).boundingBox();
  if (!box) throw new Error(`Nothing to drag: ${selector} is not shown.`);
  const at = ([x, y]: [number, number]) => [box.x + x * box.width, box.y + y * box.height] as const;
  await context.page.mouse.move(...at(from));
  await context.page.mouse.down();
  await context.page.mouse.move(...at(to), { steps });
  if (clicked) {
    await context.page.mouse.down({ button: clicked });
    await context.page.mouse.up({ button: clicked });
  }
  await context.page.mouse.up();
};

/**
 * Answers, for the test Projects whose pages this server serves without the Relay, where their Asset
 * Ids were last seen: an editing session's cache, which tells such a page where the Game is.
 */
const lastSeenIds: Plugin = {
  name: "last-seen-ids",
  configureServer(server) {
    server.middlewares.use((req, res, next) => {
      const project = /^\/(test\/[\w-]+)\/\.icicle\/cache\/asset-ids\.json/.exec(
        req.url ?? "",
      )?.[1];
      if (project === undefined) return next();
      const ids = assetIdScanner(project, ["src"])([]).map(([path, id]) => [id, path]);
      res.setHeader("Content-Type", "application/json");
      res.end(JSON.stringify(Object.fromEntries(ids)));
    });
  },
};

// A UI Build Boundary that its deps do not rebuild when it should throws.
const checkBoundaries = { ICICLE_CHECK_BOUNDARIES: "1" };

const config: ViteUserConfig = defineConfig({
  test: {
    globalSetup: ["test/setup/temp-root.ts"],
    projects: [
      {
        test: {
          name: "unit",
          environment: "node",
          include: [
            "packages/*/src/**/*.test.ts",
            "packages/*/scripts/**/*.test.ts",
            "test/**/*.test.ts",
          ],
          exclude: ["**/*.gpu.test.ts", "**/*.browser.test.ts"],
          setupFiles: ["test/setup/temp-dir.ts"],
          // Files run in parallel and share the CPU with whatever else the machine runs: a test that
          // takes 1 s of CPU takes 5 s at load 80 on 16 cores.
          testTimeout: 30_000,
          env: checkBoundaries,
        },
      },
      {
        test: {
          name: "gpu-node",
          environment: "node",
          env: checkBoundaries,
          // A native Dawn crash takes down one child process, not the runner.
          pool: "forks",
          include: ["packages/*/src/**/*.gpu.test.ts", "test/**/*.gpu.test.ts"],
          globalSetup: ["test/setup/naga.ts"],
          // Before temp-dir.ts, whose afterAll then still runs when the naga check fails.
          setupFiles: [
            "test/setup/gpu-node.ts",
            "test/setup/naga-shaders.ts",
            "test/setup/temp-dir.ts",
          ],
          // The first requestAdapter on a cold CI runner spends seconds initializing lavapipe.
          testTimeout: 30_000,
        },
      },
      {
        // An App Worker the test page starts imports wesl; found mid-run, it would reload the page.
        optimizeDeps: {
          include: ["@icicle-engine/render > wesl"],
        },
        plugins: [lastSeenIds],
        server: {
          headers: {
            "Cross-Origin-Opener-Policy": "same-origin",
            "Cross-Origin-Embedder-Policy": "require-corp",
          },
        },
        test: {
          name: "browser",
          include: ["packages/*/src/**/*.browser.test.ts", "test/**/*.browser.test.ts"],
          // Tests build Apps in Workers from cold dev servers, and the page, the servers and the
          // runner share the CPU: one that takes 2 s on an idle machine takes 20 s at load 100+.
          testTimeout: 60_000,
          hookTimeout: 60_000,
          browser: {
            enabled: true,
            headless: true,
            provider: playwright({ launchOptions: { args: webgpuFlags } }),
            instances: [{ browser: "chromium" }],
            commands: {
              openRelayPage,
              relayCall,
              relayApps,
              relayMcp,
              relayPageWrite,
              relayWriteFile,
              takeRelayFile,
              closeRelayPage,
              runPhysicsPage,
              runProjectPage,
              driveShowcaseDev,
              runShowcaseBuild,
              emulateColorScheme,
              mouseDrag,
            },
          },
        },
      },
    ],
  },
});

export default config;
