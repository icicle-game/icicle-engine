import {
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  First,
  GlobalTransform,
  type HostInput,
  type HostInputEvent,
  type Init,
  type ObjectResource,
  type Optional,
  type Plugin,
  type World,
  world,
} from "@icicle-engine/core";
import {
  Camera,
  type CameraView,
  defineRenderFeature,
  Projection,
  Renderer,
  RenderPathKind,
  RenderPlugin,
  RenderViews,
} from "@icicle-engine/render";
import { GlyphAtlas } from "./glyph-atlas.ts";
import { UiInteractionController } from "./interaction.ts";
import {
  forwardRayPointerToUi,
  type RayUiPointerInput,
  raycastUiQuad,
  type UiRayHit,
} from "./raycast-ui.ts";
import { createUiRenderer, type UiRenderer, type UiSurface, uiRenderPath } from "./ui-renderer.ts";
import type { UiTree } from "./ui-tree.ts";

/** Registration descriptor for an interactive 3D world-space UI quad panel. */
export interface WorldUiSurfaceOptions {
  /** Offscreen `icicle.image:<image>` channel bound via `setImageUi`, or a direct `UiSurface`. */
  readonly image?: Optional<number>;
  readonly surface?: Optional<UiSurface>;
  /** Entity carrying `GlobalTransform` for the 3D panel (or supply `transform`). */
  readonly entity?: Optional<Entity>;
  /** Explicit row-major 3x4 affine world transform used when `entity` is omitted. */
  readonly transform?: Optional<readonly number[]>;
  /** Quad dimensions in world meters. */
  readonly width: number;
  readonly height: number;
  /** Window whose 3D CameraView casts rays onto this panel; defaults to `"main"`. */
  readonly window?: Optional<string>;
  /** Specific 3D Camera Entity to raycast from; defaults to the window's first non-UI View. */
  readonly camera?: Optional<Entity>;
  /** Whether rays hitting the back (-Z) face are accepted; defaults to `false`. */
  readonly doubleSided?: Optional<boolean>;
}

function unprojectWindowRay(
  view: CameraView,
  x: number,
  y: number,
): Optional<{
  readonly origin: readonly [number, number, number];
  readonly dir: readonly [number, number, number];
}> {
  const [vx, vy, vw, vh] = view.viewport;
  if (vw <= 0 || vh <= 0 || x < vx || x > vx + vw || y < vy || y > vy + vh) return undefined;
  const ndcX = ((x - vx) / vw) * 2 - 1;
  const ndcY = 1 - ((y - vy) / vh) * 2;
  const p = view.projection;
  const p0 = p[0] ?? 1;
  const p5 = p[5] ?? 1;
  if (Math.abs(p0) < 1e-9 || Math.abs(p5) < 1e-9) return undefined;

  let ox = 0;
  let oy = 0;
  let oz = 0;
  let dx = 0;
  let dy = 0;
  const dz = -1;
  if ((p[11] ?? 0) === -1) {
    dx = (ndcX + (p[8] ?? 0)) / p0;
    dy = (ndcY + (p[9] ?? 0)) / p5;
  } else {
    ox = (ndcX - (p[12] ?? 0)) / p0;
    oy = (ndcY - (p[13] ?? 0)) / p5;
    oz = 0;
  }

  const m = view.transform;
  const m0 = m[0] as number;
  const m1 = m[1] as number;
  const m2 = m[2] as number;
  const tx = m[3] as number;
  const m4 = m[4] as number;
  const m5 = m[5] as number;
  const m6 = m[6] as number;
  const ty = m[7] as number;
  const m8 = m[8] as number;
  const m9 = m[9] as number;
  const m10 = m[10] as number;
  const tz = m[11] as number;

  const worldOx = m0 * ox + m1 * oy + m2 * oz + tx;
  const worldOy = m4 * ox + m5 * oy + m6 * oz + ty;
  const worldOz = m8 * ox + m9 * oy + m10 * oz + tz;

  const rdx = m0 * dx + m1 * dy + m2 * dz;
  const rdy = m4 * dx + m5 * dy + m6 * dz;
  const rdz = m8 * dx + m9 * dy + m10 * dz;
  const len = Math.hypot(rdx, rdy, rdz);
  if (len < 1e-9) return undefined;
  return {
    origin: [worldOx, worldOy, worldOz],
    dir: [rdx / len, rdy / len, rdz / len],
  };
}

/**
 * Spawns a screen-space 2D HUD Camera rendered at native display resolution after `icicle.tonemap`.
 */
export function uiHudCamera(
  camera: Partial<Camera> = {},
): readonly [Init<typeof Camera>, Init<typeof Projection>] {
  return [
    [Camera, { target: "window", order: 100, clear: "none", path: "icicle.ui", ...camera }],
    [Projection, { kind: "orthographic", near: -1, far: 1 }],
  ];
}

/**
 * Spawns an offscreen 3D world-space UI Camera rendering into `icicle.image:<image>` for sampling
 * on 3D meshes.
 */
export function uiWorldCamera(
  image: number,
  width: number,
  height: number,
  camera: Partial<Camera> = {},
): readonly [Init<typeof Camera>, Init<typeof Projection>] {
  return [
    [
      Camera,
      {
        target: "image",
        image,
        width,
        height,
        clear: "color",
        clearColor: [0, 0, 0, 0],
        path: "icicle.ui",
        ...camera,
      },
    ],
    [Projection, { kind: "orthographic", near: -1, far: 1 }],
  ];
}

/**
 * Runtime registry connecting UI trees and interaction controllers to window HUD Cameras, offscreen
 * image Cameras, and Host input events.
 */
export class UiRuntimeState {
  readonly atlas: GlyphAtlas;
  readonly #windowSurfaces: Map<string, UiSurface> = new Map();
  readonly #imageSurfaces: Map<number, UiSurface> = new Map();
  readonly #cameraSurfaces: Map<Entity, UiSurface> = new Map();
  readonly #worldSurfaces: Map<string, WorldUiSurfaceOptions> = new Map();
  readonly #hostInput: Optional<HostInput>;
  readonly #world: Optional<World>;
  #renderer: Optional<UiRenderer>;

  constructor(
    options: {
      readonly atlas?: Optional<GlyphAtlas>;
      readonly hostInput?: Optional<HostInput>;
      readonly world?: Optional<World>;
    } = {},
  ) {
    this.atlas = options.atlas ?? new GlyphAtlas();
    this.#hostInput = options.hostInput;
    this.#world = options.world;
  }

  get renderer(): Optional<UiRenderer> {
    return this.#renderer;
  }

  /** @internal */
  setRenderer(renderer: Optional<UiRenderer>): void {
    this.#renderer?.destroy();
    this.#renderer = renderer;
  }

  /** Binds a UI tree (with automatic controller if omitted) to Window `windowId` (default `"main"`). */
  setWindowUi(
    windowId: string,
    tree: UiTree,
    options?: {
      readonly controller?: Optional<UiInteractionController>;
      readonly separateOutput?: Optional<GPUTexture>;
      readonly publishOverlay?: Optional<boolean>;
    },
  ): UiSurface {
    const surface: UiSurface = {
      tree,
      controller: options?.controller ?? new UiInteractionController(windowId),
      ...(options?.separateOutput ? { separateOutput: options.separateOutput } : {}),
      ...(options?.publishOverlay !== undefined ? { publishOverlay: options.publishOverlay } : {}),
    };
    this.#windowSurfaces.set(windowId, surface);
    return surface;
  }

  /** Binds a UI tree to offscreen image channel `icicle.image:<image>` for 3D world-space UI. */
  setImageUi(
    image: number,
    tree: UiTree,
    options?: {
      readonly controller?: Optional<UiInteractionController>;
    },
  ): UiSurface {
    const surface: UiSurface = {
      tree,
      controller: options?.controller ?? new UiInteractionController(`image:${image}`),
    };
    this.#imageSurfaces.set(image, surface);
    return surface;
  }

  /** Binds a UI surface directly to a specific Camera Entity. */
  setCameraSurface(camera: Entity, surface: UiSurface): void {
    this.#cameraSurfaces.set(camera, surface);
  }

  /** Returns the UI surface bound to Window `windowId`, if any. */
  windowSurface(windowId: string): Optional<UiSurface> {
    return this.#windowSurfaces.get(windowId);
  }

  /** Returns the UI surface bound to offscreen `icicle.image:<image>`, if any. */
  imageSurface(image: number): Optional<UiSurface> {
    return this.#imageSurfaces.get(image);
  }

  removeWindowUi(windowId: string): void {
    this.#windowSurfaces.delete(windowId);
  }

  removeImageUi(image: number): void {
    this.#imageSurfaces.delete(image);
  }

  removeCameraSurface(camera: Entity): void {
    this.#cameraSurfaces.delete(camera);
  }

  /**
   * Registers an interactive 3D world-space UI quad panel so unconsumed `Host.input` pointer and
   * wheel events are automatically raycasted and forwarded to it.
   */
  registerWorldSurface(id: string, options: WorldUiSurfaceOptions): void {
    this.#worldSurfaces.set(id, options);
  }

  /** Unregisters a previously registered 3D world-space UI quad panel. */
  unregisterWorldSurface(id: string): boolean {
    return this.#worldSurfaces.delete(id);
  }

  /** Resolves the bound UI surface for `view` (camera > window > image). */
  surfaceFor(
    view: CameraView,
    resolveImage: (camera: Entity) => Optional<number>,
  ): Optional<UiSurface> {
    const byCamera = this.#cameraSurfaces.get(view.camera);
    if (byCamera) return byCamera;
    if (view.window !== undefined) {
      return this.#windowSurfaces.get(view.window);
    }
    const image = resolveImage(view.camera);
    if (image !== undefined) return this.#imageSurfaces.get(image);
    return undefined;
  }

  /** Drains pending Host input events and dispatches them to bound 2D HUD and 3D world UI controllers. */
  drainHostInput(overrideInput?: HostInput): void {
    const input = overrideInput ?? this.#hostInput;
    if (!input) return;
    const events = input.drain();
    if (events.length === 0) return;
    for (const event of events) {
      const windowSurface = this.#windowSurfaces.get(event.window);
      const scale = windowSurface?.tree.scale ?? 1;
      const hudEvent: HostInputEvent =
        scale !== 1 && (event.kind === "pointer" || event.kind === "wheel")
          ? { ...event, x: event.x / scale, y: event.y / scale }
          : event;
      const consumedByHud =
        windowSurface?.controller?.dispatchEvent(windowSurface.tree, hudEvent, input) ?? false;
      if (this.#worldSurfaces.size === 0) continue;
      if (event.kind === "pointer" || event.kind === "wheel") {
        if (!consumedByHud) {
          this.#dispatchWorldPointerOrWheel(event, input);
        }
      } else if (!consumedByHud) {
        for (const reg of this.#worldSurfaces.values()) {
          if ((reg.window ?? "main") !== event.window) continue;
          const surface = this.#resolveWorldSurface(reg);
          if (surface?.controller && surface.controller.state.focusedId !== null) {
            surface.controller.dispatchEvent(surface.tree, event, input);
          }
        }
      }
    }
  }

  #resolveWorldSurface(reg: WorldUiSurfaceOptions): Optional<UiSurface> {
    if (reg.surface) return reg.surface;
    if (reg.image !== undefined) return this.#imageSurfaces.get(reg.image);
    return undefined;
  }

  #dispatchWorldPointerOrWheel(
    event: Extract<HostInputEvent, { readonly kind: "pointer" | "wheel" }>,
    input: HostInput,
  ): void {
    const views = this.#world?.resource(RenderViews)?.views;
    if (!views || views.length === 0) return;

    let best: Optional<{
      readonly hit: UiRayHit;
      readonly surface: UiSurface;
      readonly controller: UiInteractionController;
    }>;

    for (const reg of this.#worldSurfaces.values()) {
      const targetWindow = reg.window ?? "main";
      if (targetWindow !== event.window) continue;
      const surface = this.#resolveWorldSurface(reg);
      const controller = surface?.controller;
      if (!surface || !controller) continue;

      const panelTransform =
        reg.entity !== undefined
          ? this.#world?.get(reg.entity, GlobalTransform)?.matrix
          : reg.transform;
      if (!panelTransform) continue;

      const view =
        reg.camera !== undefined
          ? views.find((v) => v.window === targetWindow && v.camera === reg.camera)
          : views.find((v) => v.window === targetWindow && v.path.id !== "icicle.ui");
      if (!view) continue;

      const ray = unprojectWindowRay(view, event.x, event.y);
      if (!ray) continue;

      const hit = raycastUiQuad(
        ray.origin,
        ray.dir,
        panelTransform,
        reg.width,
        reg.height,
        surface.tree.width,
        surface.tree.height,
        reg.doubleSided ?? false,
      );
      if (hit && (!best || hit.distance < best.hit.distance)) {
        best = { hit, surface, controller };
      }
    }

    if (!best) return;
    if (best.surface.tree.paintList.length === 0) {
      best.surface.tree.layout((text, fontSize, family, weight) =>
        this.atlas.measureText(text, fontSize, family, weight),
      );
    }
    const rayInput: RayUiPointerInput =
      event.kind === "pointer"
        ? {
            kind: "pointer",
            phase: event.phase,
            pointerId: event.pointerId,
            button: event.button,
            buttons: event.buttons,
            modifiers: event.modifiers,
          }
        : {
            kind: "wheel",
            dx: event.dx,
            dy: event.dy,
            modifiers: event.modifiers,
          };
    forwardRayPointerToUi(best.hit, best.surface.tree, best.controller, rayInput, input);
  }

  destroy(): void {
    this.#renderer?.destroy();
    this.#renderer = undefined;
    this.atlas.destroy();
  }
}

export type UiRuntime = UiRuntimeState;

export const UiRuntime: ObjectResource<UiRuntime> = defineObjectResource<UiRuntime>(
  "icicle.UiRuntime",
  { state: false },
);

const drainUiInputSystem = defineSystem({
  id: "icicle.ui.input",
  on: First,
  params: { world: world() },
  run({ world: w }) {
    w.resource(UiRuntime)?.drainHostInput();
  },
});

/**
 * Registers the GPU UI system: `icicle.ui` Render Path, `icicle.ui.render` Render Feature,
 * `UiRuntime` resource, and Host input draining for 2D HUD and 3D world-space UI.
 */
export const UiPlugin: Plugin = definePlugin({
  name: "icicle.ui",
  requires: [RenderPlugin],
  register: [
    UiRuntime,
    RenderPathKind.define(uiRenderPath),
    defineRenderFeature({
      id: "icicle.ui.render",
      create: ({ world: w }) => {
        const runtime = w.resource(UiRuntime) as UiRuntime;
        const renderer = runtime.renderer;
        if (!renderer) {
          throw new Error("UiPlugin did not initialize a UI renderer for the active GPU Session.");
        }
        return renderer.feature;
      },
    }),
    drainUiInputSystem,
  ],
  async start({ world: w, host }) {
    const atlas = new GlyphAtlas(host.rasterizeGlyph ? { rasterizer: host.rasterizeGlyph } : {});
    const runtime = new UiRuntimeState({ atlas, hostInput: host.input, world: w });
    w.insertResource(UiRuntime, runtime);
    await w.resource(Renderer)?.onSession(({ session }) => {
      const views = w.resource(RenderViews) as RenderViews;
      const renderer = createUiRenderer({
        session,
        views,
        atlas: runtime.atlas,
        windowTextures: host.windowTextures,
        surfaceFor: (view) =>
          runtime.surfaceFor(view, (camera) => {
            const cam = w.get(camera, Camera);
            return cam && cam.target === "image" ? cam.image : undefined;
          }),
      });
      runtime.setRenderer(renderer);
    });
  },
  dispose({ world: w }) {
    w.resource(UiRuntime)?.destroy();
  },
});
