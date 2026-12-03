import { existsSync } from "node:fs";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import type { Optional } from "@icicle-engine/core";
import { packageDesktop } from "@icicle-engine/host-desktop";
import { bundledEngineExports, withPublishTarget } from "@icicle-engine/host-node";
import type { ViteAlias, VitePlugin } from "@icicle-engine/vite";
import { writeProjectTsconfig } from "./project-tsconfig.ts";

export type PublishTarget = "desktop" | "web";

export interface PublishProjectOptions {
  readonly projectDir: string;
  readonly target: PublishTarget;
  readonly outDir: string;
  /** Output bundle name; the Project directory name by default. */
  readonly name?: Optional<string>;
  /** Bakes Assets and validates references; true by default. */
  readonly bake?: Optional<boolean>;
}

export interface PublishProjectResult {
  readonly target: PublishTarget;
  readonly outputDir: string;
  /** The executable launcher for Desktop, or `index.html` for Web. */
  readonly entry: string;
  readonly bakedAssets: number;
}

const VIRTUAL_ENTRY_ID = "/__icicle_publish_entry.ts";
const VIRTUAL_ENTRY_RESOLVED = "\0icicle-publish-entry.ts";

const escapeHtml = (text: string): string =>
  text
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");

const escapeRegex = (text: string): string => text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");

/** Maps every `@icicle-engine/*` export specifier to its file inside the Bundled Engine. */
function engineAliases(): ViteAlias[] {
  return bundledEngineExports().map(({ specifier, path }) => ({
    find: new RegExp(`^${escapeRegex(specifier)}$`),
    replacement: path,
  }));
}

/** Default full-viewport HTML page for Projects that do not provide their own `index.html`. */
function defaultWebHtml(title: string): string {
  return `<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <title>${escapeHtml(title)}</title>
    <style>
      html, body {
        margin: 0;
        width: 100%;
        height: 100%;
        overflow: hidden;
        background: #0d1015;
        color: #e6e9ef;
        font-family: system-ui, -apple-system, sans-serif;
      }
      #view {
        display: block;
        width: 100%;
        height: 100%;
      }
      #error {
        position: fixed;
        inset: 16px;
        margin: 0;
        padding: 12px 16px;
        max-width: 640px;
        height: fit-content;
        border-radius: 6px;
        border: 1px solid #bf616a;
        background: rgba(59, 29, 34, 0.94);
        color: #f8d7da;
        font-size: 14px;
        line-height: 1.5;
        white-space: pre-wrap;
      }
      #error[hidden] {
        display: none;
      }
    </style>
  </head>
  <body>
    <canvas id="view"></canvas>
    <p id="error" role="alert" hidden></p>
    <script type="module" src="${VIRTUAL_ENTRY_ID}"></script>
  </body>
</html>
`;
}

/** Default boot module mounting the Project's Game on `#view` in Play mode. */
const DEFAULT_WEB_ENTRY = `import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

const canvas = document.querySelector("#view");
const errorBox = document.querySelector("#error");

const showError = (message) => {
  if (!(errorBox instanceof HTMLElement)) return;
  errorBox.hidden = false;
  errorBox.textContent = message;
};

if (!(canvas instanceof HTMLCanvasElement)) {
  showError("Missing #view canvas element.");
} else {
  const fit = () => {
    const dpr = Math.max(1, Math.min(window.devicePixelRatio || 1, 2));
    const width = Math.max(1, Math.round(window.innerWidth * dpr));
    const height = Math.max(1, Math.round(window.innerHeight * dpr));
    if (canvas.width !== width) canvas.width = width;
    if (canvas.height !== height) canvas.height = height;
  };
  fit();
  window.addEventListener("resize", fit);

  openProject({
    canvas: (_, win) => (win === "main" ? canvas : undefined),
  })
    .then((manifest) =>
      createInspectionClient(connect()).call("host.create_app", {
        appId: "main",
        mode: "play",
        scene: manifest.startScenePath,
      }),
    )
    .catch((e) => {
      showError(e instanceof Error ? e.message : String(e));
    });
}
`;

/** Supplies a virtual `index.html` and boot module without writing into the Project directory. */
function virtualEntryPlugin(indexPath: string, title: string): VitePlugin {
  const normalizedIndex = indexPath.replaceAll("\\", "/");
  return {
    name: "icicle-publish-entry",
    enforce: "pre",
    resolveId(id) {
      const normalized = id.replaceAll("\\", "/");
      if (normalized === normalizedIndex) return normalizedIndex;
      if (id === VIRTUAL_ENTRY_ID) return VIRTUAL_ENTRY_RESOLVED;
      return undefined;
    },
    load(id) {
      if (id.replaceAll("\\", "/") === normalizedIndex) return defaultWebHtml(title);
      if (id === VIRTUAL_ENTRY_RESOLVED) return DEFAULT_WEB_ENTRY;
      return undefined;
    },
  };
}

/**
 * Publishes a Project as a static Web bundle into `<outDir>/<name>-web`, ready for any static host
 * serving Cross-Origin-Opener-Policy / Cross-Origin-Embedder-Policy headers.
 */
export async function publishWeb(
  options: Omit<PublishProjectOptions, "target">,
): Promise<PublishProjectResult> {
  return withPublishTarget(
    {
      projectDir: options.projectDir,
      outDir: options.outDir,
      suffix: "web",
      name: options.name,
      bake: options.bake,
    },
    async (stage) => {
      await writeProjectTsconfig(stage.projectDir);
      const cacheDir = await mkdtemp(join(tmpdir(), "icicle-publish-vite-"));
      try {
        const { icicle, viteBuild: build } = await import("@icicle-engine/vite");
        const indexPath = join(stage.projectDir, "index.html");
        const hasCustomIndex = existsSync(indexPath);
        const plugins: VitePlugin[] = hasCustomIndex
          ? [icicle()]
          : [virtualEntryPlugin(indexPath, stage.name), icicle()];
        await build({
          root: stage.projectDir,
          base: "./",
          cacheDir,
          configFile: false,
          logLevel: "silent",
          resolve: { alias: engineAliases() },
          plugins,
          build: {
            outDir: stage.outputDir,
            emptyOutDir: true,
            ...(hasCustomIndex ? {} : { rolldownOptions: { input: indexPath } }),
          },
        });

        const bakedAssets = stage.shouldBake ? await stage.bakeInto(stage.outputDir) : 0;
        return {
          target: "web",
          outputDir: stage.outputDir,
          entry: join(stage.outputDir, "index.html"),
          bakedAssets,
        };
      } finally {
        await rm(cacheDir, { recursive: true, force: true }).catch(() => {});
      }
    },
  );
}

/** Publishes a Project for Desktop or Web. */
export async function publishProject(
  options: PublishProjectOptions,
): Promise<PublishProjectResult> {
  if (options.target === "web") return publishWeb(options);
  const packaged = await packageDesktop(options);
  return {
    target: "desktop",
    outputDir: packaged.outputDir,
    entry: packaged.launcher,
    bakedAssets: packaged.bakedAssets,
  };
}
