import { rm } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import type { Optional } from "@icicle-engine/core";
import { enUS } from "@icicle-engine/editor/messages";
import type { ElectronApplication, Page } from "playwright";
import { afterAll, beforeAll, expect, test } from "vitest";
import { type EditorUi, editorUi } from "./test/editor-ui.ts";
import { launchEditor } from "./test/launch-editor.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));

let editor: Optional<ElectronApplication>;
let page: Page;
let ui: EditorUi;

beforeAll(async () => {
  await rm(`${project}/.icicle`, { recursive: true, force: true });
  ({ editor, page } = await launchEditor({ project }));
  ui = editorUi(page);
});

afterAll(async () => {
  await editor?.close();
  await rm(`${project}/.icicle`, { recursive: true, force: true });
});

/** A time as the summary writes it. */
const ms = String.raw`\d+\.\d ms`;
const summaryStep = async () =>
  Number(
    /^Step ([\d,]+)/
      .exec((await ui.profilerSummary().textContent()) ?? "")?.[1]
      ?.replaceAll(",", ""),
  );

/**
 * Leaves the latest frame for one whose GPU times came, stepping back while the selected one's
 * have not: they come a few Steps after it, and a frame whose timing slot was busy has none.
 */
async function frameWithGpuTimes(): Promise<void> {
  await ui.profilerHistory().focus();
  await page.keyboard.press("ArrowLeft");
  await expect
    .poll(
      async () => {
        const text = (await ui.profilerSummary().textContent()) ?? "";
        if (!new RegExp(`GPU ${ms}$`).test(text)) await page.keyboard.press("ArrowLeft");
        return text;
      },
      { timeout: 10_000 },
    )
    .toMatch(new RegExp(`· CPU ${ms} · GPU ${ms}$`));
}

test("the Profiler opens from the View menu, records the Edit App's frames with CPU and GPU times and its GPU passes unrounded, and starts again on the Play App's", async () => {
  await expect.poll(() => ui.treeRow("camera").count(), { timeout: 60_000 }).toBe(1);
  expect(await ui.profiler().count()).toBe(0);
  await ui.menu(enUS.shell.menuView, enUS.commands.viewShowPanelProfiler);
  await expect
    .poll(() => ui.groupOf(enUS.profiler.title))
    .toEqual([enUS.assets.title, enUS.console.title, enUS.timeline.title, enUS.profiler.title]);
  await expect.poll(() => ui.profilerApp().textContent()).toBe(enUS.profiler.appEdit);

  await ui.command(enUS.commands.profilerToggleRecord({ recording: false })).click();
  await expect
    .poll(() => ui.profilerSummary().textContent(), { timeout: 5_000 })
    .toMatch(new RegExp(`^Step [\\d,]+ · Frame \\d+ · CPU ${ms} · GPU `));
  await frameWithGpuTimes();

  // The frames up to this Step were rendered before GPU Pass Timing turned on: none has timed passes.
  const timedFrom = await summaryStep();
  await ui.command(enUS.commands.profilerTogglePassTiming).click();
  await ui.profiler().getByRole("tab", { name: enUS.profiler.tabs.gpu }).click();
  const passes = ui.profiler().locator("[role=tabpanel] tbody tr");
  // A frame's GPU times come a few Steps after it, and while the App is slow to render, the newest
  // frame with GPU times is for a while still one from before the switch, which lists no pass. So
  // the newest frame with a timed pass is looked for again until one has come.
  await expect
    .poll(
      async () => {
        await ui.profilerHistory().focus();
        await page.keyboard.press("End");
        for (
          let i = 0;
          i < 500 && (await summaryStep()) > timedFrom && (await passes.count()) === 0;
          i++
        )
          await page.keyboard.press("ArrowLeft");
        return passes.count();
      },
      { timeout: 30_000 },
    )
    .toBeGreaterThan(0);
  // The Editor turns Dawn's rounding of timestamps off.
  expect(await ui.profiler().getByText(enUS.profiler.quantized).count()).toBe(0);
  const editStep = await summaryStep();

  await ui.command("Run").click();
  await expect.poll(() => ui.profilerApp().textContent()).toBe(enUS.profiler.appPlay);
  // The Play App's own Steps, from its first, the latest followed again.
  await expect.poll(summaryStep, { timeout: 10_000 }).toBeLessThan(editStep);
  expect(await ui.command(enUS.commands.profilerToggleLive).pressed()).toBe("true");
  await ui.command("Stop").click();
  await expect.poll(() => ui.profilerApp().textContent()).toBe(enUS.profiler.appEdit);
});
