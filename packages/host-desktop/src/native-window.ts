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

/** Opens the native GLFW window of `addon`, in place of the one it opened before. */
export function createNativeWindow(
  addon: DesktopNativeAddon,
  options: NativeWindowOptions = {},
): NativeWindow {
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
  const surface =
    !hidden && createSurface && supportsSurface(created.nativeHandle)
      ? createSurface(created.nativeHandle)
      : undefined;

  const canvas = {
    width: Math.max(0, created.pixelWidth),
    height: Math.max(0, created.pixelHeight),
  };
  let scaleFactor = created.scaleFactor > 0 ? created.scaleFactor : 1;
  let presentedFrames = 0;
  let closeRequested = false;
  let disposed = false;
  let configured: Optional<ConfiguredTarget>;
  const queue: HostInputEvent[] = [];
  const held = createHeldInputTracker();
  let pointer = { x: 0, y: 0, buttons: 0 };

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
    state.width = w;
    state.height = h;
  };

  const target: PresentationTarget = {
    canvas: canvas as unknown as HTMLCanvasElement,
    get scaleFactor(): number {
      return scaleFactor;
    },
    configure(config: GPUCanvasConfiguration): undefined {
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
      if (surface && canvas.width > 0 && canvas.height > 0) {
        configureSurface(configured, canvas.width, canvas.height);
      }
      return undefined;
    },
    unconfigure(): undefined {
      if (surface && configured) {
        surface.unconfigure();
      }
      configured?.offscreen?.destroy();
      configured = undefined;
      return undefined;
    },
    getCurrentTexture(): GPUTexture {
      if (!configured) {
        throw new Error("Desktop PresentationTarget has not been configured with a GPUDevice.");
      }
      const { width: w, height: h } = canvas;
      if (w <= 0 || h <= 0) {
        throw new Error("Desktop PresentationTarget cannot acquire a texture while minimized.");
      }
      if (surface) {
        if (configured.width !== w || configured.height !== h) {
          configureSurface(configured, w, h);
        }
        return surface.getCurrentTexture();
      }
      if (!configured.offscreen || configured.width !== w || configured.height !== h) {
        configured.offscreen?.destroy();
        configured.offscreen = configured.device.createTexture({
          label: "desktop.present.headless",
          size: [w, h],
          format: configured.format,
          usage: configured.usage,
        });
        configured.width = w;
        configured.height = h;
      }
      return configured.offscreen;
    },
    present(): void {
      if (disposed || !configured || canvas.width <= 0 || canvas.height <= 0) return;
      if (surface) surface.present();
      presentedFrames++;
    },
  };

  const poll = () => {
    const polled = addon.pollEvents();
    if (!closeRequested && polled.closeRequested.length > 0) {
      if (onCloseRequest) onCloseRequest();
      else closeRequested = true;
    }
    for (const r of polled.resized) {
      canvas.width = Math.max(0, r.pixelWidth);
      canvas.height = Math.max(0, r.pixelHeight);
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
      await configured.device.queue.onSubmittedWorkDone();
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      target.unconfigure();
      addon.destroyWindow(id);
    },
  };
}
