import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";
import { page } from "vitest/browser";

/** The distinct colors the page shows where its canvas `#view` stands, as `r,g,b`. */
async function shown(): Promise<Set<string>> {
  const element = document.querySelector("#view") as Element;
  const base64 = await page.screenshot({ element, save: false });
  const png = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
  const image = await createImageBitmap(new Blob([png], { type: "image/png" }));
  const context = new OffscreenCanvas(image.width, image.height).getContext("2d");
  context?.drawImage(image, 0, 0);
  const data = context?.getImageData(0, 0, image.width, image.height).data ?? [];
  const seen = new Set<string>();
  for (let i = 0; i < data.length; i += 4) seen.add(data.slice(i, i + 3).join());
  return seen;
}

/** Waits until the page shows the Game's frame: the left half orange, the right half the clear color. */
async function drawn(): Promise<void> {
  // One screenshot per look: on a loaded machine each takes up to 3 s of CPU-starved compositing.
  const frame = async () => {
    const colors = [...(await shown())];
    return { colors: colors.length, orange: colors.some((c) => /^255,12[78],0$/.test(c)) };
  };
  await expect.poll(frame, { timeout: 30_000 }).toEqual({ colors: 2, orange: true });
}

test("host.dispose_app blanks and frees the page's canvas: each later host.create_app draws to it again, also after a rebuild", async () => {
  const view = Object.assign(document.createElement("canvas"), {
    id: "view",
    width: 16,
    height: 8,
  });
  document.body.append(view);
  // The page hands every App the canvas it first made, as an Editor page does.
  let requested = 0;
  await openProject({
    root: "/test/canvas-project/",
    canvas() {
      requested++;
      return view;
    },
  });
  const host = createInspectionClient(connect());
  for (let round = 1; round <= 3; round++) {
    await host.call("host.create_app", { appId: "play", mode: "play" });
    await drawn();
    if (round === 1) {
      await expect(
        host.call("host.create_app", { appId: "play", mode: "play" }),
      ).rejects.toMatchObject({ kind: "icicle.bad_state" });
      expect(requested).toBe(1);
    }
    if (round === 2) {
      await host.call("host.rebuild_app", { appId: "play" });
      await drawn();
    }
    await host.call("host.dispose_app", { appId: "play" });
    // The disposed App's last frame does not linger.
    expect((await shown()).size).toBe(1);
  }
  // Up to four 30 s waits for a frame: beside the other browser test files on a loaded machine,
  // the screenshots alone take tens of seconds.
}, 180_000);
