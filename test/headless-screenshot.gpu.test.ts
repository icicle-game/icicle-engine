import { copyFile, mkdir, mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { definePlugin } from "@icicle-engine/core";
import { decodePng, runHeadless } from "@icicle-engine/host-node";
import { camera2d, RenderFeatureKind, RenderPathKind, RenderPlugin } from "@icicle-engine/render";
import { expect, test } from "vitest";

const shader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

@fragment fn fs() -> @location(0) vec4f {
  return vec4f(1.0, 0.5, 0.0, 1.0);
}
`;

/** Paints the left half of each View orange. */
const Game = definePlugin({
  name: "acme",
  requires: [RenderPlugin],
  build(app) {
    app
      .add(RenderFeatureKind, {
        id: "acme.half",
        setup(graph, view) {
          graph.rasterPass("half", { color: [view.target] }, (pass, { device }) => {
            const module = device.createShaderModule({ code: shader });
            pass.setPipeline(
              device.createRenderPipeline({
                layout: "auto",
                vertex: { module },
                fragment: { module, targets: [{ format: "rgba8unorm" }] },
              }),
            );
            pass.setScissorRect(0, 0, view.width / 2, view.height);
            pass.draw(3);
          });
        },
      })
      .add(RenderPathKind, { id: "acme.path", features: ["acme.half"] });
  },
  start({ world }) {
    world.spawn(...camera2d({ path: "acme.path" }));
  },
});

test("a Headless run's shots are render.screenshot PNGs on disk, compared with Golden Images", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-shots-"));
  const golden = join(dir, "golden");
  await mkdir(golden);
  const run = () =>
    runHeadless({
      game: Game,
      shots: [{ frame: 2, name: "end" }],
      out: join(dir, "out"),
      golden,
      configure: { "icicle.render": { width: 8, height: 4 } },
      log: { write() {} },
    });

  const first = await run();
  expect(first).toMatchObject({
    exitCode: 1,
    shots: [
      {
        name: "end",
        frame: 2,
        path: join(dir, "out", "end.png"),
        width: 8,
        height: 4,
        likelyBlank: false,
        golden: { status: "missing" },
      },
    ],
  });
  const image = decodePng(await readFile(join(dir, "out", "end.png")));
  expect([...image.data.subarray(0, 4)]).toEqual([255, 128, 0, 255]);
  expect([...image.data.subarray(28, 32)]).toEqual([0, 0, 0, 0]);

  await copyFile(join(dir, "out", "end.png"), join(golden, "end.png"));
  expect(await run()).toMatchObject({ exitCode: 0, shots: [{ golden: { status: "match" } }] });
  await rm(dir, { recursive: true });
});
