import { execFile } from "node:child_process";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { createInspectionClient, parseToml } from "@icicle-engine/core";
import { editorPlugin } from "@icicle-engine/editor";
import { createAppHost, decodePng, type RgbaImage } from "@icicle-engine/host-node";
import { createUserPreferenceStore } from "@icicle-engine/node-io";
import { expect, onTestFinished, test } from "vitest";

const adapter = process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

function meanLuma(img: RgbaImage): number {
  let sum = 0;
  for (let i = 0; i < img.data.length; i += 4) {
    const [r = 0, g = 0, b = 0] = img.data.subarray(i, i + 3);
    sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
  }
  return sum / (img.width * img.height);
}

test("an agent switches the Editor's Theme with editor.run_command: editor.state, the next screenshot and settings.toml all follow", {
  timeout: 120_000,
}, async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-editor-theme-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  const appHost = await createAppHost({
    game: fileURLToPath(new URL("./test/game-transforms.ts", import.meta.url)),
    mode: "edit",
    gpu: adapter,
    root: dir,
    paused: true,
    requestFrame: () => {},
  });
  onTestFinished(() => appHost.close());
  await appHost.create({
    appId: "editor",
    role: "editor",
    mode: "play",
    paused: true,
    game: editorPlugin({
      connect: (appId) => appHost.connect(appId),
      preferences: createUserPreferenceStore(join(dir, "config")),
    }),
  });
  const editor = createInspectionClient(appHost.connect("editor"));
  const shot = async (name: string) => {
    await editor.call("app.step", {});
    await editor.call("render.ready", {});
    const path = join(dir, `${name}.png`);
    await editor.call("render.screenshot", { path });
    return decodePng(await readFile(path));
  };

  const dark = await shot("before");
  await editor.call("editor.run_command", { id: "view.theme", args: { theme: "glacier-light" } });
  expect((await editor.call("editor.state", {})).theme.active).toBe("glacier-light");
  const light = await shot("after");
  expect(meanLuma(light)).toBeGreaterThan(meanLuma(dark) + 30);
  expect(parseToml(await readFile(join(dir, "config", "editor", "settings.toml"), "utf8"))).toEqual(
    { appearance: { theme: "glacier-light" } },
  );
});

/** A user config directory in the repository's scratch folder, removed after the test. */
async function scratchConfig() {
  const scratch = fileURLToPath(new URL("../../../.icicle/scratch/", import.meta.url));
  await mkdir(scratch, { recursive: true });
  const dir = await mkdtemp(join(scratch, "editor-theme-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

const pixel = (img: RgbaImage, x: number, y: number) => [
  ...img.data.subarray((y * img.width + x) * 4, (y * img.width + x) * 4 + 3),
];

const themeFile = (app: string) =>
  `name = "Fjord"\nextends = "glacier"\n\n[colors]\n"surface.app" = "${app}"\n`;

test("an agent writes a Theme file and switches to it: editor.state lists it, the screenshot shows it, and an edit of the file shows at once", {
  timeout: 120_000,
}, async () => {
  const config = await scratchConfig();
  const themes = join(config, "editor", "themes");
  await mkdir(themes, { recursive: true });
  await writeFile(join(themes, "fjord.toml"), themeFile("#ff0000"));
  const appHost = await createAppHost({
    game: fileURLToPath(new URL("./test/game-transforms.ts", import.meta.url)),
    mode: "edit",
    gpu: adapter,
    root: config,
    paused: true,
    requestFrame: () => {},
  });
  onTestFinished(() => appHost.close());
  await appHost.create({
    appId: "editor",
    role: "editor",
    mode: "play",
    paused: true,
    game: editorPlugin({
      connect: (appId) => appHost.connect(appId),
      preferences: createUserPreferenceStore(config),
    }),
  });
  const editor = createInspectionClient(appHost.connect("editor"));
  const shot = async (name: string) => {
    await editor.call("app.step", {});
    await editor.call("render.ready", {});
    const path = join(config, `${name}.png`);
    await editor.call("render.screenshot", { path });
    return decodePng(await readFile(path));
  };

  expect(pixel(await shot("glacier"), 1, 1)).toEqual([0x0b, 0x0f, 0x13]);
  await editor.call("editor.run_command", { id: "view.theme", args: { theme: "fjord" } });
  const { theme } = await editor.call("editor.state", {});
  expect(theme.active).toBe("fjord");
  expect(theme.available.find((t) => t.id === "fjord")).toMatchObject({
    name: "Fjord",
    source: "user",
    path: join(themes, "fjord.toml"),
  });
  expect(pixel(await shot("fjord"), 1, 1)).toEqual([255, 0, 0]);

  await writeFile(join(themes, "fjord.toml"), themeFile("#00ff00"));
  await expect
    .poll(async () => (await editor.call("editor.theme", {})).tokens?.["surface.app"], {
      timeout: 5000,
    })
    .toBe("#00ff00ff");
  expect(pixel(await shot("fjord-edited"), 1, 1)).toEqual([0, 255, 0]);
  expect(parseToml(await readFile(join(config, "editor", "settings.toml"), "utf8"))).toEqual({
    appearance: { theme: "fjord" },
  });
});

test("editor-shot shoots a user Theme from the preferences it is given", {
  timeout: 120_000,
}, async () => {
  const config = await scratchConfig();
  await mkdir(join(config, "editor", "themes"), { recursive: true });
  await writeFile(join(config, "editor", "themes", "fjord.toml"), themeFile("#ff0000"));
  const out = join(config, "shots");
  await mkdir(out);
  // In a process of its own, as people run it: Node loads the Project's Game as it ships.
  const script = fileURLToPath(new URL("./test/shoot-user-theme.ts", import.meta.url));
  const { stdout } = await promisify(execFile)(process.execPath, [
    script,
    config,
    out,
    adapter,
    "glacier",
    "fjord",
  ]);
  const shots: { path: string }[] = JSON.parse(stdout);
  const [glacier, fjord] = await Promise.all(
    shots.map(async (s) => decodePng(await readFile(s.path))),
  );
  expect(glacier && pixel(glacier, 1, 1)).toEqual([0x0b, 0x0f, 0x13]);
  expect(fjord && pixel(fjord, 1, 1)).toEqual([255, 0, 0]);
  // The shots switch Themes for the session only.
  await expect(readFile(join(config, "editor", "settings.toml"))).rejects.toThrow();
});
