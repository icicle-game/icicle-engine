import {
  defineMethod,
  definePlugin,
  type Optional,
  type Plugin,
  type PresentationTarget,
  schema,
} from "@icicle-engine/core";

let device: Optional<GPUDevice>;
let target: Optional<PresentationTarget>;

/** A Game that clears its Host's presentation target to a color and reads the first pixel back. */
const game: Plugin = definePlugin({
  name: "fixture",
  register: [
    defineMethod({
      id: "fixture.scale",
      summary: "The presentation target's scale factor.",
      effect: "read",
      params: schema.empty(),
      result: schema.number(),
      handle: () => target?.scaleFactor ?? 0,
    }),
    defineMethod({
      id: "fixture.clear",
      summary: "Clears the presented frame to `color` and returns its first pixel as RGBA bytes.",
      effect: "write",
      params: schema.object({ color: schema.array(schema.number()) }),
      result: schema.array(schema.integer()),
      async handle({ color: [r = 0, g = 0, b = 0, a = 1] }) {
        if (!(device && target)) throw new Error("The Host has no GPU or presentation target.");
        const texture = target.getCurrentTexture();
        const readback = device.createBuffer({
          size: 256,
          usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
        });
        const encoder = device.createCommandEncoder();
        encoder
          .beginRenderPass({
            colorAttachments: [
              {
                view: texture.createView(),
                loadOp: "clear",
                storeOp: "store",
                clearValue: { r, g, b, a },
              },
            ],
          })
          .end();
        encoder.copyTextureToBuffer({ texture }, { buffer: readback }, [1, 1]);
        device.queue.submit([encoder.finish()]);
        await readback.mapAsync(GPUMapMode.READ);
        return [...new Uint8Array(readback.getMappedRange(0, 4))];
      },
    }),
  ],
  async start({ host }) {
    const adapter = await host.gpu?.requestAdapter();
    const presented = host.presentationTargets?.get("main");
    if (!(adapter && presented)) return;
    device = await adapter.requestDevice();
    target = presented;
    target.configure({
      device,
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
  },
});
export default game;
