import { existsSync, readdirSync, readFileSync } from "node:fs";
import { mkdtemp, readdir, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, join, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { IcicleError, type Optional } from "@icicle-engine/core";
import { packageDesktop } from "@icicle-engine/host-desktop";
import { bake, openProject } from "@icicle-engine/host-node";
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

const packagesDir = fileURLToPath(new URL("../../", import.meta.url));
const VIRTUAL_ENTRY_ID = "/__icicle_publish_entry.ts";
const VIRTUAL_ENTRY_RESOLVED = "\0icicle-publish-entry.ts";

const escapeHtml = (text: string): string =>
  text
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");

const escapeRegex = (text: string): string => text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");

const containsPath = (parent: string, child: string): boolean =>
  child === parent || child.startsWith(`${parent}${sep}`);

/** Maps every `@icicle-engine/*` export specifier to its file inside the Bundled Engine. */
function engineAliases(): ViteAlias[] {
  const aliases: { spec: string; replacement: string }[] = [];
  for (const name of readdirSync(packagesDir)) {
    const dir = join(packagesDir, name);
    let pkg: { exports?: Record<string, unknown> };
    try {
      pkg = JSON.parse(readFileSync(join(dir, "package.json"), "utf8"));
    } catch {
      continue;
    }
    for (const [subpath, target] of Object.entries(pkg.exports ?? {})) {
      if (typeof target !== "string") continue;
      const spec = `@icicle-engine/${name}${subpath.slice(1)}`;
      aliases.push({ spec, replacement: resolve(dir, target) });
    }
  }
  aliases.sort((a, b) => b.spec.length - a.spec.length);
  return aliases.map(({ spec, replacement }) => ({
    find: new RegExp(`^${escapeRegex(spec)}$`),
    replacement,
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
  const projectDir = resolve(options.projectDir);
  if (!(await openProject(projectDir, { baked: false }))) {
    throw new IcicleError("icicle.invalid_input", `"${projectDir}" is not a Project.`);
  }
  await writeProjectTsconfig(projectDir);
  const name = options.name ?? basename(projectDir);
  const outRoot = resolve(options.outDir);
  const outputDir = resolve(outRoot, `${name}-web`);
  if (containsPath(outputDir, projectDir)) {
    throw new IcicleError(
      "icicle.invalid_input",
      `Output directory "${outputDir}" cannot contain the Project directory.`,
    );
  }

  const hadOutRoot = existsSync(outRoot);
  const shouldBake = options.bake ?? true;
  const cacheDir = await mkdtemp(join(tmpdir(), "icicle-publish-vite-"));
  try {
    const { icicle, viteBuild: build } = await import("@icicle-engine/vite");
    const indexPath = join(projectDir, "index.html");
    const hasCustomIndex = existsSync(indexPath);
    const plugins: VitePlugin[] = hasCustomIndex
      ? [icicle()]
      : [virtualEntryPlugin(indexPath, name), icicle()];
    await build({
      root: projectDir,
      base: "./",
      cacheDir,
      configFile: false,
      logLevel: "silent",
      resolve: { alias: engineAliases() },
      plugins,
      build: {
        outDir: outputDir,
        emptyOutDir: true,
        ...(hasCustomIndex ? {} : { rolldownOptions: { input: indexPath } }),
      },
    });

    let bakedAssets = 0;
    if (shouldBake) {
      const result = await bake(projectDir, { out: outputDir });
      if (result.problems.length > 0) {
        throw new IcicleError("icicle.invalid_input", result.problems.join("\n"));
      }
      bakedAssets = result.assets;
    }
    return {
      target: "web",
      outputDir,
      entry: join(outputDir, "index.html"),
      bakedAssets,
    };
  } catch (e) {
    await rm(outputDir, { recursive: true, force: true }).catch(() => {});
    if (!hadOutRoot) {
      const remaining = await readdir(outRoot).catch(() => undefined);
      if (remaining?.length === 0) {
        await rm(outRoot, { recursive: true, force: true }).catch(() => {});
      }
    }
    throw e;
  } finally {
    await rm(cacheDir, { recursive: true, force: true }).catch(() => {});
  }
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
