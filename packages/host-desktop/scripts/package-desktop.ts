import { resolve } from "node:path";
import { parseArgs } from "node:util";
import { type DesktopTargetPlatform, packageDesktop } from "../src/package-desktop.ts";

const { values, positionals } = parseArgs({
  args: process.argv.slice(2),
  allowPositionals: true,
  options: {
    platform: { type: "string", default: "all" },
    out: { type: "string", default: "dist/desktop" },
    name: { type: "string" },
    addon: { type: "string" },
  },
});

const projectDir = positionals[0];
if (!projectDir) {
  process.stderr.write(
    "Usage: node packages/host-desktop/scripts/package-desktop.ts <projectDir> [--platform linux|win32|all] [--out dir] [--name app]\n",
  );
  process.exit(2);
}

const platform = values.platform as DesktopTargetPlatform | "all";
if (platform !== "linux" && platform !== "win32" && platform !== "all") {
  process.stderr.write(`Invalid --platform "${values.platform}"; use linux, win32 or all.\n`);
  process.exit(2);
}

const result = await packageDesktop({
  projectDir: resolve(projectDir),
  outDir: resolve(values.out),
  platform,
  ...(values.name ? { name: values.name } : {}),
  ...(values.addon ? { nativeAddonPath: resolve(values.addon) } : {}),
});

process.stdout.write(`${JSON.stringify(result, null, 2)}\n`);
