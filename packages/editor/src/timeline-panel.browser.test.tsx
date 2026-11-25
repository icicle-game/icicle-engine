// The dopesheet laid out and drawn by Chromium: keys where their times are, rows that scroll.
import { cleanup, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import type { Session } from "./app-sessions.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { state } from "./state.ts";
import { themeCss } from "./theme/tokens.ts";
import { type Timeline, type TimelineKeys, timelineSettings } from "./timeline.ts";
import { rowY, TimelinePanel, timeX } from "./timeline-panel.tsx";
import "./theme/theme.css";

afterEach(cleanup);

const DURATION = 2;

/** The panel, 600 × 240 px, on a Clip 2 s long with `keys`, its playhead at 1.9 s. */
function show(keys: TimelineKeys) {
  const timeline = {
    settings: timelineSettings(),
    targeted: () => true,
    clips: () => ["icicle.animationClip:hero.glb#animation/Walk"],
    clip: () => "icicle.animationClip:hero.glb#animation/Walk",
    duration: () => DURATION,
    time: () => 1.9,
    sliderTime: () => 1.9,
    ready: () => true,
    supported: () => true,
    playing: () => false,
    playable: () => true,
    status: () => undefined,
    keys: () => keys,
    pause: () => {},
  } as unknown as Timeline;
  const session = { timeline, report: (e: Error) => Promise.reject(e) } as unknown as Session;
  const commands = createEditorCommands({
    apps: {
      session: () => session,
      edit: () => session,
      shown: () => "edit",
      apps: () => [],
    },
    dock: {},
    mac: false,
    keyOverrides: state({}),
    report: (e: Error) => {
      throw e;
    },
  } as unknown as CommandContext);
  render(() => (
    <div style={{ width: "600px", height: "240px" }}>
      <TimelinePanel session={session} timeline={timeline} ui={{ commands, mac: false }} />
    </div>
  ));
  const canvas = screen
    .getByRole("slider", { name: enUS.timeline.timeLabel })
    .querySelector("canvas") as HTMLCanvasElement;
  /** Whether anything is drawn at (x, y) in CSS px of the canvas. */
  const drawn = (x: number, y: number) => {
    const scale = canvas.width / canvas.clientWidth;
    const pixel = canvas.getContext("2d")?.getImageData(x * scale, y * scale, 1, 1).data;
    return (pixel?.[3] ?? 0) > 0;
  };
  const names = canvas.closest(".icicle-timeline-sheet")?.querySelector(".icicle-timeline-names");
  return { canvas, drawn, names: names as HTMLElement };
}

const target = (target: number, times: number[], targetPath?: string) => ({
  target,
  paths: ["rotation"],
  times,
  ...(targetPath !== undefined && { targetPath }),
});

test("each row has a diamond at each of its key times and nothing between them; its name is the last part of its path", async () => {
  const keys = {
    summary: [0, 0.5, 1.25, 2],
    targets: [target(1, [0, 1.25], "Rig/Hips"), target(2, [0.5, 2], "Rig/Hips/Spine")],
  };
  const { canvas, drawn } = show(keys);
  const x = (t: number) => timeX(t, DURATION, canvas.clientWidth);
  const rows = [keys.summary, ...keys.targets.map((t) => t.times)];
  await expect.poll(() => drawn(x(0), rowY(0, 0))).toBe(true);
  for (const [row, times] of rows.entries()) {
    for (const t of times) expect(drawn(x(t), rowY(row, 0)), `row ${row} at ${t} s`).toBe(true);
    // Between keys, and off the playhead.
    for (const t of [0.25, 0.9, 1.6])
      expect(drawn(x(t), rowY(row, 0)), `row ${row} at ${t} s`).toBe(false);
  }
  const spine = screen.getByText("Spine");
  expect([spine.title, spine.getAttribute("translate")]).toEqual(["Rig/Hips/Spine", "no"]);
});

test("the dopesheet draws again in the theme's colors as the theme changes", async () => {
  const root = document.documentElement;
  const tokens = document.head.appendChild(document.createElement("style"));
  tokens.textContent = themeCss();
  root.setAttribute("data-theme", "dark");
  try {
    const { canvas } = show({ summary: [1], targets: [] });
    const x = Math.round(timeX(1, DURATION, canvas.clientWidth));
    const color = () => {
      const scale = canvas.width / canvas.clientWidth;
      const at = [x * scale, rowY(0, 0) * scale] as const;
      return [...(canvas.getContext("2d")?.getImageData(...at, 1, 1).data ?? [])].join();
    };
    await expect.poll(() => color()).not.toBe("0,0,0,0");
    // Past the first frames, which draw for their own reasons.
    const frame = () => new Promise((resolve) => requestAnimationFrame(resolve));
    await frame();
    await frame();
    const dark = color();
    root.setAttribute("data-theme", "light");
    await expect.poll(() => color()).not.toBe(dark);
    expect(color()).not.toBe("0,0,0,0");
  } finally {
    root.removeAttribute("data-theme");
    tokens.remove();
  }
});

test("200 rows scroll by their names or over the canvas, and the canvas draws the rows scrolled to", async () => {
  const targets = Array.from({ length: 200 }, (_, i) =>
    target(i + 1, [(i % 4) * 0.5], `Rig/B${i}`),
  );
  const { canvas, drawn, names } = show({ summary: [0, 0.5, 1, 1.5], targets });
  const x = (t: number) => timeX(t, DURATION, canvas.clientWidth);
  await expect.poll(() => drawn(x(0), rowY(0, 0))).toBe(true);
  expect(names.scrollHeight).toBeGreaterThan(names.clientHeight);

  names.scrollTop = names.scrollHeight;
  const last = screen.getByText("B199");
  await expect
    .poll(() => {
      const y = last.getBoundingClientRect().top + last.offsetHeight / 2;
      return y - canvas.getBoundingClientRect().top;
    })
    .toBeCloseTo(rowY(200, names.scrollTop), 0);
  // B199's key is at 1.5 s, and the summary's row is scrolled away under the ruler.
  await expect.poll(() => drawn(x(1.5), rowY(200, names.scrollTop))).toBe(true);
  expect(drawn(x(0), rowY(200, names.scrollTop))).toBe(false);

  canvas.dispatchEvent(new WheelEvent("wheel", { deltaY: -100, bubbles: true }));
  await expect.poll(() => names.scrollTop).toBe(names.scrollHeight - names.clientHeight - 100);
});
