import type {
  Host,
  HostImeState,
  HostInput,
  HostInputEvent,
  Nullable,
  Optional,
  PresentationTarget,
  UpscalerKind,
} from "@icicle-engine/core";
import { type NodeHostOptions, nodeHost } from "@icicle-engine/host-node";
import {
  type DesktopNativeAddon,
  loadDesktopNativeAddon,
  type NativePollResult,
  type NativeWindowInfo,
} from "./native-addon.ts";
import { createDesktopNativeUpscaler } from "./native-upscaler.ts";

export interface DesktopHostOptions extends Omit<NodeHostOptions, "adapter"> {
  /** Native SDL3 window registry id; defaults to `"main"`. */
  readonly id?: Optional<string>;
  readonly title?: Optional<string>;
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  readonly resizable?: Optional<boolean>;
  readonly highDpi?: Optional<boolean>;
  /** When true, runs SDL3 in headless dummy mode and hides the native window. */
  readonly headless?: Optional<boolean>;
  /** WebGPU adapter selection; defaults to `"hardware"` for real desktop GPU execution. */
  readonly adapter?: Optional<"hardware" | "software">;
  /** Native upscaler preference; `"auto"` probes vendor SDKs and falls back cleanly to WGSL. */
  readonly upscaler?: Optional<"auto" | UpscalerKind>;
  /** Optional preloaded native addon instance. */
  readonly addon?: Optional<DesktopNativeAddon>;
}

export interface DesktopWindowHandle {
  readonly id: string;
  readonly info: NativeWindowInfo;
  readonly width: number;
  readonly height: number;
  readonly scaleFactor: number;
  readonly presentedFrames: number;
  readonly closeRequested: boolean;
}

export interface DesktopHostHandle {
  readonly host: Host;
  readonly window: DesktopWindowHandle;
  /** Polls SDL3 events, updates window metrics/close state, and queues HostInput events. */
  pollEvents(): NativePollResult;
  /** Releases GPU backing textures and destroys the SDL3 native window. */
  dispose(): void;
}

interface BackingTextureState {
  device: GPUDevice;
  format: GPUTextureFormat;
  usage: GPUTextureUsageFlags;
  texture: Optional<GPUTexture>;
  width: number;
  height: number;
}

/**
 * Creates a native desktop Host combining Node 24 (`worker_threads`, Dawn WebGPU, `node-io`),
 * an SDL3 native window (`PresentationTarget` + `HostInput` + IME/Cursor), and the cross-vendor
 * native upscaler adapter.
 */
export function createDesktopHost(options: DesktopHostOptions = {}): DesktopHostHandle {
  const headless = options.headless ?? false;
  if (headless && !process.env.SDL_VIDEODRIVER) {
    process.env.SDL_VIDEODRIVER = "dummy";
  }

  const addon = options.addon ?? loadDesktopNativeAddon();
  const nativeWindowId = options.id ?? "main";
  const created = addon.createWindow({
    id: nativeWindowId,
    title: options.title ?? "Icicle Desktop",
    width: options.width ?? 1280,
    height: options.height ?? 720,
    resizable: options.resizable ?? true,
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
  let closeRequested = false;
  let disposed = false;
  let backing: Optional<BackingTextureState>;
  const pendingEvents: HostInputEvent[] = [];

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
        usage: backing.usage,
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
      backing?.texture?.destroy();
      backing = {
        device: config.device,
        format: config.format,
        usage: config.usage ?? GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
        texture: undefined,
        width: 0,
        height: 0,
      };
      return undefined;
    },
    unconfigure(): undefined {
      backing?.texture?.destroy();
      backing = undefined;
      return undefined;
    },
    getCurrentTexture(): GPUTexture {
      return ensureBackingTexture();
    },
    present(): void {
      if (disposed) return;
      const res = addon.presentFrame(nativeWindowId, {
        width: canvas.width,
        height: canvas.height,
        frameIndex: presentedFrames + 1,
      });
      if (res.presented) {
        presentedFrames = res.frameCount;
      }
    },
  };

  const pollEvents = (): NativePollResult => {
    if (disposed) {
      return { events: [], resized: [], closeRequested: [], quit: true };
    }
    const polled = addon.pollEvents();
    if (polled.quit || polled.closeRequested.includes(nativeWindowId)) {
      closeRequested = true;
    }
    for (const r of polled.resized) {
      if (r.window === nativeWindowId) {
        canvas.width = Math.max(1, r.pixelWidth);
        canvas.height = Math.max(1, r.pixelHeight);
        if (r.scaleFactor > 0) scaleFactor = r.scaleFactor;
      }
    }
    for (const ev of polled.events) {
      pendingEvents.push(ev.window === nativeWindowId ? { ...ev, window: "main" } : ev);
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
  };

  const upscalerPref = options.upscaler ?? "auto";
  const upscaler =
    upscalerPref === "none" || upscalerPref === "wgsl-fsr" || upscalerPref === "wgsl-fsr1"
      ? undefined
      : createDesktopNativeUpscaler({ preference: upscalerPref, addon });

  const presentationTargets = new Map<string, PresentationTarget>([["main", presentationTarget]]);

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
    get gpu(): GPU {
      return base.gpu as GPU;
    },
    presentationTargets,
    input,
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
    get closeRequested(): boolean {
      return closeRequested;
    },
  };

  return {
    host,
    window: windowHandle,
    pollEvents,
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
