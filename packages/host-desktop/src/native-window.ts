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
import type { NativeCanvasContext } from "@icicle-engine/host-node";
import type { DesktopNativeAddon, NativeWindowHandleInfo } from "./native-addon.ts";

export interface NativeWindowOptions {
  readonly title?: Optional<string>;
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  /** When false, creates a frameless OS window without a native titlebar; defaults to `true`. */
  readonly decorated?: Optional<boolean>;
  /** When true, runs GLFW on its built-in null platform and hides the native window. */
  readonly headless?: Optional<boolean>;
  /**
   * Creates the wgpu Surface context for a visible OS window; omitted in headless runs and unit
   * tests, which render into an offscreen texture instead.
   */
  readonly createSurface?: Optional<(handle: NativeWindowHandleInfo) => NativeCanvasContext>;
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
  /** How many frames an App presented, and whether they went to a native Surface or headless. */
  readonly presentation: {
    readonly presentedFrames: number;
    readonly mode: "surface" | "headless";
  };
  state(): Omit<HostWindowState, "inputFocus">;
  /** Acts on the window as host.window_control does; whether it was done. */
  control(action: InspectionMethods["host.window_control"]["params"]): boolean;
  /** Waits for work already submitted on the configured device's queue. */
  flush(): Promise<void>;
  dispose(): void;
}

interface ConfiguredTarget {
  readonly device: GPUDevice;
  readonly format: GPUTextureFormat;
  readonly usage: GPUTextureUsageFlags;
  readonly viewFormats?: Optional<GPUTextureFormat[]>;
  width: number;
  height: number;
  /** Allocated only in headless mode, when there is no OS window Surface. */
  offscreen: Optional<GPUTexture>;
}

const positive = (path: string, value: Optional<number>): number => {
  if (value !== undefined && value > 0) return value;
  throw invalidParams(path, "must be positive");
};

const supportsSurface = (handle: NativeWindowHandleInfo): boolean =>
  (handle.kind === "x11" && handle.displayHandle.length > 0 && handle.windowHandle.length > 0) ||
  (handle.kind === "win32" && handle.windowHandle.length > 0);

/** The addon's id of the process's one native window, the Window Id its input names too. */
const id = "main";

/** Active window per addon, so opening a replacement disposes the prior Surface first. */
const activeWindows = new WeakMap<DesktopNativeAddon, NativeWindow>();

/** Opens the native GLFW window of `addon`, in place of the one it opened before. */
export function createNativeWindow(
  addon: DesktopNativeAddon,
  options: NativeWindowOptions = {},
): NativeWindow {
  activeWindows.get(addon)?.dispose();
  const {
    title,
    width,
    height,
    decorated,
    headless: hidden,
    createSurface,
    onCloseRequest,
  } = options;
  const created = addon.createWindow({ id, title, width, height, decorated, hidden });
  let surface: Optional<NativeCanvasContext>;
  if (!hidden && createSurface && supportsSurface(created.nativeHandle)) {
    try {
      surface = createSurface(created.nativeHandle);
    } catch (e) {
      addon.destroyWindow(id);
      throw e;
    }
  }

  let pixelWidth = Math.max(0, created.pixelWidth);
  let pixelHeight = Math.max(0, created.pixelHeight);
  // In surface mode, GLFW owns the OS window's pixel dimensions; headless tests may resize canvas.
  const canvas = {
    get width(): number {
      return pixelWidth;
    },
    set width(value: number) {
      if (!surface) pixelWidth = Math.max(0, value);
    },
    get height(): number {
      return pixelHeight;
    },
    set height(value: number) {
      if (!surface) pixelHeight = Math.max(0, value);
    },
  };
  let scaleFactor = created.scaleFactor > 0 ? created.scaleFactor : 1;
  let presentedFrames = 0;
  let closeRequested = false;
  let disposed = false;
  let surfaceConfigured = false;
  let configured: Optional<ConfiguredTarget>;
  const queue: HostInputEvent[] = [];
  const held = createHeldInputTracker();
  let pointer = { x: 0, y: 0, buttons: 0 };
  const MAX_GAMEPADS = 4;
  const gpIds = new Int32Array(MAX_GAMEPADS);
  const gpButtons = new Uint32Array(MAX_GAMEPADS);
  const gpAxes = new Float32Array(MAX_GAMEPADS * 6);
  const prevGamepads = new Map<
    number,
    { buttons: number; axes: readonly [number, number, number, number, number, number] }
  >();

  const unconfigureSurface = (): void => {
    if (surface && surfaceConfigured) {
      surface.unconfigure();
      surfaceConfigured = false;
    }
    if (configured) {
      configured.width = 0;
      configured.height = 0;
    }
  };

  const configureSurface = (state: ConfiguredTarget, w: number, h: number): void => {
    if (!surface || w <= 0 || h <= 0) return;
    surface.configure({
      device: state.device,
      format: state.format,
      usage: state.usage,
      ...(state.viewFormats !== undefined && { viewFormats: state.viewFormats }),
      alphaMode: "opaque",
      presentMode: "mailbox",
      width: w,
      height: h,
    });
    surfaceConfigured = true;
    state.width = w;
    state.height = h;
  };

  const target: PresentationTarget = {
    canvas: canvas as unknown as HTMLCanvasElement,
    get scaleFactor(): number {
      return scaleFactor;
    },
    configure(config: GPUCanvasConfiguration): undefined {
      if (disposed) return undefined;
      configured?.offscreen?.destroy();
      const usage =
        config.usage ??
        (typeof GPUTextureUsage !== "undefined"
          ? GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC
          : 0x11);
      configured = {
        device: config.device,
        format: config.format,
        usage,
        viewFormats: config.viewFormats ? [...config.viewFormats] : undefined,
        width: 0,
        height: 0,
        offscreen: undefined,
      };
      if (surface) {
        if (pixelWidth > 0 && pixelHeight > 0) {
          configureSurface(configured, pixelWidth, pixelHeight);
        } else {
          unconfigureSurface();
        }
      }
      return undefined;
    },
    unconfigure(): undefined {
      unconfigureSurface();
      configured?.offscreen?.destroy();
      configured = undefined;
      return undefined;
    },
    getCurrentTexture(): GPUTexture {
      if (disposed || !configured) {
        throw new Error("Desktop PresentationTarget has not been configured with a GPUDevice.");
      }
      const w = pixelWidth;
      const h = pixelHeight;
      if (w <= 0 || h <= 0) {
        throw new Error("Desktop PresentationTarget cannot acquire a texture while minimized.");
      }
      if (surface) {
        if (!surfaceConfigured || configured.width !== w || configured.height !== h) {
          configureSurface(configured, w, h);
        }
        try {
          return surface.getCurrentTexture();
        } catch (err) {
          // A live resize or minimize may have raced between poll() and acquire; resync once.
          const m = addon.getWindowMetrics(id);
          pixelWidth = Math.max(0, m.pixelWidth);
          pixelHeight = Math.max(0, m.pixelHeight);
          if (m.scaleFactor > 0) scaleFactor = m.scaleFactor;
          if (pixelWidth <= 0 || pixelHeight <= 0) {
            unconfigureSurface();
            throw err;
          }
          configureSurface(configured, pixelWidth, pixelHeight);
          return surface.getCurrentTexture();
        }
      }
      if (!configured.offscreen || configured.width !== w || configured.height !== h) {
        configured.offscreen?.destroy();
        configured.offscreen = configured.device.createTexture({
          label: "desktop.present.headless",
          size: [w, h],
          format: configured.format,
          usage: configured.usage,
          ...(configured.viewFormats !== undefined && { viewFormats: configured.viewFormats }),
        });
        configured.width = w;
        configured.height = h;
      }
      return configured.offscreen;
    },
    present(): void {
      if (disposed || !configured || pixelWidth <= 0 || pixelHeight <= 0) return;
      if (surface) surface.present();
      presentedFrames++;
    },
  };

  const poll = () => {
    const polled = addon.pollEvents();
    if (!closeRequested && polled.closeRequested.includes(id)) {
      if (onCloseRequest) onCloseRequest();
      else closeRequested = true;
    }
    for (const r of polled.resized) {
      if (r.window !== id) continue;
      pixelWidth = Math.max(0, r.pixelWidth);
      pixelHeight = Math.max(0, r.pixelHeight);
      if (r.scaleFactor > 0) scaleFactor = r.scaleFactor;
      if (pixelWidth === 0 || pixelHeight === 0) {
        unconfigureSurface();
      }
    }
    for (const e of polled.events) {
      if (e.window !== id) continue;
      if (e.kind === "focus" && !e.focused) {
        queue.push(...held.release(id));
        pointer = { ...pointer, buttons: 0 };
      }
      if (e.kind === "pointer") pointer = e;
      if (held.track(e)) queue.push(e);
    }
    // GLFW gives a drop no position; the pointer was last seen where the files landed.
    for (const drop of polled.droppedFiles) {
      if (drop.window !== id) continue;
      queue.push({ kind: "drop", window: id, x: pointer.x, y: pointer.y, paths: drop.paths });
    }
    if (addon.pollGamepads) {
      const count = addon.pollGamepads(gpIds, gpButtons, gpAxes, MAX_GAMEPADS);
      const seen = new Set<number>();
      for (let i = 0; i < count; i++) {
        const gpId = gpIds[i] ?? i;
        seen.add(gpId);
        const buttons = gpButtons[i] ?? 0;
        const base = i * 6;
        const axes: readonly [number, number, number, number, number, number] = [
          gpAxes[base] ?? 0,
          gpAxes[base + 1] ?? 0,
          gpAxes[base + 2] ?? 0,
          gpAxes[base + 3] ?? 0,
          gpAxes[base + 4] ?? 0,
          gpAxes[base + 5] ?? 0,
        ];
        const prev = prevGamepads.get(gpId);
        const changed =
          !prev ||
          prev.buttons !== buttons ||
          axes.some((v, idx) => Math.abs(v - (prev.axes[idx] ?? 0)) > 1e-4);
        if (changed) {
          prevGamepads.set(gpId, { buttons, axes });
          queue.push({
            kind: "gamepad",
            window: id,
            gamepadId: gpId,
            connected: true,
            buttons,
            axes,
          });
        }
      }
      for (const oldId of [...prevGamepads.keys()]) {
        if (!seen.has(oldId)) {
          prevGamepads.delete(oldId);
          queue.push({
            kind: "gamepad",
            window: id,
            gamepadId: oldId,
            connected: false,
            buttons: 0,
            axes: [0, 0, 0, 0, 0, 0],
          });
        }
      }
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

  const self: NativeWindow = {
    target,
    input,
    get closeRequested() {
      return closeRequested;
    },
    get presentation() {
      return { presentedFrames, mode: surface ? "surface" : "headless" } as const;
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
      if (disposed || !configured) return;
      try {
        await configured.device.queue.onSubmittedWorkDone();
      } catch {
        // Ignore lost-device queue errors during shutdown or device rebuild.
      }
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      if (activeWindows.get(addon) === self) activeWindows.delete(addon);
      target.unconfigure();
      surface?.destroy?.();
      addon.destroyWindow(id);
    },
  };
  activeWindows.set(addon, self);
  return self;
}
