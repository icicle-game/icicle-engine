/**
 * Fails a test file whose shaders Dawn accepts but naga rejects, so shaders keep compiling on
 * wgpu. A shader Dawn rejects, at creation or in a pipeline, is a test's deliberate error.
 */
import { execFile } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { promisify } from "node:util";
import { afterAll, inject } from "vitest";

const naga = inject("naga");
if (naga) {
  const device = GPUDevice.prototype;
  const { createShaderModule, createComputePipelineAsync, createRenderPipelineAsync } = device;
  const codes = new WeakMap<GPUShaderModule, string>();
  const created = new Map<string, Promise<GPUCompilationInfo>>();
  const rejected = new Set<string>();

  device.createShaderModule = function (descriptor) {
    const module = createShaderModule.call(this, descriptor);
    codes.set(module, descriptor.code);
    if (!created.has(descriptor.code)) created.set(descriptor.code, module.getCompilationInfo());
    return module;
  };
  const noting = <D extends GPUComputePipelineDescriptor | GPURenderPipelineDescriptor, P>(
    create: (this: GPUDevice, d: D) => Promise<P>,
  ) =>
    function (this: GPUDevice, descriptor: D): Promise<P> {
      return create.call(this, descriptor).catch((error: unknown) => {
        const stages = "compute" in descriptor ? [descriptor.compute] : [descriptor.vertex];
        if ("fragment" in descriptor && descriptor.fragment) stages.push(descriptor.fragment);
        for (const { module } of stages) rejected.add(codes.get(module) ?? "");
        throw error;
      });
    };
  device.createComputePipelineAsync = noting(createComputePipelineAsync);
  device.createRenderPipelineAsync = noting(createRenderPipelineAsync);

  afterAll(async () => {
    Object.assign(device, {
      createShaderModule,
      createComputePipelineAsync,
      createRenderPipelineAsync,
    });
    const dir = mkdtempSync(join(tmpdir(), "naga-"));
    const failures = await Promise.all(
      [...created].map(async ([code, info], i) => {
        // Overrides without a default get theirs from the pipeline; naga needs one to emit SPIR-V.
        const overrides = [...code.matchAll(/\boverride\s+(\w+)\s*:\s*\w+\s*;/g)];
        const args = overrides.length
          ? ["--override", overrides.map(([, name]) => `${name}=0`).join(",")]
          : [];
        const out = join(dir, `${i}.spv`);
        const run = promisify(execFile)(naga, [...args, "--stdin-file-path", "in.wgsl", out], {
          env: { ...process.env, NO_COLOR: "1" },
        });
        run.child.stdin?.end(code);
        const error = await run.then(
          () => "",
          (e: { stderr: string }) => e.stderr,
        );
        if (!error || rejected.has(code)) return "";
        const dawn = await info.catch(() => ({ messages: [] }));
        if (dawn.messages.some((m) => m.type === "error")) return "";
        return error;
      }),
    ).finally(() => rmSync(dir, { recursive: true, force: true }));
    const failed = failures.filter(Boolean);
    if (failed.length > 0) {
      throw new Error(`${failed.length} shaders Dawn accepts fail naga:\n\n${failed.join("\n\n")}`);
    }
  });
}
