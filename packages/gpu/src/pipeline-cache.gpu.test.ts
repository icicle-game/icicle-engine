import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { createGpuSession } from "./gpu-session.ts";
import type { RenderPipelineState, ShaderSource } from "./pipeline-cache.ts";

const unmapped = (): never => {
  throw new Error("this shader has no WESL source");
};

const triangle: ShaderSource = {
  code: /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
  return vec4f(f32(i & 1u), f32(i >> 1u), 0.0, 1.0);
}
@fragment fn fs() -> @location(0) vec4f { return vec4f(1.0); }
`,
  locate: unmapped,
};

const triangleState: RenderPipelineState = {
  layout: "auto",
  vertex: {},
  fragment: { targets: [{ format: "rgba8unorm" }] },
};

test("a render pipeline is pending until created, then ready, and a key is created only once", async () => {
  const session = await createGpuSession(navigator.gpu);
  let links = 0;
  const request = {
    shader: () => {
      links++;
      return triangle;
    },
    descriptor: triangleState,
  };

  const first = session.pipelines.render("triangle", request);
  const again = session.pipelines.render("triangle", request);

  expect(first.status).toBe("pending");
  expect(first.pipeline).toBeUndefined();
  await session.pipelines.ready();
  expect(again).toBe(first);
  expect(links).toBe(1);
  expect(first.status).toBe("ready");
  expect(first.pipeline).toBeInstanceOf(GPURenderPipeline);
  expect(first.diagnostics).toEqual([]);
  session.device.destroy();
});

test("keys whose shaders link to the same code with the same state share one GPURenderPipeline", async () => {
  const session = await createGpuSession(navigator.gpu);
  const layout = session.device.createPipelineLayout({ bindGroupLayouts: [] });
  const state = (format: GPUTextureFormat, on = layout): RenderPipelineState => ({
    layout: on,
    vertex: {},
    fragment: { targets: [{ format }] },
  });
  const linked = (): ShaderSource => ({ code: triangle.code, locate: unmapped });

  const a = session.pipelines.render("a", { shader: linked, descriptor: state("rgba8unorm") });
  const b = session.pipelines.render("b", { shader: linked, descriptor: state("rgba8unorm") });
  const format = session.pipelines.render("c", { shader: linked, descriptor: state("r8unorm") });
  const sameShape = session.device.createPipelineLayout({ bindGroupLayouts: [] });
  const layoutOf = session.pipelines.render("d", {
    shader: linked,
    descriptor: state("rgba8unorm", sameShape),
  });
  await session.pipelines.ready();

  expect([a, b, format, layoutOf].map((e) => e.status)).toEqual([
    "ready",
    "ready",
    "ready",
    "ready",
  ]);
  expect(b.pipeline).toBe(a.pipeline);
  expect(format.pipeline).not.toBe(a.pipeline);
  expect(layoutOf.pipeline).not.toBe(a.pipeline);
  expect(session.pipelines.entries().map(([key]) => key)).toEqual(["a", "b", "c", "d"]);
  session.device.destroy();
});

test("compute keys that link to the same code with the same state share one pipeline, and a broken one builds its fallback", async () => {
  const session = await createGpuSession(navigator.gpu);
  const layout = session.device.createPipelineLayout({ bindGroupLayouts: [] });
  const code = "@compute @workgroup_size(1) fn one() {} @compute @workgroup_size(2) fn two() {}";
  const compute = (key: string, shader: string, entryPoint: string, fallback?: string) =>
    session.pipelines.compute(key, {
      shader: () => source(shader),
      descriptor: { label: key, layout, compute: { entryPoint } },
      ...(fallback && { fallback: source(fallback) }),
    });

  const a = compute("a", code, "one");
  const b = compute("b", code, "one");
  const other = compute("c", code, "two");
  const broken = compute("d", "fn oops(", "one", code);
  await session.pipelines.ready();

  expect(b.pipeline).toBe(a.pipeline);
  expect(other.pipeline).not.toBe(a.pipeline);
  expect(broken.status).toBe("failed");
  expect(broken.pipeline).toBeInstanceOf(GPUComputePipeline);
  expect(session.pipelines.entries().map(([key]) => key)).toEqual(["a", "b", "c", "d"]);
  session.device.destroy();
});

/** WGSL that is its own source, as module `acme::broken`. */
function source(code: string): ShaderSource {
  return {
    code,
    locate(offset) {
      const before = code.slice(0, offset);
      return {
        module: "acme::broken",
        line: before.split("\n").length,
        column: offset - before.lastIndexOf("\n"),
      };
    },
  };
}

test("a shader that fails to compile fails its pipeline, maps errors to the source and builds the fallback", async () => {
  const session = await createGpuSession(navigator.gpu);
  const broken = source(triangle.code.replace("vec4f(1.0); }", "vec4f(1u); }"));

  const entry = session.pipelines.render("broken", {
    shader: () => broken,
    descriptor: triangleState,
    fallback: triangle,
  });
  await session.pipelines.ready();

  expect(entry.status).toBe("failed");
  expect(entry.pipeline).toBeInstanceOf(GPURenderPipeline);
  expect(entry.diagnostics).toEqual([
    expect.objectContaining({ module: "acme::broken", line: 5, message: expect.any(String) }),
  ]);
  session.device.destroy();
});

test("without a fallback a failed pipeline has none; a shader that cannot even be produced fails too", async () => {
  const session = await createGpuSession(navigator.gpu);

  const broken = session.pipelines.render("broken", {
    shader: () => source("fn oops("),
    descriptor: triangleState,
  });
  const unlinkable = session.pipelines.compute("unlinkable", {
    shader: () => {
      throw new Error("Module acme::missing is not registered");
    },
    descriptor: { layout: "auto" },
  });
  await session.pipelines.ready();

  expect([broken.status, broken.pipeline]).toEqual(["failed", undefined]);
  expect(unlinkable).toMatchObject({
    status: "failed",
    pipeline: undefined,
    diagnostics: [{ message: "Error: Module acme::missing is not registered" }],
  });
  expect(session.pipelines.entries()).toEqual([
    ["broken", broken],
    ["unlinkable", unlinkable],
  ]);
  session.device.destroy();
});

test("ready waits for pipelines requested while it waits", async () => {
  const session = await createGpuSession(navigator.gpu);
  const compute = (size: number): ShaderSource =>
    source(`@compute @workgroup_size(${size}) fn main() {}`);
  const first = session.pipelines.compute("first", {
    shader: () => compute(1),
    descriptor: { layout: "auto" },
  });
  let second: Optional<{ status: string }>;
  void Promise.resolve().then(() => {
    second = session.pipelines.compute("second", {
      shader: () => compute(2),
      descriptor: { layout: "auto" },
    });
  });

  await session.pipelines.ready();

  expect([first.status, second?.status]).toEqual(["ready", "ready"]);
  session.device.destroy();
});
