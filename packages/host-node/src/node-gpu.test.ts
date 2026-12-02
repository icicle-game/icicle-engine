import { registerHooks } from "node:module";
import { definePlugin } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { runHeadless } from "./headless.ts";

test("a WebGPU addon that fails to load is an icicle.gpu error, so the run exits 4", async () => {
  const hooks = registerHooks({
    resolve(specifier, context, next) {
      if (specifier.endsWith("icicle-webgpu.node"))
        throw new Error("libvulkan.so.1: cannot open shared object file");
      return next(specifier, context);
    },
  });
  try {
    const game = definePlugin({
      name: "game",
      start: ({ host }) => void host.gpu,
    });
    const result = await runHeadless({ game, log: { write: () => {} } });
    expect(result).toMatchObject({
      exitCode: 4,
      errors: [{ kind: "icicle.gpu", message: expect.stringContaining("libvulkan.so.1") }],
    });
  } finally {
    hooks.deregister();
  }
});
