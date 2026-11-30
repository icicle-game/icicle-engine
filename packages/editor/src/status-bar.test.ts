import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type JsonValue,
  type Send,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import {
  builtinTheme,
  resolveDesignTokens,
  type ThemeDefinition,
  type UiNode,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import type { BuildContext } from "./build-context.ts";
import { type EditorPluginOptions, editorPlugin } from "./editor-plugin.ts";
import { formatters } from "./i18n/format.ts";
import { catalog } from "./i18n/locale.ts";
import { clipped } from "./i18n/pseudo.ts";
import {
  type StatusBarView,
  type StatusItemKey,
  shownStatusItems,
  statusBar,
} from "./status-bar.ts";

const t = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});
const ctx: BuildContext = {
  t,
  msg: catalog("en-US"),
  fmt: formatters("en-US"),
  locale: "en-US",
  commandTooltip: (id) => ({ title: id }),
};

const quiet: StatusBarView = {
  play: "stopped",
  receipt: undefined,
  feed: {
    errors: 0,
    warnings: 0,
    problem: undefined,
    jobs: undefined,
    fps: undefined,
    gpu: undefined,
    upscaler: undefined,
    upscaling: undefined,
    missingUpscaler: undefined,
  },
  selected: 0,
  entities: 0,
  uiScale: 1,
  run: () => {},
};

const nodes = (node: UiNode): UiNode[] => [node, ...(node.children ?? []).flatMap(nodes)];
const byKey = (root: UiNode, key: string): UiNode => {
  const found = nodes(root).find((n) => n.key === key);
  if (!found) throw new Error(`No node "${key}".`);
  return found;
};
const texts = (node: UiNode) =>
  nodes(node).flatMap((n) => (typeof n.text?.content === "string" ? [n.text.content] : []));

test("the Play state is a ring and Edit while editing, the running color while playing and the paused color while paused", () => {
  const play = (state: StatusBarView["play"]) =>
    byKey(statusBar(ctx, { ...quiet, play: state }), "play");
  const edit = play("stopped");
  expect(texts(edit)).toEqual(["Edit"]);
  expect(byKey(edit, "dot").style).toMatchObject({
    border: { color: t.color.text.tertiary },
  });
  expect(byKey(edit, "dot").style?.background).toBeUndefined();
  expect(edit.style?.color).toEqual(t.color.text.tertiary);

  const running = play("running");
  expect(texts(running)).toEqual(["Playing"]);
  expect(byKey(running, "dot").style?.background).toEqual(t.color.play.running);
  expect(running.style?.color).toBeUndefined();

  const paused = play("paused");
  expect(texts(paused)).toEqual(["Paused"]);
  expect(byKey(paused, "dot").style?.background).toEqual(t.color.play.paused);
});

test("the counts take their status colors only above zero", () => {
  const counts = (errors: number, warnings: number) =>
    byKey(statusBar(ctx, { ...quiet, feed: { ...quiet.feed, errors, warnings } }), "counts");
  expect(texts(counts(0, 2))).toEqual(["0", "2"]);
  expect(byKey(counts(0, 2), "errors").style?.color).toBeUndefined();
  expect(byKey(counts(0, 2), "warnings").style?.color).toEqual(t.color.status.warning);
  expect(byKey(counts(1, 0), "errors").style?.color).toEqual(t.color.status.danger);
  expect(byKey(counts(1, 0), "warnings").style?.color).toBeUndefined();
});

test("the status bar shows each item the protocol gave, formatted for the locale", () => {
  const view: StatusBarView = {
    ...quiet,
    feed: {
      ...quiet.feed,
      errors: 1204,
      warnings: 2,
      problem: "Texture “wood.png” is missing",
      jobs: { done: 3, total: 12 },
      fps: 60,
      gpu: { name: "Intel Arc B580", tier: "T2", software: false },
      upscaler: { backend: "fsr3", renderScale: 0.67 },
    },
    selected: 1,
    entities: 1204,
    uiScale: 1.25,
  };
  expect(texts(statusBar(ctx, view))).toEqual([
    "Edit",
    "Texture “wood.png” is missing",
    "1,204",
    "2",
    "Importing 3 of 12",
    "1 selected · 1,204 entities",
    "60 fps · 16.7 ms",
    "Intel Arc B580 · T2",
    "FSR3 67%",
    "125%",
  ]);
  const zh = statusBar(
    { ...ctx, msg: catalog("zh-CN"), fmt: formatters("zh-CN"), locale: "zh-CN" },
    view,
  );
  expect(texts(zh)).toContain("正在导入 3 / 12");
});

test("the frame rate reads Idle when no frame came, and a software adapter shows in the warning color", () => {
  const bar = statusBar(ctx, {
    ...quiet,
    feed: { ...quiet.feed, fps: 0, gpu: { name: "llvmpipe", tier: "T0", software: true } },
  });
  expect(texts(byKey(bar, "frame"))).toEqual(["Idle"]);
  expect(texts(byKey(bar, "gpu"))).toEqual(["llvmpipe (software)"]);
  expect(byKey(bar, "gpu").style?.color).toEqual(t.color.status.warning);
});

test("a receipt stands in for the newest problem, and fades out once it is leaving", () => {
  const receipt = {
    id: 7,
    text: (m: BuildContext["msg"]) => m.commands.themeReceipt({ name: "Basalt" }),
  };
  const view = { ...quiet, feed: { ...quiet.feed, problem: "a warning" } };
  const shown = byKey(
    statusBar(ctx, { ...view, receipt: { ...receipt, leaving: false } }),
    "receipt-7",
  );
  expect(texts(shown)).toEqual(["Theme: Basalt"]);
  expect(shown).toMatchObject({ presence: "fade", style: { opacity: 1 } });
  const leaving = byKey(
    statusBar(ctx, { ...view, receipt: { ...receipt, leaving: true } }),
    "receipt-7",
  );
  expect(leaving.style?.opacity).toBe(0);
  expect(texts(byKey(statusBar(ctx, view), "problem"))).toEqual(["a warning"]);
});

test("a click on the message or the jobs opens the Console, on the counts filters it to errors and warnings, and on the UI scale asks for another", () => {
  const ran: unknown[] = [];
  const bar = statusBar(ctx, {
    ...quiet,
    feed: { ...quiet.feed, problem: "a warning", jobs: { done: 0, total: 1 } },
    uiScale: 1.5,
    run: (id, args) => ran.push(args === undefined ? id : [id, args]),
  });
  for (const key of ["problem", "counts", "jobs", "uiScale", "selection", "play"]) {
    byKey(bar, key).onClick?.({} as never);
  }
  expect(ran).toEqual([
    "panel.focus.console",
    ["console.filter", { levels: ["warn", "error"] }],
    "panel.focus.console",
    "view.ui-scale",
  ]);
});

test("a click on the frame rate opens Settings on its Viewport page, on the GPU or the upscaler on its Upscaling page", () => {
  const ran: unknown[] = [];
  const bar = statusBar(ctx, {
    ...quiet,
    feed: {
      ...quiet.feed,
      fps: 60,
      gpu: { name: "Intel Arc B580", tier: "T2", software: false },
      upscaler: { backend: "fsr3", renderScale: 0.67 },
    },
    run: (id, args) => ran.push([id, args]),
  });
  for (const key of ["frame", "gpu", "upscaler"]) byKey(bar, key).onClick?.({} as never);
  expect(ran).toEqual([
    ["settings.open", { page: "viewport" }],
    ["settings.open", { page: "upscaling" }],
    ["settings.open", { page: "upscaling" }],
  ]);
});

test("every item has a tooltip, which opens above it", () => {
  const bar = statusBar(ctx, {
    ...quiet,
    feed: {
      ...quiet.feed,
      problem: "a warning",
      jobs: { done: 0, total: 1 },
      fps: 60,
      gpu: { name: "GPU", tier: "T2", software: false },
      upscaler: { backend: "fsr3", renderScale: 0.5 },
    },
    uiScale: 2,
  });
  const keys = [
    "play",
    "problem",
    "counts",
    "jobs",
    "selection",
    "frame",
    "gpu",
    "upscaler",
    "uiScale",
  ];
  expect(keys.filter((key) => byKey(bar, key).tooltip?.title === undefined)).toEqual([]);
  expect(keys.filter((key) => byKey(bar, key).tooltip?.placement !== "top")).toEqual([]);
});

const all: readonly StatusItemKey[] = [
  "play",
  "message",
  "counts",
  "jobs",
  "selection",
  "frame",
  "gpu",
  "upscaler",
  "uiScale",
];
const items = all.map((key) => ({ key, width: 100 }));

test("a status bar wide enough shows every item", () => {
  // Nine items of 100 and eight gaps of 16.
  expect(shownStatusItems(items, 1028, 16)).toEqual(all);
});

test("a narrow status bar hides UI scale, upscaling, GPU and background jobs in turn, and never the rest", () => {
  const hidden = (available: number) =>
    all.filter((key) => !shownStatusItems(items, available, 16).includes(key));
  expect(hidden(1027)).toEqual(["uiScale"]);
  expect(hidden(911)).toEqual(["upscaler", "uiScale"]);
  expect(hidden(795)).toEqual(["gpu", "upscaler", "uiScale"]);
  expect(hidden(679)).toEqual(["jobs", "gpu", "upscaler", "uiScale"]);
  expect(hidden(100)).toEqual(["jobs", "gpu", "upscaler", "uiScale"]);
});

test("an item that is not there frees no room and takes none", () => {
  const without = items.filter((i) => i.key !== "upscaler");
  expect(shownStatusItems(without, 912, 16)).toContain("uiScale");
});

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

/** What a rendering `main` answers on an Intel Arc, upscaling with FSR3 and importing 3 of 12 Assets. */
const RENDERING: Record<string, JsonValue> = {
  "asset.jobs": { importing: 9, baking: 0, done: 3, failed: [] },
  "render.frame_stats": { completedFps: 60, tier: "T2" },
  "render.device_info": {
    adapter: {
      vendor: "intel",
      architecture: "",
      device: "intel-r-arc-tm-b580-graphics-bmg-g21-",
      description: "Intel open-source Mesa driver: Mesa 26.0.8-1ubuntu0.3",
      fallback: false,
    },
    backend: "vulkan",
    tier: "T2",
  },
  "render.view_info": {
    views: [
      {
        window: "main",
        view: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1],
        projection: [1.5, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, -1, 0, 0, 0.1, 0],
        upscaler: { backend: "fsr3", renderScale: 0.67 },
      },
    ],
    windows: [],
  },
};

/** An Editor App in a 1600 x 900 window editing `main`, which also answers `answers`. */
async function statusEditor(
  answers: Record<string, JsonValue> = {},
  options: Omit<EditorPluginOptions, "connect"> = {},
) {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const toMain = serveInspection(main);
  const send: Send = async (message, signal) => {
    const { id, method } = JSON.parse(message);
    if (!(method in answers)) return toMain(message, signal);
    return JSON.stringify({ jsonrpc: "2.0", id, result: answers[method] });
  };
  const editor = await started(
    createApp({ plugins: [InspectionPlugin, editorPlugin({ ...options, connect: () => send })] }),
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** Steps the Editor by `dt` seconds, lets it hear from main, and lays its UI out. */
  const frame = async (dt = 1 / 60) => {
    editor.step(dt);
    await new Promise((resolve) => setTimeout(resolve, 0));
    tree.layout(runtime.atlas.engine);
  };
  await frame();
  const bar = () => tree.findKey("status")?.node as UiNode;
  /** The keys of the items the status bar shows, left to right. */
  const shown = () =>
    nodes(bar()).flatMap(({ key = "" }) =>
      /^(play|problem|receipt-\d+|counts|jobs|selection|frame|gpu|upscaler|uiScale)$/.test(`${key}`)
        ? [`${key}`.replace(/^receipt-\d+$/, "receipt")]
        : [],
    );
  return { main, editor, agent, tree, runtime, frame, bar, shown };
}

test("the Editor's status bar shows what main tells over the protocol", async () => {
  const { main, agent, frame, bar } = await statusEditor(RENDERING, { uiScale: 1.25 });
  main.log.write("warn", "game", "Texture “wood.png” is missing");
  await agent.call("editor.run_command", { id: "entity.create-empty" });
  // The status bar reads main at most 4 times a second.
  await frame(0.25);
  expect(texts(bar())).toEqual([
    "Edit",
    "Texture “wood.png” is missing",
    "0",
    "1",
    "Importing 3 of 12",
    "1 selected · 1 entity",
    "60 fps · 16.7 ms",
    "Intel Arc B580 · T2",
    "FSR3 67%",
    "125%",
  ]);
});

test("a status receipt shows for 4 s, fading out at the end, and gives way to the newest warning or error", async () => {
  const { main, agent, frame, shown, bar } = await statusEditor();
  main.log.write("error", "game", "Shader failed to compile");
  await agent.call("editor.run_command", { id: "view.theme", args: { theme: "basalt" } });
  await frame();
  expect(shown()).toContain("receipt");
  expect(texts(bar())).toContain("Theme: Basalt");

  const opacity = () => nodes(bar()).find((n) => `${n.key}`.startsWith("receipt-"))?.style?.opacity;
  expect(opacity()).toBe(1);
  await frame(3.9);
  expect((await agent.call("editor.state")).status).toBe("Theme: Basalt");
  expect(opacity()).toBe(0);

  await frame(0.2);
  expect((await agent.call("editor.state")).status).toBeNull();
  expect(shown()).not.toContain("receipt");
  expect(texts(bar())).toContain("Shader failed to compile");
});

test("a click on the error and warning counts opens the Console", async () => {
  const { agent, frame, tree } = await statusEditor();
  const counts = tree.findKey("counts");
  if (!counts) throw new Error("No counts in the status bar.");
  const at = { x: counts.x + counts.width / 2, y: counts.y + counts.height / 2 };
  await agent.call("editor.input", {
    events: [
      { kind: "pointer", phase: "down", ...at },
      { kind: "pointer", phase: "up", ...at },
    ],
  });
  await frame();
  await frame();
  expect((await agent.call("editor.state")).focus.panel).toBe("console");
});

test("a narrow window hides UI scale, upscaling, GPU and background jobs in turn, and cuts no text", async () => {
  for (const locale of ["en-US", "zh-CN", "en-XA"] as const) {
    const { tree, runtime, frame, shown } = await statusEditor(RENDERING, { uiScale: 1.5, locale });
    expect(shown(), locale).toEqual([
      "play",
      "counts",
      "jobs",
      "selection",
      "frame",
      "gpu",
      "upscaler",
      "uiScale",
    ]);
    const order = ["uiScale", "upscaler", "gpu", "jobs"];
    let hidden = 0;
    for (let width = 1600; width >= 300; width -= 20) {
      tree.setViewport(width, 600);
      await frame();
      const gone = order.filter((key) => !shown().includes(key));
      // Hidden from the first of the order on, never one before another.
      expect(gone, `${locale} ${width}`).toEqual(order.slice(0, gone.length));
      expect(gone.length).toBeGreaterThanOrEqual(hidden);
      hidden = gone.length;
      expect(shown()).toEqual(expect.arrayContaining(["play", "counts", "selection", "frame"]));
      // Down to the smallest window, 960 wide at 150%.
      if (width >= 640) {
        const laid = tree.layout(runtime.atlas.engine);
        expect(clipped(laid, runtime.atlas.engine, tree.locale), `${locale} ${width}`).toEqual([]);
      }
    }
    expect(hidden, locale).toBe(4);
  }
});

test("view.ui-scale run without a scale asks for one in the Quick Pick, as a click on the UI scale does", async () => {
  const { agent } = await statusEditor({}, { uiScale: 1.25 });
  expect(
    await agent.call("editor.run_command", { id: "view.ui-scale", interactive: true }),
  ).toEqual({
    result: { prompted: "quick-pick" },
  });
  expect((await agent.call("editor.state")).focus.popup).toBe("quick-pick");
});
