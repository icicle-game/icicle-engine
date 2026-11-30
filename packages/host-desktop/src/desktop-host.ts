import {
  createHeldInputTracker,
  type Host,
  type HostImeState,
  type HostInput,
  type HostInputEvent,
  type HostWindowControls,
  type Nullable,
  type Optional,
  type PresentationTarget,
  type UpscalerKind,
} from "@icicle-engine/core";
import { type NodeHostOptions, nodeHost } from "@icicle-engine/host-node";
import { systemFontFallback } from "./font-fallback.ts";
import {
  type DesktopNativeAddon,
  loadDesktopNativeAddon,
  type NativePollResult,
  type NativeWindowInfo,
} from "./native-addon.ts";
import { createDesktopNativeUpscaler } from "./native-upscaler.ts";

export interface DesktopHostOptions extends Omit<NodeHostOptions, "adapter" | "upscaler"> {
  /** Native GLFW window registry id; defaults to `"main"`. */
  readonly id?: Optional<string>;
  readonly title?: Optional<string>;
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  readonly resizable?: Optional<boolean>;
  /** When false, creates a frameless OS window without a native titlebar; defaults to `true`. */
  readonly decorated?: Optional<boolean>;
  readonly highDpi?: Optional<boolean>;
  /** When true, runs GLFW on its built-in null platform and hides the native window. */
  readonly headless?: Optional<boolean>;
  /** WebGPU adapter selection; defaults to `"hardware"` for real desktop GPU execution. */
  readonly adapter?: Optional<"hardware" | "software">;
  /** Native upscaler preference; `"auto"` probes vendor SDKs and falls back cleanly to WGSL. */
  readonly upscaler?: Optional<"auto" | UpscalerKind>;
  /** Optional preloaded native addon instance. */
  readonly addon?: Optional<DesktopNativeAddon>;
  /**
   * Hears the OS ask to close the window, such as Alt+F4; the window then stays open until
   * `windowControls.close`. Without it the request closes the window.
   */
  readonly onCloseRequest?: Optional<() => void>;
}

export interface DesktopWindowHandle {
  readonly id: string;
  readonly info: NativeWindowInfo;
  readonly width: number;
  readonly height: number;
  readonly scaleFactor: number;
  readonly presentedFrames: number;
  readonly uploadedFrames: number;
  readonly rendererName: string;
  readonly closeRequested: boolean;
  setTitle(title: string): boolean;
  setSize(width: number, height: number): boolean;
  getClipboardText(): string;
  setClipboardText(text: string): boolean;
}

export interface DesktopHostHandle {
  readonly host: Host;
  readonly window: DesktopWindowHandle;
  /** Polls GLFW events, updates window metrics/close state, and queues HostInput events. */
  pollEvents(): NativePollResult;
  /** Waits for pending GPU readback slots and uploads the latest rendered frame to GLFW. */
  flushPresent(): Promise<void>;
  /** Releases GPU backing textures and destroys the GLFW native window. */
  dispose(): void;
}

interface StagingSlot {
  buffer: GPUBuffer;
  width: number;
  height: number;
  bytesPerRow: number;
  pending: boolean;
  inFlight: Optional<Promise<void>>;
}

interface UploadedFrameBuffer {
  readonly pixels: Uint8Array;
  readonly width: number;
  readonly height: number;
  readonly bytesPerRow: number;
  readonly format: GPUTextureFormat;
}

interface BackingTextureState {
  device: GPUDevice;
  format: GPUTextureFormat;
  usage: GPUTextureUsageFlags;
  texture: Optional<GPUTexture>;
  width: number;
  height: number;
  slots: StagingSlot[];
  latest: Optional<UploadedFrameBuffer>;
  latestSeq: number;
  uploadedSeq: number;
}

const align256 = (bytes: number): number => Math.ceil(bytes / 256) * 256;

const isFourByteColorFormat = (format: GPUTextureFormat): boolean =>
  format === "rgba8unorm" ||
  format === "rgba8unorm-srgb" ||
  format === "bgra8unorm" ||
  format === "bgra8unorm-srgb";

/**
 * Creates a native desktop Host combining Node 24 (`worker_threads`, Dawn WebGPU, `node-io`),
 * a GLFW 3.4 native window (`PresentationTarget` + `HostInput` + clipboard/cursor/IME), and
 * the cross-vendor native upscaler adapter.
 */
export function createDesktopHost(options: DesktopHostOptions = {}): DesktopHostHandle {
  const headless = options.headless ?? false;

  const addon = options.addon ?? loadDesktopNativeAddon();
  const nativeWindowId = options.id ?? "main";
  const created = addon.createWindow({
    id: nativeWindowId,
    title: options.title ?? "Icicle Desktop",
    width: options.width ?? 1280,
    height: options.height ?? 720,
    resizable: options.resizable ?? true,
    decorated: options.decorated ?? true,
    highDpi: options.highDpi ?? true,
    hidden: headless,
    vulkan: !headless,
  });

  const base = nodeHost({
    adapter: options.adapter ?? "hardware",
    ...(options.unsafeApis !== undefined ? { unsafeApis: options.unsafeApis } : {}),
    ...(options.root !== undefined ? { root: options.root } : {}),
    ...(options.sharedMemory !== undefined ? { sharedMemory: options.sharedMemory } : {}),
    ...(options.threads !== undefined ? { threads: options.threads } : {}),
    ...(options.canBlock !== undefined ? { canBlock: options.canBlock } : {}),
    ...(options.coreBudget !== undefined ? { coreBudget: options.coreBudget } : {}),
    ...(options.onUncaught !== undefined ? { onUncaught: options.onUncaught } : {}),
  });

  const canvas = {
    width: Math.max(1, created.pixelWidth),
    height: Math.max(1, created.pixelHeight),
  };
  let scaleFactor = created.scaleFactor > 0 ? created.scaleFactor : 1;
  let presentedFrames = 0;
  let uploadedFrames = 0;
  let rendererName = "";
  let closeRequested = false;
  let disposed = false;
  let backing: Optional<BackingTextureState>;
  const pendingEvents: HostInputEvent[] = [];
  const held = createHeldInputTracker();
  const lastPointer = new Map<string, readonly [number, number]>();

  const destroyBacking = (state: Optional<BackingTextureState>): void => {
    if (!state) return;
    state.texture?.destroy();
    for (const slot of state.slots) {
      slot.buffer.destroy();
    }
    state.slots = [];
    state.latest = undefined;
  };

  const enqueueReadback = (state: BackingTextureState): void => {
    const tex = state.texture;
    if (!tex || !isFourByteColorFormat(state.format)) return;
    const w = state.width;
    const h = state.height;
    if (w <= 0 || h <= 0) return;
    const bytesPerRow = align256(w * 4);
    const byteLength = bytesPerRow * h;

    let slot = state.slots.find((s) => !s.pending);
    if (!slot) {
      if (state.slots.length >= 2) return;
      slot = {
        buffer: state.device.createBuffer({
          label: `desktop.present.staging.${state.slots.length}`,
          size: byteLength,
          usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
        }),
        width: w,
        height: h,
        bytesPerRow,
        pending: false,
        inFlight: undefined,
      };
      state.slots.push(slot);
    } else if (slot.width !== w || slot.height !== h || slot.bytesPerRow !== bytesPerRow) {
      slot.buffer.destroy();
      slot.buffer = state.device.createBuffer({
        label: "desktop.present.staging",
        size: byteLength,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      });
      slot.width = w;
      slot.height = h;
      slot.bytesPerRow = bytesPerRow;
    }

    const enc = state.device.createCommandEncoder({ label: "desktop.present.readback" });
    enc.copyTextureToBuffer(
      { texture: tex },
      { buffer: slot.buffer, bytesPerRow, rowsPerImage: h },
      { width: w, height: h },
    );
    state.device.queue.submit([enc.finish()]);

    const activeSlot = slot;
    activeSlot.pending = true;
    activeSlot.inFlight = activeSlot.buffer.mapAsync(GPUMapMode.READ).then(
      () => {
        if (!disposed && backing === state) {
          const pixels = new Uint8Array(activeSlot.buffer.getMappedRange()).slice();
          state.latest = { pixels, width: w, height: h, bytesPerRow, format: state.format };
          state.latestSeq += 1;
        }
        try {
          activeSlot.buffer.unmap();
        } catch {
          // Buffer may already be destroyed on dispose or resize.
        }
        activeSlot.pending = false;
        activeSlot.inFlight = undefined;
      },
      () => {
        activeSlot.pending = false;
        activeSlot.inFlight = undefined;
      },
    );
  };

  const uploadLatestToGlfw = (incrementFrame: boolean): void => {
    if (disposed) return;
    const latest = backing?.latest;
    const hasPixels =
      latest !== undefined && latest.width === canvas.width && latest.height === canvas.height;
    if (!incrementFrame && (!hasPixels || !backing || backing.uploadedSeq >= backing.latestSeq)) {
      return;
    }
    const res = addon.presentFrame(nativeWindowId, {
      width: canvas.width,
      height: canvas.height,
      frameIndex: incrementFrame ? presentedFrames + 1 : Math.max(1, presentedFrames),
      ...(hasPixels
        ? { pixels: latest.pixels, bytesPerRow: latest.bytesPerRow, format: latest.format }
        : {}),
    });
    if (res.presented && incrementFrame) {
      presentedFrames = res.frameCount;
    }
    if (res.uploadedFrames !== undefined) {
      uploadedFrames = res.uploadedFrames;
    }
    if (res.uploadedPixels && backing) {
      backing.uploadedSeq = backing.latestSeq;
    }
    if (res.rendererName) {
      rendererName = res.rendererName;
    }
  };

  const ensureBackingTexture = (): GPUTexture => {
    if (!backing) {
      throw new Error("Desktop PresentationTarget has not been configured with a GPUDevice.");
    }
    const w = Math.max(1, canvas.width);
    const h = Math.max(1, canvas.height);
    if (!backing.texture || backing.width !== w || backing.height !== h) {
      backing.texture?.destroy();
      backing.texture = backing.device.createTexture({
        label: `desktop.present.${nativeWindowId}`,
        size: [w, h],
        format: backing.format,
        usage: backing.usage | GPUTextureUsage.COPY_SRC,
      });
      backing.width = w;
      backing.height = h;
    }
    return backing.texture;
  };

  const presentationTarget: PresentationTarget = {
    canvas: canvas as unknown as HTMLCanvasElement,
    get scaleFactor(): number {
      return scaleFactor;
    },
    configure(config: GPUCanvasConfiguration): undefined {
      destroyBacking(backing);
      backing = {
        device: config.device,
        format: config.format,
        usage:
          (config.usage ?? GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC) |
          GPUTextureUsage.COPY_SRC,
        texture: undefined,
        width: 0,
        height: 0,
        slots: [],
        latest: undefined,
        latestSeq: 0,
        uploadedSeq: 0,
      };
      return undefined;
    },
    unconfigure(): undefined {
      destroyBacking(backing);
      backing = undefined;
      return undefined;
    },
    getCurrentTexture(): GPUTexture {
      return ensureBackingTexture();
    },
    present(): void {
      if (disposed) return;
      if (backing) enqueueReadback(backing);
      uploadLatestToGlfw(true);
    },
  };

  const pollEvents = (): NativePollResult => {
    if (disposed) {
      return { events: [], resized: [], closeRequested: [], quit: true };
    }
    const polled = addon.pollEvents();
    if (polled.quit) closeRequested = true;
    else if (!closeRequested && polled.closeRequested.includes(nativeWindowId)) {
      if (options.onCloseRequest) options.onCloseRequest();
      else closeRequested = true;
    }
    for (const r of polled.resized) {
      if (r.window === nativeWindowId) {
        canvas.width = Math.max(1, r.pixelWidth);
        canvas.height = Math.max(1, r.pixelHeight);
        if (r.scaleFactor > 0) scaleFactor = r.scaleFactor;
      }
    }
    const app = (window: string) => (window === nativeWindowId ? "main" : window);
    for (const native of polled.events) {
      const ev = { ...native, window: app(native.window) };
      if (ev.kind === "focus" && !ev.focused) pendingEvents.push(...held.release(ev.window));
      if (ev.kind === "pointer") lastPointer.set(ev.window, [ev.x, ev.y]);
      if (held.track(ev)) pendingEvents.push(ev);
    }
    // GLFW gives a drop no position; the pointer was last seen where the files landed.
    for (const { window, paths } of polled.droppedFiles ?? []) {
      const [x, y] = lastPointer.get(app(window)) ?? [0, 0];
      pendingEvents.push({ kind: "drop", window: app(window), x, y, paths });
    }
    return polled;
  };

  const input: HostInput = {
    drain(): readonly HostInputEvent[] {
      pollEvents();
      if (pendingEvents.length === 0) return [];
      return pendingEvents.splice(0, pendingEvents.length);
    },
    setImeState(_window: string, state: Nullable<HostImeState>): void {
      if (disposed) return;
      addon.setImeState(nativeWindowId, state);
    },
    setCursor(_window: string, cursor: string): void {
      if (disposed) return;
      addon.setCursor(nativeWindowId, cursor);
    },
    setPointerLock(_window: string, locked: boolean): void {
      if (disposed) return;
      addon.setPointerLock?.(nativeWindowId, locked);
    },
  };

  const upscalerPref = options.upscaler ?? "auto";
  const upscaler =
    upscalerPref === "none" || upscalerPref === "wgsl-fsr" || upscalerPref === "wgsl-fsr1"
      ? undefined
      : createDesktopNativeUpscaler({ preference: upscalerPref, addon });

  const presentationTargets = new Map<string, PresentationTarget>([["main", presentationTarget]]);

  const windowControls: HostWindowControls = {
    minimize(_window: string): void {
      if (!disposed) addon.minimizeWindow?.(nativeWindowId);
    },
    toggleMaximize(_window: string): void {
      if (!disposed) addon.toggleMaximizeWindow?.(nativeWindowId);
    },
    isMaximized(_window: string): boolean {
      return !disposed && (addon.isWindowMaximized?.(nativeWindowId) ?? false);
    },
    close(_window: string): void {
      if (disposed) return;
      closeRequested = true;
      addon.closeWindow?.(nativeWindowId);
    },
    startMove(_window: string): void {
      if (!disposed) addon.startWindowDrag?.(nativeWindowId, "move");
    },
    startResize(_window: string, edge): void {
      if (!disposed) addon.startWindowDrag?.(nativeWindowId, edge);
    },
  };

  const host: Host = {
    name: "desktop",
    sharedMemory: base.sharedMemory,
    threads: base.threads,
    canBlock: base.canBlock,
    coreBudget: base.coreBudget,
    ...(base.now ? { now: base.now } : {}),
    ...(base.timeOrigin !== undefined ? { timeOrigin: base.timeOrigin } : {}),
    ...(base.files ? { files: base.files } : {}),
    ...(base.writeImage ? { writeImage: base.writeImage } : {}),
    ...(base.spawnTaskWorker ? { spawnTaskWorker: base.spawnTaskWorker } : {}),
    ...(base.gpuBackend ? { gpuBackend: base.gpuBackend } : {}),
    get gpu(): GPU {
      return base.gpu as GPU;
    },
    presentationTargets,
    input,
    windowControls,
    fontFallback: systemFontFallback(),
    ...(upscaler ? { upscaler } : {}),
  };

  const windowHandle: DesktopWindowHandle = {
    id: nativeWindowId,
    info: created,
    get width(): number {
      return canvas.width;
    },
    get height(): number {
      return canvas.height;
    },
    get scaleFactor(): number {
      return scaleFactor;
    },
    get presentedFrames(): number {
      return presentedFrames;
    },
    get uploadedFrames(): number {
      return uploadedFrames;
    },
    get rendererName(): string {
      return rendererName;
    },
    get closeRequested(): boolean {
      return closeRequested;
    },
    setTitle(title: string): boolean {
      if (disposed) return false;
      return addon.setWindowTitle?.(nativeWindowId, title) ?? false;
    },
    setSize(width: number, height: number): boolean {
      if (disposed) return false;
      return addon.setWindowSize?.(nativeWindowId, width, height) ?? false;
    },
    getClipboardText(): string {
      if (disposed) return "";
      return addon.getClipboardText?.(nativeWindowId) ?? "";
    },
    setClipboardText(text: string): boolean {
      if (disposed) return false;
      return addon.setClipboardText?.(nativeWindowId, text) ?? false;
    },
  };

  return {
    host,
    window: windowHandle,
    pollEvents,
    async flushPresent(): Promise<void> {
      if (disposed || !backing) return;
      const inFlight = backing.slots.flatMap((s) => (s.inFlight ? [s.inFlight] : []));
      if (inFlight.length > 0) {
        await Promise.allSettled(inFlight);
      }
      uploadLatestToGlfw(false);
    },
    dispose(): void {
      if (disposed) return;
      disposed = true;
      presentationTarget.unconfigure();
      addon.destroyWindow(nativeWindowId);
    },
  };
}

/** Alias matching `nodeHost` naming convention. */
export const desktopHost: typeof createDesktopHost = createDesktopHost;
