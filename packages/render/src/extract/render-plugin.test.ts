import { createApp } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { RenderPlugin } from "./render-plugin.ts";
import { renderingRenderer } from "./renderer.ts";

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
