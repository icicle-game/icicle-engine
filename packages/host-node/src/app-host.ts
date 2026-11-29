import type { Optional, PresentationTarget, WindowTextures } from "@icicle-engine/core";

/**
 * The Host's Shared Device as `Host.gpuDevice` lends it: one device with every feature of the
 * adapter, made on the first call; after it is lost, or could not be made, the next call makes a
 * new one.
 */
export function createSharedGpuDevice(gpu: GPU): () => Promise<GPUDevice> {
  let current: Optional<Promise<GPUDevice>>;
  const forget = (made: Promise<GPUDevice>) => () => {
    if (current === made) current = undefined;
  };
  return () => {
    if (current) return current;
    const made = (async () => {
      const adapter = await gpu.requestAdapter();
      if (!adapter) throw new Error("No WebGPU adapter is available");
      return adapter.requestDevice({ requiredFeatures: [...adapter.features] as GPUFeatureName[] });
    })();
    current = made;
    // Registered before any App borrows the device, so a loss is forgotten before an App rebuilds.
    made.then((device) => device.lost.then(forget(made)), forget(made));
    return made;
  };
}

interface Size {
  readonly width: number;
  readonly height: number;
}

type WindowTextureTarget = PresentationTarget & { readonly texture: Optional<GPUTexture> };

/** A presentation target that only allocates a texture other Apps on its device can sample. */
function windowTextureTarget({ width, height }: Size): WindowTextureTarget {
  const canvas = { width, height } as OffscreenCanvas;
  let device: Optional<GPUDevice>;
  let texture: Optional<GPUTexture>;
  const drop = () => {
    texture?.destroy();
    texture = undefined;
  };
  return {
    canvas,
    get texture() {
      return texture;
    },
    configure(configuration) {
      drop();
      const configured = configuration.device;
      device = configured;
      // A lost device's texture can't be sampled on the next one.
      void configured.lost.then(() => {
        if (device !== configured) return;
        device = undefined;
        texture = undefined;
      });
    },
    unconfigure() {
      drop();
      device = undefined;
    },
    getCurrentTexture() {
      if (!device) throw new Error("The Window Texture is not configured.");
      if (texture?.width !== canvas.width || texture.height !== canvas.height) {
        drop();
        texture = device.createTexture({
          label: "window-texture",
          size: [canvas.width, canvas.height],
          format: "rgba8unorm",
          usage:
            GPUTextureUsage.RENDER_ATTACHMENT |
            GPUTextureUsage.TEXTURE_BINDING |
            GPUTextureUsage.COPY_SRC,
        });
      }
      return texture;
    },
    present() {},
  };
}

/** Presentation targets made on demand for any Window id, so render.add_window gets one too. */
class OnDemandTargets extends Map<string, WindowTextureTarget> {
  readonly #size: Size;
  constructor(size: Size) {
    super();
    this.#size = size;
  }
  override get(window: string): WindowTextureTarget {
    let target = super.get(window);
    if (!target) {
      target = windowTextureTarget(this.#size);
      this.set(window, target);
    }
    return target;
  }
  /** The texture Window `window` last rendered to, making no target for it. */
  texture(window: string): Optional<GPUTexture> {
    return super.get(window)?.texture;
  }
}

export interface HostWindowTextures extends WindowTextures {
  /**
   * The `Host.presentationTargets` of the App `appId`: each Window renders into a Window Texture,
   * `size` until the App sizes it.
   */
  presentationTargets(appId: string, size: Size): ReadonlyMap<string, PresentationTarget>;
}

/** The Window Textures of the Apps on one Shared Device, presented to no surface. */
export function createWindowTextures(): HostWindowTextures {
  const apps = new Map<string, OnDemandTargets>();
  return {
    get: (appId, window) => apps.get(appId)?.texture(window),
    presentationTargets(appId, size) {
      const targets = new OnDemandTargets(size);
      apps.set(appId, targets);
      return targets;
    },
  };
}
