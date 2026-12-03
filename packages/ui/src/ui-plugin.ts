import {
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineSystem,
  drainHostInput,
  type Entity,
  First,
  GlobalTransform,
  type HostImeState,
  type HostInput,
  type HostInputEvent,
  HostInputPlugin,
  IcicleError,
  type Init,
  InputConsumeSet,
  InputFrame,
  type InputFrameStore,
  type InspectionMethods,
  type Nullable,
  type ObjectResource,
  type Optional,
  type Plugin,
  type PresentationTarget,
  RedrawRequest,
  schema,
  Time,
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
import { loadTextEngine, type TextEngineReport } from "@icicle-engine/text";
import { applyLinear, invertLinear, raycastUiQuad, type UiRayHit } from "./raycast-ui.ts";
import { GlyphAtlas } from "./text/glyph-atlas.ts";
import { createUiRenderer, type UiRenderer, uiRenderPath } from "./ui-renderer.ts";
import { UiSurface, type UiSurfaceOptions } from "./ui-surface.ts";
import type { UiTree } from "./ui-tree.ts";
import { describeUiTree, type UiNodeInfo } from "./ui-tree-info.ts";

/** Registration descriptor for an interactive 3D world-space UI quad panel. */
export interface WorldUiSurfaceOptions {
  /** Offscreen `icicle.image:<image>` channel whose UI, bound via `setImageUi`, it shows. */
  readonly image: number;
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

/** A registered panel as a 3D View of its Window shows it. */
interface ShownPanel {
  readonly reg: WorldUiSurfaceOptions;
  readonly view: CameraView;
  /** World from panel, row-major 3x4. */
  readonly transform: readonly number[];
}

/** What a Surface asked its Host Input to show. */
interface SurfaceOutput {
  cursor: string;
  ime: Nullable<HostImeState>;
  locked: boolean;
}

/** What a Window shows of what its Surfaces asked for. */
interface WindowOutput {
  cursor: string;
  /** The IME state the Host was sent, as JSON, and whose it is. */
  ime: string;
  imeOf: Optional<UiSurface>;
  locked: boolean;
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

/** The box `rect` of a panel shows in, in pixels of the Window of `view`; its logical pixels are `tree`'s. */
function panelRectInWindow(
  { view, transform, reg }: ShownPanel,
  tree: UiTree,
  rect: HostImeState["rect"],
): HostImeState["rect"] {
  const [vx, vy, vw, vh] = view.viewport;
  const worldToView = invertLinear(view.transform);
  const xs: number[] = [];
  const ys: number[] = [];
  const at = (m: readonly number[], i: number) => m[i] as number;
  for (const corner of [0, 1, 2, 3]) {
    const u = (rect[0] + (corner & 1 ? rect[2] : 0)) / tree.scale / tree.width;
    const v = (rect[1] + (corner & 2 ? rect[3] : 0)) / tree.scale / tree.height;
    const lx = (u - 0.5) * reg.width;
    const ly = (0.5 - v) * reg.height;
    const world = (row: number) =>
      at(transform, row) * lx +
      at(transform, row + 1) * ly +
      at(transform, row + 3) -
      at(view.transform, row + 3);
    const p = worldToView && applyLinear(worldToView, [world(0), world(4), world(8)]);
    if (!p) continue;
    const clip = (row: number) =>
      at(view.projection, row) * p[0] +
      at(view.projection, 4 + row) * p[1] +
      at(view.projection, 8 + row) * p[2] +
      at(view.projection, 12 + row);
    const w = clip(3);
    if (w <= 0) continue;
    xs.push(vx + (clip(0) / w / 2 + 0.5) * vw);
    ys.push(vy + (0.5 - clip(1) / w / 2) * vh);
  }
  // A panel behind its Camera shows nowhere.
  if (xs.length === 0) return [vx, vy, 1, 1];
  const x = Math.min(...xs);
  const y = Math.min(...ys);
  return [x, y, Math.max(...xs) - x, Math.max(...ys) - y];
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
 * Runtime registry connecting UI Surfaces to window HUD Cameras, offscreen image Cameras, and Host
 * Input: each Window's events go to its Surfaces, its HUD's and those on world panels it shows, and
 * it shows the cursor of the one the pointer is on and the IME of the one that asked last.
 */
export class UiRuntimeState {
  readonly atlas: GlyphAtlas;
  readonly #windowSurfaces: Map<string, UiSurface> = new Map();
  readonly #imageSurfaces: Map<number, UiSurface> = new Map();
  readonly #worldSurfaces: Map<string, WorldUiSurfaceOptions> = new Map();
  /** Per Window, the world panel's UI the pointer is on, or whose gesture it holds. */
  readonly #worldPointers: Map<string, UiSurface> = new Map();
  readonly #hostInput: Optional<HostInput>;
  readonly #inputFrame: Optional<InputFrameStore>;
  readonly #targets: Optional<ReadonlyMap<string, PresentationTarget>>;
  /** The Host Input each Surface is given, which notes its output. */
  readonly #inputs: Map<UiSurface, HostInput> = new Map();
  /** In the order they last asked for the IME. */
  readonly #outputs: Map<UiSurface, SurfaceOutput> = new Map();
  readonly #shown: Map<string, WindowOutput> = new Map();
  readonly #queued: HostInputEvent[] = [];
  readonly #world: Optional<World>;
  readonly #stopFaces: () => void;
  #renderer: Optional<UiRenderer>;
  readonly #now: Optional<() => number>;
  /**
   * The frame clock UI transitions advance by, in seconds; undefined, so they land at once, after
   * a frame with neither Step time nor a Host clock to move it.
   */
  time: Optional<number> = 0;
  #elapsed: Optional<number>;
  #wall: Optional<number>;

  constructor(options: {
    readonly atlas: GlyphAtlas;
    readonly hostInput?: Optional<HostInput>;
    readonly inputFrame?: Optional<InputFrameStore>;
    /** The Windows' presentation targets, whose scale their UI follows. */
    readonly presentationTargets?: Optional<ReadonlyMap<string, PresentationTarget>>;
    readonly world?: Optional<World>;
    /** The Host clock in milliseconds. */
    readonly now?: Optional<() => number>;
  }) {
    this.atlas = options.atlas;
    this.#hostInput = options.hostInput;
    this.#inputFrame = options.inputFrame;
    this.#targets = options.presentationTargets;
    this.#world = options.world;
    this.#now = options.now;
    // A paused App draws the text again with the fallback font once it has loaded.
    this.#stopFaces = options.atlas.engine.onFacesChanged(() =>
      this.#world?.resource(RedrawRequest)?.request(),
    );
  }

  /**
   * @internal Advances `time` once a Step or Redraw: by the Step's time while Steps move it, so
   * Play is deterministic, and by the Host clock in Edit Mode and the Redraws of a paused App.
   */
  tick(elapsed: number): void {
    const wall = this.#now?.();
    const last = this.#elapsed;
    const lastWall = this.#wall;
    const clock = this.time ?? 0;
    if (last !== undefined && elapsed !== last) this.time = clock + (elapsed - last);
    else if (wall !== undefined && lastWall !== undefined)
      this.time = clock + (wall - lastWall) / 1000;
    else if (last !== undefined) this.time = undefined;
    this.#elapsed = elapsed;
    this.#wall = wall;
  }

  /** Milliseconds of the UI frame clock, which input timers run on. */
  readonly clock = (): number => (this.time ?? 0) * 1000;

  get renderer(): Optional<UiRenderer> {
    return this.#renderer;
  }

  /** @internal */
  setRenderer(renderer: Optional<UiRenderer>): void {
    this.#renderer?.destroy();
    // Its texture is on the GPU Session the last renderer drew with.
    this.atlas.destroy();
    this.#renderer = renderer;
  }

  /** Binds a UI tree to Window `windowId`. */
  setWindowUi(
    windowId: string,
    tree: UiTree,
    options?: Pick<UiSurfaceOptions, "separateOutput" | "publishOverlay">,
  ): UiSurface {
    const surface = new UiSurface(tree, { ...options, windowId, now: this.clock });
    this.removeWindowUi(windowId);
    this.#windowSurfaces.set(windowId, surface);
    return surface;
  }

  /** Binds a UI tree to offscreen image channel `icicle.image:<image>` for 3D world-space UI. */
  setImageUi(image: number, tree: UiTree): UiSurface {
    const surface = new UiSurface(tree, { now: this.clock });
    this.removeImageUi(image);
    this.#imageSurfaces.set(image, surface);
    return surface;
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
    this.#forget(this.#windowSurfaces.get(windowId));
    this.#windowSurfaces.delete(windowId);
  }

  removeImageUi(image: number): void {
    this.#forget(this.#imageSurfaces.get(image));
    this.#imageSurfaces.delete(image);
  }

  #forget(surface: Optional<UiSurface>): void {
    if (!surface) return;
    this.#inputs.delete(surface);
    this.#outputs.delete(surface);
    for (const [window, on] of this.#worldPointers) {
      if (on === surface) this.#worldPointers.delete(window);
    }
  }

  /** The Host Input `surface` is given. */
  #inputOf(surface: UiSurface): Optional<HostInput> {
    const host = this.#hostInput;
    if (!host) return undefined;
    let input = this.#inputs.get(surface);
    if (input) return input;
    const noOutput: SurfaceOutput = { cursor: "", ime: null, locked: false };
    const ask = (change: Partial<SurfaceOutput>) => {
      // A Surface taken away shows nothing more.
      if (this.#inputs.get(surface) !== input) return;
      const output = { ...(this.#outputs.get(surface) ?? noOutput), ...change };
      this.#outputs.set(surface, output);
      // Asked again, the IME is sent again: the page may have moved the keyboard off it.
      this.#show(change.ime ? surface : undefined);
    };
    input = {
      drain: () => [],
      setCursor: (_window, cursor) => ask({ cursor }),
      setImeState: (_window, ime) => ask({ ime }),
      setPointerLock: (_window, locked) => ask({ locked }),
      ...(host.readClipboard && { readClipboard: host.readClipboard.bind(host) }),
      ...(host.writeClipboard && { writeClipboard: host.writeClipboard.bind(host) }),
    };
    this.#inputs.set(surface, input);
    return input;
  }

  /** The Surfaces on Window `window`'s panels, once each: an image may be on several. */
  #panelsIn(window: string): Set<UiSurface> {
    return new Set(
      [...this.#worldSurfaces.values()].flatMap((reg) =>
        (reg.window ?? "main") === window ? (this.#imageSurfaces.get(reg.image) ?? []) : [],
      ),
    );
  }

  /** The Surface that the keyboard and IME of `window` are on when its HUD leaves them. */
  #focusedPanel(window: string): Optional<UiSurface> {
    let last: Optional<UiSurface>;
    for (const surface of this.#panelsIn(window)) {
      if (surface.focusedAt > (last?.focusedAt ?? 0)) last = surface;
    }
    return last;
  }

  /** The first panel that shows `surface`. */
  #panelOf(surface: UiSurface): Optional<WorldUiSurfaceOptions> {
    for (const reg of this.#worldSurfaces.values()) {
      if (this.#imageSurfaces.get(reg.image) === surface) return reg;
    }
    return undefined;
  }

  /** Shows in each Window what its Surfaces ask for, the IME again when it is `again`'s. */
  #show(again?: Optional<UiSurface>): void {
    const host = this.#hostInput;
    if (!host) return;
    const windows = new Set([...this.#shown.keys(), ...this.#windowSurfaces.keys()]);
    for (const { window = "main" } of this.#worldSurfaces.values()) windows.add(window);
    for (const window of windows) {
      const shown = this.#shown.get(window) ?? {
        cursor: "",
        ime: "null",
        imeOf: undefined,
        locked: false,
      };
      this.#shown.set(window, shown);
      const hud = this.#windowSurfaces.get(window);
      const panel = this.#worldPointers.get(window);
      const of = (s: Optional<UiSurface>) => (s ? this.#outputs.get(s) : undefined);

      const locked = [hud, panel].some((s) => of(s)?.locked);
      if (locked !== shown.locked) host.setPointerLock?.(window, locked);
      shown.locked = locked;

      // Nothing asked for leaves the Window's cursor alone until something was.
      const cursor = of(panel ?? hud)?.cursor || (shown.cursor && "default");
      if (cursor !== shown.cursor) host.setCursor?.(window, cursor);
      shown.cursor = cursor;

      let imeOf: Optional<UiSurface>;
      let state: Nullable<HostImeState> = null;
      for (const surface of [hud, this.#focusedPanel(window)]) {
        const asked = of(surface)?.ime;
        if (!surface || !asked) continue;
        const reg = surface === hud ? undefined : this.#panelOf(surface);
        if (reg && (reg.window ?? "main") !== window) continue;
        imeOf = surface;
        const at = reg && this.#shownPanel(reg);
        state = at ? { ...asked, rect: panelRectInWindow(at, surface.tree, asked.rect) } : asked;
        break;
      }
      const ime = JSON.stringify(state);
      // Ends a composition into the field that loses the IME.
      if (shown.imeOf && imeOf && imeOf !== shown.imeOf) host.setImeState?.(window, null);
      if (ime !== shown.ime || (imeOf && (imeOf === again || imeOf !== shown.imeOf)))
        host.setImeState?.(window, state);
      shown.ime = ime;
      shown.imeOf = imeOf;
    }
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

  /** Resolves the bound UI surface for `view` (window, else image). */
  surfaceFor(
    view: CameraView,
    resolveImage: (camera: Entity) => Optional<number>,
  ): Optional<UiSurface> {
    if (view.window !== undefined) {
      return this.#windowSurfaces.get(view.window);
    }
    const image = resolveImage(view.camera);
    if (image !== undefined) return this.#imageSurfaces.get(image);
    return undefined;
  }

  /** Dispatches the Step's Host input events to the bound 2D HUD and 3D world UI Surfaces. */
  drainHostInput(frame?: Optional<InputFrameStore>): void {
    for (const [window, { tree }] of this.#windowSurfaces) {
      // A Window of fewer pixels than the system shows it at keeps its UI readable.
      tree.systemScale = Math.max(1, this.#targets?.get(window)?.scaleFactor ?? 1);
    }
    const activeFrame = frame ?? this.#inputFrame;
    const events = activeFrame
      ? [...activeFrame.events, ...this.#queued.splice(0)]
      : [...(this.#hostInput?.drain() ?? []), ...this.#queued.splice(0)];
    const frameCount = activeFrame?.events.length ?? 0;
    for (let i = 0; i < events.length; i++) {
      const event = events[i];
      if (!event) continue;
      const windowSurface = this.#windowSurfaces.get(event.window);
      const scale = windowSurface?.tree.scale ?? 1;
      const hudEvent: HostInputEvent =
        scale !== 1 && (event.kind === "pointer" || event.kind === "wheel" || event.kind === "drop")
          ? { ...event, x: event.x / scale, y: event.y / scale }
          : event;
      let consumed = false;
      if (event.kind === "key") {
        consumed = this.#dispatchKey(event, windowSurface);
      } else {
        const used = windowSurface?.dispatch(hudEvent, this.#inputOf(windowSurface)) ?? false;
        consumed = used;
        if (event.kind === "pointer" || event.kind === "wheel" || event.kind === "drop") {
          const worldUsed = this.#dispatchWorld(event, used ? undefined : this.#worldHit(event));
          consumed = consumed || worldUsed;
        } else if (!used) {
          const panel = this.#focusedPanel(event.window);
          for (const surface of event.kind === "focus"
            ? this.#panelsIn(event.window)
            : panel
              ? [panel]
              : []) {
            if (surface.dispatch(event, this.#inputOf(surface))) consumed = true;
          }
        }
      }
      if (consumed && event.kind !== "focus" && activeFrame && i < frameCount) {
        activeFrame.consume(i);
      }
    }
    let waiting = false;
    for (const surface of [...this.#windowSurfaces.values(), ...this.#imageSurfaces.values()]) {
      if (surface.update(this.#inputOf(surface))) waiting = true;
    }
    this.#show();
    // A hover intent or tooltip waits on the clock, which only frames move.
    if (waiting) this.#world?.resource(RedrawRequest)?.request();
  }

  /**
   * A key goes to the HUD of its Window while that holds the keys, else to the panel with the
   * focus, and to the other of the two once the first leaves it. It is let go on every panel, as
   * it may have been pressed there before the focus went elsewhere; each Surface follows every key.
   */
  #dispatchKey(
    event: Extract<HostInputEvent, { readonly kind: "key" }>,
    hud: Optional<UiSurface>,
  ): boolean {
    const all = this.#panelsIn(event.window);
    const panel = this.#focusedPanel(event.window);
    const focused = event.phase === "up" ? [...all] : panel ? [panel] : [];
    let used = false;
    for (const surface of hud?.holdsKeys === false ? [...focused, hud] : [hud, ...focused]) {
      if (!surface) continue;
      if (used) surface.followKey(event, true);
      else used = surface.dispatch(event, this.#inputOf(surface));
    }
    for (const surface of all) if (!focused.includes(surface)) surface.followKey(event, true);
    return used;
  }

  /**
   * Queues events for the next frame's dispatch, after the Host's own, along the same path;
   * returns how many are waiting.
   */
  queueInput(events: readonly HostInputEvent[]): number {
    if (this.#inputFrame) return this.#inputFrame.queue(events);
    this.#queued.push(...events);
    return this.#queued.length;
  }

  /** The nearest world panel under the pointer of `event`. */
  #worldHit(
    event: Extract<HostInputEvent, { readonly kind: "pointer" | "wheel" | "drop" }>,
  ): Optional<{ readonly hit: UiRayHit; readonly surface: UiSurface }> {
    let best: Optional<{ readonly hit: UiRayHit; readonly surface: UiSurface }>;
    for (const reg of this.#worldSurfaces.values()) {
      if ((reg.window ?? "main") !== event.window) continue;
      const surface = this.#imageSurfaces.get(reg.image);
      const panel = surface && this.#shownPanel(reg);
      if (!panel) continue;

      const ray = unprojectWindowRay(panel.view, event.x, event.y);
      if (!ray) continue;

      const hit = raycastUiQuad(
        ray.origin,
        ray.dir,
        panel.transform,
        reg.width,
        reg.height,
        surface.tree.width,
        surface.tree.height,
        reg.doubleSided ?? false,
      );
      if (hit && (!best || hit.distance < best.hit.distance)) best = { hit, surface };
    }
    return best;
  }

  /** `reg` as its Camera, or else the first 3D View of its Window, shows it. */
  #shownPanel(reg: WorldUiSurfaceOptions): Optional<ShownPanel> {
    const window = reg.window ?? "main";
    const transform =
      reg.entity !== undefined
        ? this.#world?.get(reg.entity, GlobalTransform)?.matrix
        : reg.transform;
    const view = this.#world
      ?.resource(RenderViews)
      ?.views.find(
        (v) =>
          v.window === window &&
          (reg.camera !== undefined ? v.camera === reg.camera : v.path.id !== "icicle.ui"),
      );
    return transform && view && { reg, view, transform };
  }

  #dispatchWorld(
    event: Extract<HostInputEvent, { readonly kind: "pointer" | "wheel" | "drop" }>,
    over: Optional<{ readonly hit: UiRayHit; readonly surface: UiSurface }>,
  ): boolean {
    if (event.kind === "pointer") {
      const on = this.#worldPointers.get(event.window);
      if (on && on !== over?.surface) {
        // A gesture waits off its panel until the buttons are let go.
        if (on.holdsPointer && event.buttons !== 0 && event.phase !== "cancel") return true;
        this.#worldPointers.delete(event.window);
        const { pointerX: x, pointerY: y } = on.state;
        on.dispatch({ ...event, phase: "cancel", x, y }, this.#inputOf(on));
      }
      if (over) this.#worldPointers.set(event.window, over.surface);
    }
    if (!over) return false;
    const { hit, surface } = over;
    if (surface.tree.paintList.length === 0) surface.tree.layout(this.atlas.engine);
    const [x, y] = hit.pixel;
    return surface.dispatch({ ...event, x, y }, this.#inputOf(surface));
  }

  /** Summarizes every bound window HUD, offscreen image UI, and 3D world panel surface. */
  describeSurfaces(): {
    readonly windows: readonly UiSurfaceSummary[];
    readonly images: readonly (UiSurfaceSummary & { readonly image: number })[];
    readonly worldPanels: readonly {
      readonly id: string;
      readonly image: number;
      readonly window: string;
      readonly width: number;
      readonly height: number;
      readonly entity?: Optional<number>;
    }[];
  } {
    const summarize = (id: string, surface: UiSurface): UiSurfaceSummary => ({
      id,
      width: surface.tree.width,
      height: surface.tree.height,
      scale: surface.tree.scale,
      nodeCount: surface.tree.paintList.length,
      hoveredId: surface.state.hoveredId,
      activeId: surface.state.activeId,
      focusedId: surface.state.focusedId,
      focusVisible: surface.state.focusVisible,
      modality: surface.state.modality,
      pointer: Number.isFinite(surface.state.pointerX)
        ? [surface.state.pointerX, surface.state.pointerY]
        : null,
      dragging: surface.state.drag !== null,
    });
    const windows = [...this.#windowSurfaces.entries()]
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([id, surface]) => summarize(id, surface));
    const images = [...this.#imageSurfaces.entries()]
      .sort(([a], [b]) => a - b)
      .map(([image, surface]) => ({ ...summarize(`image:${image}`, surface), image }));
    const worldPanels = [...this.#worldSurfaces.entries()]
      .sort(([a], [b]) => a.localeCompare(b))
      .map(([id, reg]) => ({
        id,
        image: reg.image,
        window: reg.window ?? "main",
        width: reg.width,
        height: reg.height,
        ...(reg.entity !== undefined && { entity: reg.entity }),
      }));
    return { windows, images, worldPanels };
  }

  destroy(): void {
    this.#stopFaces();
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

export interface UiSurfaceSummary {
  readonly id: string;
  readonly width: number;
  readonly height: number;
  readonly scale: number;
  readonly nodeCount: number;
  readonly hoveredId: Nullable<string>;
  readonly activeId: Nullable<string>;
  readonly focusedId: Nullable<string>;
  readonly focusVisible: boolean;
  readonly modality: "pointer" | "keyboard";
  readonly pointer: Nullable<readonly [number, number]>;
  readonly dragging: boolean;
}

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "ui.fonts": {
      params: Record<never, never>;
      result: TextEngineReport & {
        readonly atlas: {
          readonly pages: number;
          readonly glyphs: number;
          readonly evictions: number;
        };
      };
    };
    "ui.surfaces": {
      params: Record<never, never>;
      result: {
        readonly windows: readonly UiSurfaceSummary[];
        readonly images: readonly (UiSurfaceSummary & { readonly image: number })[];
        readonly worldPanels: readonly {
          readonly id: string;
          readonly image: number;
          readonly window: string;
          readonly width: number;
          readonly height: number;
          readonly entity?: Optional<number>;
        }[];
      };
    };
    "ui.tree": {
      params: {
        readonly window?: Optional<string>;
        readonly image?: Optional<number>;
        readonly root?: Optional<string>;
        readonly depth?: Optional<number>;
      };
      result: {
        readonly surface: string;
        readonly scale: number;
        readonly nodes: readonly UiNodeInfo[];
      };
    };
  }
}

const axis = schema.object({
  min: schema.number(),
  default: schema.number(),
  max: schema.number(),
});

const fontsMethod = defineMethod({
  id: "ui.fonts",
  summary:
    "Which fonts UI text is drawn with: the Text Engine's FreeType and HarfBuzz versions and wasm sha256; each loaded Face's family, file name, source (bundled, system or project), path for a system font, sha256 and variation axes; how many Face Instances there are; the Glyph Atlas's pages, glyphs and page evictions; and the code points no Face covered lately, at most 64.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({
    engine: schema.object({
      freetype: schema.string(),
      harfbuzz: schema.string(),
      wasmSha256: schema.string(),
    }),
    faces: schema.array(
      schema.object({
        family: schema.string(),
        name: schema.string(),
        source: schema.enum("bundled", "system", "project"),
        path: schema.optional(schema.string()),
        sha256: schema.string(),
        axes: schema.record(axis),
      }),
    ),
    instances: schema.integer(),
    atlas: schema.object({
      pages: schema.integer(),
      glyphs: schema.integer(),
      evictions: schema.integer(),
    }),
    missing: schema.array(schema.integer()),
  }),
  handle: async (_, app) => {
    const runtime = app.world.resource(UiRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "UiPlugin has not started.");
    const { atlas } = runtime;
    return {
      ...(await atlas.engine.report()),
      atlas: { pages: atlas.pages, glyphs: atlas.glyphs, evictions: atlas.evictions },
    };
  },
});

const surfacesMethod = defineMethod({
  id: "ui.surfaces",
  summary:
    "Lists bound GPU UI surfaces (2D window HUDs, offscreen image UIs, and 3D world-space panels) with viewport size, scale, and live focus/hover/drag state.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<InspectionMethods["ui.surfaces"]["result"]>({ type: "object" }),
  handle: (_, app) => {
    const runtime = app.world.resource(UiRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "UiPlugin has not started.");
    return runtime.describeSurfaces();
  },
});

const treeMethod = defineMethod({
  id: "ui.tree",
  summary:
    'Returns the laid-out GPU UI node tree (ids, roles, names, rects, states, tooltips, layers) for a Window HUD (default "main") or offscreen image surface.',
  effect: "read",
  params: schema.object({
    window: schema.optional(schema.string()),
    image: schema.optional(schema.integer(0)),
    root: schema.optional(schema.string()),
    depth: schema.optional(schema.integer(0)),
  }),
  result: schema.object({
    surface: schema.string(),
    scale: schema.number(),
    nodes: schema.array(schema.raw<UiNodeInfo>({ type: "object" })),
  }),
  handle: (params, app) => {
    const runtime = app.world.resource(UiRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "UiPlugin has not started.");
    const label = params.image !== undefined ? `image:${params.image}` : (params.window ?? "main");
    const surface =
      params.image !== undefined
        ? runtime.imageSurface(params.image)
        : runtime.windowSurface(params.window ?? "main");
    if (!surface) {
      throw new IcicleError("icicle.unknown_name", `No GPU UI surface is bound to "${label}".`);
    }
    if (surface.tree.paintList.length === 0) surface.tree.layout(runtime.atlas.engine);
    const nodes = describeUiTree(surface, { root: params.root, depth: params.depth });
    if (nodes === null) {
      throw new IcicleError(
        "icicle.unknown_name",
        `No UI node with id "${params.root}" exists in surface "${label}".`,
      );
    }
    return { surface: label, scale: surface.tree.scale, nodes };
  },
});

const drainUiInputSystem = defineSystem({
  id: "icicle.ui.input",
  on: First,
  in: [InputConsumeSet],
  after: [drainHostInput],
  params: { world: world() },
  run({ world: w }) {
    const runtime = w.resource(UiRuntime);
    runtime?.tick(w.resource(Time)?.elapsed ?? 0);
    runtime?.drainHostInput(w.resource(InputFrame));
  },
});

/**
 * Registers the GPU UI system: `icicle.ui` Render Path, `icicle.ui.render` Render Feature,
 * `UiRuntime` resource, and Host input dispatching for 2D HUD and 3D world-space UI.
 */
export const UiPlugin: Plugin = definePlugin({
  name: "icicle.ui",
  requires: [RenderPlugin, HostInputPlugin],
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
    fontsMethod,
    surfacesMethod,
    treeMethod,
  ],
  async start({ world: w, host }) {
    const engine = await loadTextEngine();
    if (host.fontFallback) engine.useFallback(host.fontFallback);
    const atlas = new GlyphAtlas(engine);
    const runtime = new UiRuntimeState({
      atlas,
      hostInput: host.input,
      inputFrame: w.resource(InputFrame),
      presentationTargets: host.presentationTargets,
      world: w,
      ...(host.now && { now: () => host.now?.() ?? 0 }),
    });
    w.insertResource(UiRuntime, runtime);
    await w.resource(Renderer)?.onSession(({ session }) => {
      const renderer = createUiRenderer({
        session,
        atlas: runtime.atlas,
        windowTextures: host.windowTextures,
        time: () => runtime.time,
        onAnimating: () => w.resource(RedrawRequest)?.request(),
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
