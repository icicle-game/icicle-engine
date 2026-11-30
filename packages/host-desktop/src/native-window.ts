import {
  createHeldInputTracker,
  type HostInput,
  type HostInputEvent,
  type HostWindowState,
  type InspectionMethods,
  invalidParams,
  type Optional,
  type PresentationTarget,
} from "@icicle-engine/core";
import type { DesktopNativeAddon } from "./native-addon.ts";

export interface NativeWindowOptions {
  readonly title?: Optional<string>;
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  /** When false, creates a frameless OS window without a native titlebar; defaults to `true`. */
  readonly decorated?: Optional<boolean>;
  /** When true, runs GLFW on its built-in null platform and hides the native window. */
  readonly headless?: Optional<boolean>;
  /**
   * Hears the OS ask to close the window, such as Alt+F4; the window then stays open until
   * `control` closes it. Without it the request closes the window.
   */
  readonly onCloseRequest?: Optional<() => void>;
}

export interface NativeWindow {
  /** Where an App presents the window's frames. */
  readonly target: PresentationTarget;
  /**
   * The window's input, as that of Window `main`; draining it hears the system's resizes and close
   * requests too.
   */
  readonly input: HostInput;
  /** Whether the window is to close. */
  readonly closeRequested: boolean;
  /** How many frames an App presented, and how many of them reached the screen, drawn by what. */
  readonly presentation: {
    readonly presentedFrames: number;
    readonly uploadedFrames: number;
    readonly rendererName: string;
  };
  state(): Omit<HostWindowState, "inputFocus">;
  /** Acts on the window as host.window_control does; whether it was done. */
  control(action: InspectionMethods["host.window_control"]["params"]): boolean;
  /** Waits for the frames still being read back from the GPU and shows the latest. */
  flush(): Promise<void>;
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

const positive = (path: string, value: Optional<number>): number => {
  if (value !== undefined && value > 0) return value;
  throw invalidParams(path, "must be positive");
};

/** The addon's id of the process's one native window, the Window Id its input names too. */
const id = "main";

/** Opens the native GLFW window of `addon`, in place of the one it opened before. */
export function createNativeWindow(
  addon: DesktopNativeAddon,
  options: NativeWindowOptions = {},
): NativeWindow {
  const { title, width, height, decorated, headless: hidden, onCloseRequest } = options;
  const created = addon.createWindow({ id, title, width, height, decorated, hidden });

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
  const queue: HostInputEvent[] = [];
  const held = createHeldInputTracker();
  let pointer = { x: 0, y: 0, buttons: 0 };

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

  const upload = (incrementFrame: boolean): void => {
    const latest = backing?.latest;
    const hasPixels =
      latest !== undefined && latest.width === canvas.width && latest.height === canvas.height;
    if (!incrementFrame && (!hasPixels || !backing || backing.uploadedSeq >= backing.latestSeq)) {
      return;
    }
    const res = addon.presentFrame(id, {
      width: canvas.width,
      height: canvas.height,
      frameIndex: incrementFrame ? presentedFrames + 1 : Math.max(1, presentedFrames),
      ...(hasPixels
        ? { pixels: latest.pixels, bytesPerRow: latest.bytesPerRow, format: latest.format }
        : {}),
    });
    if (res.presented && incrementFrame) presentedFrames++;
    uploadedFrames = res.uploadedFrames;
    if (res.uploadedPixels && backing) backing.uploadedSeq = backing.latestSeq;
    if (res.rendererName) rendererName = res.rendererName;
  };

  const target: PresentationTarget = {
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
      if (!backing) {
        throw new Error("Desktop PresentationTarget has not been configured with a GPUDevice.");
      }
      const { width, height } = canvas;
      if (!backing.texture || backing.width !== width || backing.height !== height) {
        backing.texture?.destroy();
        backing.texture = backing.device.createTexture({
          label: "desktop.present",
          size: [width, height],
          format: backing.format,
          usage: backing.usage,
        });
        backing.width = width;
        backing.height = height;
      }
      return backing.texture;
    },
    present(): void {
      if (disposed) return;
      if (backing) enqueueReadback(backing);
      upload(true);
    },
  };

  const poll = () => {
    const polled = addon.pollEvents();
    if (!closeRequested && polled.closeRequested.length > 0) {
      if (onCloseRequest) onCloseRequest();
      else closeRequested = true;
    }
    for (const r of polled.resized) {
      canvas.width = Math.max(1, r.pixelWidth);
      canvas.height = Math.max(1, r.pixelHeight);
      if (r.scaleFactor > 0) scaleFactor = r.scaleFactor;
    }
    for (const e of polled.events) {
      if (e.kind === "focus" && !e.focused) {
        queue.push(...held.release(id));
        pointer = { ...pointer, buttons: 0 };
      }
      if (e.kind === "pointer") pointer = e;
      if (held.track(e)) queue.push(e);
    }
    // GLFW gives a drop no position; the pointer was last seen where the files landed.
    for (const { paths } of polled.droppedFiles) {
      queue.push({ kind: "drop", window: id, x: pointer.x, y: pointer.y, paths });
    }
  };

  const input: HostInput = {
    drain() {
      if (!disposed) poll();
      return queue.splice(0);
    },
    setImeState(_window, state) {
      if (!disposed) addon.setImeState(id, state);
    },
    setCursor(_window, cursor) {
      if (!disposed) addon.setCursor(id, cursor);
    },
    setPointerLock(_window, locked) {
      if (!disposed) addon.setPointerLock(id, locked);
    },
    async readClipboard() {
      return disposed ? "" : addon.getClipboardText(id);
    },
    async writeClipboard(text) {
      if (!disposed) addon.setClipboardText(id, text);
    },
  };

  return {
    target,
    input,
    get closeRequested() {
      return closeRequested;
    },
    get presentation() {
      return { presentedFrames, uploadedFrames, rendererName };
    },
    state() {
      const { width, height, scaleFactor } = addon.getWindowMetrics(id);
      return { width, height, scaleFactor, ...addon.getWindowState(id) };
    },
    control({ action, width, height, edge }) {
      switch (action) {
        case "minimize":
          return addon.minimizeWindow(id);
        case "maximize":
          return addon.getWindowState(id).maximized || addon.toggleMaximizeWindow(id);
        case "fullscreen":
          return addon.getWindowState(id).fullscreen || addon.setWindowFullscreen(id, true);
        case "restore":
          return addon.getWindowState(id).fullscreen
            ? addon.setWindowFullscreen(id, false)
            : addon.restoreWindow(id);
        case "close":
          closeRequested = true;
          return true;
        case "resize":
          return addon.setWindowSize(id, positive("width", width), positive("height", height));
        case "start_move":
          return pointer.buttons !== 0 && addon.startWindowDrag(id, "move");
        case "start_resize":
          if (edge === undefined) {
            throw invalidParams("edge", "is required by start_resize");
          }
          return pointer.buttons !== 0 && addon.startWindowDrag(id, edge);
      }
    },
    async flush() {
      await Promise.allSettled(backing?.slots.map((s) => s.inFlight) ?? []);
      if (!disposed) upload(false);
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      target.unconfigure();
      addon.destroyWindow(id);
    },
  };
}
