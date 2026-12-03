import { type Pointer, ptr, toArrayBuffer } from "bun:ffi";
import { cstr, readCString, type WebGpuSymbols } from "./ffi.ts";
import type {
  NativeCanvasContext,
  NativeGpu,
  NativeGpuCommandEncoder,
  NativeGpuDevice,
  NativeGpuTexture,
  NativeGpuTextureView,
  NativeVulkanHandles,
  NativeWindow,
} from "./index.ts";

const WGPU_WHOLE_SIZE = 0xffffffffffffffffn;
const WGPU_QUERY_SET_INDEX_UNDEFINED = 0xffffffff;

function hex(h: bigint): string {
  return `0x${h.toString(16)}`;
}

function parseHandle(s: string | undefined | null): bigint {
  if (!s) return 0n;
  return BigInt(s);
}

function normalizeExtent3D(size: GPUExtent3DStrict): [number, number, number] {
  if (Array.isArray(size)) {
    return [size[0] ?? 1, size[1] ?? 1, size[2] ?? 1];
  }
  const s = size as GPUExtent3DDict;
  return [s.width, s.height ?? 1, s.depthOrArrayLayers ?? 1];
}

function normalizeOrigin3D(origin?: GPUOrigin3D): [number, number, number] {
  if (!origin) return [0, 0, 0];
  if (Array.isArray(origin)) {
    return [origin[0] ?? 0, origin[1] ?? 0, origin[2] ?? 0];
  }
  const o = origin as GPUOrigin3DDict;
  return [o.x ?? 0, o.y ?? 0, o.z ?? 0];
}

function normalizeColor(color: GPUColor | Iterable<number>): [number, number, number, number] {
  if (Symbol.iterator in (color as object)) {
    const arr = Array.from(color as Iterable<number>);
    return [arr[0] ?? 0, arr[1] ?? 0, arr[2] ?? 0, arr[3] ?? 0];
  }
  const c = color as GPUColorDict;
  return [c.r, c.g, c.b, c.a];
}

function normalizeDynamicOffsets(
  dynamicOffsets?: Iterable<number> | Uint32Array,
  start?: number,
  length?: number,
): Uint32Array | null {
  if (!dynamicOffsets) return null;
  if (dynamicOffsets instanceof Uint32Array) {
    if (start !== undefined || length !== undefined) {
      const s = start ?? 0;
      const len = length ?? dynamicOffsets.length - s;
      return len > 0 ? dynamicOffsets.subarray(s, s + len) : null;
    }
    return dynamicOffsets.length > 0 ? dynamicOffsets : null;
  }
  const arr = Array.from(dynamicOffsets);
  return arr.length > 0 ? new Uint32Array(arr) : null;
}

function toByteSlice(data: BufferSource): Uint8Array {
  if (ArrayBuffer.isView(data)) {
    return new Uint8Array(data.buffer, data.byteOffset, data.byteLength);
  }
  return new Uint8Array(data);
}

// --- WebGPU Globals ---

const GPUBufferUsageValues = Object.freeze({
  MAP_READ: 0x0001,
  MAP_WRITE: 0x0002,
  COPY_SRC: 0x0004,
  COPY_DST: 0x0008,
  INDEX: 0x0010,
  VERTEX: 0x0020,
  UNIFORM: 0x0040,
  STORAGE: 0x0080,
  INDIRECT: 0x0100,
  QUERY_RESOLVE: 0x0200,
});

const GPUTextureUsageValues = Object.freeze({
  COPY_SRC: 0x01,
  COPY_DST: 0x02,
  TEXTURE_BINDING: 0x04,
  STORAGE_BINDING: 0x08,
  RENDER_ATTACHMENT: 0x10,
  TRANSIENT_ATTACHMENT: 0x20,
});

const GPUShaderStageValues = Object.freeze({
  VERTEX: 0x1,
  FRAGMENT: 0x2,
  COMPUTE: 0x4,
});

const GPUColorWriteValues = Object.freeze({
  RED: 0x1,
  GREEN: 0x2,
  BLUE: 0x4,
  ALPHA: 0x8,
  ALL: 0xf,
});

const GPUMapModeValues = Object.freeze({
  READ: 0x0001,
  WRITE: 0x0002,
});

class GPUErrorImpl {
  readonly message: string;
  constructor(message: string) {
    this.message = message;
  }
}

class GPUValidationErrorImpl extends GPUErrorImpl {}
class GPUOutOfMemoryErrorImpl extends GPUErrorImpl {}
class GPUInternalErrorImpl extends GPUErrorImpl {}

class GPUPipelineErrorImpl extends DOMException {
  readonly reason: GPUPipelineErrorReason;
  constructor(message: string, options: GPUPipelineErrorInit) {
    super(message, "GPUPipelineError");
    this.reason = options.reason;
  }
}

class GPUUncapturedErrorEventImpl extends Event {
  readonly error: GPUError;
  constructor(type: string, init: { error: GPUError }) {
    super(type, { cancelable: true });
    this.error = init.error;
  }
}

export const webGpuGlobals: Record<string, unknown> = {
  GPUBufferUsage: GPUBufferUsageValues,
  GPUTextureUsage: GPUTextureUsageValues,
  GPUShaderStage: GPUShaderStageValues,
  GPUColorWrite: GPUColorWriteValues,
  GPUMapMode: GPUMapModeValues,
  GPUError: GPUErrorImpl,
  GPUValidationError: GPUValidationErrorImpl,
  GPUOutOfMemoryError: GPUOutOfMemoryErrorImpl,
  GPUInternalError: GPUInternalErrorImpl,
  GPUPipelineError: GPUPipelineErrorImpl,
  GPUUncapturedErrorEvent: GPUUncapturedErrorEventImpl,
};

function makeGpuError(errorType: number, message: string): GPUError {
  // WGPUErrorType: 1=NoError, 2=Validation, 3=OutOfMemory, 4=Internal, 5=Unknown
  if (errorType === 3) return new GPUOutOfMemoryErrorImpl(message);
  if (errorType === 4) return new GPUInternalErrorImpl(message);
  return new GPUValidationErrorImpl(message);
}

// --- Finalization Registry ---

type ReleaseEntry = { release: () => void };
const finalizer = new FinalizationRegistry<ReleaseEntry>((entry) => {
  try {
    entry.release();
  } catch {
    // ignore cleanup errors on exit
  }
});

// --- Wrapper Classes ---

class GPUBufferImpl implements GPUBuffer {
  readonly __brand = "GPUBuffer";
  label: string;
  readonly size: number;
  readonly usage: number;
  mapState: GPUBufferMapState;
  _handle: bigint;
  private readonly _device: GPUDeviceImpl;
  private readonly _syms: WebGpuSymbols;
  private _mapMode = 0;
  private _mapOffset = 0;
  private _mapSize = 0;
  private _destroyed = false;

  constructor(
    syms: WebGpuSymbols,
    device: GPUDeviceImpl,
    handle: bigint,
    size: number,
    usage: number,
    mappedAtCreation: boolean,
    label: string,
  ) {
    this._syms = syms;
    this._device = device;
    this._handle = handle;
    this.size = size;
    this.usage = usage;
    this.label = label;
    if (mappedAtCreation) {
      this.mapState = "mapped";
      this._mapMode = GPUMapModeValues.WRITE;
      this._mapOffset = 0;
      this._mapSize = size;
    } else {
      this.mapState = "unmapped";
    }
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_buffer_release(handle) }, this);
    }
  }

  async mapAsync(mode: number, offset = 0, size?: number): Promise<undefined> {
    if (mode !== GPUMapModeValues.READ && mode !== GPUMapModeValues.WRITE) {
      throw new DOMException(
        `Invalid GPUMapMode (${mode}): must be READ or WRITE`,
        "OperationError",
      );
    }
    if (this._destroyed || this._device._destroyed) {
      throw new DOMException("Buffer or device was destroyed", "AbortError");
    }
    if (this.mapState !== "unmapped") {
      throw new DOMException("Buffer is already mapped or pending", "OperationError");
    }
    const actualSize = size ?? this.size - offset;
    this.mapState = "pending";
    const opHandle = this._syms.icicle_wgpu_buffer_map_async(
      this._handle,
      BigInt(mode),
      BigInt(offset),
      BigInt(actualSize),
    );
    try {
      const res = await this._device._waitAsyncOp(opHandle, () => {
        if (this.mapState === "pending") this.mapState = "unmapped";
      });
      if (!res.ok) {
        this.mapState = "unmapped";
        const name = res.aborted ? "AbortError" : "OperationError";
        throw new DOMException(res.message || "buffer.mapAsync failed", name);
      }
      this.mapState = "mapped";
      this._mapMode = mode;
      this._mapOffset = offset;
      this._mapSize = actualSize;
      return undefined;
    } catch (e) {
      if (this.mapState === "pending") this.mapState = "unmapped";
      throw e;
    }
  }

  getMappedRange(offset = 0, size?: number): ArrayBuffer {
    if (this.mapState !== "mapped") {
      throw new DOMException("Buffer is not mapped", "OperationError");
    }
    const actualSize = size ?? this._mapOffset + this._mapSize - offset;
    if (actualSize <= 0) {
      return new ArrayBuffer(0);
    }
    const isReadOnly = this._mapMode === GPUMapModeValues.READ ? 1 : 0;
    const rawPtr = this._syms.icicle_wgpu_buffer_get_mapped_range(
      this._handle,
      BigInt(offset),
      BigInt(actualSize),
      isReadOnly,
    );
    if (!rawPtr) {
      throw new DOMException("getMappedRange returned null pointer", "OperationError");
    }
    return toArrayBuffer(rawPtr as Pointer, 0, actualSize);
  }

  unmap(): undefined {
    if (this._handle !== 0n && this.mapState !== "unmapped") {
      this._syms.icicle_wgpu_buffer_unmap(this._handle);
    }
    this.mapState = "unmapped";
    this._mapMode = 0;
    this._mapOffset = 0;
    this._mapSize = 0;
    return undefined;
  }

  destroy(): undefined {
    this._destroyed = true;
    this.mapState = "unmapped";
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_buffer_destroy(this._handle);
    }
    return undefined;
  }
}

class GPUTextureViewImpl implements NativeGpuTextureView {
  readonly __brand = "GPUTextureView";
  label: string;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;
  private readonly _tex: GPUTextureImpl;

  constructor(syms: WebGpuSymbols, tex: GPUTextureImpl, handle: bigint, label: string) {
    this._syms = syms;
    this._tex = tex;
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_texture_view_release(handle) },
        this,
      );
    }
  }

  getNativeVulkanImageView(): string {
    if (this._handle === 0n || this._tex._destroyed) return "";
    const v = this._syms.icicle_wgpu_texture_view_get_vulkan_image_view(this._handle);
    return v === 0n ? "" : hex(v);
  }
}

class GPUTextureImpl implements NativeGpuTexture {
  readonly __brand = "GPUTexture";
  label: string;
  readonly width: number;
  readonly height: number;
  readonly depthOrArrayLayers: number;
  readonly mipLevelCount: number;
  readonly sampleCount: number;
  readonly dimension: GPUTextureDimension;
  readonly format: GPUTextureFormat;
  readonly usage: number;
  readonly textureBindingViewDimension?: GPUTextureViewDimension;
  _handle: bigint;
  _destroyed = false;
  private readonly _syms: WebGpuSymbols;
  private readonly _device: GPUDeviceImpl;

  constructor(
    syms: WebGpuSymbols,
    device: GPUDeviceImpl,
    handle: bigint,
    props: {
      width: number;
      height: number;
      depthOrArrayLayers: number;
      mipLevelCount: number;
      sampleCount: number;
      dimension: GPUTextureDimension;
      format: GPUTextureFormat;
      usage: number;
      label: string;
      owned: boolean;
    },
  ) {
    this._syms = syms;
    this._device = device;
    this._handle = handle;
    this.width = props.width;
    this.height = props.height;
    this.depthOrArrayLayers = props.depthOrArrayLayers;
    this.mipLevelCount = props.mipLevelCount;
    this.sampleCount = props.sampleCount;
    this.dimension = props.dimension;
    this.format = props.format;
    this.usage = props.usage;
    this.label = props.label;
    if (props.owned && handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_texture_release(handle) }, this);
    }
  }

  createView(descriptor?: GPUTextureViewDescriptor): NativeGpuTextureView {
    const json = descriptor ? JSON.stringify(descriptor) : "{}";
    const h = this._syms.icicle_wgpu_texture_create_view(this._handle, cstr(json));
    this._device._scheduleErrorDrain();
    return new GPUTextureViewImpl(this._syms, this, h, descriptor?.label ?? "");
  }

  destroy(): undefined {
    this._destroyed = true;
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_texture_destroy(this._handle);
    }
    return undefined;
  }

  getNativeVulkanImage(): string {
    if (this._handle === 0n || this._destroyed) return "";
    const v = this._syms.icicle_wgpu_texture_get_vulkan_image(this._handle);
    return v === 0n ? "" : hex(v);
  }
}

class GPUSamplerImpl implements GPUSampler {
  readonly __brand = "GPUSampler";
  label: string;
  _handle: bigint;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_sampler_release(handle) }, this);
    }
  }
}

class GPUBindGroupLayoutImpl implements GPUBindGroupLayout {
  readonly __brand = "GPUBindGroupLayout";
  label: string;
  _handle: bigint;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_bgl_release(handle) }, this);
    }
  }
}

class GPUPipelineLayoutImpl implements GPUPipelineLayout {
  readonly __brand = "GPUPipelineLayout";
  label: string;
  _handle: bigint;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_pipeline_layout_release(handle) },
        this,
      );
    }
  }
}

class GPUBindGroupImpl implements GPUBindGroup {
  readonly __brand = "GPUBindGroup";
  label: string;
  _handle: bigint;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_bg_release(handle) }, this);
    }
  }
}

function parseNagaCompilationMessages(errorMsg: string, code: string): GPUCompilationMessage[] {
  if (!errorMsg) return [];
  let lineNum = 0;
  let linePos = 0;
  let offset = 0;
  const m = /┌─ [^:\s]*:(\d+):(\d+)/.exec(errorMsg);
  if (m) {
    lineNum = Number(m[1]);
    linePos = Number(m[2]);
    let line = 1;
    let col = 1;
    let utf16 = 0;
    for (const ch of code) {
      if (line === lineNum && col === linePos) break;
      if (ch === "\n") {
        line++;
        col = 1;
      } else {
        col++;
      }
      utf16 += ch.length;
    }
    offset = utf16;
  }
  return [
    {
      __brand: "GPUCompilationMessage",
      message: errorMsg,
      type: "error",
      lineNum,
      linePos,
      offset,
      length: 0,
    } as unknown as GPUCompilationMessage,
  ];
}

class GPUShaderModuleImpl implements GPUShaderModule {
  readonly __brand = "GPUShaderModule";
  label: string;
  _handle: bigint;
  private readonly _code: string;
  private readonly _errorPromise: Promise<GPUError | null>;

  constructor(
    syms: WebGpuSymbols,
    handle: bigint,
    label: string,
    code: string,
    errorPromise: Promise<GPUError | null>,
  ) {
    this._handle = handle;
    this.label = label;
    this._code = code;
    this._errorPromise = errorPromise;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_shader_module_release(handle) },
        this,
      );
    }
  }

  async getCompilationInfo(): Promise<GPUCompilationInfo> {
    const err = await this._errorPromise;
    return {
      __brand: "GPUCompilationInfo",
      messages: err ? parseNagaCompilationMessages(err.message, this._code) : [],
    } as unknown as GPUCompilationInfo;
  }
}

class GPUComputePipelineImpl implements GPUComputePipeline {
  readonly __brand = "GPUComputePipeline";
  label: string;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._syms = syms;
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_compute_pipeline_release(handle) },
        this,
      );
    }
  }

  getBindGroupLayout(index: number): GPUBindGroupLayout {
    const h = this._syms.icicle_wgpu_compute_pipeline_get_bgl(this._handle, index >>> 0);
    return new GPUBindGroupLayoutImpl(this._syms, h, "");
  }
}

class GPURenderPipelineImpl implements GPURenderPipeline {
  readonly __brand = "GPURenderPipeline";
  label: string;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._syms = syms;
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_render_pipeline_release(handle) },
        this,
      );
    }
  }

  getBindGroupLayout(index: number): GPUBindGroupLayout {
    const h = this._syms.icicle_wgpu_render_pipeline_get_bgl(this._handle, index >>> 0);
    return new GPUBindGroupLayoutImpl(this._syms, h, "");
  }
}

class GPUQuerySetImpl implements GPUQuerySet {
  readonly __brand = "GPUQuerySet";
  label: string;
  readonly type: GPUQueryType;
  readonly count: number;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;

  constructor(
    syms: WebGpuSymbols,
    handle: bigint,
    type: GPUQueryType,
    count: number,
    label: string,
  ) {
    this._syms = syms;
    this._handle = handle;
    this.type = type;
    this.count = count;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_query_set_release(handle) }, this);
    }
  }

  destroy(): undefined {
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_query_set_destroy(this._handle);
    }
    return undefined;
  }
}

class GPUCommandBufferImpl implements GPUCommandBuffer {
  readonly __brand = "GPUCommandBuffer";
  label: string;
  _handle: bigint;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_command_buffer_release(handle) },
        this,
      );
    }
  }
}

class GPURenderBundleImpl implements GPURenderBundle {
  readonly __brand = "GPURenderBundle";
  label: string;
  _handle: bigint;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_rb_release(handle) }, this);
    }
  }
}

class GPURenderBundleEncoderImpl implements GPURenderBundleEncoder {
  readonly __brand = "GPURenderBundleEncoder";
  label: string;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._syms = syms;
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_rbe_release(handle) }, this);
    }
  }

  setPipeline(pipeline: GPURenderPipeline): undefined {
    this._syms.icicle_wgpu_rbe_set_pipeline(
      this._handle,
      (pipeline as GPURenderPipelineImpl)._handle,
    );
    return undefined;
  }

  setBindGroup(
    index: number,
    bindGroup: GPUBindGroup | null | undefined,
    dynamicOffsets?: Iterable<number> | Uint32Array,
    dynamicOffsetsStart?: number,
    dynamicOffsetsLength?: number,
  ): undefined {
    const bg = bindGroup ? (bindGroup as GPUBindGroupImpl)._handle : 0n;
    const dyn = normalizeDynamicOffsets(dynamicOffsets, dynamicOffsetsStart, dynamicOffsetsLength);
    this._syms.icicle_wgpu_rbe_set_bind_group(
      this._handle,
      index >>> 0,
      bg,
      dyn ? dyn.length : 0,
      dyn ? ptr(dyn) : null,
    );
    return undefined;
  }

  setVertexBuffer(
    slot: number,
    buffer: GPUBuffer | null | undefined,
    offset = 0,
    size?: number,
  ): undefined {
    const buf = buffer ? (buffer as GPUBufferImpl)._handle : 0n;
    this._syms.icicle_wgpu_rbe_set_vertex_buffer(
      this._handle,
      slot >>> 0,
      buf,
      BigInt(offset),
      size === undefined ? WGPU_WHOLE_SIZE : BigInt(size),
    );
    return undefined;
  }

  setIndexBuffer(
    buffer: GPUBuffer,
    indexFormat: GPUIndexFormat,
    offset = 0,
    size?: number,
  ): undefined {
    this._syms.icicle_wgpu_rbe_set_index_buffer(
      this._handle,
      (buffer as GPUBufferImpl)._handle,
      cstr(indexFormat),
      BigInt(offset),
      size === undefined ? WGPU_WHOLE_SIZE : BigInt(size),
    );
    return undefined;
  }

  draw(vertexCount: number, instanceCount = 1, firstVertex = 0, firstInstance = 0): undefined {
    this._syms.icicle_wgpu_rbe_draw(
      this._handle,
      vertexCount >>> 0,
      instanceCount >>> 0,
      firstVertex >>> 0,
      firstInstance >>> 0,
    );
    return undefined;
  }

  drawIndexed(
    indexCount: number,
    instanceCount = 1,
    firstIndex = 0,
    baseVertex = 0,
    firstInstance = 0,
  ): undefined {
    this._syms.icicle_wgpu_rbe_draw_indexed(
      this._handle,
      indexCount >>> 0,
      instanceCount >>> 0,
      firstIndex >>> 0,
      baseVertex | 0,
      firstInstance >>> 0,
    );
    return undefined;
  }

  drawIndirect(_indirectBuffer: GPUBuffer, _indirectOffset: number): undefined {
    return undefined;
  }

  drawIndexedIndirect(_indirectBuffer: GPUBuffer, _indirectOffset: number): undefined {
    return undefined;
  }

  setImmediates(
    _rangeOffset: number,
    _data: AllowSharedBufferSource,
    _dataOffsetElements?: number,
    _sizeElements?: number,
  ): undefined {
    return undefined;
  }

  pushDebugGroup(_groupLabel: string): undefined {
    return undefined;
  }

  popDebugGroup(): undefined {
    return undefined;
  }

  insertDebugMarker(_markerLabel: string): undefined {
    return undefined;
  }

  finish(descriptor?: GPURenderBundleDescriptor): GPURenderBundle {
    const label = descriptor?.label ?? "";
    const h = this._syms.icicle_wgpu_rbe_finish(this._handle, cstr(label));
    return new GPURenderBundleImpl(this._syms, h, label);
  }
}

class GPUComputePassEncoderImpl implements GPUComputePassEncoder {
  readonly __brand = "GPUComputePassEncoder";
  label: string;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._syms = syms;
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_compute_pass_release(handle) },
        this,
      );
    }
  }

  setPipeline(pipeline: GPUComputePipeline): undefined {
    this._syms.icicle_wgpu_compute_pass_set_pipeline(
      this._handle,
      (pipeline as GPUComputePipelineImpl)._handle,
    );
    return undefined;
  }

  setBindGroup(
    index: number,
    bindGroup: GPUBindGroup | null | undefined,
    dynamicOffsets?: Iterable<number> | Uint32Array,
    dynamicOffsetsStart?: number,
    dynamicOffsetsLength?: number,
  ): undefined {
    const bg = bindGroup ? (bindGroup as GPUBindGroupImpl)._handle : 0n;
    const dyn = normalizeDynamicOffsets(dynamicOffsets, dynamicOffsetsStart, dynamicOffsetsLength);
    this._syms.icicle_wgpu_compute_pass_set_bind_group(
      this._handle,
      index >>> 0,
      bg,
      dyn ? dyn.length : 0,
      dyn ? ptr(dyn) : null,
    );
    return undefined;
  }

  dispatchWorkgroups(x: number, y = 1, z = 1): undefined {
    this._syms.icicle_wgpu_compute_pass_dispatch(this._handle, x >>> 0, y >>> 0, z >>> 0);
    return undefined;
  }

  dispatchWorkgroupsIndirect(indirectBuffer: GPUBuffer, indirectOffset: number): undefined {
    this._syms.icicle_wgpu_compute_pass_dispatch_indirect(
      this._handle,
      (indirectBuffer as GPUBufferImpl)._handle,
      BigInt(indirectOffset),
    );
    return undefined;
  }

  setImmediates(
    _rangeOffset: number,
    _data: AllowSharedBufferSource,
    _dataOffsetElements?: number,
    _sizeElements?: number,
  ): undefined {
    return undefined;
  }

  pushDebugGroup(_groupLabel: string): undefined {
    return undefined;
  }

  popDebugGroup(): undefined {
    return undefined;
  }

  insertDebugMarker(_markerLabel: string): undefined {
    return undefined;
  }

  end(): undefined {
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_compute_pass_end(this._handle);
      finalizer.unregister(this);
      this._syms.icicle_wgpu_compute_pass_release(this._handle);
      this._handle = 0n;
    }
    return undefined;
  }
}

class GPURenderPassEncoderImpl implements GPURenderPassEncoder {
  readonly __brand = "GPURenderPassEncoder";
  label: string;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;

  constructor(syms: WebGpuSymbols, handle: bigint, label: string) {
    this._syms = syms;
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(
        this,
        { release: () => syms.icicle_wgpu_render_pass_release(handle) },
        this,
      );
    }
  }

  setPipeline(pipeline: GPURenderPipeline): undefined {
    this._syms.icicle_wgpu_render_pass_set_pipeline(
      this._handle,
      (pipeline as GPURenderPipelineImpl)._handle,
    );
    return undefined;
  }

  setBindGroup(
    index: number,
    bindGroup: GPUBindGroup | null | undefined,
    dynamicOffsets?: Iterable<number> | Uint32Array,
    dynamicOffsetsStart?: number,
    dynamicOffsetsLength?: number,
  ): undefined {
    const bg = bindGroup ? (bindGroup as GPUBindGroupImpl)._handle : 0n;
    const dyn = normalizeDynamicOffsets(dynamicOffsets, dynamicOffsetsStart, dynamicOffsetsLength);
    this._syms.icicle_wgpu_render_pass_set_bind_group(
      this._handle,
      index >>> 0,
      bg,
      dyn ? dyn.length : 0,
      dyn ? ptr(dyn) : null,
    );
    return undefined;
  }

  setVertexBuffer(
    slot: number,
    buffer: GPUBuffer | null | undefined,
    offset = 0,
    size?: number,
  ): undefined {
    const buf = buffer ? (buffer as GPUBufferImpl)._handle : 0n;
    this._syms.icicle_wgpu_render_pass_set_vertex_buffer(
      this._handle,
      slot >>> 0,
      buf,
      BigInt(offset),
      size === undefined ? WGPU_WHOLE_SIZE : BigInt(size),
    );
    return undefined;
  }

  setIndexBuffer(
    buffer: GPUBuffer,
    indexFormat: GPUIndexFormat,
    offset = 0,
    size?: number,
  ): undefined {
    this._syms.icicle_wgpu_render_pass_set_index_buffer(
      this._handle,
      (buffer as GPUBufferImpl)._handle,
      cstr(indexFormat),
      BigInt(offset),
      size === undefined ? WGPU_WHOLE_SIZE : BigInt(size),
    );
    return undefined;
  }

  setViewport(
    x: number,
    y: number,
    width: number,
    height: number,
    minDepth: number,
    maxDepth: number,
  ): undefined {
    this._syms.icicle_wgpu_render_pass_set_viewport(
      this._handle,
      x,
      y,
      width,
      height,
      minDepth,
      maxDepth,
    );
    return undefined;
  }

  setScissorRect(x: number, y: number, width: number, height: number): undefined {
    this._syms.icicle_wgpu_render_pass_set_scissor_rect(
      this._handle,
      x >>> 0,
      y >>> 0,
      width >>> 0,
      height >>> 0,
    );
    return undefined;
  }

  setBlendConstant(color: GPUColor | Iterable<number>): undefined {
    const [r, g, b, a] = normalizeColor(color);
    this._syms.icicle_wgpu_render_pass_set_blend_constant(this._handle, r, g, b, a);
    return undefined;
  }

  setStencilReference(reference: number): undefined {
    this._syms.icicle_wgpu_render_pass_set_stencil_reference(this._handle, reference >>> 0);
    return undefined;
  }

  draw(vertexCount: number, instanceCount = 1, firstVertex = 0, firstInstance = 0): undefined {
    this._syms.icicle_wgpu_render_pass_draw(
      this._handle,
      vertexCount >>> 0,
      instanceCount >>> 0,
      firstVertex >>> 0,
      firstInstance >>> 0,
    );
    return undefined;
  }

  drawIndexed(
    indexCount: number,
    instanceCount = 1,
    firstIndex = 0,
    baseVertex = 0,
    firstInstance = 0,
  ): undefined {
    this._syms.icicle_wgpu_render_pass_draw_indexed(
      this._handle,
      indexCount >>> 0,
      instanceCount >>> 0,
      firstIndex >>> 0,
      baseVertex | 0,
      firstInstance >>> 0,
    );
    return undefined;
  }

  drawIndirect(indirectBuffer: GPUBuffer, indirectOffset: number): undefined {
    this._syms.icicle_wgpu_render_pass_draw_indirect(
      this._handle,
      (indirectBuffer as GPUBufferImpl)._handle,
      BigInt(indirectOffset),
    );
    return undefined;
  }

  drawIndexedIndirect(indirectBuffer: GPUBuffer, indirectOffset: number): undefined {
    this._syms.icicle_wgpu_render_pass_draw_indexed_indirect(
      this._handle,
      (indirectBuffer as GPUBufferImpl)._handle,
      BigInt(indirectOffset),
    );
    return undefined;
  }

  multiDrawIndirect(
    indirectBuffer: GPUBuffer,
    indirectOffset: number,
    maxDrawCount: number,
    drawCountBuffer?: GPUBuffer,
    drawCountBufferOffset = 0,
  ): undefined {
    this._syms.icicle_wgpu_render_pass_multi_draw_indirect(
      this._handle,
      (indirectBuffer as GPUBufferImpl)._handle,
      BigInt(indirectOffset),
      maxDrawCount >>> 0,
      drawCountBuffer ? (drawCountBuffer as GPUBufferImpl)._handle : 0n,
      BigInt(drawCountBufferOffset),
    );
    return undefined;
  }

  multiDrawIndexedIndirect(
    indirectBuffer: GPUBuffer,
    indirectOffset: number,
    maxDrawCount: number,
    drawCountBuffer?: GPUBuffer,
    drawCountBufferOffset = 0,
  ): undefined {
    this._syms.icicle_wgpu_render_pass_multi_draw_indexed_indirect(
      this._handle,
      (indirectBuffer as GPUBufferImpl)._handle,
      BigInt(indirectOffset),
      maxDrawCount >>> 0,
      drawCountBuffer ? (drawCountBuffer as GPUBufferImpl)._handle : 0n,
      BigInt(drawCountBufferOffset),
    );
    return undefined;
  }

  executeBundles(bundles: Iterable<GPURenderBundle>): undefined {
    const arr = Array.from(bundles);
    if (arr.length === 0) return undefined;
    const handles = new BigUint64Array(arr.length);
    for (let i = 0; i < arr.length; i++) {
      handles[i] = (arr[i] as GPURenderBundleImpl)._handle;
    }
    this._syms.icicle_wgpu_render_pass_execute_bundles(this._handle, arr.length, ptr(handles));
    return undefined;
  }

  beginOcclusionQuery(queryIndex: number): undefined {
    this._syms.icicle_wgpu_render_pass_begin_occlusion_query(this._handle, queryIndex >>> 0);
    return undefined;
  }

  endOcclusionQuery(): undefined {
    this._syms.icicle_wgpu_render_pass_end_occlusion_query(this._handle);
    return undefined;
  }

  setImmediates(
    _rangeOffset: number,
    _data: AllowSharedBufferSource,
    _dataOffsetElements?: number,
    _sizeElements?: number,
  ): undefined {
    return undefined;
  }

  pushDebugGroup(_groupLabel: string): undefined {
    return undefined;
  }

  popDebugGroup(): undefined {
    return undefined;
  }

  insertDebugMarker(_markerLabel: string): undefined {
    return undefined;
  }

  end(): undefined {
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_render_pass_end(this._handle);
      finalizer.unregister(this);
      this._syms.icicle_wgpu_render_pass_release(this._handle);
      this._handle = 0n;
    }
    return undefined;
  }
}

function resolveViewHandle(v: GPUTextureView | GPUTexture | undefined | null): bigint {
  if (!v) return 0n;
  if (v instanceof GPUTextureImpl) {
    return (v.createView() as GPUTextureViewImpl)._handle;
  }
  return (v as GPUTextureViewImpl)._handle;
}

class GPUCommandEncoderImpl implements NativeGpuCommandEncoder {
  readonly __brand = "GPUCommandEncoder";
  label: string;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;
  private readonly _device: GPUDeviceImpl;

  constructor(syms: WebGpuSymbols, device: GPUDeviceImpl, handle: bigint, label: string) {
    this._syms = syms;
    this._device = device;
    this._handle = handle;
    this.label = label;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_encoder_release(handle) }, this);
    }
  }

  beginRenderPass(descriptor: GPURenderPassDescriptor): GPURenderPassEncoder {
    const colorAttachments = Array.from(descriptor.colorAttachments).map((c) => {
      if (!c) return null;
      return {
        view: hex(resolveViewHandle(c.view)),
        resolveTarget: c.resolveTarget ? hex(resolveViewHandle(c.resolveTarget)) : undefined,
        depthSlice: c.depthSlice,
        loadOp: c.loadOp,
        storeOp: c.storeOp,
        clearValue: c.clearValue !== undefined ? normalizeColor(c.clearValue) : undefined,
      };
    });
    const d = descriptor.depthStencilAttachment;
    const depthStencilAttachment = d
      ? {
          view: hex(resolveViewHandle(d.view)),
          depthLoadOp: d.depthLoadOp,
          depthStoreOp: d.depthStoreOp,
          depthClearValue: d.depthClearValue,
          depthReadOnly: d.depthReadOnly,
          stencilLoadOp: d.stencilLoadOp,
          stencilStoreOp: d.stencilStoreOp,
          stencilClearValue: d.stencilClearValue,
          stencilReadOnly: d.stencilReadOnly,
        }
      : undefined;
    const ts = descriptor.timestampWrites;
    const timestampWrites = ts
      ? {
          querySet: hex((ts.querySet as GPUQuerySetImpl)._handle),
          beginningOfPassWriteIndex: ts.beginningOfPassWriteIndex,
          endOfPassWriteIndex: ts.endOfPassWriteIndex,
        }
      : undefined;
    const payload = {
      label: descriptor.label ?? "",
      colorAttachments,
      depthStencilAttachment,
      occlusionQuerySet: descriptor.occlusionQuerySet
        ? hex((descriptor.occlusionQuerySet as GPUQuerySetImpl)._handle)
        : undefined,
      timestampWrites,
    };
    const h = this._syms.icicle_wgpu_encoder_begin_render_pass(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    return new GPURenderPassEncoderImpl(this._syms, h, descriptor.label ?? "");
  }

  beginComputePass(descriptor?: GPUComputePassDescriptor): GPUComputePassEncoder {
    const ts = descriptor?.timestampWrites;
    const qsHandle = ts ? (ts.querySet as GPUQuerySetImpl)._handle : 0n;
    const beginIdx = ts?.beginningOfPassWriteIndex ?? WGPU_QUERY_SET_INDEX_UNDEFINED;
    const endIdx = ts?.endOfPassWriteIndex ?? WGPU_QUERY_SET_INDEX_UNDEFINED;
    const h = this._syms.icicle_wgpu_encoder_begin_compute_pass(
      this._handle,
      cstr(descriptor?.label ?? ""),
      qsHandle,
      beginIdx >>> 0,
      endIdx >>> 0,
    );
    return new GPUComputePassEncoderImpl(this._syms, h, descriptor?.label ?? "");
  }

  copyBufferToBuffer(
    source: GPUBuffer,
    sourceOffsetOrDestination: number | GPUBuffer,
    destinationOrSize?: GPUBuffer | number,
    destinationOffset?: number,
    size?: number,
  ): undefined {
    let src: GPUBufferImpl;
    let srcOff: number;
    let dst: GPUBufferImpl;
    let dstOff: number;
    let copySize: number;
    if (typeof sourceOffsetOrDestination === "number") {
      src = source as GPUBufferImpl;
      srcOff = sourceOffsetOrDestination;
      dst = destinationOrSize as GPUBufferImpl;
      dstOff = destinationOffset ?? 0;
      copySize = size ?? src.size - srcOff;
    } else {
      src = source as GPUBufferImpl;
      srcOff = 0;
      dst = sourceOffsetOrDestination as GPUBufferImpl;
      dstOff = 0;
      copySize =
        typeof destinationOrSize === "number" ? destinationOrSize : Math.min(src.size, dst.size);
    }
    this._syms.icicle_wgpu_encoder_copy_buffer_to_buffer(
      this._handle,
      src._handle,
      BigInt(srcOff),
      dst._handle,
      BigInt(dstOff),
      BigInt(copySize),
    );
    return undefined;
  }

  copyBufferToTexture(
    source: GPUTexelCopyBufferInfo,
    destination: GPUTexelCopyTextureInfo,
    copySize: GPUExtent3DStrict,
  ): undefined {
    const [ox, oy, oz] = normalizeOrigin3D(destination.origin);
    const [w, h, d] = normalizeExtent3D(copySize);
    this._syms.icicle_wgpu_encoder_copy_buffer_to_texture(
      this._handle,
      (source.buffer as GPUBufferImpl)._handle,
      BigInt(source.offset ?? 0),
      (source.bytesPerRow ?? 0) >>> 0,
      (source.rowsPerImage ?? 0) >>> 0,
      (destination.texture as GPUTextureImpl)._handle,
      (destination.mipLevel ?? 0) >>> 0,
      ox >>> 0,
      oy >>> 0,
      oz >>> 0,
      cstr(destination.aspect ?? "all"),
      w >>> 0,
      h >>> 0,
      d >>> 0,
    );
    return undefined;
  }

  copyTextureToBuffer(
    source: GPUTexelCopyTextureInfo,
    destination: GPUTexelCopyBufferInfo,
    copySize: GPUExtent3DStrict,
  ): undefined {
    const [ox, oy, oz] = normalizeOrigin3D(source.origin);
    const [w, h, d] = normalizeExtent3D(copySize);
    this._syms.icicle_wgpu_encoder_copy_texture_to_buffer(
      this._handle,
      (source.texture as GPUTextureImpl)._handle,
      (source.mipLevel ?? 0) >>> 0,
      ox >>> 0,
      oy >>> 0,
      oz >>> 0,
      cstr(source.aspect ?? "all"),
      (destination.buffer as GPUBufferImpl)._handle,
      BigInt(destination.offset ?? 0),
      (destination.bytesPerRow ?? 0) >>> 0,
      (destination.rowsPerImage ?? 0) >>> 0,
      w >>> 0,
      h >>> 0,
      d >>> 0,
    );
    return undefined;
  }

  copyTextureToTexture(
    source: GPUTexelCopyTextureInfo,
    destination: GPUTexelCopyTextureInfo,
    copySize: GPUExtent3DStrict,
  ): undefined {
    const [sx, sy, sz] = normalizeOrigin3D(source.origin);
    const [dx, dy, dz] = normalizeOrigin3D(destination.origin);
    const [w, h, d] = normalizeExtent3D(copySize);
    this._syms.icicle_wgpu_encoder_copy_texture_to_texture(
      this._handle,
      (source.texture as GPUTextureImpl)._handle,
      (source.mipLevel ?? 0) >>> 0,
      sx >>> 0,
      sy >>> 0,
      sz >>> 0,
      cstr(source.aspect ?? "all"),
      (destination.texture as GPUTextureImpl)._handle,
      (destination.mipLevel ?? 0) >>> 0,
      dx >>> 0,
      dy >>> 0,
      dz >>> 0,
      cstr(destination.aspect ?? "all"),
      w >>> 0,
      h >>> 0,
      d >>> 0,
    );
    return undefined;
  }

  clearBuffer(buffer: GPUBuffer, offset = 0, size?: number): undefined {
    const buf = buffer as GPUBufferImpl;
    const clearSize = size === undefined ? WGPU_WHOLE_SIZE : BigInt(size);
    this._syms.icicle_wgpu_encoder_clear_buffer(
      this._handle,
      buf._handle,
      BigInt(offset),
      clearSize,
    );
    return undefined;
  }

  resolveQuerySet(
    querySet: GPUQuerySet,
    firstQuery: number,
    queryCount: number,
    destination: GPUBuffer,
    destinationOffset: number,
  ): undefined {
    this._syms.icicle_wgpu_encoder_resolve_query_set(
      this._handle,
      (querySet as GPUQuerySetImpl)._handle,
      firstQuery >>> 0,
      queryCount >>> 0,
      (destination as GPUBufferImpl)._handle,
      BigInt(destinationOffset),
    );
    return undefined;
  }

  transitionTextures(
    readTextures: readonly GPUTexture[],
    writeTextures: readonly GPUTexture[],
  ): undefined {
    const readArr =
      readTextures.length > 0
        ? new BigUint64Array(readTextures.map((t) => (t as GPUTextureImpl)._handle))
        : null;
    const writeArr =
      writeTextures.length > 0
        ? new BigUint64Array(writeTextures.map((t) => (t as GPUTextureImpl)._handle))
        : null;
    this._syms.icicle_wgpu_encoder_transition_textures(
      this._handle,
      readArr ? readArr.length : 0,
      readArr ? ptr(readArr) : null,
      writeArr ? writeArr.length : 0,
      writeArr ? ptr(writeArr) : null,
    );
    return undefined;
  }

  pushDebugGroup(groupLabel: string): undefined {
    this._syms.icicle_wgpu_encoder_push_debug_group(this._handle, cstr(groupLabel));
    return undefined;
  }

  popDebugGroup(): undefined {
    this._syms.icicle_wgpu_encoder_pop_debug_group(this._handle);
    return undefined;
  }

  insertDebugMarker(markerLabel: string): undefined {
    this._syms.icicle_wgpu_encoder_insert_debug_marker(this._handle, cstr(markerLabel));
    return undefined;
  }

  finish(descriptor?: GPUCommandBufferDescriptor): GPUCommandBuffer {
    const label = descriptor?.label ?? "";
    const cbHandle = this._syms.icicle_wgpu_encoder_finish(this._handle, cstr(label));
    if (this._handle !== 0n) {
      finalizer.unregister(this);
      this._syms.icicle_wgpu_encoder_release(this._handle);
      this._handle = 0n;
    }
    this._device._scheduleErrorDrain();
    return new GPUCommandBufferImpl(this._syms, cbHandle, label);
  }
}

class GPUQueueImpl implements GPUQueue {
  readonly __brand = "GPUQueue";
  label = "";
  readonly timestampPeriod: number;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;
  private readonly _device: GPUDeviceImpl;

  constructor(syms: WebGpuSymbols, device: GPUDeviceImpl, handle: bigint, timestampPeriod: number) {
    this._syms = syms;
    this._device = device;
    this._handle = handle;
    this.timestampPeriod = timestampPeriod;
    if (handle !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_queue_release(handle) }, this);
    }
  }

  submit(commandBuffers: Iterable<GPUCommandBuffer>): undefined {
    const arr = Array.from(commandBuffers);
    const handles =
      arr.length > 0
        ? new BigUint64Array(arr.map((cb) => (cb as GPUCommandBufferImpl)._handle))
        : null;
    this._syms.icicle_wgpu_queue_submit(this._handle, arr.length, handles ? ptr(handles) : null);
    this._device._scheduleErrorDrain();
    return undefined;
  }

  async onSubmittedWorkDone(): Promise<undefined> {
    if (this._device._destroyed) return undefined;
    const op = this._syms.icicle_wgpu_queue_on_submitted_work_done(this._handle);
    await this._device._waitAsyncOp(op, undefined, true);
    this._device._drainErrors();
    return undefined;
  }

  writeBuffer(
    buffer: GPUBuffer,
    bufferOffset: number,
    data: AllowSharedBufferSource,
    dataOffset?: number,
    size?: number,
  ): undefined {
    let view: Uint8Array;
    if (ArrayBuffer.isView(data)) {
      const elemSize =
        "BYTES_PER_ELEMENT" in data && typeof data.BYTES_PER_ELEMENT === "number"
          ? data.BYTES_PER_ELEMENT
          : 1;
      const offBytes = (dataOffset ?? 0) * elemSize;
      const byteLen = size !== undefined ? size * elemSize : data.byteLength - offBytes;
      view = new Uint8Array(data.buffer, data.byteOffset + offBytes, byteLen);
    } else {
      const offBytes = dataOffset ?? 0;
      const byteLen = size !== undefined ? size : data.byteLength - offBytes;
      view = new Uint8Array(data, offBytes, byteLen);
    }
    if (view.byteLength === 0) return undefined;
    this._syms.icicle_wgpu_queue_write_buffer(
      this._handle,
      (buffer as GPUBufferImpl)._handle,
      BigInt(bufferOffset),
      ptr(view),
      BigInt(view.byteLength),
    );
    this._device._scheduleErrorDrain();
    return undefined;
  }

  writeTexture(
    destination: GPUTexelCopyTextureInfo,
    data: AllowSharedBufferSource,
    dataLayout: GPUTexelCopyBufferLayout,
    size: GPUExtent3DStrict,
  ): undefined {
    const bytes = toByteSlice(data as BufferSource);
    const [ox, oy, oz] = normalizeOrigin3D(destination.origin);
    const [w, h, d] = normalizeExtent3D(size);
    this._syms.icicle_wgpu_queue_write_texture(
      this._handle,
      (destination.texture as GPUTextureImpl)._handle,
      (destination.mipLevel ?? 0) >>> 0,
      ox >>> 0,
      oy >>> 0,
      oz >>> 0,
      cstr(destination.aspect ?? "all"),
      bytes.byteLength > 0 ? ptr(bytes) : null,
      BigInt(bytes.byteLength),
      BigInt(dataLayout.offset ?? 0),
      (dataLayout.bytesPerRow ?? 0) >>> 0,
      (dataLayout.rowsPerImage ?? 0) >>> 0,
      w >>> 0,
      h >>> 0,
      d >>> 0,
    );
    this._device._scheduleErrorDrain();
    return undefined;
  }

  copyExternalImageToTexture(): undefined {
    throw new Error("copyExternalImageToTexture is not supported in native WebGPU");
  }
}

interface AsyncPollResult {
  done: boolean;
  ok: boolean;
  status: number;
  errorType: number;
  message: string;
  aborted?: boolean;
}

class GPUDeviceImpl extends EventTarget implements NativeGpuDevice {
  readonly __brand = "GPUDevice";
  label: string;
  readonly features: GPUSupportedFeatures;
  readonly limits: GPUSupportedLimits;
  readonly adapterInfo: GPUAdapterInfo;
  readonly queue: GPUQueueImpl;
  readonly lost: Promise<GPUDeviceLostInfo>;
  private _onuncapturederror: ((this: GPUDevice, ev: GPUUncapturedErrorEvent) => unknown) | null =
    null;

  _handle: bigint;
  _stateHandle: bigint;
  _destroyed = false;
  private readonly _syms: WebGpuSymbols;
  private _resolveLost!: (info: GPUDeviceLostInfo) => void;
  private _lostResolved = false;
  private _drainScheduled = false;
  private readonly _pendingAborts = new Set<() => void>();

  constructor(
    syms: WebGpuSymbols,
    info: {
      handle: bigint;
      stateHandle: bigint;
      queueHandle: bigint;
      timestampPeriod: number;
      features: string[];
      limits: Record<string, number>;
      adapterInfo: GPUAdapterInfo;
      label: string;
    },
  ) {
    super();
    this._syms = syms;
    this._handle = info.handle;
    this._stateHandle = info.stateHandle;
    this.label = info.label;
    this.features = new Set(info.features) as GPUSupportedFeatures;
    this.limits = Object.freeze({ ...info.limits }) as unknown as GPUSupportedLimits;
    this.adapterInfo = Object.freeze({ ...info.adapterInfo });
    this.queue = new GPUQueueImpl(syms, this, info.queueHandle, info.timestampPeriod);
    this.lost = new Promise<GPUDeviceLostInfo>((resolve) => {
      this._resolveLost = resolve;
    });
    const h = info.handle;
    const s = info.stateHandle;
    finalizer.register(this, { release: () => syms.icicle_wgpu_device_release(h, s) }, this);
  }

  get onuncapturederror() {
    return this._onuncapturederror;
  }

  set onuncapturederror(fn: ((this: GPUDevice, ev: GPUUncapturedErrorEvent) => unknown) | null) {
    this._onuncapturederror = fn;
  }

  _scheduleErrorDrain(): void {
    if (this._drainScheduled || this._destroyed) return;
    this._drainScheduled = true;
    queueMicrotask(() => {
      this._drainScheduled = false;
      this._drainErrors();
    });
  }

  _drainErrors(): void {
    if (this._stateHandle === 0n) return;
    const raw = readCString(this._syms.icicle_wgpu_device_drain_errors(this._stateHandle));
    if (raw && raw !== "[]") {
      const items = JSON.parse(raw) as Array<{ type: number; message: string }>;
      for (const item of items) {
        const err = makeGpuError(item.type, item.message);
        const ev = new GPUUncapturedErrorEventImpl("uncapturederror", { error: err });
        this.dispatchEvent(ev);
        if (this._onuncapturederror) {
          this._onuncapturederror.call(this, ev as unknown as GPUUncapturedErrorEvent);
        }
      }
    }
    if (!this._lostResolved) {
      const lostRaw = readCString(this._syms.icicle_wgpu_device_poll_lost(this._stateHandle));
      if (lostRaw) {
        const lostObj = JSON.parse(lostRaw) as {
          lost: boolean;
          reason?: string;
          message?: string;
        };
        if (lostObj.lost) {
          this._lostResolved = true;
          this._resolveLost({
            __brand: "GPUDeviceLostInfo",
            reason: (lostObj.reason as GPUDeviceLostReason) ?? "unknown",
            message: lostObj.message ?? "",
          } as unknown as GPUDeviceLostInfo);
        }
      }
    }
  }

  _waitAsyncOp(
    opHandle: bigint,
    onAbort?: () => void,
    resolveOnDestroy = false,
  ): Promise<AsyncPollResult> {
    return new Promise<AsyncPollResult>((resolve) => {
      let settled = false;
      const abort = () => {
        if (settled) return;
        settled = true;
        this._pendingAborts.delete(abort);
        onAbort?.();
        queueMicrotask(() => {
          if (resolveOnDestroy) {
            resolve({ done: true, ok: true, status: 0, errorType: 1, message: "" });
          } else {
            resolve({
              done: true,
              ok: false,
              status: 0,
              errorType: 0,
              message: "Device destroyed",
              aborted: true,
            });
          }
        });
      };
      this._pendingAborts.add(abort);

      // Defer the first blocking poll to a microtask so synchronous calls immediately following
      // (such as device.destroy() right after buffer.mapAsync()) can abort pending ops cleanly.
      queueMicrotask(() => {
        if (settled) return;
        const pollOnce = (wait: number): AsyncPollResult | null => {
          if (this._handle !== 0n && !this._destroyed) {
            this._syms.icicle_wgpu_device_poll(this._handle, wait);
          }
          const json = readCString(this._syms.icicle_wgpu_async_poll(opHandle));
          const parsed = JSON.parse(json) as AsyncPollResult;
          return parsed.done ? parsed : null;
        };

        let res = pollOnce(0);
        if (!res && !this._destroyed) {
          res = pollOnce(1);
        }
        if (res) {
          if (settled) return;
          settled = true;
          this._pendingAborts.delete(abort);
          this._scheduleErrorDrain();
          resolve(res);
          return;
        }
        // Fallback polling loop if still not complete.
        const step = () => {
          if (settled) return;
          if (this._destroyed) {
            abort();
            return;
          }
          const r = pollOnce(1);
          if (r) {
            settled = true;
            this._pendingAborts.delete(abort);
            this._scheduleErrorDrain();
            resolve(r);
          } else {
            setTimeout(step, 1);
          }
        };
        setTimeout(step, 0);
      });
    });
  }

  destroy(): undefined {
    if (this._destroyed) return undefined;
    this._destroyed = true;
    for (const abort of Array.from(this._pendingAborts)) {
      abort();
    }
    this._pendingAborts.clear();
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_device_destroy(this._handle, this._stateHandle);
    }
    if (!this._lostResolved) {
      this._lostResolved = true;
      this._resolveLost({
        __brand: "GPUDeviceLostInfo",
        reason: "destroyed",
        message: "Device was destroyed",
      } as unknown as GPUDeviceLostInfo);
    }
    return undefined;
  }

  getNativeVulkanHandles(): NativeVulkanHandles | null {
    if (this._destroyed || this._handle === 0n) return null;
    const raw = readCString(
      this._syms.icicle_wgpu_device_get_vulkan_handles(this._handle, this._stateHandle),
    );
    if (!raw || raw === "null") return null;
    return JSON.parse(raw) as NativeVulkanHandles;
  }

  pushErrorScope(filter: GPUErrorFilter): undefined {
    this._syms.icicle_wgpu_device_push_error_scope(this._handle, cstr(filter));
    return undefined;
  }

  async popErrorScope(): Promise<GPUError | null> {
    const op = this._syms.icicle_wgpu_device_pop_error_scope(this._handle);
    const res = await this._waitAsyncOp(op, undefined, true);
    if (res.errorType <= 1) return null;
    return makeGpuError(res.errorType, res.message);
  }

  createBuffer(descriptor: GPUBufferDescriptor): GPUBuffer {
    const mapped = descriptor.mappedAtCreation ? 1 : 0;
    const h = this._syms.icicle_wgpu_device_create_buffer(
      this._handle,
      BigInt(descriptor.size),
      BigInt(descriptor.usage),
      mapped,
      cstr(descriptor.label ?? ""),
    );
    this._scheduleErrorDrain();
    return new GPUBufferImpl(
      this._syms,
      this,
      h,
      descriptor.size,
      descriptor.usage,
      Boolean(descriptor.mappedAtCreation),
      descriptor.label ?? "",
    );
  }

  createTexture(descriptor: GPUTextureDescriptor): NativeGpuTexture {
    const [w, h, d] = normalizeExtent3D(descriptor.size);
    const dimension = descriptor.dimension ?? "2d";
    const mipLevelCount = descriptor.mipLevelCount ?? 1;
    const sampleCount = descriptor.sampleCount ?? 1;
    const payload = {
      label: descriptor.label ?? "",
      width: w,
      height: h,
      depthOrArrayLayers: d,
      mipLevelCount,
      sampleCount,
      dimension,
      format: descriptor.format,
      usage: descriptor.usage,
      viewFormats: descriptor.viewFormats ? Array.from(descriptor.viewFormats) : undefined,
    };
    const handle = this._syms.icicle_wgpu_device_create_texture(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    this._scheduleErrorDrain();
    return new GPUTextureImpl(this._syms, this, handle, {
      width: w,
      height: h,
      depthOrArrayLayers: d,
      mipLevelCount,
      sampleCount,
      dimension,
      format: descriptor.format,
      usage: descriptor.usage,
      label: descriptor.label ?? "",
      owned: true,
    });
  }

  createSampler(descriptor?: GPUSamplerDescriptor): GPUSampler {
    const json = descriptor ? JSON.stringify(descriptor) : "{}";
    const h = this._syms.icicle_wgpu_device_create_sampler(this._handle, cstr(json));
    this._scheduleErrorDrain();
    return new GPUSamplerImpl(this._syms, h, descriptor?.label ?? "");
  }

  createBindGroupLayout(descriptor: GPUBindGroupLayoutDescriptor): GPUBindGroupLayout {
    const payload = {
      label: descriptor.label ?? "",
      entries: Array.from(descriptor.entries),
    };
    const h = this._syms.icicle_wgpu_device_create_bind_group_layout(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    this._scheduleErrorDrain();
    return new GPUBindGroupLayoutImpl(this._syms, h, descriptor.label ?? "");
  }

  createPipelineLayout(descriptor: GPUPipelineLayoutDescriptor): GPUPipelineLayout {
    const bgls = Array.from(descriptor.bindGroupLayouts).map((b) =>
      b ? (b as GPUBindGroupLayoutImpl)._handle : 0n,
    );
    const arr = bgls.length > 0 ? new BigUint64Array(bgls) : null;
    const h = this._syms.icicle_wgpu_device_create_pipeline_layout(
      this._handle,
      bgls.length,
      arr ? ptr(arr) : null,
      cstr(descriptor.label ?? ""),
    );
    this._scheduleErrorDrain();
    return new GPUPipelineLayoutImpl(this._syms, h, descriptor.label ?? "");
  }

  createBindGroup(descriptor: GPUBindGroupDescriptor): GPUBindGroup {
    const entries = Array.from(descriptor.entries).map((e) => {
      const res = e.resource as unknown;
      if (res instanceof GPUSamplerImpl) {
        return { binding: e.binding, sampler: hex(res._handle) };
      }
      if (res instanceof GPUTextureViewImpl) {
        return { binding: e.binding, textureView: hex(res._handle) };
      }
      if (res instanceof GPUTextureImpl) {
        const view = res.createView() as GPUTextureViewImpl;
        return { binding: e.binding, textureView: hex(view._handle) };
      }
      if (res instanceof GPUBufferImpl) {
        return { binding: e.binding, buffer: hex(res._handle), offset: 0 };
      }
      const bb = res as GPUBufferBinding;
      return {
        binding: e.binding,
        buffer: hex((bb.buffer as GPUBufferImpl)._handle),
        offset: bb.offset ?? 0,
        size: bb.size,
      };
    });
    const payload = {
      label: descriptor.label ?? "",
      layout: hex((descriptor.layout as GPUBindGroupLayoutImpl)._handle),
      entries,
    };
    const h = this._syms.icicle_wgpu_device_create_bind_group(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    this._scheduleErrorDrain();
    return new GPUBindGroupImpl(this._syms, h, descriptor.label ?? "");
  }

  createShaderModule(descriptor: GPUShaderModuleDescriptor): GPUShaderModule {
    this.pushErrorScope("validation");
    const h = this._syms.icicle_wgpu_device_create_shader_module(
      this._handle,
      cstr(descriptor.code),
      cstr(descriptor.label ?? ""),
    );
    const errPromise = this.popErrorScope();
    this._scheduleErrorDrain();
    return new GPUShaderModuleImpl(
      this._syms,
      h,
      descriptor.label ?? "",
      descriptor.code,
      errPromise,
    );
  }

  createComputePipeline(descriptor: GPUComputePipelineDescriptor): GPUComputePipeline {
    const layout =
      descriptor.layout === "auto" || !descriptor.layout
        ? undefined
        : hex((descriptor.layout as GPUPipelineLayoutImpl)._handle);
    const payload = {
      label: descriptor.label ?? "",
      layout,
      compute: {
        module: hex((descriptor.compute.module as GPUShaderModuleImpl)._handle),
        entryPoint: descriptor.compute.entryPoint,
        constants: descriptor.compute.constants,
      },
    };
    const h = this._syms.icicle_wgpu_device_create_compute_pipeline(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    this._scheduleErrorDrain();
    return new GPUComputePipelineImpl(this._syms, h, descriptor.label ?? "");
  }

  async createComputePipelineAsync(
    descriptor: GPUComputePipelineDescriptor,
  ): Promise<GPUComputePipeline> {
    this.pushErrorScope("validation");
    const pipe = this.createComputePipeline(descriptor);
    const err = await this.popErrorScope();
    if (err) {
      throw new GPUPipelineErrorImpl(err.message, { reason: "validation" });
    }
    return pipe;
  }

  createRenderPipeline(descriptor: GPURenderPipelineDescriptor): GPURenderPipeline {
    const layout =
      descriptor.layout === "auto" || !descriptor.layout
        ? undefined
        : hex((descriptor.layout as GPUPipelineLayoutImpl)._handle);
    const vertex = {
      module: hex((descriptor.vertex.module as GPUShaderModuleImpl)._handle),
      entryPoint: descriptor.vertex.entryPoint,
      constants: descriptor.vertex.constants,
      buffers: descriptor.vertex.buffers
        ? Array.from(descriptor.vertex.buffers).map((b) =>
            b
              ? {
                  arrayStride: b.arrayStride,
                  stepMode: b.stepMode,
                  attributes: Array.from(b.attributes),
                }
              : null,
          )
        : undefined,
    };
    const fragment = descriptor.fragment
      ? {
          module: hex((descriptor.fragment.module as GPUShaderModuleImpl)._handle),
          entryPoint: descriptor.fragment.entryPoint,
          constants: descriptor.fragment.constants,
          targets: Array.from(descriptor.fragment.targets).map((t) => (t ? { ...t } : null)),
        }
      : undefined;
    const payload = {
      label: descriptor.label ?? "",
      layout,
      vertex,
      primitive: descriptor.primitive,
      depthStencil: descriptor.depthStencil,
      multisample: descriptor.multisample,
      fragment,
    };
    const h = this._syms.icicle_wgpu_device_create_render_pipeline(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    this._scheduleErrorDrain();
    return new GPURenderPipelineImpl(this._syms, h, descriptor.label ?? "");
  }

  async createRenderPipelineAsync(
    descriptor: GPURenderPipelineDescriptor,
  ): Promise<GPURenderPipeline> {
    this.pushErrorScope("validation");
    const pipe = this.createRenderPipeline(descriptor);
    const err = await this.popErrorScope();
    if (err) {
      throw new GPUPipelineErrorImpl(err.message, { reason: "validation" });
    }
    return pipe;
  }

  createCommandEncoder(descriptor?: GPUCommandEncoderDescriptor): NativeGpuCommandEncoder {
    const label = descriptor?.label ?? "";
    const h = this._syms.icicle_wgpu_device_create_command_encoder(this._handle, cstr(label));
    return new GPUCommandEncoderImpl(this._syms, this, h, label);
  }

  createRenderBundleEncoder(descriptor: GPURenderBundleEncoderDescriptor): GPURenderBundleEncoder {
    const payload = {
      label: descriptor.label ?? "",
      colorFormats: Array.from(descriptor.colorFormats),
      depthStencilFormat: descriptor.depthStencilFormat,
      sampleCount: descriptor.sampleCount,
      depthReadOnly: descriptor.depthReadOnly,
      stencilReadOnly: descriptor.stencilReadOnly,
    };
    const h = this._syms.icicle_wgpu_device_create_render_bundle_encoder(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    return new GPURenderBundleEncoderImpl(this._syms, h, descriptor.label ?? "");
  }

  createQuerySet(descriptor: GPUQuerySetDescriptor): GPUQuerySet {
    const h = this._syms.icicle_wgpu_device_create_query_set(
      this._handle,
      cstr(descriptor.type),
      descriptor.count >>> 0,
      cstr(descriptor.label ?? ""),
    );
    this._scheduleErrorDrain();
    return new GPUQuerySetImpl(
      this._syms,
      h,
      descriptor.type,
      descriptor.count,
      descriptor.label ?? "",
    );
  }

  importExternalTexture(): GPUExternalTexture {
    throw new Error("importExternalTexture is not supported in native WebGPU");
  }
}

class GPUAdapterImpl implements GPUAdapter {
  readonly __brand = "GPUAdapter";
  readonly features: GPUSupportedFeatures;
  readonly limits: GPUSupportedLimits;
  readonly info: GPUAdapterInfo;
  readonly isFallbackAdapter: boolean;
  _handle: bigint;
  private readonly _syms: WebGpuSymbols;

  constructor(
    syms: WebGpuSymbols,
    parsed: {
      handle: string;
      info: GPUAdapterInfo;
      features: string[];
      limits: Record<string, number>;
    },
  ) {
    this._syms = syms;
    this._handle = parseHandle(parsed.handle);
    this.info = Object.freeze({ ...parsed.info });
    this.isFallbackAdapter = Boolean(parsed.info.isFallbackAdapter);
    this.features = new Set(parsed.features) as GPUSupportedFeatures;
    this.limits = Object.freeze({ ...parsed.limits }) as unknown as GPUSupportedLimits;
    const h = this._handle;
    if (h !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_adapter_release(h) }, this);
    }
  }

  async requestDevice(descriptor?: GPUDeviceDescriptor): Promise<NativeGpuDevice> {
    const payload = descriptor
      ? {
          label: descriptor.label ?? "",
          requiredFeatures: descriptor.requiredFeatures
            ? Array.from(descriptor.requiredFeatures)
            : undefined,
          requiredLimits: descriptor.requiredLimits,
        }
      : {};
    const ptrRes = this._syms.icicle_wgpu_adapter_request_device(
      this._handle,
      cstr(JSON.stringify(payload)),
    );
    if (!ptrRes) {
      const err = readCString(this._syms.icicle_wgpu_last_error());
      if (err.startsWith("TYPE_ERROR:")) {
        throw new TypeError(err.slice("TYPE_ERROR:".length));
      }
      if (err.startsWith("OPERATION_ERROR:")) {
        throw new DOMException(err.slice("OPERATION_ERROR:".length), "OperationError");
      }
      throw new Error(err || "requestDevice failed");
    }
    const parsed = JSON.parse(readCString(ptrRes)) as {
      handle: string;
      state: string;
      queue: string;
      timestampPeriod: number;
      features: string[];
      limits: Record<string, number>;
      info: GPUAdapterInfo;
    };
    return new GPUDeviceImpl(this._syms, {
      handle: parseHandle(parsed.handle),
      stateHandle: parseHandle(parsed.state),
      queueHandle: parseHandle(parsed.queue),
      timestampPeriod: parsed.timestampPeriod,
      features: parsed.features,
      limits: parsed.limits,
      adapterInfo: parsed.info,
      label: descriptor?.label ?? "",
    });
  }
}

class GPUCanvasContextImpl implements NativeCanvasContext {
  readonly __brand = "GPUCanvasContext";
  readonly canvas = null as unknown as HTMLCanvasElement;
  private _handle: bigint;
  private readonly _syms: WebGpuSymbols;
  private _device: GPUDeviceImpl | null = null;
  private _config: GPUCanvasConfigurationOut | null = null;

  constructor(syms: WebGpuSymbols, handle: bigint) {
    this._syms = syms;
    this._handle = handle;
    finalizer.register(this, { release: () => syms.icicle_wgpu_surface_destroy(handle) }, this);
  }

  configure(
    configuration: GPUCanvasConfiguration & {
      width: number;
      height: number;
      presentMode?: "fifo" | "fifo-relaxed" | "immediate" | "mailbox";
    },
  ): undefined {
    const dev = configuration.device as GPUDeviceImpl;
    const viewFormats = configuration.viewFormats
      ? JSON.stringify(Array.from(configuration.viewFormats))
      : "[]";
    const ok = this._syms.icicle_wgpu_surface_configure(
      this._handle,
      dev._handle,
      dev._stateHandle,
      cstr(configuration.format),
      BigInt(configuration.usage ?? GPUTextureUsageValues.RENDER_ATTACHMENT),
      configuration.width >>> 0,
      configuration.height >>> 0,
      cstr(configuration.presentMode ?? "fifo"),
      cstr(viewFormats),
    );
    if (!ok) {
      throw new Error(
        readCString(this._syms.icicle_wgpu_last_error()) || "surface.configure failed",
      );
    }
    this._device = dev;
    this._config = {
      device: configuration.device,
      format: configuration.format,
      usage: configuration.usage ?? GPUTextureUsageValues.RENDER_ATTACHMENT,
      viewFormats: configuration.viewFormats ? Array.from(configuration.viewFormats) : [],
      colorSpace: configuration.colorSpace ?? "srgb",
      toneMapping: { mode: configuration.toneMapping?.mode ?? "standard" },
      alphaMode: configuration.alphaMode ?? "opaque",
    };
    return undefined;
  }

  unconfigure(): undefined {
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_surface_unconfigure(this._handle);
    }
    this._config = null;
    return undefined;
  }

  getConfiguration(): GPUCanvasConfigurationOut | null {
    return this._config;
  }

  getCurrentTexture(): GPUTexture {
    if (!this._device) {
      throw new Error("getCurrentTexture: context is not configured");
    }
    const p = this._syms.icicle_wgpu_surface_get_current_texture(this._handle);
    if (!p) {
      throw new Error(
        readCString(this._syms.icicle_wgpu_last_error()) || "getCurrentTexture failed",
      );
    }
    const info = JSON.parse(readCString(p)) as {
      handle: string;
      width: number;
      height: number;
      format: GPUTextureFormat;
      usage: number;
    };
    return new GPUTextureImpl(this._syms, this._device, parseHandle(info.handle), {
      width: info.width,
      height: info.height,
      depthOrArrayLayers: 1,
      mipLevelCount: 1,
      sampleCount: 1,
      dimension: "2d",
      format: info.format,
      usage: info.usage,
      label: "surface-current-texture",
      owned: false,
    });
  }

  present(): undefined {
    if (this._handle !== 0n) {
      this._syms.icicle_wgpu_surface_present(this._handle);
    }
    return undefined;
  }

  destroy(): undefined {
    if (this._handle !== 0n) {
      finalizer.unregister(this);
      this._syms.icicle_wgpu_surface_destroy(this._handle);
      this._handle = 0n;
    }
    this._config = null;
    this._device = null;
    return undefined;
  }
}

class GPUImpl implements NativeGpu {
  readonly __brand = "GPU";
  readonly wgslLanguageFeatures = new Set<string>() as WGSLLanguageFeatures;
  private readonly _syms: WebGpuSymbols;
  private readonly _instance: bigint;
  private readonly _defaultForceFallback: boolean;

  constructor(syms: WebGpuSymbols, flags: string[]) {
    this._syms = syms;
    this._defaultForceFallback = flags.includes("fallback=1");
    this._instance = syms.icicle_wgpu_create_instance();
    const inst = this._instance;
    if (inst !== 0n) {
      finalizer.register(this, { release: () => syms.icicle_wgpu_instance_release(inst) }, this);
    }
  }

  async requestAdapter(options?: GPURequestAdapterOptions): Promise<GPUAdapter | null> {
    const forceFallback = this._defaultForceFallback || Boolean(options?.forceFallbackAdapter);
    const powerPref =
      options?.powerPreference === "low-power"
        ? 1
        : options?.powerPreference === "high-performance"
          ? 2
          : 0;
    const p = this._syms.icicle_wgpu_request_adapter(
      this._instance,
      forceFallback ? 1 : 0,
      powerPref,
    );
    if (!p) return null;
    const raw = readCString(p);
    if (!raw || raw === "null") return null;
    const parsed = JSON.parse(raw) as {
      handle: string;
      info: GPUAdapterInfo;
      features: string[];
      limits: Record<string, number>;
    };
    return new GPUAdapterImpl(this._syms, parsed);
  }

  getPreferredCanvasFormat(): GPUTextureFormat {
    return "bgra8unorm";
  }

  createCanvasContext(window: NativeWindow): NativeCanvasContext {
    const h = this._syms.icicle_wgpu_create_surface(
      this._instance,
      cstr(window.kind),
      cstr(window.displayHandle ?? ""),
      cstr(window.windowHandle),
    );
    if (h === 0n) {
      throw new Error(
        readCString(this._syms.icicle_wgpu_last_error()) || "createCanvasContext failed",
      );
    }
    return new GPUCanvasContextImpl(this._syms, h);
  }
}

Object.assign(webGpuGlobals, {
  GPU: GPUImpl,
  GPUAdapter: GPUAdapterImpl,
  GPUDevice: GPUDeviceImpl,
  GPUQueue: GPUQueueImpl,
  GPUBuffer: GPUBufferImpl,
  GPUTexture: GPUTextureImpl,
  GPUTextureView: GPUTextureViewImpl,
  GPUSampler: GPUSamplerImpl,
  GPUBindGroupLayout: GPUBindGroupLayoutImpl,
  GPUPipelineLayout: GPUPipelineLayoutImpl,
  GPUBindGroup: GPUBindGroupImpl,
  GPUShaderModule: GPUShaderModuleImpl,
  GPUComputePipeline: GPUComputePipelineImpl,
  GPURenderPipeline: GPURenderPipelineImpl,
  GPUQuerySet: GPUQuerySetImpl,
  GPUCommandEncoder: GPUCommandEncoderImpl,
  GPUCommandBuffer: GPUCommandBufferImpl,
  GPUComputePassEncoder: GPUComputePassEncoderImpl,
  GPURenderPassEncoder: GPURenderPassEncoderImpl,
  GPURenderBundleEncoder: GPURenderBundleEncoderImpl,
  GPURenderBundle: GPURenderBundleImpl,
  GPUCanvasContext: GPUCanvasContextImpl,
});

export function createNativeGpu(syms: WebGpuSymbols, flags: string[]): NativeGpu {
  return new GPUImpl(syms, flags);
}
