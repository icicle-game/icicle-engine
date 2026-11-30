import { expect, test } from "vitest";
import type { Toast } from "./commands/registry.ts";
import { createFeedback } from "./feedback.ts";
import { enUS } from "./i18n/en-US/index.ts";

/** Feedback on a clock the test moves, with the ADR's delays. */
function feedback() {
  let now = 0;
  const f = createFeedback(() => now, { statusReceipt: 4000, toastInfo: 4000, toastWarning: 8000 });
  return {
    f,
    /** Moves the clock and ticks; answers whether anything timed out. */
    at(ms: number) {
      now = ms;
      return f.tick();
    },
    texts: () => f.toasts.map((t) => `${t.toast.text(enUS)}${t.count > 1 ? ` ×${t.count}` : ""}`),
  };
}

const toast = (text: string, extra: Partial<Toast> = {}): Toast => ({
  kind: "info",
  text: () => text,
  ...extra,
});

test("a status receipt shows for 4 s, and a new one takes its place and its time", () => {
  const { f, at } = feedback();
  f.status(() => "Saved main.scene.toml");
  expect(at(3000)).toBe(false);
  f.status(() => "Undid Move");
  expect(at(6999)).toBe(false);
  expect(f.receipt?.(enUS)).toBe("Undid Move");
  expect(at(7000)).toBe(true);
  expect(f.receipt).toBeUndefined();
});

test("an info Toast closes after 4 s and a warning after 8 s; an error or a Toast with actions stays", () => {
  const { f, at, texts } = feedback();
  f.toast(toast("Info."));
  f.toast(toast("Warning.", { kind: "warning" }));
  f.toast(toast("Error.", { kind: "error" }));
  expect(at(3999)).toBe(false);
  expect(at(4000)).toBe(true);
  expect(texts()).toEqual(["Warning.", "Error."]);
  f.toast(toast("Choose.", { actions: ["edit.force-undo"] }));
  at(8000);
  expect(texts()).toEqual(["Error.", "Choose."]);
  at(60_000);
  expect(texts()).toEqual(["Error.", "Choose."]);
  f.dismiss(f.toasts[0]?.id as string);
  expect(texts()).toEqual(["Choose."]);
});

test("a Toast that closes stays leaving for the exit's 100 ms, whether timed out, dismissed or pushed out", () => {
  let now = 0;
  const f = createFeedback(
    () => now,
    { statusReceipt: 4000, toastInfo: 4000, toastWarning: 8000 },
    100,
  );
  const leaving = () => f.leaving.map((t) => t.toast.text(enUS));
  f.toast(toast("Timed."));
  now = 4000;
  expect(f.tick()).toBe(true);
  expect([f.toasts, leaving()]).toEqual([[], ["Timed."]]);
  now = 4099;
  expect(f.tick()).toBe(false);
  now = 4100;
  expect(f.tick()).toBe(true);
  expect(leaving()).toEqual([]);

  f.toast(toast("Dismissed.", { kind: "error" }));
  f.dismiss(f.toasts[0]?.id as string);
  expect(leaving()).toEqual(["Dismissed."]);
  for (const text of ["One.", "Two.", "Three.", "Four."]) f.toast(toast(text, { kind: "error" }));
  expect(leaving()).toEqual(["Dismissed.", "One."]);
});

test("a hovered Toast waits, and stays at least 2 s once the pointer leaves", () => {
  const { f, at, texts } = feedback();
  f.toast(toast("Info."));
  const id = f.toasts[0]?.id as string;
  at(3000);
  f.hover(id, true);
  at(10_000);
  expect(texts()).toEqual(["Info."]);
  f.hover(id, false);
  at(11_999);
  expect(texts()).toEqual(["Info."]);
  at(12_000);
  expect(texts()).toEqual([]);

  f.toast(toast("Info."));
  const next = f.toasts[0]?.id as string;
  at(12_500);
  f.hover(next, true);
  f.hover(next, false);
  at(15_999);
  expect(texts()).toEqual(["Info."]);
  at(16_000);
  expect(texts()).toEqual([]);
});

test("three Toasts show at most, a fourth pushing out the oldest", () => {
  const { f, texts } = feedback();
  for (const text of ["One.", "Two.", "Three.", "Four."]) f.toast(toast(text, { kind: "error" }));
  expect(texts()).toEqual(["Two.", "Three.", "Four."]);
});

test("the same Toast again within 10 s takes the first one's place with ×2; after 10 s it is a new one", () => {
  const { f, at, texts } = feedback();
  f.toast(toast("Couldn't save.", { kind: "error" }));
  f.toast(toast("Other.", { kind: "error" }));
  at(9000);
  f.toast(toast("Couldn't save.", { kind: "error" }));
  expect(texts()).toEqual(["Couldn't save. ×2", "Other."]);
  at(18_999);
  f.toast(toast("Couldn't save.", { kind: "error" }));
  expect(texts()).toEqual(["Couldn't save. ×3", "Other."]);
  at(29_000);
  f.toast(toast("Couldn't save.", { kind: "error" }));
  expect(texts()).toEqual(["Other.", "Couldn't save."]);
  f.toast(toast("Different text, same key.", { kind: "error", key: "save" }));
  f.toast(toast("Couldn't save again.", { kind: "error", key: "save" }));
  expect(texts()).toEqual(["Other.", "Couldn't save.", "Couldn't save again. ×2"]);
});
