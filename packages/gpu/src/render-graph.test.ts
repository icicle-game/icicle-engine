import { expect, test, vi } from "vitest";
import type { GpuSession } from "./gpu-session.ts";
import {
  createRenderGraph,
  type GraphBuffer,
  type GraphTexture,
  type RenderFeature,
  type RenderGraphOptions,
  type View,
  type ViewFeature,
} from "./render-graph.ts";

declare module "./render-graph.ts" {
  interface PublishedResources {
    "test.color": GraphTexture;
  }
}

interface FakeTexture {
  label: string;
  format: GPUTextureFormat;
  width: number;
  height: number;
  mipLevelCount: number;
  usage: number;
  destroyed: boolean;
  createView(): { texture: FakeTexture };
  destroy(): void;
}

/** A session whose device records what the graph creates and encodes instead of touching a GPU. */
function fakeSession() {
  const log: string[] = [];
  const created: FakeTexture[] = [];
  const createdBuffers: { label: string; size: number; usage: number }[] = [];
  const renderPasses: GPURenderPassDescriptor[] = [];
  const passEncoder = (label: string) => ({
    draw: () => log.push(`draw in ${label}`),
    dispatchWorkgroups: () => log.push(`dispatch in ${label}`),
    end: () => log.push(`end ${label}`),
  });
  const attachment = (a: GPURenderPassColorAttachment | GPURenderPassDepthStencilAttachment) => {
    const texture = (a.view as unknown as { texture: FakeTexture }).texture;
    const ops =
      "loadOp" in a
        ? `${a.loadOp}/${a.storeOp}`
        : `${a.depthLoadOp ?? "-"}/${a.depthStoreOp ?? "-"}`;
    return `${texture.label} ${ops}`;
  };
  const encoder = {
    beginRenderPass(d: GPURenderPassDescriptor) {
      renderPasses.push(d);
      const attachments = [...d.colorAttachments, d.depthStencilAttachment]
        .filter((a) => a != null)
        .map(attachment);
      log.push(`render ${d.label} [${attachments.join(", ")}]`);
      return passEncoder(String(d.label));
    },
    beginComputePass(d: GPUComputePassDescriptor) {
      log.push(`compute ${d.label}`);
      return passEncoder(String(d.label));
    },
    copyBufferToBuffer: () => log.push("copyBufferToBuffer"),
    finish: () => ({}),
  };
  const device = {
    createCommandEncoder: () => encoder,
    queue: {
      submit: () => log.push("submit"),
      writeBuffer: (buffer: { label: string }, offset: number, data: ArrayBuffer) =>
        log.push(`write ${data.byteLength} bytes at ${offset} of ${buffer.label}`),
    },
  };
  const session = {
    device,
    tier: "T1",
    generation: 1,
    pipelines: { entries: () => [] },
    createTexture(d: GPUTextureDescriptor & { label: string }) {
      const [width, height] = d.size as number[];
      const texture = fakeTexture(
        d.label,
        d.format,
        width ?? 1,
        height ?? 1,
        d.usage,
        d.mipLevelCount ?? 1,
      );
      created.push(texture);
      return texture;
    },
    createBuffer(d: GPUBufferDescriptor & { label: string }) {
      const buffer = { label: d.label, size: d.size, usage: d.usage, destroy() {} };
      createdBuffers.push(buffer);
      return buffer;
    },
  } as unknown as GpuSession;
  return { session, log, created, createdBuffers, renderPasses };
}

function fakeTexture(
  label: string,
  format: GPUTextureFormat,
  width: number,
  height: number,
  usage: number,
  mipLevelCount = 1,
): FakeTexture {
  const texture: FakeTexture = {
    label,
    format,
    width,
    height,
    mipLevelCount,
    usage,
    destroyed: false,
    createView: () => ({ texture }),
    destroy() {
      texture.destroyed = true;
    },
  };
  return texture;
}

const canvas = (width = 8, height = 4): GPUTexture =>
  fakeTexture("canvas", "rgba8unorm", width, height, 0x10 | 0x01) as unknown as GPUTexture;

const view = (features: string[], target = canvas()): View => ({
  id: "main",
  path: { id: "test.path", features },
  target,
});

test("a frame runs each enabled feature's passes in order, one GPU pass each, in one submit", () => {
  const { session, log } = fakeSession();
  const scene: RenderFeature = {
    id: "test.scene",
    publishes: ["test.color"],
    setup(graph) {
      const color = graph.createTexture("color", { format: "rgba16float" });
      graph.publish("test.color", color);
      graph.rasterPass("scene", { color: [color] }, (pass) => pass.draw(3));
    },
  };
  const blit: RenderFeature = {
    id: "test.blit",
    setup(graph, view) {
      const color = graph.published("test.color");
      graph.rasterPass("blit", { color: [view.target], reads: [[color, "sampled"]] }, (pass) =>
        pass.draw(3),
      );
    },
  };
  const graph = createRenderGraph(session, { features: [scene, blit] });
  graph.render([view(["test.scene", "test.blit"])]);
  expect(log).toEqual([
    "render main/scene [main/color clear/store]",
    "draw in main/scene",
    "end main/scene",
    "render main/blit [canvas load/store]",
    "draw in main/blit",
    "end main/blit",
    "submit",
  ]);
});

test("passes no Graph Output depends on are culled: not encoded, their resources not allocated", () => {
  const { session, log, created } = fakeSession();
  const feature: RenderFeature = {
    id: "test.scene",
    setup(graph, view) {
      const debug = graph.createTexture("debug", { format: "rgba8unorm" });
      const color = graph.createTexture("color", { format: "rgba8unorm" });
      graph.rasterPass("debug", { color: [debug] }, () => log.push("debug ran"));
      graph.rasterPass("scene", { color: [color] }, () => {});
      graph.rasterPass("present", { color: [view.target], reads: [[color, "sampled"]] }, () => {});
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  graph.render([view(["test.scene"])]);
  expect(log.filter((l) => l.startsWith("render") || l.endsWith("ran"))).toEqual([
    "render main/scene [main/color clear/store]",
    "render main/present [canvas load/store]",
  ]);
  expect(created.map((t) => t.label)).toEqual(["main/color"]);
  const snapshot = graph.snapshot();
  expect(snapshot.passes.find((p) => p.id === "main/debug")?.culled).toBe(
    "no Graph Output depends on its writes",
  );
  expect(snapshot.resources.find((r) => r.name === "main/debug")?.lifetime).toBeNull();
});

/** Draws into a transient color and depth target, then copies the color into the View target. */
const sceneAndPresent: RenderFeature = {
  id: "test.scene",
  setup(graph, view) {
    const color = graph.createTexture("color", { format: "rgba8unorm", clear: [0, 0, 1, 1] });
    const depth = graph.createTexture("depth", { format: "depth24plus" });
    graph.rasterPass("scene", { color: [color], depth }, () => {});
    graph.rasterPass("present", { color: [view.target], reads: [[color, "sampled"]] }, () => {});
  },
};

test("a transient that only one pass renders to is cleared, discarded and TRANSIENT_ATTACHMENT", () => {
  vi.stubGlobal("GPUTextureUsage", { TRANSIENT_ATTACHMENT: 0x20 });
  const { session, log, created } = fakeSession();
  const graph = createRenderGraph(session, { features: [sceneAndPresent] });
  graph.render([view(["test.scene"])]);
  expect(log[0]).toBe("render main/scene [main/color clear/store, main/depth clear/discard]");
  expect(created.map((t) => [t.label, t.usage])).toEqual([
    ["main/color", 0x10 | 0x04],
    ["main/depth", 0x10 | 0x20],
  ]);
  vi.unstubAllGlobals();
});

test("transients are pooled by descriptor across frames, and ones a frame no longer uses are destroyed", () => {
  const { session, created } = fakeSession();
  const graph = createRenderGraph(session, { features: [sceneAndPresent] });
  graph.render([view(["test.scene"])]);
  graph.render([view(["test.scene"])]);
  expect(created.map((t) => t.label)).toEqual(["main/color", "main/depth"]);
  graph.render([view(["test.scene"], canvas(16, 8))]);
  expect(created.map((t) => [t.label, t.width, t.destroyed])).toEqual([
    ["main/color", 8, true],
    ["main/depth", 8, true],
    ["main/color", 16, false],
    ["main/depth", 16, false],
  ]);
});

test("a copy into an imported read-back buffer marked as Graph Output keeps the passes it reads", () => {
  const { session, log, createdBuffers } = fakeSession();
  const readbackBuffer = { label: "readback", size: 64, usage: 0x01 | 0x08 } as GPUBuffer;
  const pick: RenderFeature = {
    id: "test.pick",
    setup(graph) {
      const ids = graph.createBuffer("ids", { size: 64 });
      const readback = graph.importBuffer("readback", readbackBuffer);
      graph.computePass("classify", { writes: [[ids, "storage"]] }, (pass) => {
        pass.dispatchWorkgroups(1);
      });
      graph.copyPass(
        "readback",
        { reads: [[ids, "copy-src"]], writes: [[readback, "copy-dst"]] },
        (encoder, resources) => {
          encoder.copyBufferToBuffer(resources.buffer(ids), 0, resources.buffer(readback), 0, 64);
        },
      );
      graph.output(readback);
    },
  };
  const graph = createRenderGraph(session, { features: [pick] });
  graph.render([view(["test.pick"])]);
  expect(log).toEqual([
    "compute main/classify",
    "dispatch in main/classify",
    "end main/classify",
    "copyBufferToBuffer",
    "submit",
  ]);
  expect(createdBuffers.map((b) => [b.label, b.size, b.usage])).toEqual([
    ["main/ids", 64, 0x80 | 0x04],
  ]);
  const { passes, resources } = graph.snapshot();
  expect(passes.map((p) => [p.id, p.kind, p.dispatches])).toEqual([
    ["main/classify", "compute", 1],
    ["main/readback", "copy", 0],
  ]);
  expect(resources.find((r) => r.name === "main/readback")).toMatchObject({
    kind: "imported",
    type: "buffer",
    usage: ["MAP_READ", "COPY_DST"],
    output: true,
  });
});

test("a history texture reads in each frame what the previous frame wrote, and its writer is never culled", () => {
  const { session, log } = fakeSession();
  const accumulate: RenderFeature = {
    id: "test.accumulate",
    setup(graph) {
      const { previous, current } = graph.history("accum", { format: "rgba16float" });
      graph.rasterPass(
        "accumulate",
        { color: [current], reads: [[previous, "sampled"]] },
        (_, resources) => log.push(`reads ${resources.texture(previous).label}`),
      );
    },
  };
  const graph = createRenderGraph(session, { features: [accumulate] });
  graph.render([view(["test.accumulate"])]);
  graph.render([view(["test.accumulate"])]);
  expect(log.filter((l) => !l.startsWith("end") && l !== "submit")).toEqual([
    "render main/accumulate [main/accum#1 clear/store]",
    "reads main/accum#0",
    "render main/accumulate [main/accum#0 clear/store]",
    "reads main/accum#1",
  ]);
  const usage = ["TEXTURE_BINDING", "RENDER_ATTACHMENT"];
  expect(graph.snapshot().resources.map((r) => [r.name, r.kind, r.usage])).toEqual([
    ["main/target", "imported", ["COPY_SRC", "RENDER_ATTACHMENT"]],
    ["main/accum (previous)", "history", usage],
    ["main/accum", "history", usage],
  ]);
});

/** Accumulates one texture a frame, with the frame's number as the state it keeps. */
function accumulation() {
  const { session, created } = fakeSession();
  const opts = { frame: 0, compiled: true, size: [8, 4] as [number, number] };
  const seen: { previous: string; current: string; state: unknown; advances: boolean }[] = [];
  const graph = createRenderGraph(session, {
    features: [
      {
        id: "test.accumulate",
        setup(graph) {
          const { advances } = graph;
          const { previous, current, state } = graph.history(
            "accum",
            { format: "rgba16float", size: opts.size },
            opts.frame,
          );
          const reads = [[previous, "sampled"]] as const;
          graph.computePass("accumulate", { reads, writes: [[current, "storage"]] }, (pass, r) => {
            const label = (t: GraphTexture) => r.texture(t).label;
            seen.push({ previous: label(previous), current: label(current), state, advances });
            if (opts.compiled) pass.dispatchWorkgroups(1);
          });
        },
      },
      { id: "test.other", setup() {} },
    ],
  });
  const render = (next: Partial<typeof opts> & { advances?: boolean; feature?: string } = {}) => {
    const { advances, feature = "test.accumulate", ...rest } = next;
    Object.assign(opts, { frame: opts.frame + 1, compiled: true }, rest);
    graph.render([view([feature])], advances === undefined ? {} : { advances });
    return seen.at(-1);
  };
  return { render, created };
}

test("a history hands each frame the state the frame that wrote `previous` kept with it", () => {
  const { render } = accumulation();
  expect(render()?.state).toBeUndefined();
  expect(render()?.state).toBe(1);
  expect(render()?.state).toBe(2);
});

test("a history has no state after a frame whose writing pass recorded nothing, such as while its pipeline compiles", () => {
  const { render } = accumulation();
  render();
  expect(render({ compiled: false })?.state).toBe(1);
  expect(render()?.state).toBeUndefined();
  expect(render()?.state).toBe(3);
});

test("a history has no state after a frame that did not use it, or at another size", () => {
  const { render } = accumulation();
  render();
  render({ feature: "test.other" });
  expect(render()?.state).toBeUndefined();
  expect(render()?.state).toBe(3);
  expect(render({ size: [16, 8] })?.state).toBeUndefined();
  expect(render()?.state).toBe(5);
});

test("a redraw reads the history its frame read and commits nothing", () => {
  const { render, created } = accumulation();
  render();
  const frame = render();
  expect(frame).toMatchObject({ previous: "main/accum#1", state: 1, advances: true });

  const kept = created.filter((t) => t.label.startsWith("main/accum#"));
  for (const compiled of [true, false]) {
    const redraw = render({ advances: false, compiled, frame: 50 });
    expect(redraw).toMatchObject({ previous: "main/accum#1", state: 1, advances: false });
    expect(redraw?.current).not.toBe(frame?.current);
  }
  render({ advances: false, feature: "test.other" });
  const resized = render({ advances: false, size: [16, 8] });
  expect(resized?.state).toBeUndefined();
  expect(resized?.current).not.toBe(resized?.previous);

  expect(render({ frame: 3, size: [8, 4] })).toEqual({
    previous: frame?.current,
    current: frame?.previous,
    state: 2,
    advances: true,
  });
  expect(created.filter((t) => !t.destroyed)).toEqual(kept);
});

test("redraws in a row share the textures they write, which the next advancing frame frees", () => {
  const { render, created } = accumulation();
  render();
  render({ advances: false });
  const made = created.length;
  render({ advances: false });
  expect(created.length).toBe(made);
  render();
  expect(created.filter((t) => !t.destroyed).map((t) => t.label)).toEqual([
    "main/accum#0",
    "main/accum#1",
  ]);
});

test("what a feature keeps for a View lasts until an advancing frame in which it does not ask for it", () => {
  const { session } = fakeSession();
  const log: string[] = [];
  const keeping = (feature: string, mark = ""): RenderFeature => ({
    id: feature,
    setup(graph, view) {
      const id = `${view.id}${mark}`;
      const kept = graph.perView("work", () => {
        log.push(`make ${id}`);
        return { id, destroy: () => log.push(`destroy ${id}`) };
      });
      log.push(`use ${kept.id}`);
    },
  });
  const graph = createRenderGraph(session, {
    features: [keeping("test.keeping"), keeping("test.other", "'")],
  });
  const named = (id: string, feature = "test.keeping") => ({ ...view([feature]), id });
  const render = (views: View[], advances = true) => {
    graph.render(views, { advances });
    return log.splice(0);
  };
  expect(render([named("a"), named("b")])).toEqual(["make a", "use a", "make b", "use b"]);
  expect(render([named("a")], false)).toEqual(["use a"]);
  expect(render([named("a"), named("b")])).toEqual(["use a", "use b"]);
  expect(render([named("a"), named("b", "test.other")])).toEqual([
    "use a",
    "make b'",
    "use b'",
    "destroy b",
  ]);
  expect(render([named("a"), named("c")], false)).toEqual(["use a", "make c", "use c"]);
  expect(render([])).toEqual(["destroy a", "destroy b'", "destroy c"]);
  render([named("a"), named("b", "test.other")]);
  graph.dispose();
  expect(log.splice(0)).toEqual(["destroy a", "destroy b'"]);
  graph.dispose();
  expect(log).toEqual([]);
});

const feedback: RenderFeature = {
  id: "test.feedback",
  setup(graph) {
    const color = graph.createTexture("color", { format: "rgba8unorm" });
    graph.rasterPass("feedback", { color: [color], reads: [[color, "sampled"]] }, () => {});
    graph.output(color);
  },
};

test("before encoding, a pass using a resource both as writable and otherwise in one usage scope is an error", () => {
  const { session, log } = fakeSession();
  const graph = createRenderGraph(session, { features: [feedback] });
  expect(() => graph.render([view(["test.feedback"])])).toThrow(
    'Pass "main/feedback" uses "main/color" as attachment and sampled in one usage scope',
  );
  expect(log).toEqual([]);
});

test("with validation off, the graph leaves usage checks to WebGPU", () => {
  const { session } = fakeSession();
  const graph = createRenderGraph(session, { features: [feedback], validate: false });
  expect(() => graph.render([view(["test.feedback"])])).not.toThrow();
});

test("an imported resource created without a usage a pass declares is an error naming both", () => {
  const { session } = fakeSession();
  const mappable = { label: "readback", size: 16, usage: 0x01 } as GPUBuffer;
  const feature: RenderFeature = {
    id: "test.readback",
    setup(graph, view) {
      const readback = graph.importBuffer("readback", mappable);
      graph.copyPass(
        "readback",
        { reads: [[view.target, "copy-src"]], writes: [[readback, "copy-dst"]] },
        () => {},
      );
      graph.output(readback);
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  expect(() => graph.render([view(["test.readback"])])).toThrow(
    'Pass "main/readback" uses "main/readback" as copy-dst, but it was created without COPY_DST',
  );
});

test("a pass reaching for a resource it did not declare is an error", () => {
  const { session } = fakeSession();
  const feature: RenderFeature = {
    id: "test.sneaky",
    setup(graph, view) {
      const color = graph.createTexture("color", { format: "rgba8unorm" });
      graph.rasterPass("scene", { color: [color] }, () => {});
      graph.rasterPass("present", { color: [view.target] }, (_, resources) =>
        resources.texture(color),
      );
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  expect(() => graph.render([view(["test.sneaky"])])).toThrow(
    'Pass "main/present" uses "main/color" without declaring it',
  );
});

/** A feature with one pass that writes the View target, so it is never culled. */
const drawing = (id: string, extra: Partial<ViewFeature> = {}): ViewFeature => ({
  id,
  setup(graph, view) {
    graph.rasterPass(id, { color: [view.target] }, () => {});
  },
  ...extra,
});

test("features run in before/after anchor order, ties broken by registration order", () => {
  const { session } = fakeSession();
  const features = [
    drawing("icicle.opaque"),
    drawing("icicle.tonemap"),
    drawing("acme.outline", { after: ["icicle.opaque"], before: ["icicle.tonemap"] }),
    drawing("acme.ssao", { before: ["icicle.opaque"] }),
    drawing("acme.unused"),
  ];
  const graph = createRenderGraph(session, { features });
  graph.render([view(["icicle.tonemap", "acme.outline", "icicle.opaque", "acme.ssao"])]);
  const order = ["acme.ssao", "icicle.opaque", "acme.outline", "icicle.tonemap"];
  expect(graph.snapshot().views[0]?.features).toEqual(order);
  expect(graph.snapshot().passes.map((p) => p.feature)).toEqual(order);
});

test("a disabled feature does not run", () => {
  const { session } = fakeSession();
  const graph = createRenderGraph(session, {
    features: [drawing("icicle.opaque"), drawing("icicle.bloom")],
    disable: ["icicle.bloom"],
  });
  graph.render([view(["icicle.opaque", "icicle.bloom"])]);
  const { views, passes } = graph.snapshot();
  expect(views[0]?.features).toEqual(["icicle.opaque"]);
  expect(passes.map((p) => p.feature)).toEqual(["icicle.opaque"]);
});

const publisher = drawing("icicle.prepass", {
  publishes: ["icicle.sceneDepth"],
  setup(graph) {
    graph.publish("icicle.sceneDepth", graph.createTexture("depth", { format: "depth32float" }));
  },
});
const reader = drawing("acme.outline", {
  setup(graph) {
    graph.published("icicle.sceneDepth");
  },
});

test.each<[string, Omit<RenderGraphOptions, "features">, RenderFeature[], string[], string]>([
  [
    "anchors that form a cycle",
    {},
    [drawing("a", { after: ["b"] }), drawing("b", { after: ["a"] })],
    ["a", "b"],
    'Render Features "a", "b" have cyclic before/after anchors',
  ],
  [
    "disabling an unregistered feature",
    { disable: ["icicle.nope"] },
    [],
    [],
    'No Render Feature "icicle.nope" is registered',
  ],
  [
    "a path naming an unregistered feature",
    {},
    [],
    ["icicle.nope"],
    'Render Path "test.path" names unregistered Render Feature "icicle.nope"',
  ],
  [
    "publishing an undeclared name",
    {},
    [drawing("acme.x", { setup: (graph, v) => graph.publish("acme.color", v.target) })],
    ["acme.x"],
    'Render Feature "acme.x" publishes "acme.color" without declaring it in `publishes`',
  ],
  [
    "reading what a disabled feature publishes",
    { disable: ["icicle.prepass"] },
    [publisher, reader],
    ["icicle.prepass", "acme.outline"],
    'Render Feature "acme.outline" reads "icicle.sceneDepth", but "icicle.prepass", which publishes it, is disabled in View "main"',
  ],
  [
    "reading before the publisher runs",
    {},
    [reader, publisher],
    ["icicle.prepass", "acme.outline"],
    'Render Feature "acme.outline" reads "icicle.sceneDepth" before "icicle.prepass" publishes it; anchor it after "icicle.prepass"',
  ],
  [
    "reading what an enabled feature ran without publishing",
    {},
    [drawing("icicle.prepass", { publishes: ["icicle.sceneDepth"] }), reader],
    ["icicle.prepass", "acme.outline"],
    'Render Feature "acme.outline" reads "icicle.sceneDepth", which "icicle.prepass" did not publish in View "main" this frame',
  ],
  [
    "reading what no feature publishes",
    {},
    [reader],
    ["acme.outline"],
    'Render Feature "acme.outline" reads "icicle.sceneDepth", which no Render Feature publishes',
  ],
])("%s is an error", (_, options, features, path, message) => {
  const { session } = fakeSession();
  expect(() => createRenderGraph(session, { features, ...options }).render([view(path)])).toThrow(
    message,
  );
});

/**
 * What `graph.tryPublished("icicle.sceneDepth", from)` finds in a frame of `views`, called by a
 * feature in the place of `readsHere`, or last. A View runs every feature but "acme.unlisted".
 */
function tried(
  features: RenderFeature[],
  { views, from, disable = [] }: { views?: View[]; from?: string; disable?: string[] } = {},
): unknown {
  const { session } = fakeSession();
  let found: unknown = "never ran";
  const trying = drawing(readsHere.id, {
    setup(graph) {
      found = graph.tryPublished("icicle.sceneDepth", from);
    },
  });
  const all = features.includes(readsHere)
    ? features.map((f) => (f === readsHere ? trying : f))
    : [...features, trying];
  const listed = all.filter((f) => f.scope !== "frame" && f.id !== "acme.unlisted");
  createRenderGraph(session, { features: all, disable }).render(
    views ?? [view(listed.map((f) => f.id))],
  );
  return found;
}
const readsHere = drawing("acme.reader");
const otherPublisher = { ...publisher, id: "acme.prepass" };

test("tryPublished finds what an earlier feature of the View, or of the frame, published", () => {
  expect(tried([publisher])).toMatchObject({ type: "texture" });
  const inFrame: RenderFeature = {
    id: "icicle.shared",
    scope: "frame",
    publishes: ["icicle.sceneDepth"],
    setup(graph) {
      const size = [1, 1] as const;
      graph.publish(
        "icicle.sceneDepth",
        graph.createTexture("depth", { format: "depth32float", size }),
      );
    },
  };
  expect(tried([inFrame])).toMatchObject({ type: "texture" });
});

test.each<[string, RenderFeature[], (string[] | undefined)?]>([
  ["no feature publishes", [], undefined],
  ["only a disabled feature publishes", [publisher], ["icicle.prepass"]],
  ["only a later, disabled feature publishes", [readsHere, publisher], ["icicle.prepass"]],
  [
    "only a feature outside the View's Render Path publishes",
    [readsHere, { ...publisher, id: "acme.unlisted" }],
    undefined,
  ],
  [
    "an enabled feature ran without publishing",
    [drawing("icicle.prepass", { publishes: ["icicle.sceneDepth"] })],
    undefined,
  ],
])("tryPublished finds nothing where %s", (_, features, disable) => {
  expect(tried(features, disable ? { disable } : {})).toBeUndefined();
});

test("tryPublished before an enabled feature publishes is an error that names that feature", () => {
  expect(() => tried([readsHere, publisher])).toThrow(
    'Render Feature "acme.reader" reads "icicle.sceneDepth" before "icicle.prepass" publishes it; anchor it after "icicle.prepass"',
  );
  // Where several features publish a name, only an enabled one that has yet to run is misordered.
  expect(() =>
    tried([readsHere, publisher, otherPublisher], { disable: ["icicle.prepass"] }),
  ).toThrow('anchor it after "acme.prepass"');
});

test("tryPublished in another View finds what an earlier one published, and nothing of one not rendered", () => {
  const first: View = { ...view(["icicle.prepass"]), id: "first" };
  const reading = view(["acme.reader"]);
  const from = "first";
  expect(tried([publisher], { views: [first, reading], from })).toMatchObject({ type: "texture" });
  expect(tried([publisher], { views: [reading], from })).toBeUndefined();
  expect(() => tried([publisher], { views: [reading, first], from })).toThrow(
    'Render Feature "acme.reader" reads "icicle.sceneDepth" of View "first" before "icicle.prepass" publishes it there; render View "first" earlier',
  );
});

test("a feature gets the View it runs for, as the caller gave it to the frame", () => {
  const { session } = fakeSession();
  const seen: View[] = [];
  const looking = drawing("acme.looking", {
    setup(_, context) {
      seen.push(context.view);
    },
  });
  const given = { ...view(["acme.looking"]), camera: 7 };
  createRenderGraph(session, { features: [looking] }).render([given]);
  expect(seen[0]).toBe(given);
});

test("uploadBuffer is a transient buffer that holds this frame's data before any pass that reads it", () => {
  const { session, log, createdBuffers } = fakeSession();
  const sized = (bytes: number, name: string) =>
    drawing(`acme.${name}`, {
      setup(graph, v) {
        const params = graph.uploadBuffer(name, new Uint32Array(bytes / 4));
        graph.rasterPass(
          name,
          { color: [v.target], reads: [[params, "uniform"]] },
          (pass, resources) => {
            log.push(`bind ${resources.buffer(params).label}`);
            pass.draw(3);
          },
        );
      },
    });
  const unread = drawing("acme.unread", {
    setup(graph) {
      graph.uploadBuffer("unread", new Uint32Array(4));
    },
  });
  const graph = createRenderGraph(session, { features: [sized(48, "params"), unread] });
  graph.render([view(["acme.params", "acme.unread"])]);
  expect(createdBuffers).toMatchObject([{ label: "main/params", size: 48, usage: 0x48 }]);
  expect(log).toEqual([
    "write 48 bytes at 0 of main/params",
    "render main/params [canvas load/store]",
    "bind main/params",
    "draw in main/params",
    "end main/params",
    "submit",
  ]);
});

test("a frame-scoped feature runs once before all Views, which read what it publishes", () => {
  const { session, log } = fakeSession();
  const deform: RenderFeature = {
    id: "icicle.deform",
    scope: "frame",
    publishes: ["icicle.deformed"],
    setup(graph) {
      const deformed = graph.createBuffer("deformed", { size: 256 });
      graph.computePass("deform", { writes: [[deformed, "storage"]] }, () => {});
      graph.publish("icicle.deformed", deformed);
    },
  };
  const draw: RenderFeature = {
    id: "icicle.opaque",
    setup(graph, view) {
      const deformed = graph.published("icicle.deformed");
      graph.rasterPass(
        "opaque",
        { color: [view.target], reads: [[deformed as GraphBuffer, "vertex"]] },
        () => {},
      );
    },
  };
  const graph = createRenderGraph(session, { features: [draw, deform] });
  const path = { id: "test.path", features: ["icicle.opaque"] };
  graph.render([
    { id: "main", path, target: canvas() },
    { id: "minimap", path, target: canvas() },
  ]);
  expect(log.filter((l) => !l.startsWith("end"))).toEqual([
    "compute frame/deform",
    "render main/opaque [canvas load/store]",
    "render minimap/opaque [canvas load/store]",
    "submit",
  ]);
  const snapshot = graph.snapshot();
  expect(snapshot.frameFeatures).toEqual(["icicle.deform"]);
  expect(snapshot.resources.find((r) => r.name === "frame/deformed")?.lifetime).toEqual({
    first: "frame/deform",
    last: "minimap/opaque",
  });
});

test("a frame-scoped pass no View reads from is culled", () => {
  const { session } = fakeSession();
  const idle: RenderFeature = {
    id: "acme.idle",
    scope: "frame",
    setup(graph) {
      const scratch = graph.createBuffer("scratch", { size: 16 });
      graph.computePass("idle", { writes: [[scratch, "storage"]] }, () => {});
    },
  };
  const graph = createRenderGraph(session, { features: [idle, drawing("icicle.opaque")] });
  graph.render([view(["icicle.opaque"])]);
  expect(graph.snapshot().passes[0]).toMatchObject({
    id: "frame/idle",
    culled: expect.any(String),
  });
});

test("the structure hash ignores which GPU objects are imported and changes with the passes", () => {
  const { session } = fakeSession();
  const graph = createRenderGraph(session, {
    features: [sceneAndPresent, drawing("acme.overlay")],
  });
  graph.render([view(["test.scene"])]);
  const first = graph.snapshot().hash;
  graph.render([view(["test.scene"], canvas())]);
  expect(graph.snapshot().hash).toBe(first);
  graph.render([view(["test.scene", "acme.overlay"])]);
  expect(graph.snapshot().hash).not.toBe(first);
  expect(first).toMatch(/^[0-9a-f]{8}$/);
});

test("steady-state frames skip JSON.stringify and still recompile when structural fields change", () => {
  const { session } = fakeSession();
  let clear: GPUColor = [0, 0, 0, 1];
  let mips = 1;
  const feature: RenderFeature = {
    id: "test.dynamic",
    setup(g, ctx) {
      const tmp = g.createTexture("tmp", {
        format: "rgba8unorm",
        size: [ctx.width, ctx.height],
        mipLevelCount: mips,
        clear,
      });
      g.rasterPass("fill", { color: [tmp] }, () => {});
      g.rasterPass("copy", { reads: [[tmp, "sampled"]], color: [ctx.target] }, () => {});
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  graph.render([view(["test.dynamic"])]);
  const initialHash = graph.snapshot().hash;

  const origStringify = JSON.stringify;
  let stringifyCalls = 0;
  JSON.stringify = ((...args: Parameters<typeof JSON.stringify>) => {
    stringifyCalls++;
    return origStringify(...args);
  }) as typeof JSON.stringify;
  try {
    // Same structure, new imported canvas object: zero JSON.stringify calls.
    graph.render([view(["test.dynamic"], canvas())]);
    expect(stringifyCalls).toBe(0);
    expect(graph.snapshot().hash).toBe(initialHash);

    // Changing clear color or mipLevelCount invalidates the cache and updates the hash.
    clear = [1, 0, 0, 1];
    graph.render([view(["test.dynamic"])]);
    const clearHash = graph.snapshot().hash;
    expect(stringifyCalls).toBeGreaterThan(0);
    expect(clearHash).not.toBe(initialHash);

    stringifyCalls = 0;
    mips = 2;
    graph.render([view(["test.dynamic"])]);
    expect(stringifyCalls).toBeGreaterThan(0);
    expect(graph.snapshot().hash).not.toBe(clearHash);

    // Dict GPUColor form compares by r/g/b/a channels too.
    clear = { r: 0.2, g: 0.4, b: 0.6, a: 1 };
    graph.render([view(["test.dynamic"])]);
    const dictHash = graph.snapshot().hash;
    stringifyCalls = 0;
    clear = { r: 0.2, g: 0.4, b: 0.6, a: 1 };
    graph.render([view(["test.dynamic"])]);
    expect(stringifyCalls).toBe(0);
    expect(graph.snapshot().hash).toBe(dictHash);

    clear = { r: 0.9, g: 0.4, b: 0.6, a: 1 };
    graph.render([view(["test.dynamic"])]);
    expect(graph.snapshot().hash).not.toBe(dictHash);

    // Mutating a reused non-Array iterable clear (Float32Array) in place never falsely hits cache.
    const f32 = new Float32Array([0.1, 0.2, 0.3, 1]);
    clear = f32 as unknown as GPUColor;
    graph.render([view(["test.dynamic"])]);
    const f32Hash = graph.snapshot().hash;
    f32[0] = 0.8;
    stringifyCalls = 0;
    graph.render([view(["test.dynamic"])]);
    expect(stringifyCalls).toBeGreaterThan(0);
    expect(graph.snapshot().hash).not.toBe(f32Hash);
  } finally {
    JSON.stringify = origStringify;
  }
});

test("RenderGraph cache invalidates when ResourceNode, PassNode, or mutated view.ties fields change", () => {
  const { session } = fakeSession();
  let format: GPUTextureFormat = "rgba8unorm";
  let size: [number, number] = [8, 8];
  let passId = "fill";
  let useDepthReadOnly = false;
  let readExtra = false;
  let markOutput = false;
  let historyName = "hist";
  const feature: RenderFeature = {
    id: "test.fields",
    setup(g, ctx) {
      const tmp = g.createTexture("tmp", { format, size });
      const depth = g.createTexture("depth", { format: "depth24plus", size, clear: 1 });
      const extra = g.createBuffer("extra", { size: 64 });
      const { current } = g.history(historyName, { format: "rgba8unorm", size });
      g.computePass("prep", { writes: [[extra, "storage"]] }, () => {});
      g.rasterPass(passId, { color: [tmp], depth }, () => {});
      g.rasterPass(
        "present",
        {
          color: [ctx.target, current],
          depth,
          ...(useDepthReadOnly ? { depthReadOnly: true } : {}),
          reads: readExtra
            ? [
                [tmp, "sampled"],
                [extra, "uniform"],
              ]
            : [[tmp, "sampled"]],
        },
        () => {},
      );
      if (markOutput) g.output(extra);
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  const ties = ["peer-a"];
  const renderOnce = () => {
    graph.render([{ ...view(["test.fields"]), ties }]);
    return graph.snapshot().hash;
  };
  const mutations: Array<() => void> = [
    () => {
      format = "rgba16float";
    },
    () => {
      size = [16, 8];
    },
    () => {
      passId = "fill2";
    },
    () => {
      useDepthReadOnly = true;
    },
    () => {
      readExtra = true;
    },
    () => {
      markOutput = true;
    },
    () => {
      historyName = "hist2";
    },
    () => {
      ties[0] = "peer-b";
    },
  ];
  let prev = renderOnce();
  for (const mutate of mutations) {
    mutate();
    const next = renderOnce();
    expect(next).not.toBe(prev);
    prev = next;
  }
});

test("a View with a clear value clears its target in its first pass; its later passes and later Views load it", () => {
  const { session, log, renderPasses } = fakeSession();
  const graph = createRenderGraph(session, {
    features: [drawing("test.under"), drawing("test.over")],
  });
  const target = canvas();
  graph.render([
    { ...view(["test.under", "test.over"], target), id: "a", clear: [0, 0, 0, 0] },
    { ...view(["test.under"], target), id: "b" },
  ]);
  expect(log.filter((l) => l.startsWith("render"))).toEqual([
    "render a/test.under [canvas clear/store]",
    "render a/test.over [canvas load/store]",
    "render b/test.under [canvas load/store]",
  ]);
  expect([...(renderPasses[0]?.colorAttachments ?? [])][0]?.clearValue).toEqual([0, 0, 0, 0]);
});

test("the Graph Snapshot lists the Views a View tied with in order, and only when it tied", () => {
  const { session } = fakeSession();
  const graph = createRenderGraph(session, { features: [drawing("test.fill")] });
  const target = canvas();
  graph.render([
    { ...view(["test.fill"], target), id: "a", ties: ["b"] },
    { ...view(["test.fill"], target), id: "b", ties: ["a"] },
    { ...view(["test.fill"], target), id: "c" },
  ]);
  expect(graph.snapshot().views).toEqual([
    { id: "a", path: "test.path", features: ["test.fill"], ties: ["b"] },
    { id: "b", path: "test.path", features: ["test.fill"], ties: ["a"] },
    { id: "c", path: "test.path", features: ["test.fill"] },
  ]);
});

test("the Graph Snapshot of a two-View frame", async () => {
  const { session } = fakeSession();
  const readback = { label: "readback", size: 128, usage: 0x01 | 0x08 } as GPUBuffer;
  const deform: RenderFeature = {
    id: "icicle.deform",
    scope: "frame",
    publishes: ["icicle.deformed"],
    setup(graph) {
      const deformed = graph.createBuffer("deformed", { size: 256 });
      graph.computePass("deform", { writes: [[deformed, "storage"]] }, (pass) =>
        pass.dispatchWorkgroups(4),
      );
      graph.publish("icicle.deformed", deformed);
    },
  };
  const scene: RenderFeature = {
    id: "icicle.opaque",
    publishes: ["test.color"],
    setup(graph) {
      const deformed = graph.published("icicle.deformed") as GraphBuffer;
      const color = graph.createTexture("color", { format: "rgba16float", clear: [0, 0, 0, 1] });
      const depth = graph.createTexture("depth", { format: "depth24plus" });
      graph.rasterPass("opaque", { color: [color], depth, reads: [[deformed, "vertex"]] }, (pass) =>
        pass.draw(36),
      );
      graph.publish("test.color", color);
    },
  };
  const taa: RenderFeature = {
    id: "icicle.taa",
    after: ["icicle.opaque"],
    setup(graph, view) {
      const color = graph.published("test.color");
      const { previous, current } = graph.history("taa", { format: "rgba16float" });
      graph.rasterPass(
        "taa",
        {
          color: [current],
          reads: [
            [color, "sampled"],
            [previous, "sampled"],
          ],
        },
        (pass) => pass.draw(3),
      );
      graph.rasterPass("tonemap", { color: [view.target], reads: [[current, "sampled"]] }, (pass) =>
        pass.draw(3),
      );
    },
  };
  const debug: RenderFeature = {
    id: "acme.debug",
    setup(graph) {
      const heat = graph.createTexture("heat", { format: "r32float" });
      graph.computePass("heatmap", { writes: [[heat, "storage"]] }, () => {});
    },
  };
  const minimap: RenderFeature = {
    id: "acme.minimap",
    setup(graph, view) {
      const mainColor = graph.published("test.color", "main");
      const pixels = graph.importBuffer("readback", readback);
      graph.rasterPass("blit", { color: [view.target], reads: [[mainColor, "sampled"]] }, (pass) =>
        pass.draw(3),
      );
      graph.copyPass(
        "readback",
        { reads: [[view.target, "copy-src"]], writes: [[pixels, "copy-dst"]] },
        () => {},
      );
      graph.output(pixels);
    },
  };
  const graph = createRenderGraph(session, { features: [scene, taa, debug, minimap, deform] });
  graph.render([
    view(["icicle.opaque", "icicle.taa", "acme.debug"]),
    {
      id: "minimap",
      path: { id: "acme.minimap", features: ["acme.minimap"] },
      target: canvas(4, 4),
    },
  ]);
  await expect(`${JSON.stringify(graph.snapshot(), null, 2)}\n`).toMatchFileSnapshot(
    "./__snapshots__/two-view-frame.snapshot.json",
  );
});

test("the Graph Snapshot counts each pass's draws per Draw Bucket the pass named before them", () => {
  const { session } = fakeSession();
  const opaque = drawing("test.opaque", {
    setup(graph, view) {
      graph.rasterPass("opaque", { color: [view.target] }, (pass, resources) => {
        pass.draw(3);
        resources.drawBucket("opaque|test.pbr|a");
        pass.draw(3);
        pass.draw(3);
        resources.drawBucket("opaque|test.unlit|b");
        pass.draw(3);
      });
    },
  });
  const graph = createRenderGraph(session, { features: [opaque, drawing("test.fill")] });
  graph.render([view(["test.opaque", "test.fill"])]);
  const [buckets, plain] = graph.snapshot().passes;
  expect(buckets).toMatchObject({
    draws: 4,
    drawBuckets: { "opaque|test.pbr|a": 2, "opaque|test.unlit|b": 1 },
  });
  expect(plain).not.toHaveProperty("drawBuckets");
});

test("Draw Buckets named one after another with no draw between share the next draw, as one multi-draw covers them", () => {
  const { session } = fakeSession();
  const opaque = drawing("test.opaque", {
    setup(graph, view) {
      graph.rasterPass("opaque", { color: [view.target] }, (pass, resources) => {
        resources.drawBucket("opaque|test.pbr|a");
        resources.drawBucket("opaque|test.pbr|b");
        pass.draw(3);
        resources.drawBucket("opaque|test.unlit|a");
        pass.draw(3);
      });
    },
  });
  const graph = createRenderGraph(session, { features: [opaque] });
  graph.render([view(["test.opaque"])]);
  expect(graph.snapshot().passes[0]).toMatchObject({
    draws: 2,
    drawBuckets: { "opaque|test.pbr|a": 1, "opaque|test.pbr|b": 1, "opaque|test.unlit|a": 1 },
  });
});

test("TextureDescriptor mipLevelCount passes through to transient and history textures and separates pool keys", () => {
  const { session, created } = fakeSession();
  let mips = 3;
  const feature: RenderFeature = {
    id: "test.hzb",
    setup(graph, view) {
      const a = graph.createTexture("a", {
        format: "r32float",
        size: [8, 8],
        mipLevelCount: 1,
      });
      const b = graph.createTexture("b", {
        format: "r32float",
        size: [8, 8],
        mipLevelCount: 4,
      });
      const { current } = graph.history("pyramid", {
        format: "r32float",
        size: [8, 8],
        mipLevelCount: mips,
      });
      graph.computePass(
        "build",
        {
          writes: [
            [a, "storage"],
            [b, "storage"],
            [current, "storage"],
          ],
        },
        () => {},
      );
      graph.rasterPass(
        "present",
        {
          color: [view.target],
          reads: [
            [a, "sampled"],
            [b, "sampled"],
            [current, "sampled"],
          ],
        },
        () => {},
      );
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  graph.render([view(["test.hzb"])]);
  expect(created.map((t) => [t.label, t.mipLevelCount])).toEqual([
    ["main/a", 1],
    ["main/b", 4],
    ["main/pyramid#0", 3],
    ["main/pyramid#1", 3],
  ]);

  // Changing history mipLevelCount destroys the old pair and creates a new one.
  mips = 4;
  graph.render([view(["test.hzb"])]);
  expect(created.slice(2, 4).every((t) => t.destroyed)).toBe(true);
  expect(created.slice(4).map((t) => [t.label, t.mipLevelCount])).toEqual([
    ["main/pyramid#0", 4],
    ["main/pyramid#1", 4],
  ]);
});

test("depthReadOnly allows sampling the depth attachment in the same raster pass without load or store ops", () => {
  const { session, log, renderPasses } = fakeSession();
  const feature: RenderFeature = {
    id: "test.soft",
    setup(graph, view) {
      const depth = graph.createTexture("depth", { format: "depth32float", clear: 0 });
      graph.rasterPass("opaque", { color: [view.target], depth }, () => {});
      graph.rasterPass(
        "particles",
        {
          color: [view.target],
          depth,
          depthReadOnly: true,
          reads: [[depth, "sampled"]],
        },
        () => {},
      );
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  graph.render([view(["test.soft"])]);
  expect(log.filter((l) => l.startsWith("render"))).toEqual([
    "render main/opaque [canvas load/store, main/depth clear/store]",
    "render main/particles [canvas load/store, main/depth -/-]",
  ]);
  expect(renderPasses[1]?.depthStencilAttachment).toMatchObject({ depthReadOnly: true });
  expect(renderPasses[1]?.depthStencilAttachment).not.toHaveProperty("depthLoadOp");
  expect(renderPasses[1]?.depthStencilAttachment).not.toHaveProperty("depthStoreOp");
  const particleDepthAccess = graph
    .snapshot()
    .passes[1]?.accesses.find((a) => a.resource === "main/depth" && a.usage === "attachment");
  expect(particleDepthAccess).toEqual({
    resource: "main/depth",
    usage: "attachment",
    access: "read",
  });
});

test("depthReadOnly still rejects combining depth attachment with a writable access in the same pass", () => {
  const { session } = fakeSession();
  const bad: RenderFeature = {
    id: "test.bad",
    setup(graph, view) {
      const depth = graph.createTexture("depth", { format: "depth32float" });
      graph.rasterPass(
        "bad",
        {
          color: [view.target],
          depth,
          depthReadOnly: true,
          writes: [[depth, "copy-dst"]],
        },
        () => {},
      );
    },
  };
  const graph = createRenderGraph(session, { features: [bad] });
  expect(() => graph.render([view(["test.bad"])])).toThrow(
    'Pass "main/bad" uses "main/depth" as attachment and copy-dst in one usage scope',
  );
});
