import type { Optional } from "@icicle-engine/types";

/** WGSL linked from shader source, such as a linked Shader Variant. */
export interface ShaderSource {
  readonly code: string;
  /** Maps an offset into `code` back to the source module, 1-based line and column. */
  locate(offset: number): {
    readonly module: string;
    readonly line: number;
    readonly column: number;
  };
}

/** WGSL written as it is, whose diagnostics name `module`, such as `icicle.grid`. */
export function rawShader(module: string, code: string): ShaderSource {
  return {
    code,
    locate(offset) {
      const before = code.slice(0, offset);
      return {
        module,
        line: before.split("\n").length,
        column: offset - before.lastIndexOf("\n"),
      };
    },
  };
}

/** A shader or pipeline error; the source position is there when the error points into the code. */
export interface ShaderDiagnostic {
  readonly message: string;
  readonly module?: string;
  readonly line?: number;
  readonly column?: number;
}

export type PipelineStatus = "pending" | "ready" | "failed";

/** One pipeline of the cache; its fields change in place as creation settles. */
export interface CachedPipeline<P> {
  readonly status: PipelineStatus;
  /** Set once ready, or once failed when the request had a fallback shader. */
  readonly pipeline: Optional<P>;
  readonly diagnostics: readonly ShaderDiagnostic[];
}

export type RenderPipelineState = Omit<GPURenderPipelineDescriptor, "vertex" | "fragment"> & {
  readonly vertex: Omit<GPUVertexState, "module">;
  readonly fragment?: Omit<GPUFragmentState, "module">;
};

export type ComputePipelineState = Omit<GPUComputePipelineDescriptor, "compute"> & {
  readonly compute?: Omit<GPUProgrammableStage, "module">;
};

export interface PipelineRequest<State> {
  /** Called once per key, so linking happens only on a cache miss. */
  shader(): ShaderSource;
  /** The pipeline descriptor; every stage uses the shader's single module. */
  readonly descriptor: State;
  /** Built with the same descriptor in place of a shader that fails, e.g. to draw an error color. */
  readonly fallback?: ShaderSource;
}

export type RenderPipelineRequest = PipelineRequest<RenderPipelineState>;
export type ComputePipelineRequest = PipelineRequest<ComputePipelineState>;

/**
 * Creates pipelines asynchronously, once per key; never blocks a frame. Keys whose shaders link to
 * the same code, with the same fallback and descriptor apart from labels, share one entry and one
 * pipeline.
 */
export interface PipelineCache {
  /** The pipeline for `key`, created from `request` on first use. */
  render(key: string, request: RenderPipelineRequest): CachedPipeline<GPURenderPipeline>;
  compute(key: string, request: ComputePipelineRequest): CachedPipeline<GPUComputePipeline>;
  /** Resolves once no pipeline is pending, including ones requested while waiting. */
  ready(): Promise<void>;
  /** Every pipeline requested so far by key, render pipelines first, each in request order. */
  entries(): [string, CachedPipeline<GPURenderPipeline | GPUComputePipeline>][];
}

class ShaderError extends Error {
  readonly diagnostics: readonly ShaderDiagnostic[];
  constructor(diagnostics: readonly ShaderDiagnostic[]) {
    super(diagnostics.map((d) => d.message).join("\n"));
    this.diagnostics = diagnostics;
  }
}

const diagnosticsOf = (error: unknown): readonly ShaderDiagnostic[] =>
  error instanceof ShaderError ? error.diagnostics : [{ message: String(error) }];

export function createPipelineCache(device: GPUDevice): PipelineCache {
  const modules = new Map<string, GPUShaderModule>();
  const ids = new WeakMap<object, number>();
  let nextId = 0;
  const pending = new Set<Promise<void>>();

  async function compile(shader: ShaderSource): Promise<GPUShaderModule> {
    let module = modules.get(shader.code);
    if (!module) {
      // An invalid module reports through its compilation info, not the uncaptured-error log. The
      // scope rejects only once the GPU connection is gone, which the compilation info reports too.
      device.pushErrorScope("validation");
      module = device.createShaderModule({ code: shader.code });
      device.popErrorScope().catch(() => undefined);
      modules.set(shader.code, module);
    }
    const { messages } = await module.getCompilationInfo();
    const errors = messages.filter((m) => m.type === "error");
    if (errors.length > 0) {
      throw new ShaderError(
        errors.map((m) => ({ message: m.message, ...(m.lineNum > 0 && shader.locate(m.offset)) })),
      );
    }
    return module;
  }

  /** The descriptor as text without labels; GPU objects such as layouts stand in by identity. */
  function fingerprint(descriptor: object): string {
    return JSON.stringify(descriptor, (name, value) => {
      if (name === "label") return undefined;
      if (typeof value !== "object" || value === null || Array.isArray(value)) return value;
      if (Object.getPrototypeOf(value) === Object.prototype) return value;
      if (!ids.has(value)) ids.set(value, nextId++);
      return `#${ids.get(value)}`;
    });
  }

  /** The pipelines of one kind by key, which `create` makes from a descriptor and a compiled shader. */
  function pipelinesOf<State extends object, P>(
    create: (descriptor: State, module: GPUShaderModule) => Promise<P>,
  ) {
    const entries = new Map<string, CachedPipeline<P>>();
    // Entries by what the pipeline is built from, so keys that differ only in name share one.
    const shared = new Map<string, CachedPipeline<P>>();
    const request = (
      key: string,
      { shader, descriptor, fallback }: PipelineRequest<State>,
    ): CachedPipeline<P> => {
      const existing = entries.get(key);
      if (existing) return existing;
      let linked: () => ShaderSource;
      let identity: Optional<string>;
      try {
        const source = shader();
        linked = () => source;
        identity = [source.code, fallback?.code ?? "", fingerprint(descriptor)].join("\0");
      } catch (error) {
        linked = () => {
          throw error;
        };
      }
      const twin = identity === undefined ? undefined : shared.get(identity);
      if (twin) {
        entries.set(key, twin);
        return twin;
      }
      const entry: { -readonly [K in keyof CachedPipeline<P>]: CachedPipeline<P>[K] } = {
        status: "pending",
        pipeline: undefined,
        diagnostics: [],
      };
      entries.set(key, entry);
      if (identity !== undefined) shared.set(identity, entry);
      const job = (async () => {
        try {
          entry.pipeline = await create(descriptor, await compile(linked()));
          entry.status = "ready";
        } catch (error) {
          entry.status = "failed";
          entry.diagnostics = diagnosticsOf(error);
          if (!fallback) return;
          try {
            entry.pipeline = await create(descriptor, await compile(fallback));
          } catch (fallbackError) {
            entry.diagnostics = [...entry.diagnostics, ...diagnosticsOf(fallbackError)];
          }
        }
      })();
      pending.add(job);
      void job.finally(() => pending.delete(job));
      return entry;
    };
    return { entries, request };
  }

  const renders = pipelinesOf(({ vertex, fragment, ...rest }: RenderPipelineState, module) =>
    device.createRenderPipelineAsync({
      ...rest,
      vertex: { ...vertex, module },
      ...(fragment && { fragment: { ...fragment, module } }),
    }),
  );
  const computes = pipelinesOf(({ compute, ...rest }: ComputePipelineState, module) =>
    device.createComputePipelineAsync({ ...rest, compute: { ...compute, module } }),
  );
  return {
    render: renders.request,
    compute: computes.request,
    async ready() {
      while (pending.size > 0) await Promise.all(pending);
    },
    entries: () => [...renders.entries, ...computes.entries],
  };
}
