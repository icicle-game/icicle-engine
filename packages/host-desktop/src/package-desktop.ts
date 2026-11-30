import { chmod, copyFile, cp, mkdir, stat, writeFile } from "node:fs/promises";
import { basename, join, resolve } from "node:path";
import type { Optional } from "@icicle-engine/core";
import { defaultNativeAddonPath } from "./native-addon.ts";

export type DesktopTargetPlatform = "linux" | "win32";

export interface PackageDesktopOptions {
  readonly projectDir: string;
  readonly outDir: string;
  readonly name?: Optional<string>;
  readonly platform?: Optional<DesktopTargetPlatform | "all">;
  readonly nativeAddonPath?: Optional<string>;
}

export interface PackagedDesktopTarget {
  readonly platform: DesktopTargetPlatform;
  readonly outputDir: string;
  readonly seaConfigPath: string;
  readonly launcherPath: string;
  readonly nativeAddonIncluded: boolean;
}

export interface PackageDesktopResult {
  readonly targets: readonly PackagedDesktopTarget[];
}

interface VendorLibrarySpec {
  readonly vendor: string;
  readonly library: string;
  readonly required: boolean;
  readonly notes: string;
}

function vendorLibrariesFor(platform: DesktopTargetPlatform): readonly VendorLibrarySpec[] {
  if (platform === "win32") {
    return [
      {
        vendor: "GLFW 3.4",
        library: "statically linked in icicle-desktop.node",
        required: true,
        notes:
          "Native Win32 windowing, OpenGL/Vulkan presentation, input, clipboard and DPI runtime",
      },
      {
        vendor: "Intel XeSS-SR",
        library: "libxess.dll",
        required: false,
        notes: "Optional Windows D3D12/Vulkan XMX & DP4a upscaler SDK",
      },
      {
        vendor: "NVIDIA DLSS-SR",
        library: "sl.interposer.dll",
        required: false,
        notes: "Optional NVIDIA Streamline interposer + nvngx_dlss.dll",
      },
      {
        vendor: "AMD FSR 4 / 3.1",
        library: "amd_fidelityfx_loader_vk.dll",
        required: false,
        notes:
          "Optional SHA-256 verified AMD FidelityFX loader (ICICLE_FSR_DLL + ICICLE_FSR3_SHA256)",
      },
    ];
  }
  return [
    {
      vendor: "GLFW 3.4",
      library: "statically linked in icicle-desktop.node",
      required: true,
      notes: "Statically linked GLFW 3.4 X11/Null windowing and GL3 pixel presentation runtime",
    },
    {
      vendor: "NVIDIA DLSS-SR",
      library: "libnvidia-ngx-dlss.so",
      required: false,
      notes: "Optional NVIDIA NGX Vulkan DLSS runtime on Linux x64/arm64",
    },
    {
      vendor: "AMD FSR 3.1",
      library: "builtin-vulkan-compute (or SHA-256 pinned libffx_fsr3_vk.so)",
      required: false,
      notes:
        "Built-in SPIR-V Vulkan Compute upscaler; external FidelityFX SO requires ICICLE_FSR3_SHA256 pin",
    },
  ];
}

async function exists(path: string): Promise<boolean> {
  return (await stat(path).catch(() => undefined)) !== undefined;
}

async function buildTargetLayout(
  platform: DesktopTargetPlatform,
  projectDir: string,
  outRoot: string,
  appName: string,
  nativeAddonPath: string,
): Promise<PackagedDesktopTarget> {
  const outputDir = join(outRoot, `${appName}-${platform}-x64`);
  const appDir = join(outputDir, "app");
  const nativeDir = join(outputDir, "native");
  const projectOutDir = join(outputDir, "project");
  await mkdir(appDir, { recursive: true });
  await mkdir(nativeDir, { recursive: true });
  await mkdir(projectOutDir, { recursive: true });

  // Copy project manifest, src and assets/baked (strictly excluding node_modules / dist / .icicle).
  await cp(projectDir, projectOutDir, {
    recursive: true,
    filter: (src) => {
      const base = basename(src);
      return base !== "node_modules" && base !== "dist" && base !== ".icicle" && base !== ".git";
    },
  });

  // Standalone Node 24 desktop entrypoint (zero Electron/Chromium).
  const entryPath = join(appDir, "entry.mjs");
  await writeFile(
    entryPath,
    [
      'import { resolve } from "node:path";',
      'import { fileURLToPath } from "node:url";',
      'import { runDesktopApp } from "@icicle-engine/host-desktop";',
      "",
      'const rootDir = resolve(fileURLToPath(new URL("..", import.meta.url)));',
      'const projectDir = resolve(rootDir, "project");',
      'const addonPath = resolve(rootDir, "native", "icicle-desktop.node");',
      "if (!process.env.ICICLE_DESKTOP_ADDON) {",
      "  process.env.ICICLE_DESKTOP_ADDON = addonPath;",
      "}",
      "",
      "await runDesktopApp({",
      "  app: {",
      "    game: projectDir,",
      '    gpu: process.env.ICICLE_GPU === "software" ? "software" : "hardware",',
      "  },",
      '  headless: process.env.ICICLE_HEADLESS === "1",',
      "});",
      "",
    ].join("\n"),
  );

  // Node 24 Single Executable Application (SEA) configuration.
  const seaBlob = `${appName}.blob`;
  const seaConfigPath = join(outputDir, "sea-config.json");
  await writeFile(
    seaConfigPath,
    `${JSON.stringify(
      {
        main: "app/entry.mjs",
        output: seaBlob,
        disableExperimentalSEAWarning: true,
        useSnapshot: false,
        useCodeCache: true,
      },
      null,
      2,
    )}\n`,
  );

  // Native addon binary when building for the current host platform.
  let nativeAddonIncluded = false;
  if (platform === process.platform && (await exists(nativeAddonPath))) {
    await copyFile(nativeAddonPath, join(nativeDir, "icicle-desktop.node"));
    nativeAddonIncluded = true;
  }

  // Legal per-platform vendor upscaler SDK placement manifest.
  await writeFile(
    join(nativeDir, "vendor-sdk-manifest.json"),
    `${JSON.stringify(
      {
        platform,
        arch: "x64",
        addonBinary: "icicle-desktop.node",
        addonIncluded: nativeAddonIncluded,
        libraries: vendorLibrariesFor(platform),
      },
      null,
      2,
    )}\n`,
  );

  // Direct Node 24 launcher script (no Electron, no Chromium).
  const launcherPath =
    platform === "win32" ? join(outputDir, "launch.cmd") : join(outputDir, "launch.sh");
  if (platform === "win32") {
    await writeFile(
      launcherPath,
      [
        "@echo off",
        "setlocal",
        'set "ROOT=%~dp0"',
        'set "ICICLE_DESKTOP_ADDON=%ROOT%native\\icicle-desktop.node"',
        'node "%ROOT%app\\entry.mjs" %*',
        "",
      ].join("\r\n"),
    );
  } else {
    await writeFile(
      launcherPath,
      [
        "#!/usr/bin/env bash",
        "set -euo pipefail",
        'ROOT="$(cd "$(dirname "$0")" && pwd)"',
        'export ICICLE_DESKTOP_ADDON="$ROOT/native/icicle-desktop.node"',
        'exec node "$ROOT/app/entry.mjs" "$@"',
        "",
      ].join("\n"),
    );
    await chmod(launcherPath, 0o755);
  }

  await writeFile(
    join(outputDir, "manifest.json"),
    `${JSON.stringify(
      {
        format: "icicle.desktop-package@1",
        name: appName,
        platform,
        arch: "x64",
        runtime: "node24",
        electronFree: true,
        seaConfig: "sea-config.json",
        launcher: basename(launcherPath),
        nativeAddonIncluded,
      },
      null,
      2,
    )}\n`,
  );

  return {
    platform,
    outputDir,
    seaConfigPath,
    launcherPath,
    nativeAddonIncluded,
  };
}

/**
 * Packages a Project into standalone Node 24 desktop release layouts for Linux and/or Windows,
 * containing SEA configuration, native addon metadata, vendor SDK manifests and zero Electron/Chromium files.
 */
export async function packageDesktop(
  options: PackageDesktopOptions,
): Promise<PackageDesktopResult> {
  const projectDir = resolve(options.projectDir);
  const outDir = resolve(options.outDir);
  const appName = options.name ?? basename(projectDir);
  const addonPath = resolve(options.nativeAddonPath ?? defaultNativeAddonPath);
  const requested = options.platform ?? "all";
  const platforms: DesktopTargetPlatform[] = requested === "all" ? ["linux", "win32"] : [requested];

  await mkdir(outDir, { recursive: true });
  const targets: PackagedDesktopTarget[] = [];
  for (const platform of platforms) {
    targets.push(await buildTargetLayout(platform, projectDir, outDir, appName, addonPath));
  }
  return { targets };
}
