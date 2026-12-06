// Standard ES module browser bridge for Icicle.Host.Browser (zero third-party dependencies).

const STORAGE_PREFIX = "icicle.save:";
const BUTTON_BITS = [1, 4, 2];
const PIXELS_PER_NOTCH = 100;
const LINES_PER_NOTCH = 3;
const AXIS_EPSILON = 1e-4;

// Standard W3C Gamepad button index -> Icicle.Core.GamepadButton bitmask bit.
const W3C_BUTTON_MAP = [
  [0, 1],     // A
  [1, 2],     // B
  [2, 4],     // X
  [3, 8],     // Y
  [4, 16],    // LeftBumper
  [5, 32],    // RightBumper
  [8, 64],    // Back
  [9, 128],   // Start
  [16, 256],  // Guide
  [10, 512],  // LeftStick
  [11, 1024], // RightStick
  [12, 2048], // DpadUp
  [15, 4096], // DpadRight
  [13, 8192], // DpadDown
  [14, 16384],// DpadLeft
];

const LIMIT_KEYS = [
  "maxTextureDimension1D",
  "maxTextureDimension2D",
  "maxTextureDimension3D",
  "maxTextureArrayLayers",
  "maxBindGroups",
  "maxBindGroupsPlusVertexBuffers",
  "maxBindingsPerBindGroup",
  "maxDynamicUniformBuffersPerPipelineLayout",
  "maxDynamicStorageBuffersPerPipelineLayout",
  "maxSampledTexturesPerShaderStage",
  "maxSamplersPerShaderStage",
  "maxStorageBuffersPerShaderStage",
  "maxStorageTexturesPerShaderStage",
  "maxUniformBuffersPerShaderStage",
  "maxUniformBufferBindingSize",
  "maxStorageBufferBindingSize",
  "minUniformBufferOffsetAlignment",
  "minStorageBufferOffsetAlignment",
  "maxVertexBuffers",
  "maxBufferSize",
  "maxVertexAttributes",
  "maxVertexBufferArrayStride",
  "maxInterStageShaderVariables",
  "maxColorAttachments",
  "maxColorAttachmentBytesPerSample",
  "maxComputeWorkgroupStorageSize",
  "maxComputeInvocationsPerWorkgroup",
  "maxComputeWorkgroupSizeX",
  "maxComputeWorkgroupSizeY",
  "maxComputeWorkgroupSizeZ",
  "maxComputeWorkgroupsPerDimension",
  "maxStorageBuffersInVertexStage",
  "maxStorageBuffersInFragmentStage",
  "maxStorageTexturesInVertexStage",
  "maxStorageTexturesInFragmentStage",
];

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder();

function asByteView(bytes) {
  if (!bytes) return new Uint8Array(0);
  if (typeof bytes._unsafe_create_view === "function") return bytes._unsafe_create_view();
  return bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
}

function unsharedBytes(bytes) {
  const view = asByteView(bytes);
  return view.buffer instanceof ArrayBuffer ? view : view.slice();
}

function decodeUtf8Slice(view, offset, length) {
  if (length <= 0) return "";
  const sub = view.subarray(offset, offset + length);
  return textDecoder.decode(sub.buffer instanceof ArrayBuffer ? sub : sub.slice());
}

const offscreenCanvases = new Map();
const offscreenHints = new Map();
let lastWorkerDpr = 0;

function applyOffscreenHint(id, hint) {
  if (!hint) return;
  const dpr = Number(hint.dpr || 0);
  if (dpr > 0) lastWorkerDpr = dpr;
  const prev = offscreenHints.get(id);
  offscreenHints.set(id, {
    shownWidth: Number(hint.shownWidth || prev?.shownWidth || 0),
    shownHeight: Number(hint.shownHeight || prev?.shownHeight || 0),
    dpr: dpr > 0 ? dpr : (prev?.dpr || 0),
  });
}

export function registerOffscreenCanvas(id, canvas, hint) {
  if (!id || !canvas) return;
  const key = String(id);
  offscreenCanvases.set(key, canvas);
  if (hint) {
    if (hint.width > 0) canvas.width = hint.width | 0;
    if (hint.height > 0) canvas.height = hint.height | 0;
    applyOffscreenHint(key, hint);
  }
}

export function unregisterOffscreenCanvas(id) {
  if (!id) return;
  const key = String(id);
  offscreenCanvases.delete(key);
  offscreenHints.delete(key);
}

export function attachWorkerCanvasHost(defaultWindowId = "main") {
  if (typeof globalThis.addEventListener !== "function") return () => {};
  const onMessage = (ev) => {
    const data = ev?.data;
    if (!data || typeof data !== "object") return;
    const id = String(data.windowId || defaultWindowId);
    if (data.type === "icicle:offscreen-canvas") {
      if (data.canvas) {
        registerOffscreenCanvas(id, data.canvas, data);
        const entry = attachedCanvases.get(id);
        if (entry && entry.canvas === data.canvas) {
          updateCanvasMetricsFromHint(entry, data.shownWidth, data.shownHeight, data.dpr, true);
        }
      } else if (data.resize) {
        applyOffscreenHint(id, data);
        const entry = attachedCanvases.get(id);
        if (entry) {
          if (data.width > 0) entry.canvas.width = data.width | 0;
          if (data.height > 0) entry.canvas.height = data.height | 0;
          updateCanvasMetricsFromHint(entry, data.shownWidth, data.shownHeight, data.dpr, true);
        } else {
          const pendingCanvas = offscreenCanvases.get(id);
          if (pendingCanvas) {
            if (data.width > 0) pendingCanvas.width = data.width | 0;
            if (data.height > 0) pendingCanvas.height = data.height | 0;
          }
        }
      }
    } else if (data.type === "icicle:input" && data.event) {
      inputWindows.get(id)?.dispatchForwarded(data.event);
    }
  };
  globalThis.addEventListener("message", onMessage);
  return () => globalThis.removeEventListener("message", onMessage);
}

function isOffscreenCanvas(canvas) {
  return typeof OffscreenCanvas === "function" && canvas instanceof OffscreenCanvas;
}

function resolveCanvas(selectorOrId, windowId) {
  if (windowId && offscreenCanvases.has(windowId)) return offscreenCanvases.get(windowId);
  if (selectorOrId && offscreenCanvases.has(selectorOrId)) return offscreenCanvases.get(selectorOrId);
  if (typeof document === "undefined") return null;
  if (!selectorOrId) return document.querySelector("canvas");
  return document.getElementById(selectorOrId) ?? document.querySelector(selectorOrId);
}

// ---------------------------------------------------------------------------
// Environment, Clock, rAF, PNG Export
// ---------------------------------------------------------------------------

export function envInfo() {
  const nav = typeof navigator !== "undefined" ? navigator : undefined;
  const perf = typeof performance !== "undefined" ? performance : undefined;
  const isWorker =
    typeof globalThis.WorkerGlobalScope === "function" &&
    typeof self !== "undefined" &&
    self instanceof globalThis.WorkerGlobalScope;
  return JSON.stringify({
    crossOriginIsolated: Boolean(globalThis.crossOriginIsolated),
    hardwareConcurrency: Number(nav?.hardwareConcurrency || 1),
    hasWorker: typeof globalThis.Worker === "function",
    hasGpu: Boolean(nav?.gpu),
    timeOrigin: Number(perf?.timeOrigin ?? 0),
    devicePixelRatio: Number(globalThis.devicePixelRatio || lastWorkerDpr || 1),
    isWorker,
  });
}

export function perfNow() {
  return typeof performance !== "undefined" ? performance.now() : Date.now();
}

let nextFrameToken = 1;
const pendingFrames = new Map();

export function requestFrame(callback) {
  const token = nextFrameToken++;
  if (typeof globalThis.requestAnimationFrame === "function") {
    const rafId = globalThis.requestAnimationFrame((ts) => {
      if (!pendingFrames.delete(token)) return;
      callback(ts);
    });
    pendingFrames.set(token, () => globalThis.cancelAnimationFrame?.(rafId));
  } else {
    let cancelled = false;
    pendingFrames.set(token, () => {
      cancelled = true;
    });
    queueMicrotask(() => {
      if (cancelled || !pendingFrames.delete(token)) return;
      callback(perfNow());
    });
  }
  return token;
}

export function requestFrameAsync(token) {
  return new Promise((resolve) => {
    const done = (ts) => {
      if (!pendingFrames.delete(token)) { resolve(-1); return; }
      resolve(ts);
    };
    if (typeof globalThis.requestAnimationFrame === "function") {
      const rafId = globalThis.requestAnimationFrame(done);
      pendingFrames.set(token, () => {
        globalThis.cancelAnimationFrame?.(rafId);
        resolve(-1);
      });
    } else {
      let cancelled = false;
      pendingFrames.set(token, () => {
        cancelled = true;
        resolve(-1);
      });
      queueMicrotask(() => {
        if (!cancelled) done(perfNow());
      });
    }
  });
}

export function cancelFrame(token) {
  const cancel = pendingFrames.get(token);
  if (cancel) {
    pendingFrames.delete(token);
    cancel();
  }
}

export async function encodePng(width, height, rgbaBytes) {
  if (typeof OffscreenCanvas !== "function") {
    throw new Error("OffscreenCanvas is not available in this browser context.");
  }
  // shortcut: 2D canvas stores premultiplied alpha, so translucent pixels may differ by +-1.
  const canvas = new OffscreenCanvas(width, height);
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error("Failed to acquire 2D context on OffscreenCanvas.");
  const clamped = new Uint8ClampedArray(rgbaBytes.byteLength);
  clamped.set(rgbaBytes);
  ctx.putImageData(new ImageData(clamped, width, height), 0, 0);
  const blob = await canvas.convertToBlob({ type: "image/png" });
  return new Uint8Array(await blob.arrayBuffer());
}

export async function encodePngBegin(width, height, rgbaBytes) {
  const bytes = await encodePng(width, height, rgbaBytes);
  const token = nextFetchToken++;
  fetchPayloads.set(token, bytes);
  return token;
}

// ---------------------------------------------------------------------------
// WebGPU Handle Table Bridge
// ---------------------------------------------------------------------------

// Index 0 is reserved as the null/invalid handle.
const gpuHandles = [undefined];
const gpuFreeIds = [];
const gpuDeviceMeta = new Map();

function allocGpu(obj) {
  if (!obj) return 0;
  const id = gpuFreeIds.length > 0 ? gpuFreeIds.pop() : gpuHandles.length;
  gpuHandles[id] = obj;
  return id;
}

function tryGetGpu(id) {
  return id > 0 && id < gpuHandles.length ? gpuHandles[id] : undefined;
}

function getGpu(id) {
  const obj = id > 0 && id < gpuHandles.length ? gpuHandles[id] : undefined;
  if (obj === undefined) throw new Error(`Invalid WebGPU handle ${id}.`);
  return obj;
}

function readLimits(limits) {
  const out = {};
  if (!limits) return out;
  for (const key of LIMIT_KEYS) {
    const v = limits[key];
    if (typeof v === "number") out[key] = v;
  }
  return out;
}

function readAdapterInfo(info) {
  return {
    vendor: String(info?.vendor ?? ""),
    architecture: String(info?.architecture ?? ""),
    device: String(info?.device ?? ""),
    description: String(info?.description ?? ""),
    subgroupMinSize: Number(info?.subgroupMinSize ?? 0),
    subgroupMaxSize: Number(info?.subgroupMaxSize ?? 0),
    isFallbackAdapter: Boolean(info?.isFallbackAdapter ?? false),
  };
}

function classifyGpuError(err) {
  if (!err) return { type: "validation", message: "" };
  let type = "validation";
  if (typeof GPUOutOfMemoryError !== "undefined" && err instanceof GPUOutOfMemoryError) {
    type = "out-of-memory";
  } else if (typeof GPUInternalError !== "undefined" && err instanceof GPUInternalError) {
    type = "internal";
  } else if (err.constructor?.name === "GPUOutOfMemoryError") {
    type = "out-of-memory";
  } else if (err.constructor?.name === "GPUInternalError") {
    type = "internal";
  }
  return { type, message: String(err.message ?? err) };
}

function mapPipelineError(err) {
  if (typeof GPUPipelineError !== "undefined" && err instanceof GPUPipelineError) {
    return new Error(`ICICLE_PIPELINE_ERROR:${err.reason ?? "validation"}:${err.message}`);
  }
  return err;
}

function resolveRenderPipelineDescriptor(raw) {
  const desc = {
    label: raw.label ?? "",
    layout: raw.layout && raw.layout !== 0 ? getGpu(raw.layout) : "auto",
    vertex: {
      module: getGpu(raw.vertex.module),
      ...(raw.vertex.entryPoint ? { entryPoint: raw.vertex.entryPoint } : {}),
      ...(raw.vertex.constants ? { constants: raw.vertex.constants } : {}),
      ...(raw.vertex.buffers ? { buffers: raw.vertex.buffers } : {}),
    },
  };
  if (raw.primitive) desc.primitive = raw.primitive;
  if (raw.depthStencil) desc.depthStencil = raw.depthStencil;
  if (raw.multisample) desc.multisample = raw.multisample;
  if (raw.fragment) {
    desc.fragment = {
      module: getGpu(raw.fragment.module),
      ...(raw.fragment.entryPoint ? { entryPoint: raw.fragment.entryPoint } : {}),
      ...(raw.fragment.constants ? { constants: raw.fragment.constants } : {}),
      targets: raw.fragment.targets,
    };
  }
  return desc;
}

function resolveComputePipelineDescriptor(raw) {
  return {
    label: raw.label ?? "",
    layout: raw.layout && raw.layout !== 0 ? getGpu(raw.layout) : "auto",
    compute: {
      module: getGpu(raw.compute.module),
      ...(raw.compute.entryPoint ? { entryPoint: raw.compute.entryPoint } : {}),
      ...(raw.compute.constants ? { constants: raw.compute.constants } : {}),
    },
  };
}

function resolveTexelCopyTexture(info) {
  return {
    texture: getGpu(info.texture),
    mipLevel: info.mipLevel ?? 0,
    origin: info.origin ?? { x: 0, y: 0, z: 0 },
    aspect: info.aspect ?? "all",
  };
}

function resolveTexelCopyBuffer(info) {
  const out = {
    buffer: getGpu(info.buffer),
    offset: info.offset ?? 0,
  };
  if (info.bytesPerRow !== undefined && info.bytesPerRow !== null) out.bytesPerRow = info.bytesPerRow;
  if (info.rowsPerImage !== undefined && info.rowsPerImage !== null) out.rowsPerImage = info.rowsPerImage;
  return out;
}

export function gpuHasNavigator() {
  return Boolean(typeof navigator !== "undefined" && navigator.gpu);
}

export function gpuGetPreferredCanvasFormat() {
  if (typeof navigator === "undefined" || !navigator.gpu) return "bgra8unorm";
  return navigator.gpu.getPreferredCanvasFormat();
}

export async function gpuRequestAdapter(forceFallback, powerPreference) {
  if (typeof navigator === "undefined" || !navigator.gpu) return "";
  const opts = {};
  if (forceFallback) opts.forceFallbackAdapter = true;
  if (powerPreference === "low-power" || powerPreference === "high-performance") {
    opts.powerPreference = powerPreference;
  }
  const adapter = await navigator.gpu.requestAdapter(opts);
  if (!adapter) return "";
  const info = adapter.info ?? (typeof adapter.requestAdapterInfo === "function"
    ? await adapter.requestAdapterInfo().catch(() => ({}))
    : {});
  const handle = allocGpu(adapter);
  return JSON.stringify({
    handle,
    info: readAdapterInfo(info),
    features: Array.from(adapter.features ?? []),
    limits: readLimits(adapter.limits),
  });
}

export async function gpuAdapterRequestDevice(adapterHandle, descJson) {
  const adapter = getGpu(adapterHandle);
  const raw = descJson ? JSON.parse(descJson) : {};
  const desc = {};
  if (raw.label) desc.label = raw.label;
  if (Array.isArray(raw.requiredFeatures) && raw.requiredFeatures.length > 0) {
    desc.requiredFeatures = raw.requiredFeatures;
  }
  if (raw.requiredLimits && typeof raw.requiredLimits === "object") {
    desc.requiredLimits = raw.requiredLimits;
  }
  const device = await adapter.requestDevice(desc);
  const handle = allocGpu(device);
  const queue = allocGpu(device.queue);
  const errors = [];
  const onError = (ev) => {
    if (ev?.error) errors.push(classifyGpuError(ev.error));
  };
  device.addEventListener?.("uncapturederror", onError);
  const lostPromise = device.lost
    ? device.lost.then((info) => ({
        reason: info?.reason === "destroyed" ? "destroyed" : "unknown",
        message: String(info?.message ?? ""),
      }))
    : new Promise(() => {});
  gpuDeviceMeta.set(handle, { errors, onError, lostPromise, queueHandle: queue });
  const info = device.adapterInfo ?? adapter.info ?? {};
  return JSON.stringify({
    handle,
    queue,
    timestampPeriod: 1.0,
    features: Array.from(device.features ?? []),
    limits: readLimits(device.limits),
    info: readAdapterInfo(info),
  });
}

export async function gpuDeviceAwaitLost(deviceHandle) {
  const meta = gpuDeviceMeta.get(deviceHandle);
  if (!meta) return JSON.stringify({ reason: "unknown", message: "Device handle released." });
  const info = await meta.lostPromise;
  return JSON.stringify(info);
}

export function gpuDeviceDrainErrors(deviceHandle) {
  const meta = gpuDeviceMeta.get(deviceHandle);
  if (!meta || meta.errors.length === 0) return "[]";
  const batch = meta.errors.splice(0, meta.errors.length);
  return JSON.stringify(batch);
}

export function gpuDevicePushErrorScope(deviceHandle, filter) {
  getGpu(deviceHandle).pushErrorScope(filter);
}

export async function gpuDevicePopErrorScope(deviceHandle) {
  const err = await getGpu(deviceHandle).popErrorScope();
  return err ? JSON.stringify(classifyGpuError(err)) : "";
}

export function gpuDeviceDestroy(deviceHandle) {
  const device = tryGetGpu(deviceHandle);
  if (device) device.destroy();
}

export function gpuSetLabel(handle, label) {
  const obj = tryGetGpu(handle);
  if (obj && "label" in obj) obj.label = label ?? "";
}

export function gpuRelease(handle) {
  if (!(handle > 0 && handle < gpuHandles.length) || gpuHandles[handle] === undefined) return;
  disposeOffscreenBackbuffer(handle);
  const meta = gpuDeviceMeta.get(handle);
  if (meta) {
    gpuHandles[handle]?.removeEventListener?.("uncapturederror", meta.onError);
    gpuDeviceMeta.delete(handle);
  }
  gpuHandles[handle] = undefined;
  gpuFreeIds.push(handle);
}

export function gpuDeviceCreateBuffer(deviceHandle, size, usage, mappedAtCreation, label) {
  const buf = getGpu(deviceHandle).createBuffer({
    label: label ?? "",
    size,
    usage,
    mappedAtCreation: Boolean(mappedAtCreation),
  });
  return allocGpu(buf);
}

export async function gpuBufferMapAsync(bufferHandle, mode, offset, size) {
  const buf = getGpu(bufferHandle);
  try {
    if (size < 0) await buf.mapAsync(mode, offset);
    else await buf.mapAsync(mode, offset, size);
  } catch (err) {
    if (err?.name === "AbortError") {
      throw new Error(`ICICLE_GPU_ABORT:${err.message ?? "Buffer mapping aborted."}`);
    }
    throw err;
  }
}

export function gpuBufferReadMappedRange(bufferHandle, offset, size) {
  const buf = getGpu(bufferHandle);
  const ab = size < 0 ? buf.getMappedRange(offset) : buf.getMappedRange(offset, size);
  return new Uint8Array(ab.slice(0));
}

export function gpuBufferWriteMappedRange(bufferHandle, offset, data) {
  const buf = getGpu(bufferHandle);
  const view = asByteView(data);
  const ab = buf.getMappedRange(offset, view.byteLength);
  new Uint8Array(ab).set(view);
}

export function gpuBufferUnmap(bufferHandle) {
  getGpu(bufferHandle).unmap();
}

export function gpuBufferDestroy(bufferHandle) {
  const buf = tryGetGpu(bufferHandle);
  if (buf) buf.destroy();
}

export function gpuDeviceCreateTexture(deviceHandle, descJson) {
  const raw = JSON.parse(descJson);
  const desc = {
    label: raw.label ?? "",
    size: {
      width: raw.width,
      height: raw.height ?? 1,
      depthOrArrayLayers: raw.depthOrArrayLayers ?? 1,
    },
    mipLevelCount: raw.mipLevelCount ?? 1,
    sampleCount: raw.sampleCount ?? 1,
    dimension: raw.dimension ?? "2d",
    format: raw.format,
    usage: raw.usage,
  };
  if (Array.isArray(raw.viewFormats) && raw.viewFormats.length > 0) {
    desc.viewFormats = raw.viewFormats;
  }
  return allocGpu(getGpu(deviceHandle).createTexture(desc));
}

export function gpuTextureCreateView(textureHandle, descJson) {
  const tex = getGpu(textureHandle);
  if (!descJson) return allocGpu(tex.createView());
  return allocGpu(tex.createView(JSON.parse(descJson)));
}

export function gpuTextureDestroy(textureHandle) {
  const tex = tryGetGpu(textureHandle);
  if (tex && !isManagedOffscreenBackbuffer(tex)) tex.destroy();
}

export function gpuDeviceCreateSampler(deviceHandle, descJson) {
  const dev = getGpu(deviceHandle);
  return allocGpu(descJson ? dev.createSampler(JSON.parse(descJson)) : dev.createSampler());
}

export function gpuDeviceCreateBindGroupLayout(deviceHandle, descJson) {
  return allocGpu(getGpu(deviceHandle).createBindGroupLayout(JSON.parse(descJson)));
}

export function gpuDeviceCreatePipelineLayout(deviceHandle, layoutHandles, label) {
  const bindGroupLayouts = Array.from(layoutHandles, (h) => getGpu(h));
  return allocGpu(getGpu(deviceHandle).createPipelineLayout({ label: label ?? "", bindGroupLayouts }));
}

export function gpuDeviceCreateBindGroup(deviceHandle, descJson) {
  const raw = JSON.parse(descJson);
  const entries = raw.entries.map((e) => {
    let resource;
    if (e.buffer !== undefined) {
      resource = { buffer: getGpu(e.buffer), offset: e.offset ?? 0 };
      if (e.size !== undefined && e.size !== null) resource.size = e.size;
    } else if (e.sampler !== undefined) {
      resource = getGpu(e.sampler);
    } else {
      resource = getGpu(e.textureView);
    }
    return { binding: e.binding, resource };
  });
  return allocGpu(getGpu(deviceHandle).createBindGroup({
    label: raw.label ?? "",
    layout: getGpu(raw.layout),
    entries,
  }));
}

export function gpuDeviceCreateShaderModule(deviceHandle, code, label) {
  return allocGpu(getGpu(deviceHandle).createShaderModule({ label: label ?? "", code }));
}

export async function gpuShaderGetCompilationInfo(moduleHandle) {
  const info = await getGpu(moduleHandle).getCompilationInfo();
  const messages = Array.from(info?.messages ?? [], (m) => ({
    message: String(m.message ?? ""),
    type: String(m.type ?? "info"),
    lineNum: Number(m.lineNum ?? 0),
    linePos: Number(m.linePos ?? 0),
    offset: Number(m.offset ?? 0),
    length: Number(m.length ?? 0),
  }));
  return JSON.stringify(messages);
}

export function gpuDeviceCreateComputePipeline(deviceHandle, descJson) {
  try {
    return allocGpu(getGpu(deviceHandle).createComputePipeline(resolveComputePipelineDescriptor(JSON.parse(descJson))));
  } catch (err) {
    throw mapPipelineError(err);
  }
}

export async function gpuDeviceCreateComputePipelineAsync(deviceHandle, descJson) {
  try {
    const p = await getGpu(deviceHandle).createComputePipelineAsync(resolveComputePipelineDescriptor(JSON.parse(descJson)));
    return allocGpu(p);
  } catch (err) {
    throw mapPipelineError(err);
  }
}

export function gpuDeviceCreateRenderPipeline(deviceHandle, descJson) {
  try {
    return allocGpu(getGpu(deviceHandle).createRenderPipeline(resolveRenderPipelineDescriptor(JSON.parse(descJson))));
  } catch (err) {
    throw mapPipelineError(err);
  }
}

export async function gpuDeviceCreateRenderPipelineAsync(deviceHandle, descJson) {
  try {
    const p = await getGpu(deviceHandle).createRenderPipelineAsync(resolveRenderPipelineDescriptor(JSON.parse(descJson)));
    return allocGpu(p);
  } catch (err) {
    throw mapPipelineError(err);
  }
}

export function gpuPipelineGetBindGroupLayout(pipelineHandle, index) {
  return allocGpu(getGpu(pipelineHandle).getBindGroupLayout(index));
}

export function gpuDeviceCreateQuerySet(deviceHandle, type, count, label) {
  return allocGpu(getGpu(deviceHandle).createQuerySet({ label: label ?? "", type, count }));
}

export function gpuQuerySetDestroy(querySetHandle) {
  const qs = tryGetGpu(querySetHandle);
  if (qs) qs.destroy();
}

export function gpuDeviceCreateRenderBundleEncoder(deviceHandle, descJson) {
  return allocGpu(getGpu(deviceHandle).createRenderBundleEncoder(JSON.parse(descJson)));
}

export function gpuRbeFinish(rbeHandle, label) {
  return allocGpu(getGpu(rbeHandle).finish(label ? { label } : undefined));
}

export function gpuDeviceCreateCommandEncoder(deviceHandle, label) {
  return allocGpu(getGpu(deviceHandle).createCommandEncoder(label ? { label } : undefined));
}

// Binary pass descriptor layout written by BrowserCommandStream.WriteBeginRenderPass / WriteBeginComputePass.
const LOAD_OPS = [undefined, "clear", "load"];
const STORE_OPS = [undefined, "store", "discard"];
const COLOR_ATTACHMENT_BYTES = 51;
const DEPTH_STENCIL_BYTES = 17;
const TIMESTAMP_WRITES_BYTES = 21;

function readTimestampWrites(view, dv, pos) {
  if (!view[pos]) return undefined;
  const out = { querySet: getGpu(dv.getInt32(pos + 1, true)) };
  const begin = dv.getFloat64(pos + 5, true);
  const end = dv.getFloat64(pos + 13, true);
  if (begin >= 0) out.beginningOfPassWriteIndex = begin;
  if (end >= 0) out.endOfPassWriteIndex = end;
  return out;
}

// Returns the position after the descriptor; stores the pass in localPasses.
function replayBeginRenderPass(view, dv, pos, localPasses) {
  const slot = dv.getInt32(pos, true); pos += 4;
  const enc = dv.getInt32(pos, true); pos += 4;
  const slen = dv.getInt32(pos, true); pos += 4;
  const label = decodeUtf8Slice(view, pos, slen); pos += slen;
  const count = dv.getInt32(pos, true); pos += 4;
  const colorAttachments = new Array(count);
  for (let i = 0; i < count; i++, pos += COLOR_ATTACHMENT_BYTES) {
    const v = dv.getInt32(pos, true);
    if (v === 0) { colorAttachments[i] = null; continue; }
    const out = { view: getGpu(v), loadOp: LOAD_OPS[view[pos + 16]], storeOp: STORE_OPS[view[pos + 17]] };
    const resolve = dv.getInt32(pos + 4, true);
    if (resolve !== 0) out.resolveTarget = getGpu(resolve);
    const depthSlice = dv.getFloat64(pos + 8, true);
    if (depthSlice >= 0) out.depthSlice = depthSlice;
    if (view[pos + 18]) {
      out.clearValue = {
        r: dv.getFloat64(pos + 19, true),
        g: dv.getFloat64(pos + 27, true),
        b: dv.getFloat64(pos + 35, true),
        a: dv.getFloat64(pos + 43, true),
      };
    }
    colorAttachments[i] = out;
  }
  const desc = { label, colorAttachments };
  const flags = view[pos];
  if (flags & 1) {
    const out = { view: getGpu(dv.getInt32(pos + 1, true)) };
    if (flags & 2) out.depthClearValue = dv.getFloat32(pos + 5, true);
    if (view[pos + 9]) out.depthLoadOp = LOAD_OPS[view[pos + 9]];
    if (view[pos + 10]) out.depthStoreOp = STORE_OPS[view[pos + 10]];
    if (flags & 4) out.depthReadOnly = true;
    out.stencilClearValue = dv.getUint32(pos + 11, true);
    if (view[pos + 15]) out.stencilLoadOp = LOAD_OPS[view[pos + 15]];
    if (view[pos + 16]) out.stencilStoreOp = STORE_OPS[view[pos + 16]];
    if (flags & 8) out.stencilReadOnly = true;
    desc.depthStencilAttachment = out;
  }
  pos += DEPTH_STENCIL_BYTES;
  const occlusion = dv.getInt32(pos, true); pos += 4;
  if (occlusion !== 0) desc.occlusionQuerySet = getGpu(occlusion);
  const ts = readTimestampWrites(view, dv, pos); pos += TIMESTAMP_WRITES_BYTES;
  if (ts) desc.timestampWrites = ts;
  localPasses[-slot - 1] = getGpu(enc).beginRenderPass(desc);
  return pos;
}

function replayBeginComputePass(view, dv, pos, localPasses) {
  const slot = dv.getInt32(pos, true); pos += 4;
  const enc = dv.getInt32(pos, true); pos += 4;
  const slen = dv.getInt32(pos, true); pos += 4;
  const label = decodeUtf8Slice(view, pos, slen); pos += slen;
  const desc = {};
  if (label) desc.label = label;
  const ts = readTimestampWrites(view, dv, pos); pos += TIMESTAMP_WRITES_BYTES;
  if (ts) desc.timestampWrites = ts;
  localPasses[-slot - 1] = getGpu(enc).beginComputePass(desc);
  return pos;
}

export function gpuEncoderCopyBufferToBuffer(encHandle, src, srcOff, dst, dstOff, size) {
  getGpu(encHandle).copyBufferToBuffer(getGpu(src), srcOff, getGpu(dst), dstOff, size);
}

export function gpuEncoderCopyBufferToTexture(encHandle, descJson) {
  const raw = JSON.parse(descJson);
  getGpu(encHandle).copyBufferToTexture(
    resolveTexelCopyBuffer(raw.source),
    resolveTexelCopyTexture(raw.destination),
    raw.copySize,
  );
}

export function gpuEncoderCopyTextureToBuffer(encHandle, descJson) {
  const raw = JSON.parse(descJson);
  getGpu(encHandle).copyTextureToBuffer(
    resolveTexelCopyTexture(raw.source),
    resolveTexelCopyBuffer(raw.destination),
    raw.copySize,
  );
}

export function gpuEncoderCopyTextureToTexture(encHandle, descJson) {
  const raw = JSON.parse(descJson);
  getGpu(encHandle).copyTextureToTexture(
    resolveTexelCopyTexture(raw.source),
    resolveTexelCopyTexture(raw.destination),
    raw.copySize,
  );
}

export function gpuEncoderClearBuffer(encHandle, buf, offset, size) {
  const enc = getGpu(encHandle);
  if (size < 0) enc.clearBuffer(getGpu(buf), offset);
  else enc.clearBuffer(getGpu(buf), offset, size);
}

export function gpuEncoderResolveQuerySet(encHandle, qs, first, count, dst, dstOff) {
  getGpu(encHandle).resolveQuerySet(getGpu(qs), first, count, getGpu(dst), dstOff);
}

export function gpuEncoderPushDebugGroup(encHandle, label) {
  getGpu(encHandle).pushDebugGroup(label);
}

export function gpuEncoderPopDebugGroup(encHandle) {
  getGpu(encHandle).popDebugGroup();
}

export function gpuEncoderInsertDebugMarker(encHandle, label) {
  getGpu(encHandle).insertDebugMarker(label);
}

export function gpuEncoderFinish(encHandle, label) {
  return allocGpu(getGpu(encHandle).finish(label ? { label } : undefined));
}

// Shared encoder calls for RenderPass, ComputePass, and RenderBundleEncoder.
export function gpuPassSetPipeline(passHandle, pipelineHandle) {
  getGpu(passHandle).setPipeline(getGpu(pipelineHandle));
}

let replayDynOffsets = new Uint32Array(16);

function ensureReplayDynOffsets(count) {
  if (replayDynOffsets.length >= count) return replayDynOffsets;
  let next = replayDynOffsets.length;
  while (next < count) next *= 2;
  replayDynOffsets = new Uint32Array(next);
  return replayDynOffsets;
}

export function gpuPassSetBindGroup(passHandle, index, bgHandle, dynamicOffsets) {
  const pass = getGpu(passHandle);
  const bg = getGpu(bgHandle);
  if (!dynamicOffsets) {
    pass.setBindGroup(index, bg);
    return;
  }
  if (typeof dynamicOffsets._unsafe_create_view === "function" || dynamicOffsets instanceof Uint8Array) {
    const view = asByteView(dynamicOffsets);
    const count = view.byteLength >>> 2;
    if (count === 0) {
      pass.setBindGroup(index, bg);
    } else if ((view.byteOffset & 3) === 0 && view.buffer instanceof ArrayBuffer) {
      pass.setBindGroup(index, bg, new Uint32Array(view.buffer, view.byteOffset, count));
    } else {
      const dst = ensureReplayDynOffsets(count);
      const dv = new DataView(view.buffer, view.byteOffset, view.byteLength);
      for (let i = 0; i < count; i++) dst[i] = dv.getUint32(i * 4, true);
      pass.setBindGroup(index, bg, dst.subarray(0, count));
    }
    return;
  }
  if (dynamicOffsets.length > 0) {
    pass.setBindGroup(index, bg, new Uint32Array(dynamicOffsets));
  } else {
    pass.setBindGroup(index, bg);
  }
}

export function gpuPassSetVertexBuffer(passHandle, slot, bufHandle, offset, size) {
  const pass = getGpu(passHandle);
  if (size < 0) pass.setVertexBuffer(slot, getGpu(bufHandle), offset);
  else pass.setVertexBuffer(slot, getGpu(bufHandle), offset, size);
}

export function gpuPassSetIndexBuffer(passHandle, bufHandle, format, offset, size) {
  const pass = getGpu(passHandle);
  if (size < 0) pass.setIndexBuffer(getGpu(bufHandle), format, offset);
  else pass.setIndexBuffer(getGpu(bufHandle), format, offset, size);
}

export function gpuRpSetViewport(passHandle, x, y, w, h, minD, maxD) {
  getGpu(passHandle).setViewport(x, y, w, h, minD, maxD);
}

export function gpuRpSetScissorRect(passHandle, x, y, w, h) {
  getGpu(passHandle).setScissorRect(x, y, w, h);
}

export function gpuRpSetBlendConstant(passHandle, r, g, b, a) {
  getGpu(passHandle).setBlendConstant({ r, g, b, a });
}

export function gpuRpSetStencilReference(passHandle, reference) {
  getGpu(passHandle).setStencilReference(reference >>> 0);
}

export function gpuPassDraw(passHandle, vertexCount, instanceCount, firstVertex, firstInstance) {
  getGpu(passHandle).draw(vertexCount >>> 0, instanceCount >>> 0, firstVertex >>> 0, firstInstance >>> 0);
}

export function gpuPassDrawIndexed(passHandle, indexCount, instanceCount, firstIndex, baseVertex, firstInstance) {
  getGpu(passHandle).drawIndexed(
    indexCount >>> 0,
    instanceCount >>> 0,
    firstIndex >>> 0,
    baseVertex | 0,
    firstInstance >>> 0,
  );
}

export function gpuRpDrawIndirect(passHandle, bufHandle, offset) {
  getGpu(passHandle).drawIndirect(getGpu(bufHandle), offset);
}

export function gpuRpDrawIndexedIndirect(passHandle, bufHandle, offset) {
  getGpu(passHandle).drawIndexedIndirect(getGpu(bufHandle), offset);
}

export function gpuRpMultiDrawIndirect(passHandle, bufHandle, offset, maxCount, countBufHandle, countOffset) {
  const pass = getGpu(passHandle);
  const buf = getGpu(bufHandle);
  if (typeof pass.multiDrawIndirect === "function") {
    if (countBufHandle) {
      pass.multiDrawIndirect(buf, offset, maxCount >>> 0, getGpu(countBufHandle), countOffset);
    } else {
      pass.multiDrawIndirect(buf, offset, maxCount >>> 0);
    }
    return;
  }
  if (countBufHandle) {
    throw new Error("multiDrawIndirect with a drawCountBuffer is not supported by this browser WebGPU implementation.");
  }
  for (let i = 0; i < (maxCount >>> 0); i++) {
    pass.drawIndirect(buf, offset + i * 16);
  }
}

export function gpuRpMultiDrawIndexedIndirect(passHandle, bufHandle, offset, maxCount, countBufHandle, countOffset) {
  const pass = getGpu(passHandle);
  const buf = getGpu(bufHandle);
  if (typeof pass.multiDrawIndexedIndirect === "function") {
    if (countBufHandle) {
      pass.multiDrawIndexedIndirect(buf, offset, maxCount >>> 0, getGpu(countBufHandle), countOffset);
    } else {
      pass.multiDrawIndexedIndirect(buf, offset, maxCount >>> 0);
    }
    return;
  }
  if (countBufHandle) {
    throw new Error("multiDrawIndexedIndirect with a drawCountBuffer is not supported by this browser WebGPU implementation.");
  }
  for (let i = 0; i < (maxCount >>> 0); i++) {
    pass.drawIndexedIndirect(buf, offset + i * 20);
  }
}

export function gpuRpExecuteBundles(passHandle, bundleHandles) {
  getGpu(passHandle).executeBundles(Array.from(bundleHandles, (h) => getGpu(h)));
}

export function gpuRpBeginOcclusionQuery(passHandle, queryIndex) {
  getGpu(passHandle).beginOcclusionQuery(queryIndex >>> 0);
}

export function gpuRpEndOcclusionQuery(passHandle) {
  getGpu(passHandle).endOcclusionQuery();
}

export function gpuCpDispatch(passHandle, x, y, z) {
  getGpu(passHandle).dispatchWorkgroups(x >>> 0, y >>> 0, z >>> 0);
}

export function gpuCpDispatchIndirect(passHandle, bufHandle, offset) {
  getGpu(passHandle).dispatchWorkgroupsIndirect(getGpu(bufHandle), offset);
}

export function gpuPassEnd(passHandle) {
  getGpu(passHandle).end();
}

function replayMultiDraw(pass, isIndexed, bufHandle, offset, maxCount, countBufHandle, countOffset) {
  const buf = getGpu(bufHandle);
  const method = isIndexed ? "multiDrawIndexedIndirect" : "multiDrawIndirect";
  if (typeof pass[method] === "function") {
    if (countBufHandle) {
      pass[method](buf, offset, maxCount >>> 0, getGpu(countBufHandle), countOffset);
    } else {
      pass[method](buf, offset, maxCount >>> 0);
    }
    return;
  }
  if (countBufHandle) {
    throw new Error(`${method} with a drawCountBuffer is not supported by this browser WebGPU implementation.`);
  }
  const stride = isIndexed ? 20 : 16;
  const fallback = isIndexed ? "drawIndexedIndirect" : "drawIndirect";
  for (let i = 0; i < (maxCount >>> 0); i++) {
    pass[fallback](buf, offset + i * stride);
  }
}

export function gpuReplayCommands(commands) {
  const view = asByteView(commands);
  const len = view.byteLength;
  if (len === 0) return;
  const dv = new DataView(view.buffer, view.byteOffset, len);
  const localPasses = [];
  const resolveTarget = (h) => {
    if (h < 0) {
      const p = localPasses[-h - 1];
      if (p === undefined) throw new Error(`Invalid local WebGPU pass slot ${h}.`);
      return p;
    }
    return getGpu(h);
  };
  let pos = 0;
  while (pos < len) {
    const op = view[pos++];
    switch (op) {
      case 1: // BeginRenderPass
        pos = replayBeginRenderPass(view, dv, pos, localPasses);
        break;
      case 2: // BeginComputePass
        pos = replayBeginComputePass(view, dv, pos, localPasses);
        break;
      case 3: { // SetPipeline
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const pipe = getGpu(dv.getInt32(pos, true)); pos += 4;
        pass.setPipeline(pipe);
        break;
      }
      case 4: { // SetBindGroup
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const index = dv.getUint32(pos, true); pos += 4;
        const bg = getGpu(dv.getInt32(pos, true)); pos += 4;
        const count = dv.getUint32(pos, true); pos += 4;
        if (count === 0) {
          pass.setBindGroup(index, bg);
        } else {
          const dst = ensureReplayDynOffsets(count);
          for (let i = 0; i < count; i++) {
            dst[i] = dv.getUint32(pos, true);
            pos += 4;
          }
          pass.setBindGroup(index, bg, dst.subarray(0, count));
        }
        break;
      }
      case 5: { // SetVertexBuffer
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const slot = dv.getUint32(pos, true); pos += 4;
        const buf = getGpu(dv.getInt32(pos, true)); pos += 4;
        const offset = dv.getFloat64(pos, true); pos += 8;
        const size = dv.getFloat64(pos, true); pos += 8;
        if (size < 0) pass.setVertexBuffer(slot, buf, offset);
        else pass.setVertexBuffer(slot, buf, offset, size);
        break;
      }
      case 6: { // SetIndexBuffer
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const buf = getGpu(dv.getInt32(pos, true)); pos += 4;
        const fmt = view[pos++] === 1 ? "uint32" : "uint16";
        const offset = dv.getFloat64(pos, true); pos += 8;
        const size = dv.getFloat64(pos, true); pos += 8;
        if (size < 0) pass.setIndexBuffer(buf, fmt, offset);
        else pass.setIndexBuffer(buf, fmt, offset, size);
        break;
      }
      case 7: { // SetViewport
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const x = dv.getFloat32(pos, true); pos += 4;
        const y = dv.getFloat32(pos, true); pos += 4;
        const w = dv.getFloat32(pos, true); pos += 4;
        const h = dv.getFloat32(pos, true); pos += 4;
        const minD = dv.getFloat32(pos, true); pos += 4;
        const maxD = dv.getFloat32(pos, true); pos += 4;
        pass.setViewport(x, y, w, h, minD, maxD);
        break;
      }
      case 8: { // SetScissorRect
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const x = dv.getUint32(pos, true); pos += 4;
        const y = dv.getUint32(pos, true); pos += 4;
        const w = dv.getUint32(pos, true); pos += 4;
        const h = dv.getUint32(pos, true); pos += 4;
        pass.setScissorRect(x, y, w, h);
        break;
      }
      case 9: { // SetBlendConstant
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const r = dv.getFloat64(pos, true); pos += 8;
        const g = dv.getFloat64(pos, true); pos += 8;
        const b = dv.getFloat64(pos, true); pos += 8;
        const a = dv.getFloat64(pos, true); pos += 8;
        pass.setBlendConstant({ r, g, b, a });
        break;
      }
      case 10: { // SetStencilReference
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const ref = dv.getUint32(pos, true); pos += 4;
        pass.setStencilReference(ref);
        break;
      }
      case 11: { // Draw
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const vc = dv.getUint32(pos, true); pos += 4;
        const ic = dv.getUint32(pos, true); pos += 4;
        const fv = dv.getUint32(pos, true); pos += 4;
        const fi = dv.getUint32(pos, true); pos += 4;
        pass.draw(vc, ic, fv, fi);
        break;
      }
      case 12: { // DrawIndexed
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const ic = dv.getUint32(pos, true); pos += 4;
        const instc = dv.getUint32(pos, true); pos += 4;
        const fi = dv.getUint32(pos, true); pos += 4;
        const bv = dv.getInt32(pos, true); pos += 4;
        const finst = dv.getUint32(pos, true); pos += 4;
        pass.drawIndexed(ic, instc, fi, bv, finst);
        break;
      }
      case 13: { // DrawIndirect
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const buf = getGpu(dv.getInt32(pos, true)); pos += 4;
        const offset = dv.getFloat64(pos, true); pos += 8;
        pass.drawIndirect(buf, offset);
        break;
      }
      case 14: { // DrawIndexedIndirect
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const buf = getGpu(dv.getInt32(pos, true)); pos += 4;
        const offset = dv.getFloat64(pos, true); pos += 8;
        pass.drawIndexedIndirect(buf, offset);
        break;
      }
      case 15: // MultiDrawIndirect
      case 16: { // MultiDrawIndexedIndirect
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const bufHandle = dv.getInt32(pos, true); pos += 4;
        const offset = dv.getFloat64(pos, true); pos += 8;
        const maxCount = dv.getUint32(pos, true); pos += 4;
        const countBufHandle = dv.getInt32(pos, true); pos += 4;
        const countOffset = dv.getFloat64(pos, true); pos += 8;
        replayMultiDraw(pass, op === 16, bufHandle, offset, maxCount, countBufHandle, countOffset);
        break;
      }
      case 17: { // ExecuteBundles
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const count = dv.getUint32(pos, true); pos += 4;
        const bundles = new Array(count);
        for (let i = 0; i < count; i++) {
          bundles[i] = getGpu(dv.getInt32(pos, true));
          pos += 4;
        }
        pass.executeBundles(bundles);
        break;
      }
      case 18: { // BeginOcclusionQuery
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const q = dv.getUint32(pos, true); pos += 4;
        pass.beginOcclusionQuery(q);
        break;
      }
      case 19: { // EndOcclusionQuery
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        pass.endOcclusionQuery();
        break;
      }
      case 20: { // DispatchWorkgroups
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const x = dv.getUint32(pos, true); pos += 4;
        const y = dv.getUint32(pos, true); pos += 4;
        const z = dv.getUint32(pos, true); pos += 4;
        pass.dispatchWorkgroups(x, y, z);
        break;
      }
      case 21: { // DispatchWorkgroupsIndirect
        const pass = resolveTarget(dv.getInt32(pos, true)); pos += 4;
        const buf = getGpu(dv.getInt32(pos, true)); pos += 4;
        const offset = dv.getFloat64(pos, true); pos += 8;
        pass.dispatchWorkgroupsIndirect(buf, offset);
        break;
      }
      case 22: { // EndPass
        const handle = dv.getInt32(pos, true); pos += 4;
        resolveTarget(handle).end();
        if (handle < 0) localPasses[-handle - 1] = undefined;
        break;
      }
      case 23: { // CopyBufferToBuffer
        const enc = getGpu(dv.getInt32(pos, true)); pos += 4;
        const src = getGpu(dv.getInt32(pos, true)); pos += 4;
        const srcOff = dv.getFloat64(pos, true); pos += 8;
        const dst = getGpu(dv.getInt32(pos, true)); pos += 4;
        const dstOff = dv.getFloat64(pos, true); pos += 8;
        const size = dv.getFloat64(pos, true); pos += 8;
        enc.copyBufferToBuffer(src, srcOff, dst, dstOff, size);
        break;
      }
      case 24: { // CopyBufferToTexture
        const enc = dv.getInt32(pos, true); pos += 4;
        const slen = dv.getInt32(pos, true); pos += 4;
        const json = decodeUtf8Slice(view, pos, slen); pos += slen;
        gpuEncoderCopyBufferToTexture(enc, json);
        break;
      }
      case 25: { // CopyTextureToBuffer
        const enc = dv.getInt32(pos, true); pos += 4;
        const slen = dv.getInt32(pos, true); pos += 4;
        const json = decodeUtf8Slice(view, pos, slen); pos += slen;
        gpuEncoderCopyTextureToBuffer(enc, json);
        break;
      }
      case 26: { // CopyTextureToTexture
        const enc = dv.getInt32(pos, true); pos += 4;
        const slen = dv.getInt32(pos, true); pos += 4;
        const json = decodeUtf8Slice(view, pos, slen); pos += slen;
        gpuEncoderCopyTextureToTexture(enc, json);
        break;
      }
      case 27: { // ClearBuffer
        const enc = getGpu(dv.getInt32(pos, true)); pos += 4;
        const buf = getGpu(dv.getInt32(pos, true)); pos += 4;
        const offset = dv.getFloat64(pos, true); pos += 8;
        const size = dv.getFloat64(pos, true); pos += 8;
        if (size < 0) enc.clearBuffer(buf, offset);
        else enc.clearBuffer(buf, offset, size);
        break;
      }
      case 28: { // ResolveQuerySet
        const enc = getGpu(dv.getInt32(pos, true)); pos += 4;
        const qs = getGpu(dv.getInt32(pos, true)); pos += 4;
        const first = dv.getUint32(pos, true); pos += 4;
        const count = dv.getUint32(pos, true); pos += 4;
        const dst = getGpu(dv.getInt32(pos, true)); pos += 4;
        const dstOff = dv.getFloat64(pos, true); pos += 8;
        enc.resolveQuerySet(qs, first, count, dst, dstOff);
        break;
      }
      case 29: { // PushDebugGroup
        const enc = getGpu(dv.getInt32(pos, true)); pos += 4;
        const slen = dv.getInt32(pos, true); pos += 4;
        const label = decodeUtf8Slice(view, pos, slen); pos += slen;
        enc.pushDebugGroup(label);
        break;
      }
      case 30: { // PopDebugGroup
        const enc = getGpu(dv.getInt32(pos, true)); pos += 4;
        enc.popDebugGroup();
        break;
      }
      case 31: { // InsertDebugMarker
        const enc = getGpu(dv.getInt32(pos, true)); pos += 4;
        const slen = dv.getInt32(pos, true); pos += 4;
        const label = decodeUtf8Slice(view, pos, slen); pos += slen;
        enc.insertDebugMarker(label);
        break;
      }
      case 32: { // SetLabel
        const handle = dv.getInt32(pos, true); pos += 4;
        const slen = dv.getInt32(pos, true); pos += 4;
        const label = decodeUtf8Slice(view, pos, slen); pos += slen;
        const obj = handle < 0 ? localPasses[-handle - 1] : tryGetGpu(handle);
        if (obj && "label" in obj) obj.label = label;
        break;
      }
      default:
        throw new Error(`Unknown browser GPU command opcode ${op} at offset ${pos - 1}.`);
    }
  }
}

export function gpuQueueSubmit(queueHandle, cmdBufferHandles) {
  getGpu(queueHandle).submit(Array.from(cmdBufferHandles, (h) => getGpu(h)));
}

export function gpuQueueWriteBuffer(queueHandle, bufHandle, bufferOffset, data) {
  getGpu(queueHandle).writeBuffer(getGpu(bufHandle), bufferOffset, unsharedBytes(data));
}

export function gpuQueueWriteTexture(queueHandle, descJson, data) {
  const raw = JSON.parse(descJson);
  const layout = { offset: raw.dataLayout.offset ?? 0 };
  if (raw.dataLayout.bytesPerRow !== undefined && raw.dataLayout.bytesPerRow !== null) {
    layout.bytesPerRow = raw.dataLayout.bytesPerRow;
  }
  if (raw.dataLayout.rowsPerImage !== undefined && raw.dataLayout.rowsPerImage !== null) {
    layout.rowsPerImage = raw.dataLayout.rowsPerImage;
  }
  getGpu(queueHandle).writeTexture(
    resolveTexelCopyTexture(raw.destination),
    unsharedBytes(data),
    layout,
    raw.size,
  );
}

export async function gpuQueueOnSubmittedWorkDone(queueHandle) {
  await getGpu(queueHandle).onSubmittedWorkDone();
}

// ---------------------------------------------------------------------------
// Canvas & Multi-Window with ResizeObserver + devicePixelRatio sync
// ---------------------------------------------------------------------------

const attachedCanvases = new Map();

function buildCanvasMetrics(entry, shownWidth, shownHeight, dpr) {
  const { canvas, syncDpr } = entry;
  const nextDpr = Number(dpr || 0);
  if (nextDpr > 0) entry.dpr = nextDpr;
  const effDpr = Number(entry.dpr || globalThis.devicePixelRatio || lastWorkerDpr || 1);
  const sw = Number(shownWidth || entry.shownWidth || 0);
  const sh = Number(shownHeight || entry.shownHeight || 0);
  if (syncDpr && sw > 0 && sh > 0) {
    const targetW = Math.max(1, Math.round(sw * effDpr));
    const targetH = Math.max(1, Math.round(sh * effDpr));
    if (canvas.width !== targetW) canvas.width = targetW;
    if (canvas.height !== targetH) canvas.height = targetH;
  }
  entry.shownWidth = sw;
  entry.shownHeight = sh;
  const scaleFactor = sw > 0 ? canvas.width / sw : effDpr;
  const metrics = {
    contextHandle: entry.contextHandle,
    width: canvas.width >>> 0,
    height: canvas.height >>> 0,
    shownWidth: sw,
    scaleFactor: Number.isFinite(scaleFactor) && scaleFactor > 0 ? scaleFactor : 1,
    devicePixelRatio: effDpr,
  };
  entry.metrics = metrics;
  entry.metricsJson = JSON.stringify(metrics);
  return entry.metricsJson;
}

function updateCanvasMetricsFromHint(entry, shownWidth, shownHeight, dpr, notify) {
  const prev = entry.metrics;
  const json = buildCanvasMetrics(entry, shownWidth, shownHeight, dpr);
  const cur = entry.metrics;
  if (notify && entry.onResize &&
      (!prev || prev.width !== cur.width || prev.height !== cur.height ||
       prev.scaleFactor !== cur.scaleFactor || prev.devicePixelRatio !== cur.devicePixelRatio)) {
    entry.onResize(json);
  }
  return json;
}

function measureCanvasMetrics(entry, notify = false) {
  const rect = entry.canvas.getBoundingClientRect?.();
  const sw = rect ? Number(rect.width || entry.shownWidth || 0) : entry.shownWidth;
  const sh = rect ? Number(rect.height || entry.shownHeight || 0) : entry.shownHeight;
  return updateCanvasMetricsFromHint(entry, sw, sh, globalThis.devicePixelRatio, notify);
}

export function canvasAttach(windowId, selectorOrId, syncDpr) {
  canvasDetach(windowId);
  const canvas = resolveCanvas(selectorOrId, windowId);
  if (!canvas) throw new Error(`Canvas "${selectorOrId}" was not found for window "${windowId}".`);
  const ctx = canvas.getContext?.("webgpu") ?? null;
  const contextHandle = ctx ? allocGpu(ctx) : 0;
  const hint = offscreenHints.get(windowId) ?? offscreenHints.get(selectorOrId);
  const entry = {
    canvas,
    ctx,
    contextHandle,
    syncDpr: Boolean(syncDpr),
    shownWidth: hint?.shownWidth ?? 0,
    shownHeight: hint?.shownHeight ?? 0,
    dpr: hint?.dpr ?? 0,
    metrics: null,
    metricsJson: "",
    onResize: null,
    observer: null,
    onWinResize: null,
    view: null,
  };
  const offscreen = isOffscreenCanvas(canvas);
  if (!offscreen && typeof globalThis.ResizeObserver === "function") {
    const observer = new globalThis.ResizeObserver((entries) => {
      const box = entries?.[0]?.contentRect;
      if (box) {
        updateCanvasMetricsFromHint(entry, box.width, box.height, globalThis.devicePixelRatio, true);
      } else {
        measureCanvasMetrics(entry, true);
      }
    });
    observer.observe(canvas);
    entry.observer = observer;
  }
  const view = canvas.ownerDocument?.defaultView;
  if (view?.addEventListener) {
    entry.onWinResize = () => measureCanvasMetrics(entry, true);
    entry.view = view;
    view.addEventListener("resize", entry.onWinResize, { passive: true });
  }
  attachedCanvases.set(windowId, entry);
  return measureCanvasMetrics(entry, false);
}

export function canvasSetResizeCallback(windowId, callback) {
  const entry = attachedCanvases.get(windowId);
  if (entry) entry.onResize = typeof callback === "function" ? callback : null;
}

export function canvasGetMetrics(windowId) {
  const entry = attachedCanvases.get(windowId);
  if (!entry) {
    return JSON.stringify({
      contextHandle: 0,
      width: 0,
      height: 0,
      shownWidth: 0,
      scaleFactor: 1,
      devicePixelRatio: Number(globalThis.devicePixelRatio || lastWorkerDpr || 1),
    });
  }
  const dpr = Number(globalThis.devicePixelRatio || entry.dpr || lastWorkerDpr || 1);
  if (!entry.metrics ||
      entry.metrics.width !== (entry.canvas.width >>> 0) ||
      entry.metrics.height !== (entry.canvas.height >>> 0) ||
      entry.metrics.devicePixelRatio !== dpr) {
    if (!entry.observer && !isOffscreenCanvas(entry.canvas)) {
      return measureCanvasMetrics(entry, false);
    }
    return buildCanvasMetrics(entry, entry.shownWidth, entry.shownHeight, dpr);
  }
  return entry.metricsJson;
}

export function canvasSetSize(windowId, width, height) {
  const entry = attachedCanvases.get(windowId);
  if (!entry) return;
  entry.canvas.width = Math.max(0, width | 0);
  entry.canvas.height = Math.max(0, height | 0);
  buildCanvasMetrics(entry, entry.shownWidth, entry.shownHeight, globalThis.devicePixelRatio || entry.dpr);
}

export function canvasDetach(windowId) {
  const entry = attachedCanvases.get(windowId);
  if (!entry) return;
  attachedCanvases.delete(windowId);
  entry.onResize = null;
  entry.observer?.disconnect();
  if (entry.view && entry.onWinResize) {
    entry.view.removeEventListener?.("resize", entry.onWinResize);
  }
  if (entry.contextHandle) disposeOffscreenBackbuffer(entry.contextHandle);
  if (entry.ctx) {
    try { entry.ctx.unconfigure(); } catch {}
  }
  if (entry.contextHandle) gpuRelease(entry.contextHandle);
}

// Persistent device-owned backbuffers for OffscreenCanvas contexts so cross-turn proxied
// JSImport calls in multithreaded WebAssembly never submit against an expired swapchain texture.
const offscreenBackbuffers = new Map();

function disposeOffscreenBackbuffer(ctxHandle) {
  const state = offscreenBackbuffers.get(ctxHandle);
  if (!state) return;
  offscreenBackbuffers.delete(ctxHandle);
  if (state.tex) {
    try { state.tex.destroy(); } catch {}
    state.tex = null;
  }
}

function isManagedOffscreenBackbuffer(tex) {
  for (const state of offscreenBackbuffers.values()) {
    if (state.tex === tex) return true;
  }
  return false;
}

function ensureOffscreenBackbuffer(state) {
  const w = Math.max(1, (state.ctx.canvas?.width >>> 0) || 1);
  const h = Math.max(1, (state.ctx.canvas?.height >>> 0) || 1);
  if (state.tex && state.width === w && state.height === h) return state.tex;
  if (state.tex) {
    try { state.tex.destroy(); } catch {}
  }
  const copySrc = globalThis.GPUTextureUsage?.COPY_SRC ?? 1;
  const desc = {
    label: "icicle.offscreen.backbuffer",
    size: [w, h, 1],
    format: state.format,
    usage: state.usage | copySrc,
  };
  if (state.viewFormats) desc.viewFormats = state.viewFormats;
  state.tex = state.device.createTexture(desc);
  state.width = w;
  state.height = h;
  return state.tex;
}

export function gpuCanvasConfigure(ctxHandle, descJson) {
  const ctx = getGpu(ctxHandle);
  const raw = JSON.parse(descJson);
  if (ctx.canvas && raw.width > 0 && raw.height > 0) {
    if (ctx.canvas.width !== raw.width) ctx.canvas.width = raw.width;
    if (ctx.canvas.height !== raw.height) ctx.canvas.height = raw.height;
  }
  const useBackbuffer = isOffscreenCanvas(ctx.canvas);
  const copyDst = globalThis.GPUTextureUsage?.COPY_DST ?? 2;
  const cfg = {
    device: getGpu(raw.device),
    format: raw.format,
    usage: useBackbuffer ? (raw.usage | copyDst) : raw.usage,
    alphaMode: raw.alphaMode ?? "opaque",
  };
  if (Array.isArray(raw.viewFormats) && raw.viewFormats.length > 0) {
    cfg.viewFormats = raw.viewFormats;
  }
  disposeOffscreenBackbuffer(ctxHandle);
  ctx.configure(cfg);
  if (useBackbuffer) {
    offscreenBackbuffers.set(ctxHandle, {
      ctx,
      device: cfg.device,
      format: cfg.format,
      usage: raw.usage,
      viewFormats: cfg.viewFormats,
      tex: null,
      width: 0,
      height: 0,
      dirty: false,
    });
  }
}

export function gpuCanvasUnconfigure(ctxHandle) {
  disposeOffscreenBackbuffer(ctxHandle);
  const ctx = tryGetGpu(ctxHandle);
  if (ctx) ctx.unconfigure();
}

export function gpuCanvasGetCurrentTexture(ctxHandle) {
  const state = offscreenBackbuffers.get(ctxHandle);
  if (state) {
    const tex = ensureOffscreenBackbuffer(state);
    state.dirty = true;
    const copySrc = globalThis.GPUTextureUsage?.COPY_SRC ?? 1;
    return JSON.stringify({
      handle: allocGpu(tex),
      width: state.width,
      height: state.height,
      format: String(state.format),
      usage: Number(tex.usage ?? (state.usage | copySrc)),
    });
  }
  const tex = getGpu(ctxHandle).getCurrentTexture();
  return JSON.stringify({
    handle: allocGpu(tex),
    width: tex.width >>> 0,
    height: tex.height >>> 0,
    format: String(tex.format),
    usage: Number(tex.usage),
  });
}

export function gpuCanvasPresent(ctxHandle) {
  const state = offscreenBackbuffers.get(ctxHandle);
  if (!state || !state.dirty || !state.tex) return;
  state.dirty = false;
  const swap = state.ctx.getCurrentTexture();
  const cw = Math.min(state.width, swap.width >>> 0);
  const ch = Math.min(state.height, swap.height >>> 0);
  if (cw === 0 || ch === 0) return;
  const enc = state.device.createCommandEncoder({ label: "icicle.offscreen.present" });
  enc.copyTextureToTexture(
    { texture: state.tex },
    { texture: swap },
    { width: cw, height: ch, depthOrArrayLayers: 1 },
  );
  state.device.queue.submit([enc.finish()]);
}

// ---------------------------------------------------------------------------
// DOM Input, IME, Clipboard, Touch, Gamepad, Drop, Cursor, PointerLock
// ---------------------------------------------------------------------------

function buttonBit(button) {
  return BUTTON_BITS[button] ?? (1 << button);
}

function wheelNotches(delta, deltaMode) {
  const per = deltaMode === 1 ? LINES_PER_NOTCH : deltaMode === 2 ? 1 : PIXELS_PER_NOTCH;
  return delta === 0 ? 0 : -delta / per;
}

function modifiersOf(event) {
  return (
    (event.shiftKey ? 1 : 0) |
    (event.ctrlKey ? 2 : 0) |
    (event.altKey ? 4 : 0) |
    (event.metaKey ? 8 : 0)
  );
}

function createHeldTracker() {
  const keys = new Map();
  const pointers = new Map();
  return {
    track(ev) {
      if (ev.kind === "key") {
        const id = `${ev.window}\0${ev.code}`;
        if (ev.phase === "down") {
          keys.set(id, ev);
          return true;
        }
        return keys.delete(id);
      }
      if (ev.kind === "pointer") {
        const id = `${ev.window}\0${ev.pointerId}`;
        if (ev.phase === "move") {
          if (pointers.has(id)) pointers.set(id, ev);
          return true;
        }
        if (ev.phase === "down") {
          pointers.set(id, ev);
          return true;
        }
        if (ev.phase === "cancel") {
          pointers.delete(id);
          return true;
        }
        if (ev.phase === "up") {
          if (!pointers.has(id)) return false;
          if (ev.buttons !== 0) pointers.set(id, ev);
          else pointers.delete(id);
          return true;
        }
      }
      return true;
    },
    release(windowId, keysOnly = false) {
      const out = [];
      for (const [id, ke] of [...keys]) {
        if (ke.window !== windowId) continue;
        keys.delete(id);
        out.push({ ...ke, phase: "up", repeat: false, modifiers: 0 });
      }
      if (!keysOnly) {
        for (const [id, pe] of [...pointers]) {
          if (pe.window !== windowId) continue;
          pointers.delete(id);
          out.push({
            kind: "pointer",
            window: windowId,
            phase: "cancel",
            pointerId: pe.pointerId,
            x: pe.x,
            y: pe.y,
            button: pe.button,
            buttons: 0,
            modifiers: 0,
          });
        }
      }
      return out;
    },
  };
}

function createGamepadDiffTracker() {
  const prev = new Map();
  return {
    hasConnected: () => prev.size > 0,
    diff(windowId, snapshots) {
      const out = [];
      const seen = new Set();
      for (const snap of snapshots) {
        seen.add(snap.gamepadId);
        const old = prev.get(snap.gamepadId);
        let changed = !old || old.buttons !== snap.buttons;
        if (!changed) {
          for (let i = 0; i < 6; i++) {
            if (Math.abs(old.axes[i] - snap.axes[i]) > AXIS_EPSILON) {
              changed = true;
              break;
            }
          }
        }
        if (changed) {
          prev.set(snap.gamepadId, { buttons: snap.buttons, axes: [...snap.axes] });
          out.push({
            kind: "gamepad",
            window: windowId,
            gamepadId: snap.gamepadId,
            connected: true,
            buttons: snap.buttons,
            axes: [...snap.axes],
          });
        }
      }
      for (const oldId of [...prev.keys()]) {
        if (seen.has(oldId)) continue;
        prev.delete(oldId);
        out.push({
          kind: "gamepad",
          window: windowId,
          gamepadId: oldId,
          connected: false,
          buttons: 0,
          axes: [0, 0, 0, 0, 0, 0],
        });
      }
      return out;
    },
  };
}

const inputWindows = new Map();
const readyInputEvents = [];
let recentPaste = null;

export function inputAttach(windowId, selectorOrId) {
  inputDetach(windowId);
  const canvas = resolveCanvas(selectorOrId, windowId);
  if (!canvas) throw new Error(`Canvas "${selectorOrId}" was not found for input window "${windowId}".`);

  if (typeof canvas.getAttribute === "function" && canvas.getAttribute("tabindex") === null) {
    canvas.setAttribute?.("tabindex", "0");
  }

  const pending = [];
  const cleanups = [];
  const held = createHeldTracker();
  const gamepads = createGamepadDiffTracker();
  let flushScheduled = false;
  let disposed = false;
  let composing = false;
  let imeOn = false;
  let pasteKey = false;
  let textarea = null;
  let lastPointer = [0, 0];
  let lockPoint = null;

  const scheduleFlush =
    typeof globalThis.requestAnimationFrame === "function"
      ? (fn) => globalThis.requestAnimationFrame(fn)
      : (fn) => queueMicrotask(fn);

  const pollGamepads = () => {
    if (typeof navigator?.getGamepads !== "function") return;
    let list;
    try { list = navigator.getGamepads(); } catch { return; }
    const snapshots = [];
    for (let i = 0; i < list.length; i++) {
      const gp = list[i];
      if (!gp?.connected) continue;
      let buttons = 0;
      for (const [w3cIdx, bit] of W3C_BUTTON_MAP) {
        if (gp.buttons[w3cIdx]?.pressed) buttons |= bit;
      }
      snapshots.push({
        gamepadId: gp.index ?? i,
        buttons,
        axes: [
          gp.axes[0] ?? 0,
          gp.axes[1] ?? 0,
          gp.axes[2] ?? 0,
          gp.axes[3] ?? 0,
          gp.buttons[6]?.value ?? 0,
          gp.buttons[7]?.value ?? 0,
        ],
      });
    }
    const changed = gamepads.diff(windowId, snapshots);
    if (changed.length > 0) pending.push(...changed);
  };

  const ensureFlush = () => {
    if (disposed || flushScheduled) return;
    flushScheduled = true;
    scheduleFlush(flush);
  };

  const flush = () => {
    flushScheduled = false;
    if (disposed) return;
    pollGamepads();
    if (pending.length > 0) {
      readyInputEvents.push(...pending.splice(0, pending.length));
    }
    if (!disposed && typeof globalThis.requestAnimationFrame === "function" && gamepads.hasConnected()) {
      ensureFlush();
    }
  };

  const send = (ev) => {
    if (disposed) return;
    pending.push(ev);
    ensureFlush();
  };
  const enqueue = (ev) => {
    if (held.track(ev)) send(ev);
  };

  let cachedRect = { left: 0, top: 0, width: 0, height: 0 };
  let rectDirty = true;
  const markRectDirty = () => { rectDirty = true; };
  const canObserveRect = !isOffscreenCanvas(canvas) && typeof globalThis.ResizeObserver === "function";
  if (canObserveRect) {
    const ro = new globalThis.ResizeObserver(markRectDirty);
    ro.observe(canvas);
    cleanups.push(() => ro.disconnect());
  }
  const shown = () => {
    if (rectDirty || !canObserveRect) {
      const r = canvas.getBoundingClientRect?.();
      if (r) {
        cachedRect = { left: Number(r.left || 0), top: Number(r.top || 0), width: Number(r.width || 0), height: Number(r.height || 0) };
      } else {
        const attached = attachedCanvases.get(windowId);
        const hint = offscreenHints.get(windowId) ?? offscreenHints.get(selectorOrId);
        cachedRect = {
          left: 0,
          top: 0,
          width: Number(attached?.shownWidth || hint?.shownWidth || 0),
          height: Number(attached?.shownHeight || hint?.shownHeight || 0),
        };
      }
      rectDirty = false;
    }
    const sx = cachedRect.width > 0 ? canvas.width / cachedRect.width : 1;
    const sy = cachedRect.height > 0 ? canvas.height / cachedRect.height : 1;
    return { left: cachedRect.left, top: cachedRect.top, width: cachedRect.width, sx, sy };
  };
  const pointOf = (e) => {
    const { left, top, sx, sy } = shown();
    return [(Number(e.clientX ?? 0) - left) * sx, (Number(e.clientY ?? 0) - top) * sy];
  };

  const listen = (target, type, handler, options) => {
    if (!target?.addEventListener) return;
    target.addEventListener(type, handler, options);
    cleanups.push(() => target.removeEventListener?.(type, handler, options));
  };

  const pointerEvent = (phase, e) => {
    const locked = lockPoint !== null && canvas.ownerDocument?.pointerLockElement === canvas;
    const { left, top, sx, sy } = shown();
    if (!locked) {
      lastPointer = [(Number(e.clientX ?? 0) - left) * sx, (Number(e.clientY ?? 0) - top) * sy];
    }
    const [x, y] = locked && lockPoint ? lockPoint : lastPointer;
    enqueue({
      kind: "pointer",
      window: windowId,
      phase,
      pointerId: Number(e.pointerId ?? 1),
      x,
      y,
      button: Number(e.button ?? 0),
      buttons: Number(e.buttons ?? 0),
      modifiers: modifiersOf(e),
      ...(locked ? { dx: Number(e.movementX ?? 0) * sx, dy: Number(e.movementY ?? 0) * sy } : {}),
    });
  };

  const setPointerLock = (locked) => {
    const doc = canvas.ownerDocument;
    if (locked) {
      lockPoint = lastPointer;
      Promise.resolve(canvas.requestPointerLock?.()).catch(() => {});
      return;
    }
    lockPoint = null;
    if (doc?.pointerLockElement === canvas) doc.exitPointerLock?.();
  };

  const keyEvent = (phase, e) => {
    pasteKey = phase === "down" && e.ctrlKey === true && String(e.key).toLowerCase() === "v";
    if (e.isComposing || e.keyCode === 229) return;
    enqueue({
      kind: "key",
      window: windowId,
      phase,
      code: String(e.code ?? ""),
      key: String(e.key ?? ""),
      repeat: Boolean(e.repeat),
      modifiers: modifiersOf(e),
    });
  };

  const pasteEvent = (e) => {
    const data = e.clipboardData;
    if (!pasteKey || !data) return;
    e.preventDefault?.();
    recentPaste = { text: data.getData("text/plain"), at: perfNow() };
  };

  const release = (keysOnly = false) => {
    for (const ev of held.release(windowId, keysOnly)) send(ev);
  };

  const blurEvent = (e) => {
    if (e.relatedTarget !== canvas && (textarea === null || e.relatedTarget !== textarea)) {
      release(true);
    }
  };

  const ensureTextarea = () => {
    if (textarea !== null) return textarea;
    const doc = canvas.ownerDocument;
    if (!doc) return null;
    const el = doc.createElement("textarea");
    el.style.position = "fixed";
    el.style.opacity = "0";
    el.style.pointerEvents = "none";
    el.style.border = "0";
    el.style.padding = "0";
    el.style.margin = "0";
    el.style.resize = "none";
    el.style.zIndex = "-1";
    doc.body?.appendChild(el);

    listen(el, "compositionstart", (e) => {
      composing = true;
      enqueue({ kind: "ime", window: windowId, phase: "start", text: String(e.data ?? "") });
    });
    listen(el, "compositionupdate", (e) => {
      composing = true;
      const text = String(e.data ?? "");
      enqueue({ kind: "ime", window: windowId, phase: "update", text, cursor: text.length });
    });
    listen(el, "compositionend", (e) => {
      const text = composing ? String(e.data ?? "") : "";
      composing = false;
      enqueue({
        kind: "ime",
        window: windowId,
        phase: text.length > 0 ? "commit" : "cancel",
        text,
      });
      el.value = "";
    });
    listen(el, "input", (e) => {
      if (composing || e.isComposing) return;
      const text = typeof e.data === "string" ? e.data : el.value;
      if (text.length > 0) enqueue({ kind: "text", window: windowId, text });
      el.value = "";
    });
    listen(el, "keydown", (e) => keyEvent("down", e));
    listen(el, "keyup", (e) => keyEvent("up", e));
    listen(el, "paste", pasteEvent);
    listen(el, "blur", blurEvent);
    textarea = el;
    return el;
  };

  const applyImeState = (active, x, y, width, height) => {
    const wasOn = imeOn;
    imeOn = Boolean(active);
    if (!imeOn) {
      composing = false;
      if (textarea) {
        if (canvas.ownerDocument?.activeElement === textarea) {
          canvas.focus?.({ preventScroll: true });
        }
        textarea.blur();
        textarea.value = "";
        textarea.style.left = "-9999px";
        textarea.style.top = "-9999px";
      }
      return;
    }
    const el = ensureTextarea();
    if (!el) return;
    const { left, top, sx, sy } = shown();
    el.style.left = `${Math.round(left + x / sx)}px`;
    el.style.top = `${Math.round(top + y / sy)}px`;
    el.style.width = `${Math.max(1, Math.round(width / sx))}px`;
    el.style.height = `${Math.max(1, Math.round(height / sy))}px`;
    if (!composing) el.value = "";
    const { activeElement: activeEl, body } = canvas.ownerDocument ?? {};
    if (!wasOn || !activeEl || activeEl === body || activeEl === canvas) el.focus();
  };

  const onPointerMove = (e) => {
    const button = Number(e.button ?? -1);
    if (button < 0) pointerEvent("move", e);
    else pointerEvent(Number(e.buttons ?? 0) & buttonBit(button) ? "down" : "up", e);
  };
  const onWheel = (e) => {
    const [x, y] = pointOf(e);
    enqueue({
      kind: "wheel",
      window: windowId,
      x,
      y,
      dx: wheelNotches(Number(e.deltaX ?? 0), Number(e.deltaMode ?? 0)),
      dy: wheelNotches(Number(e.deltaY ?? 0), Number(e.deltaMode ?? 0)),
      modifiers: modifiersOf(e),
    });
  };
  listen(canvas, "pointerdown", (e) => {
    pointerEvent("down", e);
    try { canvas.setPointerCapture?.(Number(e.pointerId ?? 1)); } catch {}
  });
  listen(canvas, "pointermove", onPointerMove);
  listen(canvas, "pointerup", (e) => pointerEvent("up", e));
  listen(canvas, "pointercancel", (e) => pointerEvent("cancel", e));
  listen(canvas, "mouseup", (e) => {
    if (Number(e.button ?? 0) >= 3) e.preventDefault?.();
  });
  listen(canvas, "wheel", onWheel);
  listen(canvas, "dragover", (e) => e.preventDefault?.());
  listen(canvas, "drop", (e) => {
    e.preventDefault?.();
    const files = e.dataTransfer?.files;
    if (!files || files.length === 0) return;
    const [x, y] = pointOf(e);
    send({
      kind: "drop",
      window: windowId,
      x,
      y,
      paths: Array.from(files, (f) => f.name),
    });
  });
  listen(canvas, "keydown", (e) => keyEvent("down", e));
  listen(canvas, "keyup", (e) => keyEvent("up", e));
  listen(canvas, "paste", pasteEvent);
  listen(canvas, "blur", blurEvent);
  listen(canvas, "focus", () => {
    if (imeOn) textarea?.focus();
  });

  const touchEvent = (phase, e) => {
    const changed = e.changedTouches;
    if (!changed || changed.length === 0) return;
    const { left, top, sx, sy } = shown();
    for (let i = 0; i < changed.length; i++) {
      const t = changed[i];
      if (!t) continue;
      const x = (Number(t.clientX ?? 0) - left) * sx;
      const y = (Number(t.clientY ?? 0) - top) * sy;
      enqueue({ kind: "touch", window: windowId, phase, touchId: Number(t.identifier ?? i), x, y });
    }
  };
  listen(canvas, "touchstart", (e) => touchEvent("start", e));
  listen(canvas, "touchmove", (e) => touchEvent("move", e));
  listen(canvas, "touchend", (e) => touchEvent("end", e));
  listen(canvas, "touchcancel", (e) => touchEvent("cancel", e));

  const view = canvas.ownerDocument?.defaultView;
  if (view) {
    listen(view, "resize", markRectDirty, { passive: true });
    listen(view, "scroll", markRectDirty, { capture: true, passive: true });
    listen(view, "focus", () => send({ kind: "focus", window: windowId, focused: true }));
    listen(view, "blur", () => {
      release();
      send({ kind: "focus", window: windowId, focused: false });
    });
    listen(view, "gamepadconnected", () => {
      pollGamepads();
      if (pending.length > 0 || gamepads.hasConnected()) ensureFlush();
    });
    listen(view, "gamepaddisconnected", () => {
      pollGamepads();
      if (pending.length > 0) ensureFlush();
    });
  }

  inputWindows.set(windowId, {
    flush,
    applyImeState,
    dispatchForwarded(e) {
      switch (e.type) {
        case "pointerdown": pointerEvent("down", e); break;
        case "pointermove": onPointerMove(e); break;
        case "pointerup": pointerEvent("up", e); break;
        case "pointercancel": pointerEvent("cancel", e); break;
        case "wheel": onWheel(e); break;
        case "keydown": keyEvent("down", e); break;
        case "keyup": keyEvent("up", e); break;
        case "blur": release(); send({ kind: "focus", window: windowId, focused: false }); break;
        case "focus": send({ kind: "focus", window: windowId, focused: true }); break;
      }
    },
    setCursor(cursor) {
      if (canvas.style) canvas.style.cursor = cursor;
    },
    setPointerLock,
    dispose() {
      if (disposed) return;
      setPointerLock(false);
      disposed = true;
      pending.length = 0;
      for (const cleanup of cleanups.splice(0)) cleanup();
      textarea?.remove();
      textarea = null;
    },
  });
}

export function inputDetach(windowId) {
  const handle = inputWindows.get(windowId);
  if (!handle) return;
  inputWindows.delete(windowId);
  handle.dispose();
}

export function inputDrainJson() {
  for (const handle of inputWindows.values()) handle.flush();
  if (readyInputEvents.length === 0) return "[]";
  return JSON.stringify(readyInputEvents.splice(0, readyInputEvents.length));
}

let inputBinBuf = new Uint8Array(4096);
let inputBinDv = new DataView(inputBinBuf.buffer);
let stashedInputBinLen = 0;

function ensureInputBin(pos, add) {
  const needed = pos + add;
  if (needed <= inputBinBuf.byteLength) return;
  let next = inputBinBuf.byteLength;
  while (next < needed) next *= 2;
  const grown = new Uint8Array(next);
  grown.set(inputBinBuf.subarray(0, pos));
  inputBinBuf = grown;
  inputBinDv = new DataView(inputBinBuf.buffer);
}

function writeInputBinStr(pos, value) {
  const str = String(value ?? "");
  const maxBytes = str.length * 3;
  ensureInputBin(pos, 4 + maxBytes);
  const { written } = textEncoder.encodeInto(str, inputBinBuf.subarray(pos + 4));
  inputBinDv.setInt32(pos, written, true);
  return pos + 4 + written;
}

export function encodeInputEventsBin(events) {
  let pos = 0;
  for (let i = 0; i < events.length; i++) {
    const ev = events[i];
    if (!ev) continue;
    switch (ev.kind) {
      case "pointer": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 1;
        pos = writeInputBinStr(pos, ev.window);
        const hasDelta = typeof ev.dx === "number" && typeof ev.dy === "number";
        ensureInputBin(pos, hasDelta ? 50 : 34);
        inputBinBuf[pos++] = ev.phase === "down" ? 1 : ev.phase === "up" ? 2 : ev.phase === "cancel" ? 3 : 0;
        inputBinBuf[pos++] = hasDelta ? 1 : 0;
        inputBinDv.setInt32(pos, ev.pointerId ?? 1, true); pos += 4;
        inputBinDv.setFloat64(pos, ev.x ?? 0, true); pos += 8;
        inputBinDv.setFloat64(pos, ev.y ?? 0, true); pos += 8;
        inputBinDv.setInt32(pos, ev.button ?? 0, true); pos += 4;
        inputBinDv.setInt32(pos, ev.buttons ?? 0, true); pos += 4;
        inputBinDv.setInt32(pos, ev.modifiers ?? 0, true); pos += 4;
        if (hasDelta) {
          inputBinDv.setFloat64(pos, ev.dx, true); pos += 8;
          inputBinDv.setFloat64(pos, ev.dy, true); pos += 8;
        }
        break;
      }
      case "wheel": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 2;
        pos = writeInputBinStr(pos, ev.window);
        ensureInputBin(pos, 36);
        inputBinDv.setFloat64(pos, ev.x ?? 0, true); pos += 8;
        inputBinDv.setFloat64(pos, ev.y ?? 0, true); pos += 8;
        inputBinDv.setFloat64(pos, ev.dx ?? 0, true); pos += 8;
        inputBinDv.setFloat64(pos, ev.dy ?? 0, true); pos += 8;
        inputBinDv.setInt32(pos, ev.modifiers ?? 0, true); pos += 4;
        break;
      }
      case "key": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 3;
        pos = writeInputBinStr(pos, ev.window);
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = ev.phase === "up" ? 1 : 0;
        pos = writeInputBinStr(pos, ev.code);
        pos = writeInputBinStr(pos, ev.key);
        ensureInputBin(pos, 5);
        inputBinBuf[pos++] = ev.repeat ? 1 : 0;
        inputBinDv.setInt32(pos, ev.modifiers ?? 0, true); pos += 4;
        break;
      }
      case "text": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 4;
        pos = writeInputBinStr(pos, ev.window);
        pos = writeInputBinStr(pos, ev.text);
        break;
      }
      case "ime": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 5;
        pos = writeInputBinStr(pos, ev.window);
        const hasCursor = typeof ev.cursor === "number";
        ensureInputBin(pos, hasCursor ? 6 : 2);
        inputBinBuf[pos++] = ev.phase === "start" ? 0 : ev.phase === "update" ? 1 : ev.phase === "commit" ? 2 : 3;
        inputBinBuf[pos++] = hasCursor ? 1 : 0;
        if (hasCursor) {
          inputBinDv.setInt32(pos, ev.cursor | 0, true); pos += 4;
        }
        pos = writeInputBinStr(pos, ev.text);
        break;
      }
      case "drop": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 6;
        pos = writeInputBinStr(pos, ev.window);
        const paths = Array.isArray(ev.paths) ? ev.paths : [];
        ensureInputBin(pos, 20);
        inputBinDv.setFloat64(pos, ev.x ?? 0, true); pos += 8;
        inputBinDv.setFloat64(pos, ev.y ?? 0, true); pos += 8;
        inputBinDv.setInt32(pos, paths.length, true); pos += 4;
        for (let j = 0; j < paths.length; j++) pos = writeInputBinStr(pos, paths[j]);
        break;
      }
      case "focus": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 7;
        pos = writeInputBinStr(pos, ev.window);
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = ev.focused ? 1 : 0;
        break;
      }
      case "gamepad": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 8;
        pos = writeInputBinStr(pos, ev.window);
        ensureInputBin(pos, 33);
        inputBinDv.setInt32(pos, ev.gamepadId ?? 0, true); pos += 4;
        inputBinBuf[pos++] = ev.connected ? 1 : 0;
        inputBinDv.setInt32(pos, ev.buttons ?? 0, true); pos += 4;
        const axes = ev.axes ?? [];
        for (let j = 0; j < 6; j++) {
          inputBinDv.setFloat32(pos, Number(axes[j] ?? 0), true);
          pos += 4;
        }
        break;
      }
      case "touch": {
        ensureInputBin(pos, 1);
        inputBinBuf[pos++] = 9;
        pos = writeInputBinStr(pos, ev.window);
        ensureInputBin(pos, 21);
        inputBinBuf[pos++] = ev.phase === "start" ? 0 : ev.phase === "move" ? 1 : ev.phase === "end" ? 2 : 3;
        inputBinDv.setInt32(pos, ev.touchId ?? 0, true); pos += 4;
        inputBinDv.setFloat64(pos, ev.x ?? 0, true); pos += 8;
        inputBinDv.setFloat64(pos, ev.y ?? 0, true); pos += 8;
        break;
      }
      default:
        break;
    }
  }
  return pos;
}

export function inputDrainBin(destView) {
  const dest = asByteView(destView);
  let len = stashedInputBinLen;
  if (len === 0) {
    for (const handle of inputWindows.values()) handle.flush();
    if (readyInputEvents.length === 0) return 0;
    len = encodeInputEventsBin(readyInputEvents);
    readyInputEvents.length = 0;
  }
  if (len > dest.byteLength) {
    stashedInputBinLen = len;
    return -len;
  }
  dest.set(inputBinBuf.subarray(0, len));
  stashedInputBinLen = 0;
  return len;
}

export function inputSetImeState(windowId, active, x, y, width, height) {
  inputWindows.get(windowId)?.applyImeState(active, x, y, width, height);
}

export function inputSetCursor(windowId, cursor) {
  inputWindows.get(windowId)?.setCursor(cursor);
}

export function inputSetPointerLock(windowId, locked) {
  inputWindows.get(windowId)?.setPointerLock(Boolean(locked));
}

export function inputTakeRecentPaste(maxAgeMs) {
  const paste = recentPaste;
  recentPaste = null;
  if (!paste) return null;
  return perfNow() - paste.at < maxAgeMs ? paste.text : null;
}

export async function clipboardReadText() {
  const clip = typeof navigator !== "undefined" ? navigator.clipboard : undefined;
  if (!clip) throw new Error("Only a page in a secure context has the clipboard.");
  return await clip.readText();
}

export async function clipboardWriteText(text) {
  recentPaste = null;
  const clip = typeof navigator !== "undefined" ? navigator.clipboard : undefined;
  if (!clip) throw new Error("Only a page in a secure context has the clipboard.");
  await clip.writeText(text);
}

// ---------------------------------------------------------------------------
// Web Audio Bridge (lazy AudioContext, autoplay unlock, pendingPlays, HRTF)
// ---------------------------------------------------------------------------

let nextAudioId = 1;
const audioInstances = new Map();

export function audioCreate() {
  const id = nextAudioId++;
  let ctx = undefined;
  let masterGain = undefined;
  let closed = false;
  const decodedClips = new Map();
  const decodingClips = new Map();
  const voices = new Map();
  const pendingPlays = new Map();

  function getState() {
    if (closed) return "closed";
    if (!ctx) return typeof globalThis.AudioContext === "function" ? "suspended" : "headless";
    if (ctx.state === "running") return "running";
    if (ctx.state === "closed") return "closed";
    return "suspended";
  }

  function ensureContext() {
    if (closed) return undefined;
    if (!ctx) {
      const Ctor = globalThis.AudioContext;
      if (typeof Ctor !== "function") return undefined;
      try {
        ctx = new Ctor();
        masterGain = ctx.createGain();
        masterGain.gain.value = 1;
        masterGain.connect(ctx.destination);
      } catch {
        ctx = undefined;
      }
    }
    return ctx;
  }

  function stopVoice(voiceId) {
    pendingPlays.delete(voiceId);
    const active = voices.get(voiceId);
    if (!active) return;
    voices.delete(voiceId);
    try { active.source.stop(); } catch {}
    try {
      active.source.disconnect();
      active.gain.disconnect();
      active.panner?.disconnect();
    } catch {}
  }

  function startVoiceNow(voiceId, params, buffer) {
    const audio = ensureContext();
    if (!audio || !masterGain) return;
    stopVoice(voiceId);
    const source = audio.createBufferSource();
    source.buffer = buffer;
    source.loop = Boolean(params.loop);
    source.playbackRate.value = Math.max(0.05, Number(params.pitch ?? 1));
    const gain = audio.createGain();
    gain.gain.value = Math.max(0, Number(params.gain ?? 1));
    source.connect(gain);
    let panner = undefined;
    if (params.spatial) {
      panner = audio.createPanner();
      panner.panningModel = "HRTF";
      panner.distanceModel = "inverse";
      panner.refDistance = Math.max(0.001, Number(params.refDistance ?? 1));
      panner.maxDistance = Math.max(panner.refDistance, Number(params.maxDistance ?? 100));
      panner.rolloffFactor = Math.max(0, Number(params.rolloff ?? 1));
      const pos = params.position ?? [0, 0, 0];
      panner.positionX.value = pos[0];
      panner.positionY.value = pos[1];
      panner.positionZ.value = pos[2];
      gain.connect(panner);
      panner.connect(masterGain);
    } else {
      gain.connect(masterGain);
    }
    voices.set(voiceId, { source, gain, panner });
    source.start(0, Math.max(0, Number(params.offset ?? 0)));
  }

  const unlock = () => {
    if (ctx && ctx.state === "suspended") {
      ctx.resume().catch(() => {});
    }
  };
  const win = typeof globalThis.addEventListener === "function" ? globalThis : undefined;
  win?.addEventListener("pointerdown", unlock, { passive: true });
  win?.addEventListener("keydown", unlock, { passive: true });

  audioInstances.set(id, {
    getState,
    getSampleRate: () => (closed ? 0 : Number(ctx?.sampleRate ?? 48000)),
    loadClip(clipId, bytes) {
      const audio = ensureContext();
      if (!audio) return;
      const copy = unsharedBytes(bytes).slice().buffer;
      const task = audio
        .decodeAudioData(copy)
        .then((decoded) => {
          if (closed) return;
          decodedClips.set(clipId, decoded);
          decodingClips.delete(clipId);
          for (const [vid, pending] of [...pendingPlays]) {
            if (pending.clipId === clipId) {
              pendingPlays.delete(vid);
              startVoiceNow(vid, pending, decoded);
            }
          }
        })
        .catch(() => {
          decodingClips.delete(clipId);
        });
      decodingClips.set(clipId, task);
    },
    unloadClip(clipId) {
      decodedClips.delete(clipId);
      decodingClips.delete(clipId);
    },
    playVoice(voiceId, params) {
      const buffer = decodedClips.get(params.clipId);
      if (buffer !== undefined) {
        startVoiceNow(voiceId, params, buffer);
      } else if (decodingClips.has(params.clipId)) {
        pendingPlays.set(voiceId, params);
      }
    },
    updateVoice(voiceId, update) {
      const active = voices.get(voiceId);
      if (active) {
        active.gain.gain.value = Math.max(0, Number(update.gain ?? 1));
        active.source.playbackRate.value = Math.max(0.05, Number(update.pitch ?? 1));
        active.source.loop = Boolean(update.loop);
        if (active.panner) {
          active.panner.refDistance = Math.max(0.001, Number(update.refDistance ?? 1));
          active.panner.maxDistance = Math.max(active.panner.refDistance, Number(update.maxDistance ?? 100));
          active.panner.rolloffFactor = Math.max(0, Number(update.rolloff ?? 1));
          if (update.position) {
            active.panner.positionX.value = update.position[0];
            active.panner.positionY.value = update.position[1];
            active.panner.positionZ.value = update.position[2];
          }
        }
      } else {
        const pending = pendingPlays.get(voiceId);
        if (pending) pendingPlays.set(voiceId, { ...pending, ...update });
      }
    },
    stopVoice,
    setListener(pose) {
      const audio = ensureContext();
      if (!audio || !masterGain) return;
      masterGain.gain.value = Math.max(0, Number(pose.gain ?? 1));
      const l = audio.listener;
      if (l.positionX) l.positionX.value = pose.position[0];
      if (l.positionY) l.positionY.value = pose.position[1];
      if (l.positionZ) l.positionZ.value = pose.position[2];
      if (l.forwardX) l.forwardX.value = pose.forward[0];
      if (l.forwardY) l.forwardY.value = pose.forward[1];
      if (l.forwardZ) l.forwardZ.value = pose.forward[2];
      if (l.upX) l.upX.value = pose.up[0];
      if (l.upY) l.upY.value = pose.up[1];
      if (l.upZ) l.upZ.value = pose.up[2];
    },
    resume() {
      const audio = ensureContext();
      if (audio && audio.state === "suspended") audio.resume().catch(() => {});
    },
    dispose() {
      if (closed) return;
      closed = true;
      win?.removeEventListener("pointerdown", unlock);
      win?.removeEventListener("keydown", unlock);
      for (const vid of [...voices.keys()]) stopVoice(vid);
      decodedClips.clear();
      decodingClips.clear();
      pendingPlays.clear();
      if (ctx) {
        const closing = ctx;
        ctx = undefined;
        masterGain = undefined;
        closing.close().catch(() => {});
      }
    },
  });
  return id;
}

export function audioGetState(id) {
  return audioInstances.get(id)?.getState() ?? "closed";
}

export function audioGetSampleRate(id) {
  return audioInstances.get(id)?.getSampleRate() ?? 0;
}

export function audioLoadClip(id, clipId, bytes) {
  audioInstances.get(id)?.loadClip(clipId, bytes);
}

export function audioUnloadClip(id, clipId) {
  audioInstances.get(id)?.unloadClip(clipId);
}

export function audioPlayVoice(
  id, voiceId, clipId, gain, pitch, loop, offset, spatial,
  posX, posY, posZ, refDistance, maxDistance, rolloff,
) {
  const params = { clipId, gain, pitch, loop: Boolean(loop), offset, spatial: Boolean(spatial) };
  if (Number.isFinite(posX) && Number.isFinite(posY) && Number.isFinite(posZ)) {
    params.position = [posX, posY, posZ];
  }
  if (Number.isFinite(refDistance)) params.refDistance = refDistance;
  if (Number.isFinite(maxDistance)) params.maxDistance = maxDistance;
  if (Number.isFinite(rolloff)) params.rolloff = rolloff;
  audioInstances.get(id)?.playVoice(voiceId, params);
}

export function audioUpdateVoice(
  id, voiceId, gain, pitch, loop, spatial,
  posX, posY, posZ, refDistance, maxDistance, rolloff,
) {
  const update = { gain, pitch, loop: Boolean(loop), spatial: Boolean(spatial) };
  if (Number.isFinite(posX) && Number.isFinite(posY) && Number.isFinite(posZ)) {
    update.position = [posX, posY, posZ];
  }
  if (Number.isFinite(refDistance)) update.refDistance = refDistance;
  if (Number.isFinite(maxDistance)) update.maxDistance = maxDistance;
  if (Number.isFinite(rolloff)) update.rolloff = rolloff;
  audioInstances.get(id)?.updateVoice(voiceId, update);
}

export function audioStopVoice(id, voiceId) {
  audioInstances.get(id)?.stopVoice(voiceId);
}

export function audioSetListener(id, px, py, pz, fx, fy, fz, ux, uy, uz, gain) {
  audioInstances.get(id)?.setListener({
    position: [px, py, pz],
    forward: [fx, fy, fz],
    up: [ux, uy, uz],
    gain,
  });
}

export function audioResume(id) {
  audioInstances.get(id)?.resume();
}

export function audioDispose(id) {
  const inst = audioInstances.get(id);
  if (!inst) return;
  audioInstances.delete(id);
  inst.dispose();
}

// ---------------------------------------------------------------------------
// Storage Bridge (localStorage with "icicle.save:" prefix; failures reject to the caller)
// A Dedicated Worker has no localStorage: it posts "icicle:storage" requests to the page, which answers
// them from its own localStorage via serveWorkerStorage.
// ---------------------------------------------------------------------------

const storageInWorker =
  typeof globalThis.WorkerGlobalScope === "function" && globalThis instanceof globalThis.WorkerGlobalScope;
let storageReplies = null;
let nextStorageRequest = 1;

function storageLocal(op, key, value) {
  const ls = globalThis.localStorage;
  if (!ls) throw new Error("localStorage is unavailable");
  switch (op) {
    case "get":
      return ls.getItem(`${STORAGE_PREFIX}${key}`);
    case "set":
      ls.setItem(`${STORAGE_PREFIX}${key}`, value);
      return null;
    case "remove":
      ls.removeItem(`${STORAGE_PREFIX}${key}`);
      return null;
    case "keys": {
      const fullPrefix = `${STORAGE_PREFIX}${key}`;
      const out = [];
      for (let i = 0; i < ls.length; i++) {
        const k = ls.key(i);
        if (k && k.startsWith(fullPrefix)) out.push(k.slice(STORAGE_PREFIX.length));
      }
      return JSON.stringify(out.sort());
    }
  }
  throw new Error(`Unknown storage operation "${op}".`);
}

function storageCall(op, key, value) {
  if (!storageInWorker) return new Promise((resolve) => resolve(storageLocal(op, key, value)));
  if (!storageReplies) {
    storageReplies = new Map();
    globalThis.addEventListener("message", (ev) => {
      const data = ev?.data;
      if (data?.type !== "icicle:storage-result") return;
      const pending = storageReplies.get(data.id);
      if (!pending) return;
      storageReplies.delete(data.id);
      if (data.ok) pending.resolve(data.value);
      else pending.reject(new Error(data.error));
    });
  }
  const id = nextStorageRequest++;
  return new Promise((resolve, reject) => {
    storageReplies.set(id, { resolve, reject });
    globalThis.postMessage({ type: "icicle:storage", id, op, key, value });
  });
}

export function storageGet(key) {
  return storageCall("get", key);
}

export function storageSet(key, value) {
  return storageCall("set", key, value);
}

export function storageRemove(key) {
  return storageCall("remove", key);
}

export function storageKeys(prefix) {
  return storageCall("keys", prefix);
}

/** Answers a Dedicated Worker's "icicle:storage" requests from this page's localStorage. */
export function serveWorkerStorage(worker) {
  worker.addEventListener("message", (ev) => {
    const data = ev?.data;
    if (data?.type !== "icicle:storage") return;
    try {
      const value = storageLocal(data.op, data.key, data.value);
      worker.postMessage({ type: "icicle:storage-result", id: data.id, ok: true, value });
    } catch (err) {
      const error = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
      worker.postMessage({ type: "icicle:storage-result", id: data.id, ok: false, error });
    }
  });
}

// ---------------------------------------------------------------------------
// HTTP File Fetch (404 & SPA text/html fallback detection)
// ---------------------------------------------------------------------------

let nextFetchToken = 1;
const fetchPayloads = new Map();

async function finishFetch(response) {
  const contentType = response.headers.get("content-type") ?? "";
  let token = 0;
  if (response.ok) {
    token = nextFetchToken++;
    fetchPayloads.set(token, new Uint8Array(await response.arrayBuffer()));
  }
  return JSON.stringify({
    status: response.status,
    statusText: response.statusText ?? "",
    contentType,
    token,
  });
}

export async function fetchBegin(url, noStore) {
  const response = await fetch(url, noStore ? { cache: "no-store" } : undefined);
  return finishFetch(response);
}

export async function fetchRangeBegin(url, noStore, start, endInclusive) {
  const init = { headers: { Range: `bytes=${start}-${endInclusive}` } };
  if (noStore) init.cache = "no-store";
  const response = await fetch(url, init);
  return finishFetch(response);
}

export function fetchTakeBytes(token) {
  const bytes = fetchPayloads.get(token);
  if (!bytes) return new Uint8Array(0);
  fetchPayloads.delete(token);
  return bytes;
}

// ---------------------------------------------------------------------------
// icicle-text.wasm Sandbox Bridge (13 WASI stubs, isolated probe, trap rebuild)
// ---------------------------------------------------------------------------

const WASI_STUB_NAMES = [
  "environ_get",
  "environ_sizes_get",
  "clock_time_get",
  "fd_close",
  "fd_fdstat_get",
  "fd_fdstat_set_flags",
  "fd_prestat_get",
  "fd_prestat_dir_name",
  "fd_read",
  "fd_seek",
  "fd_write",
  "path_open",
  "proc_exit",
];

const TEXT_PROBE_MAX_MEMORY_BYTES = 64 * 1024 * 1024;

let textModule = null;
let textExports = null;
let textProbeExports = null;
let textSha256 = "";
const textFaces = [];
const textInstances = [];
let textScratch = createEmptyTextScratch();

function createEmptyTextScratch() {
  return {
    utf16Ptr: 0, utf16Cap: 0,
    featPtr: 0, featCap: 0,
    langPtr: 0, langCap: 0,
    shapeOutPtr: 0, shapeOutCap: 0,
    cpPtr: 0, cpCap: 0,
    instPtr: 0, instCap: 0,
    scriptPtr: 0, scriptCap: 0,
    covPtr: 0, covCap: 0,
    metricsPtr: 0,
  };
}

function ensureTextScratch(x, ptrKey, capKey, needed) {
  const prevCap = textScratch[capKey];
  if (prevCap >= needed && textScratch[ptrKey] !== 0) return textScratch[ptrKey];
  if (textScratch[ptrKey] !== 0) {
    try { x.itx_free(textScratch[ptrKey]); } catch {}
    textScratch[ptrKey] = 0;
    textScratch[capKey] = 0;
  }
  const cap = Math.max(needed, prevCap * 2, 64);
  const ptr = x.itx_alloc(cap);
  if (!ptr) return 0;
  textScratch[ptrKey] = ptr;
  textScratch[capKey] = cap;
  return ptr;
}

function writeCStringInto(mem, ptr, cap, str) {
  const dst = new Uint8Array(mem.buffer, ptr, cap);
  const { written } = textEncoder.encodeInto(str, dst.subarray(0, cap - 1));
  dst[written] = 0;
}

function createWasiStubs(module, getMemory) {
  const stubs = {};
  for (const name of WASI_STUB_NAMES) stubs[name] = () => 52; // ENOSYS
  for (const imp of WebAssembly.Module.imports(module)) {
    if (imp.module === "wasi_snapshot_preview1" && !(imp.name in stubs)) {
      stubs[imp.name] = () => 52;
    }
  }
  stubs.environ_sizes_get = (count = 0, size = 0) => {
    const view = new DataView(getMemory().buffer);
    view.setUint32(count, 0, true);
    view.setUint32(size, 0, true);
    return 0;
  };
  stubs.proc_exit = (code = 0) => {
    throw new Error(`ICICLE_WASM_TRAP:The Text Engine module exited with code ${code}.`);
  };
  return {
    env: { emscripten_notify_memory_growth: () => {} },
    wasi_snapshot_preview1: stubs,
  };
}

function instantiateTextModule(module) {
  let exportsObj = null;
  const instance = new WebAssembly.Instance(module, createWasiStubs(module, () => exportsObj.memory));
  exportsObj = instance.exports;
  if (typeof exportsObj._initialize === "function") exportsObj._initialize();
  return exportsObj;
}

function requireTextExports() {
  if (!textExports) throw new Error("icicle-text.wasm is not initialized.");
  return textExports;
}

function readCString(mem, ptr) {
  const bytes = new Uint8Array(mem.buffer, ptr);
  const end = bytes.indexOf(0);
  return textDecoder.decode(end >= 0 ? bytes.subarray(0, end) : bytes);
}

function openFaceRaw(x, bytes, index, hinting) {
  const view = asByteView(bytes);
  const at = x.itx_alloc(view.byteLength);
  if (!at) return { face: -1, at: 0, oom: true };
  new Uint8Array(x.memory.buffer, at, view.byteLength).set(view);
  const face = x.itx_face_load(at, view.byteLength, index >>> 0, hinting ? 1 : 0);
  if (face < 0) x.itx_free(at);
  return { face, at, oom: false };
}

function wrapWasmCall(fn) {
  try {
    return fn();
  } catch (err) {
    if (err instanceof WebAssembly.RuntimeError) {
      throw new Error(`ICICLE_WASM_TRAP:${err.message}`);
    }
    throw err;
  }
}

async function computeSha256Hex(bytes) {
  try {
    if (!globalThis.crypto?.subtle) return "";
    const digest = await globalThis.crypto.subtle.digest("SHA-256", unsharedBytes(bytes));
    return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, "0")).join("");
  } catch {
    return "";
  }
}

export async function textInitBytes(wasmBytes) {
  const raw = unsharedBytes(wasmBytes);
  textSha256 = await computeSha256Hex(raw);
  textModule = await WebAssembly.compile(raw);
  textExports = instantiateTextModule(textModule);
  textProbeExports = null;
  textScratch = createEmptyTextScratch();
  textFaces.length = 0;
  textInstances.length = 0;
  const version = readCString(textExports.memory, textExports.itx_version());
  return JSON.stringify({ version, sha256: textSha256 });
}

export async function textInit(wasmUrl) {
  const resp = await fetch(wasmUrl);
  if (!resp.ok) {
    throw new Error(`Failed to fetch "${wasmUrl}": ${resp.status} ${resp.statusText}`.trimEnd());
  }
  const bytes = new Uint8Array(await resp.arrayBuffer());
  return await textInitBytes(bytes);
}

export function textVersion() {
  const x = requireTextExports();
  return readCString(x.memory, x.itx_version());
}

function allocTextSlot(table) {
  for (let i = 0; i < table.length; i++) {
    if (!table[i]) return i;
  }
  return table.length;
}

function resolveRawFace(id) {
  const rec = id >= 0 && id < textFaces.length ? textFaces[id] : null;
  return rec ? rec.raw : (id | 0);
}

function resolveRawInst(id) {
  const rec = id >= 0 && id < textInstances.length ? textInstances[id] : null;
  return rec ? rec.raw : (id | 0);
}

export function textLoadFace(bytes, index, hinting) {
  const x = requireTextExports();
  const view = asByteView(bytes);
  return wrapWasmCall(() => {
    const { face, at } = openFaceRaw(x, view, index, hinting);
    if (face < 0) return face;
    const extId = !textFaces[face] ? face : allocTextSlot(textFaces);
    textFaces[extId] = { raw: face, at, length: view.byteLength, index: index >>> 0, hinting: hinting ? 1 : 0 };
    return extId;
  });
}

export function textFaceUnload(faceHandle) {
  const x = requireTextExports();
  const id = faceHandle | 0;
  return wrapWasmCall(() => {
    const rec = id >= 0 && id < textFaces.length ? textFaces[id] : null;
    const rc = x.itx_face_unload(rec ? rec.raw : id);
    if (rc === 0) {
      if (rec) textFaces[id] = null;
      for (let i = 0; i < textInstances.length; i++) {
        if (textInstances[i]?.face === id) textInstances[i] = null;
      }
    }
    return rc;
  });
}

export function textGetInstance(face, wght, opsz) {
  const x = requireTextExports();
  const extFace = face | 0;
  return wrapWasmCall(() => {
    const rawFace = resolveRawFace(extFace);
    const inst = x.itx_instance(rawFace, wght, opsz);
    if (inst < 0) return inst;
    for (let i = 0; i < textInstances.length; i++) {
      if (textInstances[i]?.raw === inst) return i;
    }
    const extId = !textInstances[inst] ? inst : allocTextSlot(textInstances);
    textInstances[extId] = { raw: inst, face: extFace, wght, opsz };
    return extId;
  });
}

function prepareShapeInputs(x, isString, textOrUtf16Bytes, utf16View, charLen, featStr, langStr, outBytes) {
  const utf16BytesLen = charLen * 2;
  const featNeed = featStr.length * 3 + 1;
  const langNeed = langStr.length * 3 + 1;
  // Grow all scratch buffers before opening typed-array views over x.memory.buffer.
  const utf16Ptr = ensureTextScratch(x, "utf16Ptr", "utf16Cap", utf16BytesLen);
  const featPtr = ensureTextScratch(x, "featPtr", "featCap", featNeed);
  const langPtr = ensureTextScratch(x, "langPtr", "langCap", langNeed);
  const outPtr = outBytes > 0 ? ensureTextScratch(x, "shapeOutPtr", "shapeOutCap", outBytes) : 0;
  if (!utf16Ptr || !featPtr || !langPtr || (outBytes > 0 && !outPtr)) return null;

  if (isString) {
    const view = new DataView(x.memory.buffer, utf16Ptr, utf16BytesLen);
    for (let i = 0; i < charLen; i++) view.setUint16(i * 2, textOrUtf16Bytes.charCodeAt(i), true);
  } else {
    new Uint8Array(x.memory.buffer, utf16Ptr, utf16BytesLen).set(utf16View.subarray(0, utf16BytesLen));
  }
  writeCStringInto(x.memory, featPtr, textScratch.featCap, featStr);
  writeCStringInto(x.memory, langPtr, textScratch.langCap, langStr);
  return { utf16Ptr, featPtr, langPtr, outPtr };
}

export function textShape(inst, textOrUtf16Bytes, features, script, lang) {
  const x = requireTextExports();
  const isString = typeof textOrUtf16Bytes === "string";
  const utf16View = isString ? null : asByteView(textOrUtf16Bytes);
  const charLen = isString ? textOrUtf16Bytes.length : (utf16View.byteLength >>> 1);
  if (charLen === 0) return new Int32Array(0);
  const featStr = features ?? "";
  const langStr = lang ?? "en";
  return wrapWasmCall(() => {
    const prep = prepareShapeInputs(x, isString, textOrUtf16Bytes, utf16View, charLen, featStr, langStr, 0);
    if (!prep) return new Int32Array(0);

    const count = x.itx_shape(resolveRawInst(inst | 0), prep.utf16Ptr, charLen >>> 0, prep.featPtr, script >>> 0, prep.langPtr);
    if (count <= 0) return new Int32Array(0);
    const bufPtr = x.itx_shape_buffer();
    if (!bufPtr) return new Int32Array(0);
    return new Int32Array(x.memory.buffer, bufPtr, count * 5).slice();
  });
}

export function textShapeInto(inst, textOrUtf16Bytes, features, script, lang, destBytes) {
  const x = requireTextExports();
  const isString = typeof textOrUtf16Bytes === "string";
  const utf16View = isString ? null : asByteView(textOrUtf16Bytes);
  const charLen = isString ? textOrUtf16Bytes.length : (utf16View.byteLength >>> 1);
  if (charLen === 0) return 0;
  const dest = asByteView(destBytes);
  const outCap = (dest.byteLength / 20) | 0;
  const featStr = features ?? "";
  const langStr = lang ?? "en";
  return wrapWasmCall(() => {
    const prep = prepareShapeInputs(x, isString, textOrUtf16Bytes, utf16View, charLen, featStr, langStr, outCap * 20);
    if (!prep) return -1;

    const count = x.itx_shape_into(
      resolveRawInst(inst | 0),
      prep.utf16Ptr,
      charLen >>> 0,
      prep.featPtr,
      script >>> 0,
      prep.langPtr,
      prep.outPtr,
      outCap >>> 0,
    );
    if (count <= 0) return count;
    const toCopy = Math.min(count, outCap);
    if (toCopy > 0) {
      dest.set(new Uint8Array(x.memory.buffer, prep.outPtr, toCopy * 20));
    }
    return count;
  });
}

export function textGlyphFor(inst, codePoint) {
  const x = requireTextExports();
  return wrapWasmCall(() => x.itx_glyph_for(resolveRawInst(inst | 0), codePoint >>> 0));
}

export function textScriptFor(codePoint) {
  const x = requireTextExports();
  return wrapWasmCall(() => x.itx_script(codePoint >>> 0) | 0);
}

export function textAnalyzeCodepoints(codePointBytes, instanceBytes, scriptBytes, coverageBytes) {
  const x = requireTextExports();
  const cpView = asByteView(codePointBytes);
  const cpCount = cpView.byteLength >>> 2;
  if (cpCount === 0) return 0;
  const instView = asByteView(instanceBytes);
  const instCount = instView.byteLength >>> 2;
  const scriptView = asByteView(scriptBytes);
  const covView = asByteView(coverageBytes);
  const cpBytesLen = cpCount * 4;
  const instBytesLen = instCount * 4;
  const covBytesLen = cpCount * instCount;
  const wantScripts = scriptView.byteLength > 0;
  const wantCov = covView.byteLength > 0 && instCount > 0;
  if (wantScripts && scriptView.byteLength < cpBytesLen) return -1;
  if (wantCov && covView.byteLength < covBytesLen) return -1;
  return wrapWasmCall(() => {
    const cpPtr = ensureTextScratch(x, "cpPtr", "cpCap", cpBytesLen);
    const instPtr = wantCov ? ensureTextScratch(x, "instPtr", "instCap", instBytesLen) : 0;
    const scriptPtr = wantScripts ? ensureTextScratch(x, "scriptPtr", "scriptCap", cpBytesLen) : 0;
    const covPtr = wantCov ? ensureTextScratch(x, "covPtr", "covCap", covBytesLen) : 0;
    if (!cpPtr || (wantCov && (!instPtr || !covPtr)) || (wantScripts && !scriptPtr)) return -1;

    new Uint8Array(x.memory.buffer, cpPtr, cpBytesLen).set(cpView.subarray(0, cpBytesLen));
    if (wantCov) {
      const srcDv = new DataView(instView.buffer, instView.byteOffset, instBytesLen);
      const dstDv = new DataView(x.memory.buffer, instPtr, instBytesLen);
      for (let i = 0; i < instCount; i++) {
        dstDv.setInt32(i * 4, resolveRawInst(srcDv.getInt32(i * 4, true)), true);
      }
    }
    const rc = x.itx_analyze_codepoints(
      cpPtr,
      cpCount >>> 0,
      wantCov ? instPtr : 0,
      wantCov ? (instCount >>> 0) : 0,
      wantScripts ? scriptPtr : 0,
      wantCov ? covPtr : 0,
    );
    if (rc !== 0) return rc;
    if (wantScripts) {
      scriptView.set(new Uint8Array(x.memory.buffer, scriptPtr, cpBytesLen));
    }
    if (wantCov) {
      covView.set(new Uint8Array(x.memory.buffer, covPtr, covBytesLen));
    }
    return 0;
  });
}

export function textMetrics(inst) {
  const x = requireTextExports();
  return wrapWasmCall(() => {
    if (!textScratch.metricsPtr) {
      textScratch.metricsPtr = x.itx_alloc(24);
      if (!textScratch.metricsPtr) return new Int32Array(0);
    }
    x.itx_metrics(resolveRawInst(inst | 0), textScratch.metricsPtr);
    return new Int32Array(x.memory.buffer, textScratch.metricsPtr, 6).slice();
  });
}

export function textRasterize(inst, glyphId, size26_6, bin) {
  const x = requireTextExports();
  return wrapWasmCall(() => {
    const ptr = x.itx_raster(resolveRawInst(inst | 0), glyphId >>> 0, size26_6 >>> 0, bin >>> 0);
    if (!ptr) return new Uint8Array(0);
    const hdr = new DataView(x.memory.buffer, ptr, 16);
    const width = hdr.getInt32(0, true);
    const height = hdr.getInt32(4, true);
    const total = 16 + width * height;
    return new Uint8Array(x.memory.buffer, ptr, total).slice();
  });
}

export function textProbeFace(bytes, index, hinting, testCodePoint) {
  if (!textModule) return 2; // Broken
  const view = asByteView(bytes);
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      if (!textProbeExports) textProbeExports = instantiateTextModule(textModule);
      const probe = textProbeExports;
      const opened = openFaceRaw(probe, view, index, hinting);
      if (opened.oom && attempt === 0) {
        textProbeExports = null;
        continue;
      }
      if (opened.face < 0) return 2;
      try {
        const inst = probe.itx_instance(opened.face, 400, 14);
        if (inst < 0) return 2;
        const hasCp = testCodePoint >= 0;
        const glyph = hasCp ? probe.itx_glyph_for(inst, testCodePoint >>> 0) : 0;
        if (hasCp && glyph === 0) return 1; // Uncovered
        const raster = probe.itx_raster(inst, glyph >>> 0, 16 * 64, 0);
        return raster ? 0 : 2; // Ok : Broken
      } finally {
        if (typeof probe.itx_face_unload === "function") {
          try { probe.itx_face_unload(opened.face); } catch { textProbeExports = null; }
        }
        if (textProbeExports && probe.memory.buffer.byteLength > TEXT_PROBE_MAX_MEMORY_BYTES) {
          textProbeExports = null;
        }
      }
    } catch {
      // Trap isolates corruption by discarding the cached probe instance.
      textProbeExports = null;
      return 2; // Broken
    }
  }
  return 2;
}

export function textRebuild(replay) {
  if (!textModule) throw new Error("icicle-text.wasm is not initialized.");
  const oldBuffer = textExports?.memory?.buffer ?? null;
  textExports = instantiateTextModule(textModule);
  textScratch = createEmptyTextScratch();
  if (replay && oldBuffer) {
    const prevFaces = textFaces.slice();
    const prevInsts = textInstances.slice();
    textFaces.length = prevFaces.length;
    textFaces.fill(null);
    textInstances.length = prevInsts.length;
    textInstances.fill(null);
    for (let i = 0; i < prevFaces.length; i++) {
      const face = prevFaces[i];
      if (!face) continue;
      const slice = new Uint8Array(oldBuffer, face.at, face.length);
      const reopened = openFaceRaw(textExports, slice, face.index, face.hinting);
      if (reopened.face >= 0) {
        // Keep external handle index `i` stable even when earlier unloaded faces left sparse holes.
        textFaces[i] = { raw: reopened.face, at: reopened.at, length: face.length, index: face.index, hinting: face.hinting };
      }
    }
    for (let i = 0; i < prevInsts.length; i++) {
      const m = prevInsts[i];
      if (!m) continue;
      const faceRec = m.face >= 0 && m.face < textFaces.length ? textFaces[m.face] : null;
      if (!faceRec) continue;
      const inst = textExports.itx_instance(faceRec.raw, m.wght, m.opsz);
      if (inst >= 0) textInstances[i] = { raw: inst, face: m.face, wght: m.wght, opsz: m.opsz };
    }
  } else {
    textFaces.length = 0;
    textInstances.length = 0;
  }
}

// ---------------------------------------------------------------------------
// WebSocket Relay Client
// ---------------------------------------------------------------------------

let nextRelayId = 1;
const relaySockets = new Map();

export function relayConnect(url, onMessage, onState) {
  const id = nextRelayId++;
  const ws = new WebSocket(url);
  ws.addEventListener("open", () => onState("open"));
  ws.addEventListener("close", () => {
    relaySockets.delete(id);
    onState("close");
  });
  ws.addEventListener("error", () => onState("error"));
  ws.addEventListener("message", (ev) => {
    if (typeof ev.data === "string") onMessage(ev.data);
  });
  relaySockets.set(id, ws);
  return id;
}

export function relaySend(id, json) {
  const ws = relaySockets.get(id);
  if (!ws || ws.readyState !== WebSocket.OPEN) return false;
  ws.send(json);
  return true;
}

export function relayClose(id) {
  const ws = relaySockets.get(id);
  if (!ws) return;
  relaySockets.delete(id);
  try { ws.close(); } catch {}
}

// ---------------------------------------------------------------------------
// Jolt Physics WASM bridge (loaded on demand only when physics is linked)
// ---------------------------------------------------------------------------

let joltExports = null;
let joltLoadPromise = null;
let joltLoadedUrl = null;
let joltScratch = {};

function requireJolt() {
  if (!joltExports) throw new Error("icicle-jolt.wasm is not loaded.");
  return joltExports;
}

function joltSlot(x, key, bytes) {
  if (bytes <= 0) return 0;
  if (!Number.isSafeInteger(bytes) || bytes > 0x7fff_ffff) {
    throw new RangeError(`icicle-jolt.wasm scratch allocation out of range: ${bytes} bytes.`);
  }
  let slot = joltScratch[key];
  if (!slot || slot.cap < bytes) {
    if (slot?.ptr) x.ij_free(slot.ptr);
    const cap = Math.max(256, bytes);
    const ptr = x.ij_alloc(cap >>> 0) >>> 0;
    if (!ptr) {
      joltScratch[key] = null;
      throw new Error(`icicle-jolt.wasm failed to allocate ${cap} bytes.`);
    }
    slot = { ptr, cap };
    joltScratch[key] = slot;
  }
  return slot.ptr;
}

function joltIn(x, ptr, view) {
  if (ptr && view.byteLength > 0) new Uint8Array(x.memory.buffer, ptr, view.byteLength).set(view);
}

function joltOut(x, ptr, view, bytes) {
  const n = Math.min(bytes, view.byteLength);
  if (ptr && n > 0) view.set(new Uint8Array(x.memory.buffer, ptr, n));
}

export function joltLoad(wasmUrl) {
  const url = String(wasmUrl);
  if (joltExports && joltLoadedUrl === url) return Promise.resolve();
  if (joltLoadPromise && joltLoadedUrl === url) return joltLoadPromise;
  if (joltExports || joltLoadPromise) {
    return Promise.reject(new Error(`icicle-jolt.wasm is already loaded from "${joltLoadedUrl}".`));
  }
  joltLoadedUrl = url;
  joltLoadPromise = (async () => {
    try {
      const resp = await fetch(url);
      if (!resp.ok) throw new Error(`Failed to fetch "${url}": ${resp.status} ${resp.statusText}`.trimEnd());
      const bytes = await resp.arrayBuffer();
      let exp = null;
      const { instance } = await WebAssembly.instantiate(bytes, {
        env: { emscripten_notify_memory_growth() {} },
        wasi_snapshot_preview1: {
          clock_time_get(_id, _prec, outPtr) {
            if (exp?.memory) {
              const ms = globalThis.performance?.now ? performance.now() : Date.now();
              new DataView(exp.memory.buffer).setBigUint64(outPtr >>> 0, BigInt(Math.max(0, Math.round(ms * 1e6))), true);
            }
            return 0;
          },
        },
      });
      exp = instance.exports;
      if (typeof exp._initialize === "function") exp._initialize();
      const ver = exp.ij_version() >>> 0;
      if (ver !== 1) throw new Error(`Unsupported icicle-jolt.wasm ABI version ${ver}; expected 1.`);
      joltExports = exp;
      joltScratch = {};
    } catch (err) {
      joltLoadPromise = null;
      joltLoadedUrl = null;
      throw err;
    }
  })();
  return joltLoadPromise;
}

export function joltVersion() { return requireJolt().ij_version() | 0; }
export function joltWorldCreate(mb, mbp, mcc, wt, vi, pi) { return requireJolt().ij_world_create(mb >>> 0, mbp >>> 0, mcc >>> 0, wt | 0, vi >>> 0, pi >>> 0) | 0; }
export function joltWorldDestroy(w) { requireJolt().ij_world_destroy(w >>> 0); }
export function joltWorldSetGravity(w, gx, gy, gz) { requireJolt().ij_world_set_gravity(w >>> 0, gx, gy, gz); }
export function joltBodyDestroy(w, h) { requireJolt().ij_body_destroy(w >>> 0, h >>> 0); }
export function joltBodySetPose(w, h, px, py, pz, qx, qy, qz, qw, a) { requireJolt().ij_body_set_pose(w >>> 0, h >>> 0, px, py, pz, qx, qy, qz, qw, a >>> 0); }
export function joltBodySetVelocity(w, h, lx, ly, lz, ax, ay, az, a) { requireJolt().ij_body_set_velocity(w >>> 0, h >>> 0, lx, ly, lz, ax, ay, az, a >>> 0); }
export function joltBodyMoveKinematic(w, h, px, py, pz, qx, qy, qz, qw, dt) { requireJolt().ij_body_move_kinematic(w >>> 0, h >>> 0, px, py, pz, qx, qy, qz, qw, dt); }
export function joltBodyAddForce(w, h, fx, fy, fz, tx, ty, tz) { requireJolt().ij_body_add_force(w >>> 0, h >>> 0, fx, fy, fz, tx, ty, tz); }
export function joltBodyAddImpulse(w, h, lx, ly, lz, ax, ay, az) { requireJolt().ij_body_add_impulse(w >>> 0, h >>> 0, lx, ly, lz, ax, ay, az); }
export function joltJointUpdateMotor(w, h, t, mf, pm) { return requireJolt().ij_joint_update_motor(w >>> 0, h >>> 0, t, mf, pm >>> 0) | 0; }
export function joltJointDestroy(w, h) { requireJolt().ij_joint_destroy(w >>> 0, h >>> 0); }
export function joltCharacterDestroy(w, h) { requireJolt().ij_character_destroy(w >>> 0, h >>> 0); }
export function joltWorldStep(w, dt, steps) { requireJolt().ij_world_step(w >>> 0, dt, steps | 0); }

export function joltBodyCreate(w, descBytes, hullBytes, hullVertCount) {
  const x = requireJolt(), dv = asByteView(descBytes), hv = asByteView(hullBytes);
  const dp = joltSlot(x, "a", dv.byteLength), hp = joltSlot(x, "b", hv.byteLength);
  joltIn(x, dp, dv); joltIn(x, hp, hv);
  return x.ij_body_create(w >>> 0, dp, hp, hullVertCount >>> 0) | 0;
}
export function joltBodySetDynamicProps(w, h, propsBytes) {
  const x = requireJolt(), pv = asByteView(propsBytes), pp = joltSlot(x, "a", pv.byteLength);
  joltIn(x, pp, pv);
  x.ij_body_set_dynamic_props(w >>> 0, h >>> 0, pp);
}
export function joltBodyGetInfo(w, h, outBytes) {
  const x = requireJolt(), ov = asByteView(outBytes), op = joltSlot(x, "d", 80);
  const ok = x.ij_body_get_info(w >>> 0, h >>> 0, op) >>> 0;
  if (ok) joltOut(x, op, ov, 80);
  return ok | 0;
}
export function joltJointCreate(w, descBytes) {
  const x = requireJolt(), dv = asByteView(descBytes), dp = joltSlot(x, "a", dv.byteLength);
  joltIn(x, dp, dv);
  return x.ij_joint_create(w >>> 0, dp) | 0;
}
export function joltCharacterCreate(w, descBytes, px, py, pz) {
  const x = requireJolt(), dv = asByteView(descBytes), dp = joltSlot(x, "a", dv.byteLength);
  joltIn(x, dp, dv);
  return x.ij_character_create(w >>> 0, dp, px, py, pz) | 0;
}
export function joltCharacterPrepare(w, h, inputBytes) {
  const x = requireJolt(), iv = asByteView(inputBytes), ip = joltSlot(x, "a", iv.byteLength);
  joltIn(x, ip, iv);
  x.ij_character_prepare(w >>> 0, h >>> 0, ip);
}
export function joltWorldCopyActiveStates(w, outBytes, cap) {
  const x = requireJolt(), ov = asByteView(outBytes), c = cap >>> 0, op = joltSlot(x, "d", c * 80);
  const n = x.ij_world_copy_active_states(w >>> 0, op, c) >>> 0;
  joltOut(x, op, ov, Math.min(n, c) * 80);
  return n | 0;
}
export function joltWorldCopyAllStates(w, outBytes, cap) {
  const x = requireJolt(), ov = asByteView(outBytes), c = cap >>> 0, op = joltSlot(x, "d", c * 80);
  const n = x.ij_world_copy_all_states(w >>> 0, op, c) >>> 0;
  joltOut(x, op, ov, Math.min(n, c) * 80);
  return n | 0;
}
export function joltWorldCopyCharacterResults(w, outBytes, cap) {
  const x = requireJolt(), ov = asByteView(outBytes), c = cap >>> 0, op = joltSlot(x, "d", c * 64);
  const n = x.ij_world_copy_character_results(w >>> 0, op, c) >>> 0;
  joltOut(x, op, ov, Math.min(n, c) * 64);
  return n | 0;
}
export function joltWorldGetEventCounts(w, outCountsBytes) {
  const x = requireJolt(), ov = asByteView(outCountsBytes), op = joltSlot(x, "d", 8);
  x.ij_world_get_event_counts(w >>> 0, op, op + 4);
  joltOut(x, op, ov, 8);
}
export function joltWorldDrainEvents(w, outStartedBytes, capStarted, outEndedBytes, capEnded) {
  const x = requireJolt(), sv = asByteView(outStartedBytes), ev = asByteView(outEndedBytes);
  const cs = capStarted >>> 0, ce = capEnded >>> 0;
  const sp = joltSlot(x, "c", cs * 64), ep = joltSlot(x, "d", ce * 40);
  x.ij_world_drain_events(w >>> 0, sp, cs, ep, ce);
  joltOut(x, sp, sv, cs * 64); joltOut(x, ep, ev, ce * 40);
}
export function joltWorldGetStats(w, outBytes) {
  const x = requireJolt(), ov = asByteView(outBytes), op = joltSlot(x, "d", 40);
  const ok = x.ij_world_get_stats(w >>> 0, op) >>> 0;
  if (ok) joltOut(x, op, ov, 40);
  return ok | 0;
}
export function joltQueryRaycast(w, qBytes, exBytes, exCount, outHitsBytes, cap) {
  const x = requireJolt(), qv = asByteView(qBytes), xv = asByteView(exBytes), ov = asByteView(outHitsBytes), c = cap >>> 0;
  const qp = joltSlot(x, "a", qv.byteLength), xp = joltSlot(x, "c", xv.byteLength), op = joltSlot(x, "d", c * 40);
  joltIn(x, qp, qv); joltIn(x, xp, xv);
  const n = x.ij_query_raycast(w >>> 0, qp, xp, exCount >>> 0, op, c) >>> 0;
  joltOut(x, op, ov, Math.min(n, c) * 40);
  return n | 0;
}
export function joltQueryShapeCast(w, qBytes, hullBytes, hullCount, exBytes, exCount, outHitBytes) {
  const x = requireJolt(), qv = asByteView(qBytes), hv = asByteView(hullBytes), xv = asByteView(exBytes), ov = asByteView(outHitBytes);
  const qp = joltSlot(x, "a", qv.byteLength), hp = joltSlot(x, "b", hv.byteLength), xp = joltSlot(x, "c", xv.byteLength), op = joltSlot(x, "d", 40);
  joltIn(x, qp, qv); joltIn(x, hp, hv); joltIn(x, xp, xv);
  const ok = x.ij_query_shape_cast(w >>> 0, qp, hp, hullCount >>> 0, xp, exCount >>> 0, op) >>> 0;
  if (ok) joltOut(x, op, ov, 40);
  return ok | 0;
}
export function joltQueryOverlapShape(w, qBytes, hullBytes, hullCount, exBytes, exCount, outEntBytes, cap) {
  const x = requireJolt(), qv = asByteView(qBytes), hv = asByteView(hullBytes), xv = asByteView(exBytes), ov = asByteView(outEntBytes), c = cap >>> 0;
  const qp = joltSlot(x, "a", qv.byteLength), hp = joltSlot(x, "b", hv.byteLength), xp = joltSlot(x, "c", xv.byteLength), op = joltSlot(x, "d", c * 8);
  joltIn(x, qp, qv); joltIn(x, hp, hv); joltIn(x, xp, xv);
  const n = x.ij_query_overlap_shape(w >>> 0, qp, hp, hullCount >>> 0, xp, exCount >>> 0, op, c) >>> 0;
  joltOut(x, op, ov, Math.min(n, c) * 8);
  return n | 0;
}
export function joltQueryOverlapPoint(w, px, py, pz, isPlanar, mask, exBytes, exCount, outEntBytes, cap) {
  const x = requireJolt(), xv = asByteView(exBytes), ov = asByteView(outEntBytes), c = cap >>> 0;
  const xp = joltSlot(x, "c", xv.byteLength), op = joltSlot(x, "d", c * 8);
  joltIn(x, xp, xv);
  const n = x.ij_query_overlap_point(w >>> 0, px, py, pz, isPlanar >>> 0, mask >>> 0, xp, exCount >>> 0, op, c) >>> 0;
  joltOut(x, op, ov, Math.min(n, c) * 8);
  return n | 0;
}
