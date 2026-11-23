import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, mount } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";
import { page } from "vitest/browser";

/** What the page shows where `canvas` stands: its size and RGBA bytes. */
async function shown(canvas: HTMLCanvasElement) {
  const base64 = await page.screenshot({ element: canvas, save: false });
  const png = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
  const image = await createImageBitmap(new Blob([png], { type: "image/png" }));
  const context = new OffscreenCanvas(image.width, image.height).getContext("2d");
  context?.drawImage(image, 0, 0);
  const data = context?.getImageData(0, 0, image.width, image.height).data ?? [];
  return { width: image.width, height: image.height, data: [...data] };
}

test("after the App Worker destroys its GPU device, the App renders to the page's canvas from a new device: render.graph_snapshot's generation goes up by one and the canvas shows the frame it showed before", async () => {
  const canvas = Object.assign(document.createElement("canvas"), { width: 16, height: 8 });
  document.body.append(canvas);
  await mount(new URL("./relay-page/game-lossy.ts", import.meta.url), {
    appId: "lossy",
    inspect: true,
    canvas,
  });
  const client = createInspectionClient(connect("lossy"));
  // Fails while the render side rebuilds.
  const generation = () =>
    client.call("render.graph_snapshot").then(
      (s) => s.generation,
      () => 0,
    );
  const orange = (s: Awaited<ReturnType<typeof shown>>) =>
    s.data.slice(0, 3).join() === "255,128,0" || s.data.slice(0, 3).join() === "255,127,0";
  await expect.poll(async () => orange(await shown(canvas)), { timeout: 10_000 }).toBe(true);
  const before = await shown(canvas);
  expect(await generation()).toBe(1);

  await client.call("lossy.destroy_device");
  await expect.poll(generation, { timeout: 10_000 }).toBe(2);
  // A frame of another size shows only once the new device renders it.
  await client.call("render.set_window_size", { width: 8, height: 8 });
  await expect
    .poll(
      async () => {
        const { width, height, data } = await shown(canvas);
        return [width, height, data.slice(0, 3).join(), data.slice(7 * 4, 7 * 4 + 3).join()];
      },
      { timeout: 10_000 },
    )
    .toEqual([8, 8, before.data.slice(0, 3).join(), before.data.slice(15 * 4, 15 * 4 + 3).join()]);
  await client.call("render.set_window_size", { width: 16, height: 8 });
  await expect.poll(() => shown(canvas), { timeout: 10_000 }).toEqual(before);
});
