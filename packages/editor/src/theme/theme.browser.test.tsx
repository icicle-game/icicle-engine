// The theme's CSS in Chromium, with the OS's color scheme emulated.
import { cleanup, render } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { commands } from "vitest/browser";
import { defaultGameSettings } from "../game-view.ts";
import { defaultSnap } from "../snap.ts";
import { ViewportOverlay } from "../viewport-chrome.tsx";
import { createViewportHost } from "../viewport-host.ts";
import { color, lightColor, themeCss } from "./tokens.ts";

declare module "vitest/browser" {
  interface BrowserCommands {
    emulateColorScheme(scheme: "light" | "dark" | null): Promise<void>;
  }
}

afterEach(async () => {
  cleanup();
  document.documentElement.removeAttribute("data-theme");
  await commands.emulateColorScheme(null);
});

/** `#rrggbb` as Chromium computes it. */
const rgb = (hex: string) =>
  `rgb(${[1, 3, 5].map((i) => Number.parseInt(hex.slice(i, i + 2), 16)).join(", ")})`;

function setUp() {
  const viewports = createViewportHost(document, {
    apps: {
      apps: () => [],
      shown: () => "edit",
      session: () => undefined,
      edit: () => undefined,
      addWindow: async () => {},
    },
    settings: { snap: () => false, steps: () => defaultSnap, grid: () => true },
    gameSettings: () => defaultGameSettings,
    panelShown: () => true,
    openError: () => undefined,
    mac: false,
    report: () => {},
  });
  let panel!: HTMLDivElement;
  const { container } = render(() => (
    <>
      <style>{themeCss()}</style>
      <div ref={panel} style={{ background: "var(--bg-panel)" }} />
      {viewports.viewportElement}
      <ViewportOverlay
        state={{ kind: "play", status: "running" }}
        error={undefined}
        stats={{ fps: 60 }}
        onShowConsole={() => {}}
      />
    </>
  ));
  flush();
  const onScene = [
    ...container.querySelectorAll<HTMLElement>(".icicle-mode-badge, .icicle-viewport-stats"),
    viewports.viewportElement.querySelector(".cell-label") as HTMLElement,
  ];
  expect(onScene).toHaveLength(3);
  for (const e of onScene) expect(e.hasAttribute("data-on-scene")).toBe(true);
  return {
    panelBackground: () => getComputedStyle(panel).backgroundColor,
    onScenePanels: () => onScene.map((e) => getComputedStyle(e).getPropertyValue("--bg-panel")),
  };
}

test("following the system, the panels are light where the OS prefers light; what lies over the scene stays dark", async () => {
  const { panelBackground, onScenePanels } = setUp();
  await commands.emulateColorScheme("dark");
  expect(panelBackground()).toBe(rgb(color["bg.panel"]));
  await commands.emulateColorScheme("light");
  expect(panelBackground()).toBe(rgb(lightColor["bg.panel"]));
  expect(getComputedStyle(document.documentElement).colorScheme).toBe("light");
  expect(onScenePanels()).toEqual([color["bg.panel"], color["bg.panel"], color["bg.panel"]]);
});

test("a chosen theme wins over the OS's preference", async () => {
  const { panelBackground, onScenePanels } = setUp();
  await commands.emulateColorScheme("light");
  document.documentElement.dataset.theme = "dark";
  expect(panelBackground()).toBe(rgb(color["bg.panel"]));
  await commands.emulateColorScheme("dark");
  document.documentElement.dataset.theme = "light";
  expect(panelBackground()).toBe(rgb(lightColor["bg.panel"]));
  expect(onScenePanels()).toEqual([color["bg.panel"], color["bg.panel"], color["bg.panel"]]);
});
