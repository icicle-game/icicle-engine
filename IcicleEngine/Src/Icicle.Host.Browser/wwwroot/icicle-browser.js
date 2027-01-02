// Standard ES module browser bridge for Icicle.Host.Browser (zero third-party dependencies).

const STORAGE_PREFIX = "icicle.save:";
const BUTTON_BITS = [1, 4, 2];
const PIXELS_PER_NOTCH = 100;
const LINES_PER_NOTCH = 3;
const AXIS_EPSILON = 1e-4;
const PASTE_WAIT_MS = 1000;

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

// ---------------------------------------------------------------------------
// A game in a Dedicated Worker: the page gives it the canvas and does for it what only a page can.
// The worker posts "icicle:call"; the page posts "icicle:canvas", "icicle:shown", "icicle:input", "icicle:audio" and "icicle:answer".
// ---------------------------------------------------------------------------

const GIVEN_WINDOW = "main";

// What the worker may call on the page.
const pageCalls = {
  reportFailure, reportStarted, storageLocal, clipboardReadText, clipboardWriteText, givenCanvasSized,
  inputAttach, inputDetach, inputSetImeState, inputSetCursor, inputSetPointerLock, workerAudioCall,
};

// On the page: the canvas it gave away, whose size only the worker can read, and the way to that worker.
let given = null; // { canvas, width, height, post }
// In the worker: the canvas it got with its size on the page, and the way back.
let received = null; // { canvas, shownWidth, shownHeight, dpr }
let page = null; // { tell, ask }

/** Page: lets a worker that called receiveCanvas run the game on this canvas. */
export function giveCanvasToWorker(selector, worker, dotnetUrl) {
  if (!globalThis.crossOriginIsolated) {
    throw new Error("Threaded Web builds require Cross-Origin-Opener-Policy: same-origin and Cross-Origin-Embedder-Policy: require-corp headers.");
  }
  const canvas = resolveCanvas(selector);
  if (!canvas) throw new Error(`Canvas "${selector}" was not found.`);
  if (typeof canvas.transferControlToOffscreen !== "function") throw new Error("This browser has no OffscreenCanvas.");

  worker.addEventListener("message", async ({ data }) => {
    if (data?.type !== "icicle:call") return;
    const { id, name, args } = data;
    if (id === undefined) {
      pageCalls[name](...args);
      return;
    }
    try {
      worker.postMessage({ type: "icicle:answer", id, value: await pageCalls[name](...args) });
    } catch (err) {
      worker.postMessage({ type: "icicle:answer", id, error: String(err) });
    }
  });
  worker.addEventListener("error", () => reportFailure("ICICLE-START"));
  worker.addEventListener("messageerror", () => reportFailure("ICICLE-START"));

  const shown = () => {
    const { width, height } = canvas.getBoundingClientRect();
    return { shownWidth: width, shownHeight: height, dpr: globalThis.devicePixelRatio };
  };
  const offscreen = canvas.transferControlToOffscreen();
  given = { canvas, width: offscreen.width, height: offscreen.height, post: (message) => worker.postMessage(message) };
  worker.postMessage({ type: "icicle:canvas", canvas: offscreen, dotnetUrl, ...shown() }, [offscreen]);
  const sendShown = () => given.post({ type: "icicle:shown", ...shown() });
  new ResizeObserver(sendShown).observe(canvas);
  globalThis.addEventListener("resize", sendShown, { passive: true });
}

function givenCanvasSized(width, height) {
  Object.assign(given, { width, height });
}

/** Worker: resolves with what the page sent along with its canvas. Call it before the first await; the page sends at once. */
export function receiveCanvas() {
  const answers = new Map();
  let lastId = 0;
  const post = (message) => globalThis.postMessage({ type: "icicle:call", ...message }, message.args.filter((arg) => arg instanceof ArrayBuffer));
  page = {
    tell: (name, ...args) => post({ name, args }),
    ask: (name, ...args) => new Promise((resolve, reject) => {
      answers.set(++lastId, { resolve, reject });
      post({ id: lastId, name, args });
    }),
  };
  return new Promise((resolve) => globalThis.addEventListener("message", ({ data }) => {
    switch (data?.type) {
      case "icicle:canvas":
        received = data;
        resolve(data);
        break;
      case "icicle:shown": {
        Object.assign(received, data);
        const entry = attachedCanvases.get(GIVEN_WINDOW);
        if (entry) updateCanvasMetricsFromHint(entry, data.shownWidth, data.shownHeight, data.dpr, true);
        break;
      }
      case "icicle:input":
        readyInputEvents.push(data.event);
        break;
      case "icicle:audio":
        audioInstances.get(data.id)?.heard[data.name](...data.values);
        break;
      case "icicle:answer": {
        const { resolve: succeed, reject: fail } = answers.get(data.id);
        answers.delete(data.id);
        if (data.error === undefined) succeed(data.value);
        else fail(new Error(data.error));
        break;
      }
    }
  }));
}

/**
 * Worker: to call with the threads of .NET as soon as it runs. It starts a thread by a message to a Web Worker, also to one that still
 * loads and hears nothing yet: that thread would never run, and whoever starts it waits for it. Such messages are kept until it has loaded.
 */
export function holdThreadStarts(threads) {
  const load = threads.loadWasmModuleToWorker;
  threads.loadWasmModuleToWorker = (worker) => {
    const loaded = load(worker), held = [];
    worker.postMessage = (...message) => held.push(message);
    loaded.then(() => {
      delete worker.postMessage;
      for (const message of held) worker.postMessage(...message);
    });
    return loaded;
  };
}

function isOffscreenCanvas(canvas) {
  return typeof OffscreenCanvas === "function" && canvas instanceof OffscreenCanvas;
}

function resolveCanvas(selectorOrId, windowId) {
  if (windowId === GIVEN_WINDOW && (received ?? given)) return (received ?? given).canvas;
  if (typeof document === "undefined") return null;
  if (!selectorOrId) return document.querySelector("canvas");
  return document.getElementById(selectorOrId) ?? document.querySelector(selectorOrId);
}

// ---------------------------------------------------------------------------
// Environment, Clock, rAF, PNG Export
// ---------------------------------------------------------------------------

export function reportFailure(code) {
  if (page) page.tell("reportFailure", code);
  else globalThis.dispatchEvent(new CustomEvent("icicle:failure", { detail: code }));
}

/** The game runs: what the page shows while it loads can go. */
export function reportStarted() {
  if (page) page.tell("reportStarted");
  else globalThis.dispatchEvent(new CustomEvent("icicle:started"));
}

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
    devicePixelRatio: Number(globalThis.devicePixelRatio || received?.dpr || 1),
    isWorker,
  });
}

export function perfNow() {
  return typeof performance !== "undefined" ? performance.now() : Date.now();
}

export function requestFrame(callback) {
  if (typeof globalThis.requestAnimationFrame === "function") globalThis.requestAnimationFrame(callback);
  else queueMicrotask(() => callback(perfNow()));
}

export function requestFrameAsync() {
  return new Promise((resolve) => requestFrame(resolve));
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

// A driver may take gigabytes to compile one large shader, and a browser ends its GPU process when that needs too much.
const PIPELINES_AT_ONCE = 3;
let compiling = 0;
const turns = [];

async function compileInTurn(compile) {
  if (compiling < PIPELINES_AT_ONCE) compiling++;
  else await new Promise((turn) => turns.push(turn));
  try {
    return allocGpu(await compile());
  } finally {
    const next = turns.shift();
    if (next) next();
    else compiling--;
  }
}

export async function gpuDeviceCreateComputePipelineAsync(deviceHandle, descJson) {
  try {
    const [device, desc] = [getGpu(deviceHandle), resolveComputePipelineDescriptor(JSON.parse(descJson))];
    return await compileInTurn(() => device.createComputePipelineAsync(desc));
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
    const [device, desc] = [getGpu(deviceHandle), resolveRenderPipelineDescriptor(JSON.parse(descJson))];
    return await compileInTurn(() => device.createRenderPipelineAsync(desc));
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

function gpuEncoderCopyBufferToTexture(encHandle, descJson) {
  const raw = JSON.parse(descJson);
  getGpu(encHandle).copyBufferToTexture(
    resolveTexelCopyBuffer(raw.source),
    resolveTexelCopyTexture(raw.destination),
    raw.copySize,
  );
}

function gpuEncoderCopyTextureToBuffer(encHandle, descJson) {
  const raw = JSON.parse(descJson);
  getGpu(encHandle).copyTextureToBuffer(
    resolveTexelCopyTexture(raw.source),
    resolveTexelCopyBuffer(raw.destination),
    raw.copySize,
  );
}

function gpuEncoderCopyTextureToTexture(encHandle, descJson) {
  const raw = JSON.parse(descJson);
  getGpu(encHandle).copyTextureToTexture(
    resolveTexelCopyTexture(raw.source),
    resolveTexelCopyTexture(raw.destination),
    raw.copySize,
  );
}

export function gpuEncoderFinish(encHandle, label) {
  return allocGpu(getGpu(encHandle).finish(label ? { label } : undefined));
}

let replayDynOffsets = new Uint32Array(16);

function ensureReplayDynOffsets(count) {
  if (replayDynOffsets.length >= count) return replayDynOffsets;
  let next = replayDynOffsets.length;
  while (next < count) next *= 2;
  replayDynOffsets = new Uint32Array(next);
  return replayDynOffsets;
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
  const effDpr = Number(entry.dpr || globalThis.devicePixelRatio || received?.dpr || 1);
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
  if (page && (entry.metrics?.width !== metrics.width || entry.metrics.height !== metrics.height)) {
    page.tell("givenCanvasSized", metrics.width, metrics.height);
  }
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
  if (!canvas && page) throw new Error(`A game in a worker has one canvas, that of window "${GIVEN_WINDOW}": window "${windowId}" cannot have another.`);
  if (!canvas) throw new Error(`Canvas "${selectorOrId}" was not found for window "${windowId}".`);
  const ctx = canvas.getContext?.("webgpu") ?? null;
  const contextHandle = ctx ? allocGpu(ctx) : 0;
  const entry = {
    canvas,
    ctx,
    contextHandle,
    syncDpr: Boolean(syncDpr),
    shownWidth: received?.shownWidth ?? 0,
    shownHeight: received?.shownHeight ?? 0,
    dpr: received?.dpr ?? 0,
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

// Threaded hosts must not enter C# synchronously while a Step is importing JS.
export function canvasWaitResize(windowId, token, previous) {
  const entry = attachedCanvases.get(windowId);
  if (!entry) return Promise.resolve("");
  if (!previous) {
    entry.finishResize?.("");
    entry.resizeToken = token;
  }
  if (entry.resizeToken !== token) return Promise.resolve("");
  if (entry.metricsJson !== previous) return Promise.resolve(entry.metricsJson);
  return new Promise(resolve => {
    entry.finishResize = entry.onResize = value => {
      entry.finishResize = entry.onResize = null;
      resolve(value);
    };
  });
}

export function canvasStopResize(windowId) {
  const entry = attachedCanvases.get(windowId);
  if (!entry) return;
  entry.resizeToken = null;
  entry.finishResize?.("");
  entry.onResize = null;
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
      devicePixelRatio: Number(globalThis.devicePixelRatio || received?.dpr || 1),
    });
  }
  const dpr = Number(globalThis.devicePixelRatio || entry.dpr || received?.dpr || 1);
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
  canvasStopResize(windowId);
  attachedCanvases.delete(windowId);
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

// Calls dispatch with "focus", "blur" or "background" whenever that changes, and at once when it is not "focus".
function watchWindowFocus(doc, dispatch) {
  const view = doc.defaultView;
  let state = "focus";
  const set = (next) => {
    if (state === next) return;
    state = next;
    dispatch(next);
  };
  const hide = () => set("background");
  const show = () => set(doc.hidden ? "background" : doc.hasFocus?.() === false ? "blur" : "focus");
  const focus = () => { if (!doc.hidden) set("focus"); };
  const blur = () => { if (state !== "background") set("blur"); };
  doc.addEventListener("visibilitychange", show);
  view.addEventListener("pagehide", hide);
  view.addEventListener("pageshow", show);
  view.addEventListener("focus", focus);
  view.addEventListener("blur", blur);
  show();
  return () => {
    doc.removeEventListener("visibilitychange", show);
    view.removeEventListener("pagehide", hide);
    view.removeEventListener("pageshow", show);
    view.removeEventListener("focus", focus);
    view.removeEventListener("blur", blur);
  };
}

export function inputAttach(windowId, selectorOrId) {
  inputDetach(windowId);
  const canvas = resolveCanvas(selectorOrId, windowId);
  if (!canvas) throw new Error(`Canvas "${selectorOrId}" was not found for input window "${windowId}".`);

  if (page) {
    page.tell("inputAttach", windowId, selectorOrId);
    return;
  }

  if (typeof canvas.getAttribute === "function" && canvas.getAttribute("tabindex") === null) {
    canvas.setAttribute?.("tabindex", "0");
  }

  const isGiven = given?.canvas === canvas;
  const backing = isGiven ? given : canvas;
  const cleanups = [];
  const held = createHeldTracker();
  const gamepads = createGamepadDiffTracker();
  let disposed = false;
  let pollingGamepads = false;
  let composing = false;
  let imeOn = false;
  let latinOn = false;
  let pasteKey = false;
  let textarea = null;
  let lastPointer = [0, 0];
  let lockPoint = null;

  const send = (event) => {
    if (disposed) return;
    if (isGiven) given.post({ type: "icicle:input", event });
    else readyInputEvents.push(event);
  };
  const enqueue = (ev) => {
    if (held.track(ev)) send(ev);
  };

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
    gamepads.diff(windowId, snapshots).forEach(send);
  };

  // A game on the page polls when it takes its input. For one in a worker the page looks once a frame while a pad is there.
  const pollGamepadsEachFrame = () => {
    if (disposed || pollingGamepads) return;
    pollGamepads();
    if (!gamepads.hasConnected()) return;
    pollingGamepads = true;
    globalThis.requestAnimationFrame(() => {
      pollingGamepads = false;
      pollGamepadsEachFrame();
    });
  };

  let cachedRect = { left: 0, top: 0, width: 0, height: 0 };
  let rectDirty = true;
  const markRectDirty = () => { rectDirty = true; };
  const canObserveRect = typeof globalThis.ResizeObserver === "function";
  if (canObserveRect) {
    const ro = new globalThis.ResizeObserver(markRectDirty);
    ro.observe(canvas);
    cleanups.push(() => ro.disconnect());
  }
  const shown = () => {
    if (rectDirty || !canObserveRect) {
      const r = canvas.getBoundingClientRect?.();
      cachedRect = { left: Number(r?.left || 0), top: Number(r?.top || 0), width: Number(r?.width || 0), height: Number(r?.height || 0) };
      rectDirty = false;
    }
    const sx = cachedRect.width > 0 ? backing.width / cachedRect.width : 1;
    const sy = cachedRect.height > 0 ? backing.height / cachedRect.height : 1;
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

  // The canvas gets no text from the browser, and an input method does not work there.
  const latinEvent = (e) => {
    const alone = !e.ctrlKey && !e.metaKey && !e.altKey;
    if (!latinOn || !(alone || e.getModifierState?.("AltGraph")) || /^F\d+$/.test(e.key)) return;
    // Tab would leave the canvas, and Firefox searches the page at a slash.
    e.preventDefault?.();
    if ([...String(e.key ?? "")].length === 1) enqueue({ kind: "text", window: windowId, text: e.key });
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

  const applyImeState = (active, x, y, width, height, latin) => {
    const wasOn = imeOn;
    imeOn = Boolean(active) && !latin;
    latinOn = Boolean(active) && Boolean(latin);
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
  listen(canvas, "keydown", (e) => {
    keyEvent("down", e);
    latinEvent(e);
  });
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

  const focusEvent = (type) => {
    const focused = type === "focus";
    if (!focused) {
      release();
      setPointerLock(false);
    }
    send({ kind: "focus", window: windowId, focused, background: type === "background" });
  };
  const view = canvas.ownerDocument?.defaultView;
  if (view) {
    listen(view, "resize", markRectDirty, { passive: true });
    listen(view, "scroll", markRectDirty, { capture: true, passive: true });
    cleanups.push(watchWindowFocus(canvas.ownerDocument, focusEvent));
    if (isGiven) {
      listen(view, "gamepadconnected", pollGamepadsEachFrame);
      pollGamepadsEachFrame();
    }
  }

  inputWindows.set(windowId, {
    pollGamepads,
    applyImeState,
    setCursor(cursor) {
      if (canvas.style) canvas.style.cursor = cursor;
    },
    setPointerLock,
    dispose() {
      if (disposed) return;
      setPointerLock(false);
      disposed = true;
      for (const cleanup of cleanups.splice(0)) cleanup();
      textarea?.remove();
      textarea = null;
    },
  });
}

export function inputDetach(windowId) {
  page?.tell("inputDetach", windowId);
  const handle = inputWindows.get(windowId);
  if (!handle) return;
  inputWindows.delete(windowId);
  handle.dispose();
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

// A phase is sent as its place in the list, which is its value in the engine's enum of that kind.
const inputPhases = {
  pointer: ["down", "move", "up", "cancel"],
  key: ["down", "up"],
  ime: ["start", "update", "commit", "cancel"],
  touch: ["start", "move", "end", "cancel"],
};

function inputPhaseByte(ev) {
  const at = inputPhases[ev.kind].indexOf(ev.phase);
  if (at < 0) throw new Error(`A ${ev.kind} event has no phase "${ev.phase}".`);
  return at;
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
        inputBinBuf[pos++] = inputPhaseByte(ev);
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
        inputBinBuf[pos++] = inputPhaseByte(ev);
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
        inputBinBuf[pos++] = inputPhaseByte(ev);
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
        inputBinBuf[pos++] = ev.background ? 2 : ev.focused ? 1 : 0;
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
        inputBinBuf[pos++] = inputPhaseByte(ev);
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
    for (const handle of inputWindows.values()) handle.pollGamepads();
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

export function inputSetImeState(windowId, active, x, y, width, height, latin) {
  page?.tell("inputSetImeState", windowId, active, x, y, width, height, latin);
  inputWindows.get(windowId)?.applyImeState(active, x, y, width, height, latin);
}

export function inputSetCursor(windowId, cursor) {
  page?.tell("inputSetCursor", windowId, cursor);
  inputWindows.get(windowId)?.setCursor(cursor);
}

export function inputSetPointerLock(windowId, locked) {
  page?.tell("inputSetPointerLock", windowId, locked);
  inputWindows.get(windowId)?.setPointerLock(Boolean(locked));
}

export function inputTakeRecentPaste() {
  const paste = recentPaste;
  recentPaste = null;
  return paste && perfNow() - paste.at < PASTE_WAIT_MS ? paste.text : null;
}

export async function clipboardReadText() {
  if (page) return page.ask("clipboardReadText");
  const paste = inputTakeRecentPaste();
  if (paste !== null) return paste;
  const clip = typeof navigator !== "undefined" ? navigator.clipboard : undefined;
  if (!clip) throw new Error("Only a page in a secure context has the clipboard.");
  return await clip.readText();
}

export async function clipboardWriteText(text) {
  if (page) return page.ask("clipboardWriteText", text);
  recentPaste = null;
  const clip = typeof navigator !== "undefined" ? navigator.clipboard : undefined;
  if (!clip) throw new Error("Only a page in a secure context has the clipboard.");
  await clip.writeText(text);
}

// ---------------------------------------------------------------------------
// Web Audio Bridge (lazy AudioContext, autoplay unlock, voices that wait for their decode)
// ---------------------------------------------------------------------------

// The bytes of an AudioVoiceMix, as C# lays them out: 36 of them.
function readVoiceMix(bytes, at) {
  const f32 = (field) => bytes.getFloat32(at + field * 4, true);
  return { left: f32(0), right: f32(1), echo: f32(2), cutoff: f32(3), pitch: f32(4), loop: bytes.getUint8(at + 20) !== 0, spatial: bytes.getUint8(at + 21) !== 0,
    headphones: bytes.getUint8(at + 22) !== 0, direction: [f32(6), f32(7), f32(8)] };
}

// How fast a changed loudness or cutoff glides there: after this many seconds a third of the way is left.
const AUDIO_GLIDE = 0.015;

// The half that makes the sound, on the page. Each load of a clip has its own data number, so a voice keeps the data it
// started with while the clip already has other data.
function createAudioOutput(decoded, statusChanged) {
  let ctx = undefined;
  let closed = false;
  const sounds = new Map(); // data -> { buffer }: undefined while it is being decoded, null when there is nothing to play
  const voices = new Map();
  // voice id -> { sound, mix, at, since }: started, but its data is still being decoded, or the page may not make sound yet.
  // It was `at` seconds in at `since`.
  const waiting = new Map();

  function status() {
    if (!ctx) return { state: typeof globalThis.AudioContext === "function" ? "suspended" : "headless", sampleRate: 48000 };
    const state = ctx.state === "running" || ctx.state === "closed" ? ctx.state : "suspended";
    return { state, sampleRate: ctx.sampleRate };
  }

  function ensureContext() {
    if (closed) return undefined;
    if (!ctx) {
      const Ctor = globalThis.AudioContext;
      if (typeof Ctor !== "function") return undefined;
      try {
        ctx = new Ctor({ sampleRate: 48000 }); // The rate at which the engine works out what it gives to a context.
        ctx.onstatechange = () => {
          startWaiting();
          statusChanged();
        };
        if (background) ctx.suspend().catch(() => {});
      } catch {
        ctx = undefined;
      }
    }
    return ctx;
  }

  function stopVoice(voiceId) {
    waiting.delete(voiceId);
    const active = voices.get(voiceId);
    if (!active) return;
    voices.delete(voiceId);
    try { active.source.stop(); } catch {}
    for (const node of [active.source, ...active.nodes]) node.disconnect();
  }

  const rateOf = (mix) => Math.max(0.01, mix.pitch);

  let echoes = undefined; // What all voices send into the rooms.
  const rooms = []; // { gain, sound }: how much of it goes in, and the convolution
  let roomGains = [0, 0];

  function echoBus() {
    if (!echoes) {
      echoes = gainOf(1);
      echoes.channelCount = 1;
      echoes.channelCountMode = "explicit";
    }
    return echoes;
  }

  function gainOf(value) {
    const node = ctx.createGain();
    node.gain.value = value;
    return node;
  }

  // A spatial voice is mixed down to one channel, dulled and given to each ear as loud as the engine says. Two gains cost less
  // than a panner that moves, and do the same as the mixer of the desktop. For headphones the panner of the browser has the
  // measured heads. A flat voice keeps its channels.
  function wireVoice(voice, mix) {
    for (const node of [voice.source, ...voice.nodes]) node.disconnect();
    voice.spatial = mix.spatial;
    voice.head = undefined;
    voice.echo = undefined;
    voice.left = gainOf(mix.left);
    if (!mix.spatial) {
      voice.nodes = [voice.left];
      voice.source.connect(voice.left).connect(ctx.destination);
      return;
    }
    voice.dull = ctx.createBiquadFilter();
    voice.dull.channelCount = 1;
    voice.dull.channelCountMode = "explicit";
    voice.dull.Q.value = 20 * Math.log10(Math.SQRT1_2);
    voice.dull.frequency.value = mix.cutoff;
    voice.source.connect(voice.dull);
    if (mix.headphones) {
      voice.head = ctx.createPanner();
      voice.head.panningModel = "HRTF";
      voice.head.rolloffFactor = 0;
      place(voice.head, mix.direction);
      voice.nodes = [voice.dull, voice.left, voice.head];
      voice.dull.connect(voice.left).connect(voice.head).connect(ctx.destination);
    } else {
      voice.right = gainOf(mix.right);
      const ears = ctx.createChannelMerger(2);
      voice.nodes = [voice.dull, voice.left, voice.right, ears];
      voice.dull.connect(voice.left).connect(ears, 0, 0);
      voice.dull.connect(voice.right).connect(ears, 0, 1);
      ears.connect(ctx.destination);
    }
    sendEcho(voice, mix.echo);
  }

  // Only a voice that has been in a room has a way there.
  function sendEcho(voice, loudness) {
    if (voice.echo) {
      glide(voice.echo.gain, loudness);
    } else if (loudness > 0) {
      voice.echo = gainOf(loudness);
      voice.nodes.push(voice.echo);
      voice.dull.connect(voice.echo).connect(echoBus());
    }
  }

  // The listener of the context stays where it is, at the origin and facing -Z. A panner glides to its new place by itself.
  function place(head, [right, up, back]) {
    head.positionX.value = right;
    head.positionY.value = up;
    head.positionZ.value = back;
  }

  const glide = (param, value) => param.setTargetAtTime(value, ctx.currentTime, AUDIO_GLIDE);

  function changeVoice(voice, mix) {
    voice.source.playbackRate.value = rateOf(mix);
    voice.source.loop = mix.loop;
    if (mix.spatial !== voice.spatial || mix.headphones !== (voice.head !== undefined)) {
      wireVoice(voice, mix);
      return;
    }
    glide(voice.left.gain, mix.left);
    if (!mix.spatial) return;
    if (voice.head) place(voice.head, mix.direction);
    else glide(voice.right.gain, mix.right);
    glide(voice.dull.frequency, mix.cutoff);
    sendEcho(voice, mix.echo);
  }

  function startVoice(voiceId, mix, buffer, offset) {
    const voice = { source: ctx.createBufferSource(), nodes: [] };
    voice.source.buffer = buffer;
    voice.source.playbackRate.value = rateOf(mix);
    voice.source.loop = mix.loop;
    wireVoice(voice, mix);
    voices.set(voiceId, voice);
    voice.source.start(0, Math.max(0, offset));
  }

  // The game counts a voice's time from when it asked for it, whether or not there is sound yet. The clock of the context stands
  // still until the browser lets it sound.
  const now = () => performance.now() / 1000;
  function advance(waiter) {
    waiter.at += (now() - waiter.since) * rateOf(waiter.mix);
    waiter.since = now();
  }

  // Before the player has done something on the page a browser starts no source, and says so in its console for each.
  function startWaiting() {
    if (ctx?.state !== "running") return;
    for (const [voiceId, voice] of [...waiting]) {
      const buffer = voice.sound.buffer;
      if (buffer === undefined) continue;
      waiting.delete(voiceId);
      if (!buffer) continue;
      advance(voice);
      if (voice.mix.loop) startVoice(voiceId, voice.mix, buffer, voice.at % buffer.duration);
      else if (voice.at < buffer.duration) startVoice(voiceId, voice.mix, buffer, voice.at);
    }
  }

  let background = false;
  let sounded = false; // when the page went out of sight
  const stopWatching = globalThis.document?.defaultView && watchWindowFocus(document, (type) => {
    if (background === (type === "background")) return;
    background = !background;
    if (background) {
      waiting.forEach(advance);
      sounded = ctx?.state === "running";
      ctx?.suspend().catch(() => {});
    } else {
      // Without frames the game stood still meanwhile.
      for (const waiter of waiting.values()) waiter.since = now();
      if (sounded) ctx?.resume().catch(() => {});
    }
  });
  const unlock = () => {
    if (!background && ctx && ctx.state === "suspended") {
      ctx.resume().catch(() => {});
    }
  };
  const win = typeof globalThis.addEventListener === "function" ? globalThis : undefined;
  win?.addEventListener("pointerdown", unlock, { passive: true });
  win?.addEventListener("keydown", unlock, { passive: true });

  return {
    status,
    load(clipId, data, bytes) {
      const sound = { buffer: undefined };
      sounds.set(data, sound);
      const finish = (buffer, error) => {
        if (closed) return;
        sound.buffer = buffer ?? null;
        decoded(clipId, data, error);
        startWaiting();
      };
      const audio = ensureContext();
      if (audio) audio.decodeAudioData(bytes).then((buffer) => finish(buffer), (error) => finish(undefined, String(error)));
      else finish(null);
    },
    drop(data) {
      sounds.delete(data);
    },
    playVoice(voiceId, data, offset, mix) {
      stopVoice(voiceId);
      const sound = sounds.get(data);
      if (!sound || sound.buffer === null) return;
      waiting.set(voiceId, { sound, mix: readVoiceMix(new DataView(mix), 0), at: offset, since: now() });
      startWaiting();
    },
    updateVoices(changes) {
      const bytes = new DataView(changes);
      for (let at = 0; at < bytes.byteLength; at += 40) {
        const voiceId = bytes.getInt32(at, true);
        const mix = readVoiceMix(bytes, at + 4);
        const voice = voices.get(voiceId);
        const waiter = waiting.get(voiceId);
        if (voice) changeVoice(voice, mix);
        else if (waiter) {
          advance(waiter);
          waiter.mix = mix;
        }
      }
    },
    stopVoice,
    setRoom(room, left, right) {
      if (!ensureContext()) return;
      const ears = [new Float32Array(left), new Float32Array(right)];
      // 512 samples late, as the mixer of the desktop has to be.
      const click = ctx.createBuffer(2, 512 + ears[0].length, 48000);
      ears.forEach((samples, ear) => click.copyToChannel(samples, ear, 512));
      if (rooms[room]) {
        echoBus().disconnect(rooms[room].gain);
        rooms[room].gain.disconnect();
        rooms[room].sound.disconnect();
      }
      const [gain, sound] = [gainOf(roomGains[room]), ctx.createConvolver()];
      sound.normalize = false;
      sound.buffer = click;
      echoBus().connect(gain).connect(sound).connect(ctx.destination);
      rooms[room] = { gain, sound };
    },
    setOutput(...gains) {
      roomGains = gains;
      rooms.forEach(({ gain }, room) => glide(gain.gain, gains[room]));
    },
    resume() {
      if (!background && ensureContext()) unlock();
    },
    dispose() {
      if (closed) return;
      closed = true;
      stopWatching?.();
      win?.removeEventListener("pointerdown", unlock);
      win?.removeEventListener("keydown", unlock);
      for (const vid of [...voices.keys()]) stopVoice(vid);
      sounds.clear();
      waiting.clear();
      if (ctx) {
        const closing = ctx;
        ctx = undefined;
        closing.close().catch(() => {});
      }
    },
  };
}

// The outputs of a game in a worker, on its page. The game is told each new status, since it cannot look.
const workerAudio = new Map(); // audio id -> { output, tellStatus }

function connectWorkerAudio(id) {
  const post = (name, ...values) => given.post({ type: "icicle:audio", id, name, values });
  let told = {};
  const tellStatus = () => {
    const now = output.status();
    if (now.state === told.state && now.sampleRate === told.sampleRate) return;
    told = now;
    post("status", now);
  };
  const output = createAudioOutput((...values) => post("decoded", ...values), tellStatus);
  return { output, tellStatus };
}

function workerAudioCall(id, name, ...args) {
  if (!workerAudio.has(id)) workerAudio.set(id, connectWorkerAudio(id));
  const { output, tellStatus } = workerAudio.get(id);
  output[name](...args);
  if (name === "dispose") workerAudio.delete(id);
  else tellStatus();
}

let nextAudioId = 1;
const audioInstances = new Map();

// The half that answers at once, where the game runs: which clips have data, and which failed.
export function audioCreate() {
  const id = nextAudioId++;
  const clips = new Map(); // clip id -> its decoded data
  const loads = new Map(); // clip id -> its latest data, while that is being decoded
  const failures = new Map(); // clip id -> why its latest data did not decode, until taken
  let lastData = 0;
  let status = { state: "suspended", sampleRate: 48000 };

  const heard = {
    decoded(clipId, data, error) {
      if (loads.get(clipId) !== data) return;
      loads.delete(clipId);
      if (error === undefined) {
        drop(clips.get(clipId));
        clips.set(clipId, data);
      } else {
        drop(data);
        failures.set(clipId, error);
      }
    },
    status(value) { status = value; },
  };
  const output = page
    ? new Proxy({}, { get: (_, name) => (...args) => page.tell("workerAudioCall", id, name, ...args) })
    : createAudioOutput(heard.decoded, () => {});
  const drop = (data) => { if (data !== undefined) output.drop(data); };

  if (page) output.status(); // The page answers with its first status.

  audioInstances.set(id, {
    heard,
    output,
    status: page ? () => status : output.status,
    loadClip(clipId, bytes) {
      drop(loads.get(clipId));
      failures.delete(clipId);
      loads.set(clipId, ++lastData);
      output.load(clipId, lastData, unsharedBytes(bytes).slice().buffer);
    },
    takeClipFailure() {
      for (const [clipId, error] of failures) {
        failures.delete(clipId);
        return `${clipId} ${error}`;
      }
      return null;
    },
    unloadClip(clipId) {
      drop(clips.get(clipId));
      drop(loads.get(clipId));
      clips.delete(clipId);
      loads.delete(clipId);
      failures.delete(clipId);
    },
    playVoice(voiceId, clipId, offset, mix) {
      const data = loads.get(clipId) ?? clips.get(clipId);
      if (data === undefined) return false;
      output.playVoice(voiceId, data, offset, asByteView(mix).slice().buffer);
      return true;
    },
  });
  return id;
}

export function audioGetState(id) {
  return audioInstances.get(id)?.status().state ?? "closed";
}

export function audioGetSampleRate(id) {
  return audioInstances.get(id)?.status().sampleRate ?? 0;
}

export function audioLoadClip(id, clipId, bytes) {
  audioInstances.get(id)?.loadClip(clipId, bytes);
}

export function audioTakeClipFailure(id) {
  return audioInstances.get(id).takeClipFailure();
}

export function audioUnloadClip(id, clipId) {
  audioInstances.get(id)?.unloadClip(clipId);
}

export function audioPlayVoice(id, voiceId, clipId, offset, mix) {
  return audioInstances.get(id).playVoice(voiceId, clipId, offset, mix);
}

export function audioUpdateVoices(id, changes) {
  audioInstances.get(id)?.output.updateVoices(asByteView(changes).slice().buffer);
}

export function audioStopVoice(id, voiceId) {
  audioInstances.get(id)?.output.stopVoice(voiceId);
}

export function audioSetRoom(id, room, left, right) {
  audioInstances.get(id)?.output.setRoom(room, asByteView(left).slice().buffer, asByteView(right).slice().buffer);
}

export function audioSetOutput(id, roomA, roomB) {
  audioInstances.get(id)?.output.setOutput(roomA, roomB);
}

export function audioResume(id) {
  audioInstances.get(id)?.output.resume();
}

export function audioDispose(id) {
  const inst = audioInstances.get(id);
  if (!inst) return;
  audioInstances.delete(id);
  inst.output.dispose();
}

// ---------------------------------------------------------------------------
// Storage Bridge (localStorage with "icicle.save:" prefix; failures reject to the caller)
// ---------------------------------------------------------------------------

function storageLocal(op, key, value) {
  const ls = globalThis.localStorage;
  if (!ls) throw new Error("localStorage is unavailable");
  switch (op) {
    case "get":
      return ls.getItem(`${STORAGE_PREFIX}${key}`);
    case "set":
      ls.setItem(`${STORAGE_PREFIX}${key}`, value);
      return null;
    case "replace": {
      const current = ls.getItem(STORAGE_PREFIX + key);
      if (current !== value.expected) return false;
      if (current !== null && value.backupKey != null) ls.setItem(STORAGE_PREFIX + value.backupKey, current);
      ls.setItem(STORAGE_PREFIX + key, value.next);
      return true;
    }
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
  return page ? page.ask("storageLocal", op, key, value) : new Promise((resolve) => resolve(storageLocal(op, key, value)));
}

export function storageGet(key) {
  return storageCall("get", key);
}

export function storageSet(key, value) {
  return storageCall("set", key, value);
}

export function storageTryReplace(key, expected, next, backupKey) {
  const replace = () => storageCall("replace", key, { expected: expected ?? null, next, backupKey });
  const locks = globalThis.navigator?.locks;
  return locks ? locks.request(STORAGE_PREFIX + key, replace) : replace();
}

export function storageRemove(key) {
  return storageCall("remove", key);
}

export function storageKeys(prefix) {
  return storageCall("keys", prefix);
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

export async function fetchBegin(url) {
  return finishFetch(await fetch(url));
}

export async function fetchRangeBegin(url, start, endInclusive) {
  return finishFetch(await fetch(url, { headers: { Range: `bytes=${start}-${endInclusive}` } }));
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
export function joltWorldCapture(w, image) { return requireJolt().ij_world_capture(w >>> 0, image >>> 0) | 0; }
export function joltWorldGoBack(w, image) { return requireJolt().ij_world_go_back(w >>> 0, image >>> 0) | 0; }
export function joltWorldDropImage(w, image) { requireJolt().ij_world_drop_image(w >>> 0, image >>> 0); }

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
export function joltQueryOverlapPoint(w, px, py, pz, isPlanar, mask, includeSensors, exBytes, exCount, outEntBytes, cap) {
  const x = requireJolt(), xv = asByteView(exBytes), ov = asByteView(outEntBytes), c = cap >>> 0;
  const xp = joltSlot(x, "c", xv.byteLength), op = joltSlot(x, "d", c * 8);
  joltIn(x, xp, xv);
  const n = x.ij_query_overlap_point(w >>> 0, px, py, pz, isPlanar >>> 0, mask >>> 0, includeSensors >>> 0, xp, exCount >>> 0, op, c) >>> 0;
  joltOut(x, op, ov, Math.min(n, c) * 8);
  return n | 0;
}
export function joltQueryRaycastBatch(w, reqsBytes, count, outHitsBytes, outFlagsBytes) {
  const n = count >>> 0;
  if (n === 0) return 0;
  const x = requireJolt(), rv = asByteView(reqsBytes), hv = asByteView(outHitsBytes), fv = asByteView(outFlagsBytes);
  const rp = joltSlot(x, "a", rv.byteLength), hp = joltSlot(x, "d", n * 40), fp = joltSlot(x, "e", n);
  joltIn(x, rp, rv);
  const hits = x.ij_query_raycast_batch(w >>> 0, rp, n, hp, fp) >>> 0;
  joltOut(x, hp, hv, n * 40);
  joltOut(x, fp, fv, n);
  return hits | 0;
}
export function joltQueryShapeCastBatch(w, reqsBytes, count, outHitsBytes, outFlagsBytes) {
  const n = count >>> 0;
  if (n === 0) return 0;
  const x = requireJolt(), rv = asByteView(reqsBytes), hv = asByteView(outHitsBytes), fv = asByteView(outFlagsBytes);
  const rp = joltSlot(x, "a", rv.byteLength), hp = joltSlot(x, "d", n * 40), fp = joltSlot(x, "e", n);
  joltIn(x, rp, rv);
  const hits = x.ij_query_shape_cast_batch(w >>> 0, rp, n, hp, fp) >>> 0;
  joltOut(x, hp, hv, n * 40);
  joltOut(x, fp, fv, n);
  return hits | 0;
}
export function joltQueryOverlapShapeBatch(w, reqsBytes, count, outEntBytes, entityCap, outOffsetsBytes, outCountsBytes) {
  const n = count >>> 0;
  if (n === 0) return 0;
  const x = requireJolt(), rv = asByteView(reqsBytes), ev = asByteView(outEntBytes);
  const ov = asByteView(outOffsetsBytes), cv = asByteView(outCountsBytes), cap = entityCap >>> 0;
  const rp = joltSlot(x, "a", rv.byteLength);
  const ep = joltSlot(x, "b", cap * 8);
  const op = joltSlot(x, "c", ov.byteLength > 0 ? n * 4 : 0);
  const cp = joltSlot(x, "d", cv.byteLength > 0 ? n * 4 : 0);
  joltIn(x, rp, rv);
  const total = x.ij_query_overlap_shape_batch(w >>> 0, rp, n, ep, cap, op, cp) >>> 0;
  joltOut(x, ep, ev, Math.min(total, cap) * 8);
  if (op) joltOut(x, op, ov, n * 4);
  if (cp) joltOut(x, cp, cv, n * 4);
  return total | 0;
}
