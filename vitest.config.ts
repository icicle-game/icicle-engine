import solid from "@solidjs/vite-plugin";
import { playwright } from "@vitest/browser-playwright";
import { defineConfig, type ViteUserConfig } from "vitest/config";
import type { BrowserCommand } from "vitest/node";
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
const mouseDrag: BrowserCommand<[string, [number, number], [number, number], number?]> = async (
  context,
  selector,
  from,
  to,
  steps = 10,
) => {
  const box = await (await context.frame()).locator(selector).boundingBox();
  if (!box) throw new Error(`Nothing to drag: ${selector} is not shown.`);
  const at = ([x, y]: [number, number]) => [box.x + x * box.width, box.y + y * box.height] as const;
  await context.page.mouse.move(...at(from));
  await context.page.mouse.down();
  await context.page.mouse.move(...at(to), { steps });
  await context.page.mouse.up();
};

const config: ViteUserConfig = defineConfig({
  test: {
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
          exclude: [
            "**/*.gpu.test.ts",
            "**/*.browser.test.ts",
            "**/*.electron.test.ts",
            "**/*.artifact.test.ts",
            "packages/editor/**",
          ],
          // Files run in parallel and share the CPU with whatever else the machine runs: a test that
          // takes 1 s of CPU takes 5 s at load 80 on 16 cores.
          testTimeout: 30_000,
        },
      },
      {
        // In a DOM environment solid-js resolves to its browser build; under Node it gets the server
        // build, where effects never run and memos never update.
        plugins: [solid()],
        test: {
          name: "editor",
          environment: "happy-dom",
          include: ["packages/editor/src/**/*.test.{ts,tsx}"],
          exclude: ["**/*.browser.test.{ts,tsx}"],
          // Left external, Node would load it and its @solidjs/web with the `node` condition: the
          // server build, whose render() throws.
          server: { deps: { inline: ["@solidjs/testing-library"] } },
          testTimeout: 30_000,
        },
      },
      {
        test: {
          name: "gpu-node",
          environment: "node",
          // A native Dawn crash takes down one child process, not the runner.
          pool: "forks",
          include: ["packages/*/src/**/*.gpu.test.ts", "test/**/*.gpu.test.ts"],
          setupFiles: ["test/setup/gpu-node.ts"],
          // The first requestAdapter on a cold CI runner spends seconds initializing lavapipe.
          testTimeout: 30_000,
        },
      },
      {
        // The Editor's components, laid out for real.
        plugins: [solid()],
        // An App Worker the test page starts imports it, and the Editor's component tests the Solid
        // ones; found mid-run, any of them would reload the page.
        optimizeDeps: {
          include: [
            "@icicle-engine/render > wesl",
            "@icicle-engine/editor > @solidjs/testing-library",
            "@icicle-engine/editor > @solidjs/web",
            "@icicle-engine/editor > solid-js",
            "@icicle-engine/editor > solid-js/refresh",
          ],
        },
        server: {
          headers: {
            "Cross-Origin-Opener-Policy": "same-origin",
            "Cross-Origin-Embedder-Policy": "require-corp",
          },
        },
        test: {
          name: "browser",
          include: ["packages/*/src/**/*.browser.test.{ts,tsx}", "test/**/*.browser.test.ts"],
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
      {
        test: {
          name: "electron",
          environment: "node",
          include: ["packages/*/src/**/*.electron.test.ts"],
          setupFiles: ["packages/editor-electron/src/test/user-config.ts"],
          // Each file opens test/editor-project in an Editor, and they write the same files there.
          fileParallelism: false,
          // Starting Electron and its first App Worker takes seconds on a cold machine.
          hookTimeout: 60_000,
          // The Editor, its App Workers and the dev server share the CPU with whatever else the
          // machine runs: a rebuild or a Play App start that takes 2 s idle takes 10–15 s at load 80.
          testTimeout: 60_000,
          expect: { poll: { timeout: 30_000 } },
        },
      },
      {
        // The packaged Editor in dist/editor/, which `pnpm package:editor` builds first.
        test: {
          name: "artifact",
          environment: "node",
          include: ["packages/*/scripts/**/*.artifact.test.ts"],
          setupFiles: ["packages/editor-electron/src/test/user-config.ts"],
          fileParallelism: false,
          hookTimeout: 60_000,
          testTimeout: 60_000,
          expect: { poll: { timeout: 30_000 } },
        },
      },
    ],
  },
});

export default config;
