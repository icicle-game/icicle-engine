import { definePlugin } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { runHeadless } from "./headless.ts";

test("a WebGPU addon that fails to load is an icicle.gpu error, so the run exits 4", async () => {
  const prev = process.env.ICICLE_WEBGPU_LIB;
  process.env.ICICLE_WEBGPU_LIB = "/nonexistent/libvulkan-missing/libicicle_webgpu.so";
  try {
    const game = definePlugin({
      name: "game",
      start: ({ host }) => void host.gpu,
    });
    const result = await runHeadless({ game, log: { write: () => {} } });
    expect(result).toMatchObject({
      exitCode: 4,
      errors: [{ kind: "icicle.gpu", message: expect.stringContaining("libicicle_webgpu") }],
    });
  } finally {
    if (prev === undefined) delete process.env.ICICLE_WEBGPU_LIB;
    else process.env.ICICLE_WEBGPU_LIB = prev;
  }
});
