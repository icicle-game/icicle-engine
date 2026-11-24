import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { GameActions } from "./game-panel.tsx";
import { defaultGameSettings, type GameSettings } from "./game-view.ts";
import { state } from "./state.ts";

afterEach(cleanup);

function setUp(percent = 42) {
  const settings = state<GameSettings>(defaultGameSettings);
  render(() => <GameActions settings={settings} percent={() => percent} />);
  const size = screen.getByLabelText("Game size") as HTMLSelectElement;
  const scale = screen.getByLabelText("Scale") as HTMLSelectElement;
  return { settings, size, scale };
}

test("the sizes list free on its own, then the aspect ratios and fixed resolutions each in a group", () => {
  const { size } = setUp();
  const options = (parent: Element) =>
    [...parent.children].filter((e) => e.tagName === "OPTION").map((e) => e.textContent);
  expect(options(size)).toEqual(["Free aspect"]);
  const groups = [...size.querySelectorAll("optgroup")];
  expect(groups.map((g) => [g.label, options(g)])).toEqual([
    ["Aspect ratio", ["16:9", "16:10", "4:3", "9:16"]],
    [
      "Fixed resolution",
      ["1280 × 720", "1920 × 1080", "2560 × 1440", "3840 × 2160", "1080 × 1920"],
    ],
  ]);
});

test("the scale is for a fixed resolution alone, Fit showing the scale it comes to", () => {
  const { settings, size, scale } = setUp(42);
  expect(scale.disabled).toBe(true);
  fireEvent.change(size, { target: { value: "16:9" } });
  flush();
  expect(settings.get()).toEqual({ size: "16:9", scale: "fit" });
  expect(scale.disabled).toBe(true);

  fireEvent.change(size, { target: { value: "1920x1080" } });
  flush();
  expect(scale.disabled).toBe(false);
  expect([...scale.options].map((o) => o.textContent)).toEqual([
    "Fit (42%)",
    "50%",
    "100%",
    "200%",
  ]);
  fireEvent.change(scale, { target: { value: "2" } });
  flush();
  expect(settings.get()).toEqual({ size: "1920x1080", scale: "2" });
});
