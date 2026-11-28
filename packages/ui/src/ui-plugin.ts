import {
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  First,
  type HostInput,
  type Init,
  type ObjectResource,
  type Optional,
  type Plugin,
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
import { createUiRenderer, type UiRenderer, type UiSurface, uiRenderPath } from "./ui-renderer.ts";
import type { UiTree } from "./ui-tree.ts";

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
  readonly #hostInput: Optional<HostInput>;
  #renderer: Optional<UiRenderer>;

  constructor(
    options: {
      readonly atlas?: Optional<GlyphAtlas>;
      readonly hostInput?: Optional<HostInput>;
    } = {},
  ) {
    this.atlas = options.atlas ?? new GlyphAtlas();
    this.#hostInput = options.hostInput;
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

  removeWindowUi(windowId: string): void {
    this.#windowSurfaces.delete(windowId);
  }

  removeImageUi(image: number): void {
    this.#imageSurfaces.delete(image);
  }

  removeCameraSurface(camera: Entity): void {
    this.#cameraSurfaces.delete(camera);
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

  /** Drains pending Host input events and dispatches them to bound window UI controllers. */
  drainHostInput(overrideInput?: Optional<HostInput>): void {
    const input = overrideInput ?? this.#hostInput;
    if (!input) return;
    const events = input.drain();
    if (events.length === 0) return;
    for (const surface of this.#windowSurfaces.values()) {
      surface.controller?.processEvents(surface.tree, events, input);
    }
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
    const runtime = new UiRuntimeState({ hostInput: host.input });
    w.insertResource(UiRuntime, runtime);
    await w.resource(Renderer)?.onSession(({ session }) => {
      const views = w.resource(RenderViews) as RenderViews;
      const renderer = createUiRenderer({
        session,
        views,
        atlas: runtime.atlas,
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
