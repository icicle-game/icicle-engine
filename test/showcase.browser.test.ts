import type { Nullable } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { commands } from "vitest/browser";

interface Call {
  readonly code: Nullable<number>;
  readonly out: Record<string, unknown>;
}

declare module "vitest/browser" {
  interface BrowserCommands {
    driveShowcaseDev(): Promise<{
      status: string;
      info: Call;
      pause: Call;
      mutate: Call;
      shot: Call;
      written: number;
      printed: number;
    }>;
    runShowcaseBuild(): Promise<{ status: string; canvas: number; printed: number }>;
  }
}

// Each run cold-starts or builds a server, then loads glTF, Jolt and a Task Pool; slow on a CI runner.
const timeout = 180_000;

test("7. on the showcase's dev server an agent pauses its browser App, edits it and has the Relay write its screenshot", {
  timeout,
}, async () => {
  const { status, info, pause, mutate, shot, written, printed } = await commands.driveShowcaseDev();
  expect(status).toMatch(/^Running: frame \d+, 8 instances, 1 sprites\.$/);
  expect(info).toEqual({
    code: 0,
    out: {
      instance: expect.any(String),
      mode: "play",
      seed: 0,
      host: "browser",
      executor: "parallel",
      threads: expect.any(Number),
      paused: false,
      frame: expect.any(Number),
      time: expect.any(Number),
    },
  });
  expect(pause.code).toBe(0);
  expect(mutate).toMatchObject({ code: 0, out: { sceneId: "mascot" } });
  expect(shot).toMatchObject({
    code: 0,
    out: { path: ".icicle/out/browser.png", likelyBlank: false },
  });
  // Paused, the App redrew the edit, so the shot is not stale.
  expect(shot.out).not.toHaveProperty("stale");
  expect(shot.out).not.toHaveProperty("failedPipelines");
  expect(written).toBeGreaterThan(100);
  expect(printed).toBeGreaterThan(20);
});

test("a production build of the showcase runs and draws, its screen message too, on a static server with cross-origin isolation", {
  timeout,
}, async () => {
  const { status, canvas, printed } = await commands.runShowcaseBuild();
  expect(status).toMatch(/^Running: frame \d+, 8 instances, 1 sprites\.$/);
  expect(canvas).toBeGreaterThan(100);
  expect(printed).toBeGreaterThan(20);
});
