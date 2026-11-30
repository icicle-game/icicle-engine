import {
  defineMethod,
  type Host,
  type MethodOf,
  type Optional,
  RedrawRequest,
  type ScreenMessage,
  ScreenMessages,
  schema,
  type World,
} from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { RasterizedGlyph, TextEngine } from "@icicle-engine/text";
import { fullscreenVertex } from "../features/fullscreen.ts";
import type { ScreenLayout } from "../protocol.ts";
import { type RendererState, type RenderWindow, rendererStateOf, windowOf } from "./renderer.ts";
import { windowParam } from "./views.ts";

// In logical pixels.
const FONT_SIZE = 13;
const LINE_HEIGHT = 18;
const PAD_X = 6;
const PAD_Y = 1;
const GAP = 2;
const INSET = 8;
const MAX_WIDTH = 640;
const MAX_LINES = 8;
/** How dark the chip behind a message is, of 255. */
const CHIP = 168;

/** The most rasterized glyphs kept, as text that changes each frame draws the same few again. */
const GLYPHS = 4096;

const style = { family: "ui", size: FONT_SIZE, lineHeight: LINE_HEIGHT, weight: 500 };

/** Premultiplied display-encoded RGBA pixels, and where they go in the Window's. */
export interface ScreenPicture {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
  readonly data: Uint8Array<ArrayBuffer>;
}

/**
 * The `messages`, top first, each a chip of text from the top left of a Window of `width` by
 * `height` pixels, as many as fit above the bottom inset; undefined when none does.
 */
export function composeScreen(
  engine: Pick<TextEngine, "layout" | "rasterize">,
  messages: readonly Pick<ScreenMessage, "text" | "color">[],
  window: { readonly width: number; readonly height: number },
  { scale = 1, inset = {} }: ScreenLayout = {},
): Optional<ScreenPicture> {
  const { top = INSET, right = INSET, bottom = INSET, left = INSET } = inset;
  const room = Math.min(MAX_WIDTH, window.width / scale - left - right) - 2 * PAD_X;
  if (room < FONT_SIZE) return undefined;
  const device = (logical: number) => Math.round(logical * scale);
  const chips = [];
  let y = 0;
  for (const { text, color } of messages) {
    const layout = engine.layout(text, style, {
      maxWidth: room,
      wrap: "word",
      maxLines: MAX_LINES,
    });
    const height = layout.height + 2 * PAD_Y;
    if (top + y + height > window.height / scale - bottom) break;
    const width = Math.min(layout.width, room) + 2 * PAD_X;
    chips.push({ y, right: device(width), bottom: device(y + height), layout, color });
    y += height + GAP;
  }
  if (chips.length === 0) return undefined;
  const width = Math.max(...chips.map((c) => c.right));
  const height = Math.max(...chips.map((c) => c.bottom));
  const data = new Uint8Array(width * height * 4);
  for (const chip of chips) {
    for (let row = device(chip.y); row < chip.bottom; row++) {
      for (let x = 0; x < chip.right; x++) data[(row * width + x) * 4 + 3] = CHIP;
    }
    for (const g of chip.layout.glyphs) {
      const pen = (PAD_X + g.x) * scale;
      // Quarter pixels, as the Text Engine rasterizes.
      const quarters = Math.round(pen * 4);
      const glyph = engine.rasterize(
        g.instance,
        g.glyph,
        Math.round(g.size * scale * 64),
        quarters & 3,
      );
      const x0 = (quarters >> 2) + glyph.left;
      const y0 = device(chip.y + PAD_Y + g.y) - glyph.top;
      for (let gy = 0; gy < glyph.height; gy++) {
        const py = y0 + gy;
        if (py < 0 || py >= height) continue;
        for (let gx = 0; gx < glyph.width; gx++) {
          const px = x0 + gx;
          const a = (glyph.coverage[gy * glyph.width + gx] as number) / 255;
          if (a === 0 || px < 0 || px >= chip.right) continue;
          const at = (py * width + px) * 4;
          for (let c = 0; c < 4; c++) {
            const over = c < 3 ? (chip.color[c] as number) * 255 : 255;
            data[at + c] = Math.round(over * a + (data[at + c] as number) * (1 - a));
          }
        }
      }
    }
  }
  return { x: device(left), y: device(top), width, height, data };
}

/** The picture of a Window's messages. */
interface Shown {
  readonly texture: GPUTexture;
  readonly x: number;
  readonly y: number;
}

const shader = /* wgsl */ `
@group(0) @binding(0) var text: texture_2d<f32>;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  return textureLoad(text, vec2u(in.uv * vec2f(textureDimensions(text))), 0);
}
${fullscreenVertex}`;

/** The App's Text Engine once a message first asks for it, which loads its module and fonts. */
export interface ScreenText {
  engine: Optional<TextEngine>;
  /** The loaded engine's `rasterize`, each glyph kept. */
  readonly rasterize: TextEngine["rasterize"];
  /** Settles once the engine has loaded or failed to. */
  load(): Promise<void>;
  dispose(): void;
}

/**
 * Loads the Text Engine only as the first message is drawn, so a Game that prints nothing never
 * downloads it; a paused App then draws the message.
 */
export function createScreenText(
  world: World,
  host: Host,
  failed: (message: string) => void,
): ScreenText {
  let loading: Optional<Promise<void>>;
  let stop: Optional<() => void>;
  let disposed = false;
  const redraw = () => world.resource(RedrawRequest)?.request();
  const glyphs = new Map<string, RasterizedGlyph>();
  const text: ScreenText = {
    engine: undefined,
    rasterize(...glyph) {
      const key = glyph.join();
      const known = glyphs.get(key);
      if (known) return known;
      if (glyphs.size >= GLYPHS) glyphs.clear();
      const made = (text.engine as TextEngine).rasterize(...glyph);
      glyphs.set(key, made);
      return made;
    },
    load() {
      loading ??= import("@icicle-engine/text")
        .then(async ({ loadTextEngine }) => {
          const engine = await loadTextEngine();
          if (disposed) return;
          if (host.fontFallback) engine.useFallback(host.fontFallback);
          stop = engine.onFacesChanged(() => {
            glyphs.clear();
            redraw();
          });
          text.engine = engine;
          redraw();
        })
        .catch((e) => failed((e as Error).message));
      return loading;
    },
    dispose() {
      disposed = true;
      stop?.();
    },
  };
  return text;
}

/** Each Window's screen layout, as `render.set_screen_layout` last left it. */
export type ScreenLayouts = Map<string, ScreenLayout>;

/** The screen messages on one GPU Session. */
export interface ScreenOverlay {
  /**
   * Draws the messages of each Window `to` names over that texture, a frame of it already submitted;
   * one no View `rendered` to is cleared first. Outside the Render Graph, so a Graph Snapshot is
   * the same with and without them.
   */
  draw(
    to: Iterable<{
      readonly window: RenderWindow;
      readonly target: GPUTexture;
      readonly rendered: boolean;
    }>,
  ): void;
  /** Drops what it keeps of a Window that is gone. */
  forget(window: string): void;
  /** Settles once the messages showing can be drawn. */
  ready(): Promise<void>;
}

export function createScreenOverlay(
  session: GpuSession,
  world: World,
  text: ScreenText,
  layouts: ScreenLayouts,
): ScreenOverlay {
  /** Per Window, the picture last made and what it was made of, as JSON. */
  const made = new Map<string, { readonly key: string; readonly shown: Optional<Shown> }>();
  const { device } = session;
  const pipelines = new Map<GPUTextureFormat, GPURenderPipeline>();
  const pipelineOf = (format: GPUTextureFormat): GPURenderPipeline => {
    const known = pipelines.get(format);
    if (known) return known;
    const module = device.createShaderModule({ label: "screen messages", code: shader });
    const over = { srcFactor: "one", dstFactor: "one-minus-src-alpha" } as const;
    const made = device.createRenderPipeline({
      label: "screen messages",
      layout: "auto",
      vertex: { module },
      fragment: { module, targets: [{ format, blend: { color: over, alpha: over } }] },
    });
    pipelines.set(format, made);
    return made;
  };
  const messages = (window?: string) =>
    (world.resource(ScreenMessages)?.read() ?? [])
      .filter((m) => window === undefined || m.window === undefined || m.window === window)
      .map(({ text, color }) => ({ text, color }));
  const picture = (w: RenderWindow, target: GPUTexture): Optional<Shown> => {
    const texts = messages(w.id);
    const last = made.get(w.id);
    if (texts.length === 0 && !last?.shown) return undefined;
    const { engine } = text;
    if (!engine) void text.load();
    const { width, height } = target;
    const layout = {
      scale: Math.max(1, w.presented?.scaleFactor ?? 1),
      ...layouts.get(w.id),
    };
    const key = JSON.stringify([texts, width, height, layout, engine?.revision]);
    if (last?.key === key) return last.shown;
    last?.shown?.texture.destroy();
    const drawn =
      engine &&
      composeScreen(
        { layout: engine.layout, rasterize: text.rasterize },
        texts,
        { width, height },
        layout,
      );
    let shown: Optional<Shown>;
    if (drawn) {
      const size = [drawn.width, drawn.height];
      const texture = session.createTexture({
        label: `screen messages ${w.id}`,
        size,
        format: "rgba8unorm",
        usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
      });
      const layout = { bytesPerRow: drawn.width * 4 };
      device.queue.writeTexture({ texture }, drawn.data, layout, size);
      shown = { texture, x: drawn.x, y: drawn.y };
    }
    made.set(w.id, { key, shown });
    return shown;
  };
  return {
    draw(to) {
      let encoder: Optional<GPUCommandEncoder>;
      for (const { window, target, rendered } of to) {
        const screen = picture(window, target);
        if (!screen) continue;
        const { texture, x, y } = screen;
        const pipeline = pipelineOf(target.format);
        encoder ??= device.createCommandEncoder({ label: "screen messages" });
        const pass = encoder.beginRenderPass({
          colorAttachments: [
            { view: target.createView(), loadOp: rendered ? "load" : "clear", storeOp: "store" },
          ],
        });
        pass.setViewport(x, y, texture.width, texture.height, 0, 1);
        pass.setPipeline(pipeline);
        const layout = pipeline.getBindGroupLayout(0);
        const entries = [{ binding: 0, resource: texture.createView() }];
        pass.setBindGroup(0, device.createBindGroup({ layout, entries }));
        pass.draw(3);
        pass.end();
      }
      if (encoder) device.queue.submit([encoder.finish()]);
    },
    forget(window) {
      made.get(window)?.shown?.texture.destroy();
      made.delete(window);
    },
    async ready() {
      if (messages().length === 0) return;
      await text.load();
      await text.engine?.settled();
    },
  };
}

const side = schema.raw<number>({ type: "number", minimum: 0 }, (value, path) =>
  typeof value === "number" && value >= 0 ? undefined : { path, message: "must be a number >= 0" },
);

export const setScreenLayout: MethodOf<"render.set_screen_layout"> = defineMethod({
  id: "render.set_screen_layout",
  summary:
    "Sets where the messages of screen.print go in a Window, the `main` Window by default: how far they stay inside each edge, 8 by default, in logical pixels of `scale` device pixels each, by default those of the display the Window is on. What is left out goes back to its default. The World is unchanged.",
  effect: "control",
  params: schema.object({
    ...windowParam,
    scale: schema.optional(
      schema.raw<number>({ type: "number", exclusiveMinimum: 0 }, (value, path) =>
        typeof value === "number" && value > 0
          ? undefined
          : { path, message: "must be a number above 0" },
      ),
    ),
    inset: schema.optional(
      schema.object({
        top: schema.optional(side),
        right: schema.optional(side),
        bottom: schema.optional(side),
        left: schema.optional(side),
      }),
    ),
  }),
  result: schema.empty(),
  handle({ window, ...layout }, app) {
    const state: RendererState = rendererStateOf(app);
    state.screenLayouts.set(windowOf(app, state, window).id, layout);
    return {};
  },
});
