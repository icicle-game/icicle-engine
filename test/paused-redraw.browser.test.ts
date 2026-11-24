import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";
import { page } from "vitest/browser";

const view = Object.assign(document.createElement("canvas"), { width: 32, height: 24 });

/** The canvas's pixels as the page shows them, and how many distinct colors they hold. */
async function shown(): Promise<{ pixels: string; colors: number }> {
  const base64 = await page.screenshot({ element: view, save: false });
  const png = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
  const image = await createImageBitmap(new Blob([png], { type: "image/png" }));
  const context = new OffscreenCanvas(image.width, image.height).getContext("2d");
  context?.drawImage(image, 0, 0);
  const data = context?.getImageData(0, 0, image.width, image.height).data ?? [];
  const seen = new Set<string>();
  for (let i = 0; i < data.length; i += 4) seen.add(data.slice(i, i + 3).join());
  return { pixels: data.join(), colors: seen.size };
}

/** Looks down -Z from 3 m, `x` meters to the side. */
const from = (x: number) => ({
  transform: { translation: [x, 0, 3], rotation: [0, 0, 0, 1] },
  projection: { kind: "perspective" as const, near: 0.1, far: 100 },
});

test("a paused App's canvas shows a new View Override at the next frame, without app.step", async () => {
  document.body.append(view);
  await openProject({ root: "/test/windows-project/", canvas: () => view });
  const host = createInspectionClient(connect());
  await host.call("host.create_app", { appId: "play", mode: "play" });
  const play = createInspectionClient(connect("play"));
  await play.call("render.debug_draw", {
    layer: "acme.marks",
    shapes: [
      {
        kind: "polyline",
        points: [
          [-1, -1, 0],
          [1, -1, 0],
          [1, 1, 0],
          [-1, 1, 0],
        ],
        closed: true,
        color: [1, 0, 0, 1],
      },
    ],
  });
  await play.call("render.set_view_override", { override: from(0) });
  await expect.poll(async () => (await shown()).colors, { timeout: 30_000 }).toBeGreaterThan(1);
  const { frame } = await play.call("app.pause");
  const before = (await shown()).pixels;

  await play.call("render.set_view_override", { override: from(0.6) });

  await expect.poll(async () => (await shown()).pixels !== before, { timeout: 30_000 }).toBe(true);
  expect((await play.call("app.pause")).frame).toBe(frame);
  await host.call("host.dispose_app", { appId: "play" });
});
