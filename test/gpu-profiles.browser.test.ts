import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, mount } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";

test("in a browser, a running App's window frames come back from render.gpu_profiles with each pass's time once pass timing is on, under Step numbers perf.profiles has", async () => {
  const canvas = Object.assign(document.createElement("canvas"), { width: 16, height: 8 });
  document.body.append(canvas);
  await mount(new URL("./relay-page/game-render.ts", import.meta.url), {
    appId: "timed",
    inspect: true,
    canvas,
  });
  const client = createInspectionClient(connect("timed"));
  await client.call("render.set_pass_timing", { enabled: true });
  const timed = async () => {
    const { profiles, passTiming } = await client.call("render.gpu_profiles", {});
    expect(passTiming).toBe(true);
    return profiles.find((p) => p.passes?.some((pass) => pass.feature === "acme.half"));
  };
  await expect.poll(timed, { timeout: 10_000 }).toBeDefined();
  const profile = await timed();
  for (const pass of profile?.passes ?? []) {
    expect(pass.ms).toBeGreaterThanOrEqual(0);
    expect(pass.startMs + pass.ms).toBeLessThanOrEqual((profile?.ms ?? 0) + 0.01);
  }
  const { profiles } = await client.call("perf.profiles", { since: profile?.step ?? 0, limit: 1 });
  expect(profiles[0]?.step).toBe(profile?.step);
});
