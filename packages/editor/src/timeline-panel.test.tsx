// The timeline stands in for the Pose Preview's controller; the Play App's Session for the Inspector's reads.
import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { attachKeymap } from "./keymap.ts";
import type { CommandUi } from "./menu.tsx";
import { state } from "./state.ts";
import { type Timeline, timelineSettings } from "./timeline.ts";
import { TimelinePanel } from "./timeline-panel.tsx";

const WALK = "icicle.animationClip:hero.rig#animation/Walk";
const msg = enUS.timeline;
const titles = enUS.commands;

let detach: (() => void) | undefined;
afterEach(async () => {
  detach?.();
  cleanup();
  await setLocale("en-US");
});

/** A timeline with Walk, 2 s long, posed at 0.5 s; its moves are recorded. */
function posed() {
  const playing = state(false);
  const time = state<number | undefined>(0.5);
  return {
    settings: timelineSettings(),
    targeted: () => true,
    clips: () => [WALK],
    clip: () => WALK,
    duration: () => 2,
    time: time.get,
    sliderTime: time.get,
    ready: () => true,
    supported: () => true,
    playing: playing.get,
    playable: () => true,
    status: () => undefined,
    target: vi.fn(),
    pick: vi.fn(async () => {}),
    scrub: vi.fn(async (t: number) => time.set(t)),
    play: vi.fn(() => playing.set(true)),
    pause: vi.fn(() => playing.set(false)),
    step: vi.fn(async () => {}),
    toStart: vi.fn(async () => {}),
    toEnd: vi.fn(async () => {}),
    clear: vi.fn(async () => {}),
    cancelPending: vi.fn(),
    dispose: vi.fn(),
  } satisfies Timeline;
}

/** The panel in the Dock's `data-panel` element, beside a button outside it, with keys attached. */
function show(session: Session, shown: "edit" | "play" = "edit", timeline = session.timeline) {
  const commands = createEditorCommands({
    apps: {
      session: () => session,
      edit: () => (shown === "edit" ? session : { timeline }),
      shown: () => shown,
      apps: () => [],
    },
    dock: {},
    mac: false,
    keyOverrides: state({}),
    report: (e: Error) => {
      throw e;
    },
  } as unknown as CommandContext);
  const ui: CommandUi = { commands, mac: false };
  detach = attachKeymap(document, commands, false, () => shown);
  return render(() => (
    <>
      <button type="button">outside</button>
      <div data-panel="timeline">
        <TimelinePanel session={session} timeline={timeline} ui={ui} />
      </div>
    </>
  ));
}

const editSession = (timeline: Timeline) =>
  ({ timeline, report: (e: Error) => Promise.reject(e) }) as unknown as Session;

const button = (name: string) => screen.getByRole("button", { name });
const ruler = () => screen.getByRole("slider", { name: msg.timeLabel });

test("every transport button has a name, and Play says whether it is playing", async () => {
  const timeline = posed();
  show(editSession(timeline));
  for (const name of [titles.timelineToStart, titles.timelineToEnd, titles.timelineToggleLoop]) {
    expect(button(name)).toBeTruthy();
  }
  expect(button(titles.timelineToggleLoop).getAttribute("aria-pressed")).toBe("true");
  const play = button(titles.timelinePlayPause);
  expect(play.getAttribute("aria-pressed")).toBe("false");
  fireEvent.click(play);
  flush();
  expect(timeline.play).toHaveBeenCalledOnce();
  expect(play.getAttribute("aria-pressed")).toBe("true");
  fireEvent.click(button(msg.clear));
  expect(timeline.clear).toHaveBeenCalledOnce();
});

test("Space, the arrows, Home and End work the timeline only while the focus is in its panel", async () => {
  const timeline = posed();
  show(editSession(timeline));
  const press = (key: string) => {
    fireEvent.keyDown(document.activeElement as Element, {
      key,
      code: key === " " ? "Space" : key,
    });
    flush();
  };
  button("outside").focus();
  for (const key of [" ", "ArrowLeft", "ArrowRight", "Home", "End"]) press(key);
  expect(timeline.play).not.toHaveBeenCalled();
  expect(timeline.step).not.toHaveBeenCalled();
  expect(timeline.toStart).not.toHaveBeenCalled();

  ruler().focus();
  press(" ");
  expect(timeline.play).toHaveBeenCalledOnce();
  press(" ");
  expect(timeline.pause).toHaveBeenCalledOnce();
  press("ArrowLeft");
  press(",");
  press("ArrowRight");
  press(".");
  await vi.waitFor(() => expect(timeline.step.mock.calls).toEqual([[-1], [-1], [1], [1]]));
  press("Home");
  press("End");
  await vi.waitFor(() => expect(timeline.toStart).toHaveBeenCalledOnce());
  expect(timeline.toEnd).toHaveBeenCalledOnce();
});

test("the playhead shows the time, in seconds or frames at 30 a second, and dragging along the ruler scrubs", async () => {
  const timeline = posed();
  show(editSession(timeline));
  expect(ruler().getAttribute("aria-valuenow")).toBe("0.5");
  expect(ruler().getAttribute("aria-valuemax")).toBe("2");
  expect(ruler().getAttribute("aria-valuetext")).toBe("0.50 seconds");
  const readout = button("0.50 s / 2.00 s");
  expect(readout.title).toBe(msg.showFrames);
  fireEvent.click(readout);
  flush();
  expect(button("15 / 60").title).toBe(msg.showSeconds);

  ruler().getBoundingClientRect = () => ({ left: 10, width: 200 }) as DOMRect;
  fireEvent.pointerDown(ruler(), { clientX: 60, button: 0 });
  fireEvent.pointerMove(ruler(), { clientX: 110 });
  fireEvent.pointerUp(ruler(), { clientX: 110 });
  expect(timeline.scrub.mock.calls).toEqual([[0.5], [1]]);
});

test("with nothing targeted, the panel asks for a Scene Instance", async () => {
  show(editSession({ ...posed(), targeted: () => false }));
  expect(screen.getByText(msg.emptyNoInstance)).toBeTruthy();
});

test("in Play the timeline follows the selected Animation Player's heaviest Clip, read only", async () => {
  const player = {
    clip: [null, WALK, "icicle.animationClip:hero.rig#animation/Run", null],
    time: [0, 0.5, 1.5, 0],
    weight: [0, 0.75, 0.25, 0],
  };
  const values = state<Record<string, unknown>>({ "icicle.AnimationPlayer": player });
  const client = { call: vi.fn(async () => ({ details: { duration: 2 } })) };
  const session = {
    client,
    inspect: { selected: () => ({ entity: 1 }), components: values.get },
    report: (e: Error) => Promise.reject(e),
  } as unknown as Session;
  show(session, "play", posed());

  expect(screen.getByText(msg.readOnlyInPlay)).toBeTruthy();
  expect(screen.getByText("animation/Walk")).toBeTruthy();
  for (const name of [titles.timelinePlayPause, titles.timelineToStart, titles.timelineToEnd]) {
    expect(button(name).getAttribute("aria-disabled")).toBe("true");
  }
  await vi.waitFor(() => expect(client.call).toHaveBeenCalledWith("asset.info", { ref: WALK }));
  await vi.waitFor(() => expect(ruler().getAttribute("aria-valuemax")).toBe("2"));
  expect(ruler().getAttribute("aria-valuenow")).toBe("0.5");
  expect(ruler().getAttribute("aria-disabled")).toBe("true");

  values.set({ "icicle.AnimationPlayer": { ...player, time: [0, 1.25, 1.5, 0] } });
  flush();
  expect(ruler().getAttribute("aria-valuenow")).toBe("1.25");

  values.set({});
  flush();
  expect(screen.getByText(msg.emptyNoPlayer)).toBeTruthy();
});

test("in the pseudo locale every word of the panel is translated", async () => {
  const { container } = show(editSession(posed()));
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([
    // The button outside the panel.
    "outside",
  ]);
});
