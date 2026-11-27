import { createApp } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { RenderPlugin, renderingRenderer, renderSettled } from "./render-plugin.ts";

function fakeSession(statuses: readonly ("pending" | "ready")[]) {
  let pass = 0;
  let readyCalls = 0;
  const session = {
    pipelines: {
      entries: () => [["p", { status: statuses[Math.min(pass, statuses.length - 1)] }]],
      async ready() {
        readyCalls++;
        pass++;
      },
    },
  } as unknown as GpuSession;
  return { session, readyCalls: () => readyCalls };
}

test("renderSettled runs draw once when no pipeline is pending", async () => {
  const { session, readyCalls } = fakeSession(["ready"]);
  const draw = vi.fn();
  await renderSettled(session, draw);
  expect(draw).toHaveBeenCalledTimes(1);
  expect(readyCalls()).toBe(0);
});

test("renderSettled awaits pipelines.ready and redraws until pipelines settle, stopping after 3 passes", async () => {
  const settled = fakeSession(["pending", "ready"]);
  const draw1 = vi.fn();
  await renderSettled(settled.session, draw1);
  expect(draw1).toHaveBeenCalledTimes(2);
  expect(settled.readyCalls()).toBe(1);

  const stuck = fakeSession(["pending", "pending", "pending", "pending"]);
  const draw2 = vi.fn();
  await renderSettled(stuck.session, draw2);
  expect(draw2).toHaveBeenCalledTimes(3);
  expect(stuck.readyCalls()).toBe(2);
});

test("renderingRenderer rejects when the Host has no GPU", async () => {
  const app = createApp({ plugins: [RenderPlugin] });
  await app.start();
  expect(() => renderingRenderer(app)).toThrow(
    expect.objectContaining({
      kind: "icicle.bad_state",
      message: "The App renders nothing: its Host has no GPU.",
    }),
  );
  await app.dispose();
});
