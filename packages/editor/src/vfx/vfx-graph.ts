import {
  InputModifier,
  type JsonObject,
  type JsonValue,
  type Nullable,
  type Optional,
  parseToml,
  type SchemaValue,
  schema,
  tomlText,
  vfxSuffix,
} from "@icicle-engine/core";
import {
  type DesignTokens,
  elevationStyle,
  ICON_SIZES,
  type IconName,
  type IconSize,
  icon,
  type UiColor,
  type UiNode,
  type UiPointerEvent,
  type UiSurface,
  type UiText,
  type UiVectorStroke,
} from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import { type AssetDocument, createAssetDocuments } from "../asset-document.ts";
import type { AssetCatalogue } from "../assets/catalogue.ts";
import { assetEntries } from "../assets/reference-menu.ts";
import type { BuildContext } from "../build-context.ts";
import type {
  CommandContext,
  CommandRegistry,
  CommandSource,
  Toast,
} from "../commands/registry.ts";
import {
  chromeButton,
  chromeGroup,
  commandLink,
  emptyState,
  iconButton,
  textStyle,
} from "../controls/controls.ts";
import type { LayoutStore } from "../dock/dock.ts";
import type { FieldEdit, Fields } from "../fields/fields.ts";
import { createFieldGestures } from "../fields/gesture.ts";
import type { NumberSpec } from "../fields/number.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { Menus } from "../menus/menu.ts";
import {
  boxed,
  clicked,
  NO_SELECTION,
  type Selection,
  selectionOf,
} from "../selection/selection.ts";
import type { UndoLabel, UndoRecorder } from "../undo.ts";
import {
  autoPosition,
  type ConnectProblem,
  connected,
  connectProblem,
  deletable,
  disconnected,
  emitterOf,
  emittersOf,
  framed,
  type GraphNode,
  graphOf,
  HEADER,
  NODE_WIDTH,
  type NodeKind,
  nodeAt,
  nodeHeight,
  nodesIn,
  type PinInfo,
  type PinType,
  pinAt,
  pinPoint,
  pinRows,
  ROW,
  removedEmitters,
  toGraph,
  toScreen,
  type Vec,
  type View,
  valueAt,
  type Wire,
  wireAt,
  wireCurve,
  withCollision,
  withEmitter,
  withoutNodes,
  withParam,
  zoomAt,
} from "./graph.ts";

const PANEL = "vfx-graph";
const KIND = "icicle.vfx";
const CANVAS = "vfx-canvas";
/** Screen pixels from a pin, or a wire, a press still takes it at. */
const PIN_HIT = 8;
const WIRE_HIT = 5;
const SIDEBAR = 288;
const { Shift: SHIFT, Control: CTRL, Alt: ALT } = InputModifier;

const ICONS: Readonly<Record<NodeKind, IconName>> = {
  spawn: "vfx-spawn",
  shape: "vfx-shape",
  forces: "force-field",
  collision: "vfx-collision",
  output: "vfx-output",
};

/**
 * One field of a node, at `path` in its emitter; in a list's item, at a key of the item, or for a
 * tuple at an index, where a color takes the four numbers from there.
 */
interface Param {
  readonly key: keyof Messages["vfxParams"];
  readonly path: readonly string[];
  readonly kind: "number" | "vector" | "color" | "toggle" | "choice" | "text" | "asset" | "list";
  /** Components of a vector: 2 for a min and max range. */
  readonly size?: Optional<number>;
  readonly number?: Optional<NumberSpec>;
  readonly options?: Optional<readonly string[]>;
  /** What an asset field refers to. */
  readonly assetKind?: Optional<string>;
  /** What the runtime takes when the file leaves the field out. */
  readonly fallback?: Optional<JsonValue>;
  /** Shown only for an emitter this holds for. */
  readonly when?: Optional<(emitter: JsonObject) => boolean>;
  /** A list's items: their fields, the item a new one is made from the last, and how many at most. */
  readonly list?: Optional<{
    readonly item: readonly Param[];
    readonly fresh: (last: unknown) => JsonValue;
    readonly max?: Optional<number>;
    readonly add: (m: Messages) => string;
    readonly remove: (m: Messages) => string;
    readonly name: (m: Messages, n: number) => string;
  }>;
}

const sub = (e: JsonObject) => valueAt(e, ["spawn", "subEmitter"]) !== undefined;
const seconds: NumberSpec = { min: 0, unit: "s" };
const lifeTime: Param = {
  key: "time",
  path: ["0"],
  kind: "number",
  number: { min: 0, max: 1, softMin: 0, softMax: 1 },
};
/** The new key of a curve: the last one moved to the end of life, or `first`. */
const nextKey = (first: readonly number[]) => (last: unknown) =>
  Array.isArray(last) ? [1, ...last.slice(1)] : [...first];
/** The most stops a curve takes. */
const CURVE_STOPS = 8;
const localForce = (e: JsonObject) => valueAt(e, ["update", "localForce", "kind"]) ?? "none";
const renderMode = (e: JsonObject) => valueAt(e, ["render", "mode"]);
const PARAMS: Readonly<Record<NodeKind, readonly Param[]>> = {
  spawn: [
    { key: "name", path: ["name"], kind: "text" },
    { key: "rate", path: ["spawn", "rate"], kind: "number", number: { min: 0, unit: "/s" } },
    {
      key: "capacity",
      path: ["capacity"],
      kind: "number",
      number: { integer: true, min: 1, max: 262_144 },
    },
    { key: "duration", path: ["duration"], kind: "number", number: { ...seconds, min: 0.0001 } },
    { key: "startDelay", path: ["startDelay"], kind: "number", number: seconds },
    { key: "looping", path: ["looping"], kind: "toggle" },
    { key: "prewarm", path: ["prewarm"], kind: "toggle" },
    { key: "lifetime", path: ["init", "lifetime"], kind: "vector", size: 2, number: seconds },
    { key: "speed", path: ["init", "speed"], kind: "vector", size: 2 },
    { key: "size", path: ["init", "size"], kind: "vector", size: 2, number: { min: 0 } },
    { key: "color", path: ["init", "color"], kind: "color" },
    {
      key: "triggerCount",
      path: ["spawn", "subEmitter", "count"],
      kind: "number",
      number: { integer: true, min: 1, max: 1024 },
      when: sub,
    },
    {
      key: "inheritVelocity",
      path: ["spawn", "subEmitter", "inheritVelocity"],
      kind: "number",
      number: { min: 0, max: 10 },
      when: sub,
    },
    {
      key: "inheritColor",
      path: ["spawn", "subEmitter", "inheritColor"],
      kind: "toggle",
      when: sub,
    },
    {
      key: "bursts",
      path: ["spawn", "bursts"],
      kind: "list",
      list: {
        item: [
          { key: "time", path: ["time"], kind: "number", number: seconds },
          { key: "count", path: ["count"], kind: "number", number: { integer: true, min: 0 } },
          { key: "cycles", path: ["cycles"], kind: "number", number: { integer: true, min: 0 } },
          { key: "interval", path: ["interval"], kind: "number", number: seconds },
        ],
        fresh: () => ({ time: 0, count: 10, cycles: 1, interval: 0 }),
        add: (m) => m.common.addBurst,
        remove: (m) => m.common.removeBurst,
        name: (m, n) => m.vfx.burst({ n }),
      },
    },
  ],
  shape: [
    {
      key: "shape",
      path: ["shape", "kind"],
      kind: "choice",
      options: ["point", "sphere", "hemisphere", "box", "cone", "circle", "ring"],
    },
    { key: "radius", path: ["shape", "radius"], kind: "number", number: { min: 0 } },
    { key: "angle", path: ["shape", "angle"], kind: "number", number: { min: 0, max: Math.PI } },
    { key: "thickness", path: ["shape", "thickness"], kind: "number", number: { min: 0, max: 1 } },
    { key: "halfExtents", path: ["shape", "halfExtents"], kind: "vector", number: { min: 0 } },
    { key: "offset", path: ["shape", "offset"], kind: "vector" },
  ],
  forces: [
    { key: "gravity", path: ["update", "gravity"], kind: "vector" },
    { key: "drag", path: ["update", "drag"], kind: "number", number: { min: 0 } },
    {
      key: "turbulence",
      path: ["update", "turbulence", "strength"],
      kind: "number",
      number: { min: 0 },
    },
    {
      key: "turbulenceFrequency",
      path: ["update", "turbulence", "frequency"],
      kind: "number",
      number: { min: 0.0001 },
    },
    {
      key: "localForce",
      path: ["update", "localForce", "kind"],
      kind: "choice",
      options: ["none", "attractor", "vortex"],
    },
    { key: "localForceStrength", path: ["update", "localForce", "strength"], kind: "number" },
    {
      key: "localForceCenter",
      path: ["update", "localForce", "center"],
      kind: "vector",
      when: (e) => localForce(e) !== "none",
    },
    {
      key: "localForceAxis",
      path: ["update", "localForce", "axis"],
      kind: "vector",
      fallback: [0, 1, 0],
      when: (e) => localForce(e) === "vortex",
    },
    {
      key: "localForceFalloff",
      path: ["update", "localForce", "falloff"],
      kind: "number",
      number: { min: 0, max: 4 },
      fallback: 1,
      when: (e) => localForce(e) !== "none",
    },
    {
      key: "sizeOverLife",
      path: ["update", "sizeOverLife"],
      kind: "list",
      list: {
        item: [lifeTime, { key: "size", path: ["1"], kind: "number", number: { min: 0 } }],
        fresh: nextKey([0, 1]),
        max: CURVE_STOPS,
        add: (m) => m.common.addSizeKey,
        remove: (m) => m.common.removeSizeKey,
        name: (m, n) => m.vfx.key({ n }),
      },
    },
    {
      key: "colorOverLife",
      path: ["update", "colorOverLife"],
      kind: "list",
      list: {
        item: [lifeTime, { key: "color", path: ["1"], kind: "color" }],
        fresh: nextKey([0, 1, 1, 1, 1]),
        max: CURVE_STOPS,
        add: (m) => m.common.addColorKey,
        remove: (m) => m.common.removeColorKey,
        name: (m, n) => m.vfx.key({ n }),
      },
    },
  ],
  collision: [
    {
      key: "collisionMode",
      path: ["update", "collision", "mode"],
      kind: "choice",
      options: ["plane", "depthBuffer", "globalSdf"],
    },
    {
      key: "bounce",
      path: ["update", "collision", "bounce"],
      kind: "number",
      number: { min: 0, max: 1 },
    },
    {
      key: "friction",
      path: ["update", "collision", "friction"],
      kind: "number",
      number: { min: 0, max: 1 },
    },
    {
      key: "planeDistance",
      path: ["update", "collision", "planeDistance"],
      kind: "number",
      when: (e) => valueAt(e, ["update", "collision", "mode"]) === "plane",
    },
    { key: "killOnHit", path: ["update", "collision", "killOnHit"], kind: "toggle" },
  ],
  output: [
    {
      key: "renderMode",
      path: ["render", "mode"],
      kind: "choice",
      options: ["billboard", "stretchedBillboard", "horizontalBillboard", "ribbon", "mesh"],
    },
    { key: "texture", path: ["render", "texture"], kind: "asset", assetKind: "icicle.texture" },
    {
      key: "mesh",
      path: ["render", "mesh"],
      kind: "asset",
      assetKind: "icicle.mesh",
      when: (e) => renderMode(e) === "mesh",
    },
    {
      key: "ribbonWidth",
      path: ["render", "ribbon", "width"],
      kind: "number",
      number: { min: 0.0001 },
      fallback: 0.15,
      when: (e) => renderMode(e) === "ribbon",
    },
    {
      key: "ribbonUvMode",
      path: ["render", "ribbon", "uvMode"],
      kind: "choice",
      options: ["stretch", "tile"],
      fallback: "stretch",
      when: (e) => renderMode(e) === "ribbon",
    },
    {
      key: "ribbonUvTileLength",
      path: ["render", "ribbon", "uvTileLength"],
      kind: "number",
      number: { min: 0.0001 },
      fallback: 1,
      when: (e) => renderMode(e) === "ribbon",
    },
    {
      key: "ribbonMinVertexDistance",
      path: ["render", "ribbon", "minVertexDistance"],
      kind: "number",
      number: { min: 0 },
      fallback: 0.05,
      when: (e) => renderMode(e) === "ribbon",
    },
    {
      key: "blend",
      path: ["render", "blend"],
      kind: "choice",
      options: ["alpha", "additive", "premultiplied"],
    },
    {
      key: "sortMode",
      path: ["render", "sortMode"],
      kind: "choice",
      options: ["none", "byDistance", "byAge"],
    },
    {
      key: "softParticleFade",
      path: ["render", "softParticleFade"],
      kind: "number",
      number: { min: 0 },
    },
    {
      key: "velocityStretch",
      path: ["render", "velocityStretch"],
      kind: "number",
      number: { min: 0 },
    },
    { key: "lit", path: ["render", "lit"], kind: "toggle" },
    { key: "castShadow", path: ["render", "castShadow"], kind: "toggle" },
  ],
};

const PROBLEMS: Readonly<Record<ConnectProblem, (m: Messages) => string>> = {
  direction: (m) => m.vfx.problemDirection,
  type: (m) => m.vfx.problemType,
  fixed: (m) => m.vfx.problemFixed,
  self: (m) => m.vfx.problemSelf,
  cycle: (m) => m.vfx.problemCycle,
};

type Gesture =
  | { readonly kind: "pan" }
  | {
      readonly kind: "move";
      readonly start: Vec;
      readonly starts: ReadonlyMap<string, Vec>;
      /** Where the asset's moved nodes stood before. */
      readonly before: Readonly<Record<string, Vec>>;
      moved: boolean;
    }
  | {
      readonly kind: "box";
      readonly start: Vec;
      at: Vec;
      readonly modifiers: number;
      moved: boolean;
    }
  | {
      readonly kind: "connect";
      readonly from: PinInfo;
      /** The emitter whose incoming wire the gesture picked up from its Spawn's trigger. */
      readonly detach: Optional<number>;
      at: Vec;
    };

/** Where the moved nodes of an asset stand, by node id. */
type Places = Record<string, Vec>;

export interface VfxGraphOptions {
  readonly main: AppSession;
  readonly assets: AssetCatalogue;
  readonly fields: Fields;
  readonly menus: Menus;
  readonly surface: () => Optional<UiSurface>;
  /** Runs an Editor Command, asking for its args when it has none. */
  readonly run: (id: string, source: CommandSource) => void;
  readonly status: (text: (m: Messages) => string) => void;
  readonly toast: (toast: Toast) => void;
  readonly rebuild: () => void;
  /** Milliseconds of the UI frame clock. */
  readonly now: () => number;
  /** Where the nodes' places are kept, by asset; none keeps them in memory. */
  readonly store?: Optional<LayoutStore>;
}

/**
 * The VFX Graph Panel: the open `.vfx` asset of main as stage nodes and wires on a canvas that
 * pans and zooms, with the selected node's fields beside it. Every edit writes the asset through
 * `asset.write`, so main runs it at once; a drag previews it with `asset.preview` and writes once
 * at the end. Each edit is one Undo Group of the file's contents.
 */
export function createVfxGraph(options: VfxGraphOptions) {
  const { main, fields, rebuild } = options;
  const { undo } = main;
  const documents = createAssetDocuments<JsonObject>({
    main,
    kind: KIND,
    extension: vfxSuffix,
    decode(info) {
      if (info.state !== "ready") throw new Error(info.error);
      return info.details as JsonObject;
    },
    nameOf: options.assets.nameOf,
    encode: (doc) => doc,
    toast: options.toast,
    rebuild,
  });
  options.assets.onChanged((paths) => {
    documents.changed(paths);
    // An asset whose file moved is shown from where it is now, with its nodes where they were.
    const path = openRef === undefined ? undefined : options.assets.pathOf(openRef);
    if (!open || path === undefined) return;
    if (path !== open.path && options.assets.paths.includes(path)) {
      const view = views.get(open.path);
      if (view) views.set(path, view);
      places[path] = placesOf(open.path);
      savePlaces();
      open = documents.at(path);
    }
    openRef = options.assets.refOf(KIND, path);
  });
  let open: Optional<AssetDocument<JsonObject>>;
  /** The reference to the asset open. */
  let openRef: Optional<string>;
  const views = new Map<string, View>();
  /** Where moved nodes stand, by asset path then node id. */
  let places: Record<string, Places> = {};
  let selection: Selection<string> = NO_SELECTION;
  let selectedWire: Optional<string>;
  let gesture: Optional<Gesture>;
  let hoverPin: Optional<string>;
  /** The pointer over the canvas, in canvas pixels. */
  let pointer: Optional<Vec>;
  /** Where the next added node goes, in graph units, as Tab or a right click asked. */
  let placeAt: Optional<Vec>;
  let tokens: Optional<DesignTokens>;
  const gestures = createFieldGestures({
    now: options.now,
    keyBurst: () => tokens?.motion.delay.keyBurst ?? 500,
  });
  let registry: Optional<CommandRegistry>;

  /** Forgets the open asset and reads where the Project's nodes were moved to. */
  async function opened() {
    void gestures.cancel();
    open = openRef = undefined;
    views.clear();
    selection = NO_SELECTION;
    selectedWire = undefined;
    gesture = undefined;
    const text = await options.store?.read().catch(() => undefined);
    try {
      places = text ? (parseToml(text) as unknown as typeof places) : {};
    } catch {
      places = {};
    }
  }

  const canvas = () => options.surface()?.tree.findKey(CANVAS);
  const placesOf = (path: string) => {
    places[path] ??= {};
    return places[path];
  };
  const at = (id: string): Vec => (open && places[open.path]?.[id]) ?? autoPosition(id);
  const view = (): View => (open && views.get(open.path)) ?? { x: 24, y: 48, zoom: 1 };
  const setView = (v: View) => {
    if (open) views.set(open.path, v);
    rebuild();
  };
  /** The canvas size the last build drew the grid for. */
  let drawnFor = "";
  const sizeOf = (c: Optional<{ readonly width: number; readonly height: number }>) =>
    `${c?.width ?? 0}x${c?.height ?? 0}`;
  const local = (e: { readonly x: number; readonly y: number }): Vec => {
    const c = canvas();
    return [e.x - (c?.x ?? 0), e.y - (c?.y ?? 0)];
  };
  const savePlaces = () => void options.store?.write(tomlText(places as never)).catch(() => {});
  /** Puts `path`'s moved nodes where `to` says. */
  function show(path: string, to: Places) {
    places[path] = { ...to };
    savePlaces();
    rebuild();
  }
  /** Writes `next`, whose moved nodes stand where `after` says, as one undoable write in `group`. */
  async function commitMoved(next: JsonObject, after: Places, group: UndoRecorder): Promise<void> {
    if (!open) return;
    const { path, commit } = open;
    const before = { ...placesOf(path) };
    show(path, after);
    try {
      await commit(next, group, {
        rejects: true,
        undone: () => show(path, before),
        redone: () => show(path, after),
      });
    } catch (e) {
      show(path, before);
      throw e;
    }
  }

  function load(path: string) {
    // An asset that could not be read is tried again.
    documents.changed([path]);
    if (open?.path === path) return;
    void gestures.cancel();
    open = documents.at(path);
    openRef = options.assets.refOf(KIND, path);
    selection = NO_SELECTION;
    selectedWire = undefined;
    gesture = undefined;
    rebuild();
  }

  /** A field's edit: a drag previews, and writes the file when it ends. */
  async function edit<T>(
    key: string,
    start: () => T,
    set: (v: T) => JsonObject,
    label: UndoLabel,
    e: FieldEdit<T>,
  ): Promise<void> {
    if (!open?.file) return;
    const { preview, commit: write, revert } = open;
    return gestures.edit<T, T, JsonObject>(
      { key, label, undo, start, next: (from, apply) => set(apply(from)), preview, write, revert },
      e,
    );
  }

  // ---- Building ----

  const say = (
    t: DesignTokens,
    size: "body" | "caption",
    content: string,
    zoom = 1,
  ): Pick<UiText, "content" | "style"> => {
    const style = textStyle(t.type[size]);
    return {
      content,
      style: { ...style, size: style.size * zoom, lineHeight: style.lineHeight * zoom },
    };
  };

  const empty = (ctx: BuildContext, message: string, link: boolean, detail?: string) =>
    emptyState(ctx, "vfx-empty", message, {
      ...(detail !== undefined && { detail: { content: detail, verbatim: true } }),
      ...(link && {
        actions: [
          commandLink(
            ctx,
            "vfx.open",
            (id) => options.run(id, "button"),
            ctx.msg.vfx.openFromAssets,
          ),
        ],
      }),
    });

  const typeColor = (t: DesignTokens, type: PinType): UiColor =>
    type === "particles" ? t.color.assetType.vfx : t.color.assetType.animation;
  const iconSize = (zoom: number): Optional<IconSize> =>
    [...ICON_SIZES].reverse().find((s) => s <= 16 * zoom && s <= 16);

  /** Every wire on screen, in canvas pixels. */
  function curves(nodes: readonly GraphNode[], wires: readonly Wire[], v: View) {
    const byId = new Map(nodes.map((n) => [n.id, n]));
    const end = (ref: { node: string; pin: string }): Optional<Vec> => {
      const node = byId.get(ref.node);
      const pin = node?.pins.find((p) => p.pin === ref.pin);
      return node && pin && toScreen(v, pinPoint(at(node.id), pin));
    };
    return wires.flatMap((w) => {
      const a = end(w.from);
      const b = end(w.to);
      return a && b ? [{ id: w.id, wire: w, points: wireCurve(a, b) }] : [];
    });
  }

  function grid(t: DesignTokens, v: View, width: number, height: number): UiVectorStroke[] {
    let step = 16 * v.zoom;
    while (step < 8) step *= 4;
    const [r, g, b, a] = t.color.border.subtle;
    const minor: UiColor = [r, g, b, a * 0.5];
    const lines: UiVectorStroke[] = [];
    const along = (offset: number, size: number, line: (p: number) => UiVectorStroke["points"]) => {
      const first = Math.floor(-offset / step);
      for (let i = first; i * step + offset <= size; i++) {
        const p = Math.round(i * step + offset);
        lines.push({
          points: line(p),
          width: t.stroke.hairline,
          color: i % 4 === 0 ? t.color.border.subtle : minor,
          cap: "butt",
        });
      }
    };
    along(v.x, width, (x) => [
      [x, 0],
      [x, height],
    ]);
    along(v.y, height, (y) => [
      [0, y],
      [width, y],
    ]);
    return lines;
  }

  function summary(node: GraphNode, emitter: JsonObject, ctx: BuildContext): string {
    const n = (path: string[]) => ctx.fmt.decimal(Number(valueAt(emitter, path) ?? 0), 1);
    switch (node.kind) {
      case "spawn":
        return `${n(["spawn", "rate"])}/s`;
      case "shape":
        return String(valueAt(emitter, ["shape", "kind"]) ?? "");
      case "forces": {
        const g = valueAt(emitter, ["update", "gravity"]);
        return Array.isArray(g) ? g.map((c) => ctx.fmt.decimal(Number(c), 1)).join(", ") : "";
      }
      case "collision":
        return String(valueAt(emitter, ["update", "collision", "mode"]) ?? "");
      case "output":
        return [valueAt(emitter, ["render", "mode"]), valueAt(emitter, ["render", "blend"])]
          .filter((s) => s !== undefined)
          .join(" · ");
    }
  }

  function card(
    ctx: BuildContext,
    node: GraphNode,
    emitter: JsonObject,
    v: View,
    linked: ReadonlySet<string>,
  ): UiNode {
    const { t, msg } = ctx;
    const z = v.zoom;
    const [x, y] = toScreen(v, at(node.id));
    const selected = selection.ids.includes(node.id);
    const words = z >= 0.5;
    const size = iconSize(z);
    const title = msg.vfxNodes[node.kind];
    return {
      key: `node:${node.id}`,
      role: "group",
      name: title,
      pointerEvents: "none",
      states: { selected },
      style: {
        position: "absolute",
        left: Math.round(x),
        top: Math.round(y),
        width: Math.round(NODE_WIDTH * z),
        height: Math.round(nodeHeight(node) * z),
        radius: Math.max(2, t.radius.md * z),
        background: t.color.surface.raised,
        border: selected
          ? { width: t.stroke.focus, color: t.color.accent.base }
          : { width: t.stroke.hairline, color: t.color.border.subtle },
        ...elevationStyle(t, "low"),
      },
      children: [
        {
          key: "head",
          style: {
            position: "absolute",
            left: 0,
            top: 0,
            width: Math.round(NODE_WIDTH * z),
            height: Math.round(HEADER * z),
            flexDirection: "row",
            alignItems: "center",
            gap: 6 * z,
            padding: [0, 10 * z],
            color: t.color.text.primary,
            overflow: "clip",
          },
          children: [
            ...(size
              ? [
                  {
                    ...icon(ICONS[node.kind], size),
                    key: "icon",
                    style: { color: t.color.text.secondary },
                  },
                ]
              : []),
            ...(words ? [{ key: "title", text: say(t, "body", title, z) }] : []),
          ],
        },
        {
          key: "rule",
          style: {
            position: "absolute",
            left: 0,
            top: Math.round(HEADER * z),
            width: Math.round(NODE_WIDTH * z),
            height: t.stroke.hairline,
            background: t.color.border.subtle,
          },
        },
        ...Array.from({ length: pinRows(node) }, (_, row) => {
          const side = (dir: "in" | "out") => node.pins.find((p) => p.row === row && p.dir === dir);
          const label = (pin: Optional<PinInfo>, key: string): UiNode => ({
            key,
            ...(pin && words && { text: say(t, "caption", msg.vfxPins[pin.pin as never], z) }),
          });
          return {
            key: `row:${row}`,
            style: {
              position: "absolute" as const,
              left: 0,
              top: Math.round((HEADER + row * ROW) * z),
              width: Math.round(NODE_WIDTH * z),
              height: Math.round(ROW * z),
              flexDirection: "row" as const,
              alignItems: "center" as const,
              justifyContent: "space-between" as const,
              padding: [0, 12 * z] as const,
              color: t.color.text.secondary,
            },
            children: [label(side("in"), "in"), label(side("out"), "out")],
          };
        }),
        ...(words
          ? [
              {
                key: "summary",
                style: {
                  position: "absolute" as const,
                  left: Math.round(10 * z),
                  top: Math.round((HEADER + pinRows(node) * ROW) * z),
                  color: t.color.text.tertiary,
                },
                text: verbatim(say(t, "caption", summary(node, emitter, ctx), z)),
              },
            ]
          : []),
        ...node.pins.map((pin): UiNode => {
          const id = `${pin.node}.${pin.pin}`;
          const on = linked.has(id);
          const hot = hoverPin === id;
          const d = Math.round((hot ? 10 : 8) * Math.max(z, 0.75));
          const [px, py] = pinPoint([0, 0], pin);
          const color = typeColor(t, pin.type);
          return {
            key: `pin:${pin.pin}`,
            name: msg.vfxPins[pin.pin as never],
            states: { checked: on },
            style: {
              position: "absolute",
              left: Math.round(px * z - d / 2),
              top: Math.round(py * z - d / 2),
              width: d,
              height: d,
              radius: d / 2,
              background: on ? color : t.color.surface.raised,
              border: { width: Math.max(1, 1.5 * Math.min(z, 1)), color },
            },
          };
        }),
      ],
    };
  }

  function canvasNode(ctx: BuildContext, doc: JsonObject): UiNode {
    const { t, msg } = ctx;
    const v = view();
    const c = canvas();
    const width = c?.width ?? 0;
    const height = c?.height ?? 0;
    drawnFor = sizeOf(c);
    const { nodes, wires } = graphOf(doc);
    const all = emittersOf(doc);
    const g = gesture;
    const lines = curves(nodes, wires, v);
    const linked = new Set(wires.flatMap((w) => [`${w.from.node}.${w.from.pin}`, w.id]));
    const strokes: UiVectorStroke[] = [
      ...grid(t, v, width, height),
      ...lines
        .filter(
          ({ id }) =>
            !(
              g?.kind === "connect" &&
              g.detach !== undefined &&
              id === `${g.detach}:spawn.trigger`
            ),
        )
        .map(({ id, wire, points }) => ({
          points,
          curve: "quadratic" as const,
          width: id === selectedWire ? 3 : 2,
          color: id === selectedWire ? t.color.accent.base : typeColor(t, wire.type),
        })),
    ];
    if (g?.kind === "connect") {
      const node = nodes.find((n) => n.id === g.from.node);
      if (node) {
        const a = toScreen(v, pinPoint(at(node.id), g.from));
        const target = pinAt(nodes, at, toGraph(v, g.at), PIN_HIT / v.zoom);
        const base = g.detach === undefined ? doc : disconnected(doc, g.detach);
        const refused = target && target !== g.from && connectProblem(base, g.from, target);
        const [from, to] = g.from.dir === "out" ? [a, g.at] : [g.at, a];
        strokes.push({
          points: wireCurve(from, to),
          curve: "quadratic",
          width: 2,
          color: refused ? t.color.status.danger : typeColor(t, g.from.type),
        });
      }
    }
    const children: UiNode[] = [];
    for (const node of nodes) {
      const emitter = all[node.emitter] ?? {};
      if (node.kind === "spawn" && v.zoom >= 0.5) {
        const [x, y] = toScreen(v, at(node.id));
        children.push({
          key: `lane:${node.emitter}`,
          pointerEvents: "none",
          style: {
            position: "absolute",
            left: Math.round(x),
            top: Math.round(y - 20 * v.zoom),
            color: t.color.text.tertiary,
          },
          text: verbatim(say(t, "caption", String(emitter.name ?? ""), v.zoom)),
        });
      }
      children.push(card(ctx, node, emitter, v, linked));
    }
    if (g?.kind === "box" && g.moved) {
      children.push({
        key: "marquee",
        pointerEvents: "none",
        style: {
          position: "absolute",
          left: Math.min(g.start[0], g.at[0]),
          top: Math.min(g.start[1], g.at[1]),
          width: Math.abs(g.at[0] - g.start[0]),
          height: Math.abs(g.at[1] - g.start[1]),
          background: t.color.accent.muted,
          border: { width: t.stroke.hairline, color: t.color.accent.base },
        },
      });
    }
    const button = (spec: Parameters<typeof chromeButton>[1]) => chromeButton(t, spec);
    const path = open?.path ?? "";
    const name = options.assets.nameOf(path);
    children.push({
      key: "tools",
      style: { position: "absolute", left: 8, top: 8, flexDirection: "row", gap: 4 },
      children: [
        chromeGroup(t, "asset", msg.panels.vfxGraph, [
          button({
            key: "open",
            name: msg.assets.typed({ name, type: options.assets.lookOf(KIND).label(msg) }),
            icon: "vfx",
            label: name,
            verbatim: true,
            chevron: true,
            tooltip: {
              ...ctx.commandTooltip("vfx.open"),
              data: [path, options.assets.idOf(path)].filter((line) => line !== undefined),
            },
            onClick: () => options.run("vfx.open", "button"),
          }),
          button({
            key: "add",
            icon: "add",
            tooltip: ctx.commandTooltip("vfx.add-node"),
            onClick: () => {
              placeAt = undefined;
              options.run("vfx.add-node", "button");
            },
          }),
        ]),
        chromeGroup(t, "view", msg.vfx.zoom, [
          button({
            key: "frame",
            icon: "frame-selection",
            tooltip: ctx.commandTooltip("vfx.frame-all"),
            onClick: () => frameAll(),
          }),
          button({
            key: "zoom",
            label: ctx.fmt.percent(v.zoom),
            verbatim: true,
            tooltip: { title: msg.vfx.zoom, description: msg.vfx.zoomHint },
            onClick: () => setView(zoomAt(v, [width / 2, height / 2], 1 / v.zoom)),
          }),
        ]),
      ],
    });
    return {
      key: CANVAS,
      role: "group",
      name: msg.panels.vfxGraph,
      focusable: true,
      defaultFocus: true,
      vectorPaths: strokes,
      style: {
        position: "relative",
        flexGrow: 1,
        flexBasis: 0,
        minWidth: 0,
        minHeight: 0,
        overflow: "clip",
        background: t.color.surface.input,
      },
      variants: {
        focusVisible: {
          outline: { width: t.stroke.focus, offset: -t.stroke.focus, color: t.color.focus.ring },
        },
      },
      children,
      onPointerDown: (e) => pointerDown(e, doc),
      onDrag: (e) => dragTo(e),
      onPointerUp: () => pointerUp(doc),
      onPointerCancel: () => {
        if (gesture?.kind === "move") {
          for (const [id, p] of gesture.starts) placesOf(open?.path ?? "")[id] = p;
        }
        gesture = undefined;
        rebuild();
      },
      onPointerMove: (e) => {
        pointer = local(e);
        if (gesture) return;
        const gp = toGraph(view(), pointer);
        const pin = pinAt(graphOf(doc).nodes, at, gp, PIN_HIT / view().zoom);
        const id = pin && `${pin.node}.${pin.pin}`;
        if (id === hoverPin) return;
        hoverPin = id;
        rebuild();
      },
      onPointerLeave: () => {
        pointer = undefined;
        if (hoverPin === undefined) return;
        hoverPin = undefined;
        rebuild();
      },
      onRightClick: (e) => {
        if (e.pressedId !== e.nodeId) return;
        placeAt = toGraph(view(), local(e));
        options.run("vfx.add-node", "context-menu");
      },
      onWheel: (e) => {
        e.stop();
        const v = view();
        if (e.modifiers & CTRL) setView(zoomAt(v, local(e), 1.1 ** -e.dy));
        else {
          const step = 3 * t.size.row;
          const [dx, dy] = e.modifiers & SHIFT ? [e.dy, 0] : [e.dx, e.dy];
          setView({ ...v, x: v.x - dx * step, y: v.y - dy * step });
        }
      },
      onKeyDown: (e) => {
        if (e.chord === "Tab") {
          e.stop();
          placeAt = pointer && toGraph(view(), pointer);
          options.run("vfx.add-node", "key");
        }
        // Space held pans a left drag; it does nothing else here.
        if (e.chord === "Space") e.stop();
      },
    };
  }

  function pointerDown(e: UiPointerEvent, doc: JsonObject) {
    if (e.pressedId !== e.nodeId) return;
    const s = options.surface();
    // A press shows no focus ring, whatever focused the graph before.
    s?.focus(e.nodeId, "pointer");
    const p = local(e);
    pointer = p;
    const space = options.surface()?.state.pressedKeys.has("Space") === true;
    if (
      e.button === 1 ||
      (e.button === 0 && (space || (e.modifiers & ALT && e.modifiers & SHIFT)))
    ) {
      gesture = { kind: "pan" };
      return;
    }
    if (e.button !== 0) return;
    const v = view();
    const { nodes, wires } = graphOf(doc);
    const gp = toGraph(v, p);
    const pin = pinAt(nodes, at, gp, PIN_HIT / v.zoom);
    if (pin) {
      const incoming =
        pin.dir === "in" ? wires.find((w) => w.id === `${pin.node}.${pin.pin}`) : undefined;
      const source =
        incoming?.type === "event"
          ? nodes
              .find((n) => n.id === incoming.from.node)
              ?.pins.find((q) => q.pin === incoming.from.pin)
          : undefined;
      gesture = source
        ? { kind: "connect", from: source, detach: emitterOf(pin.node), at: p }
        : { kind: "connect", from: pin, detach: undefined, at: p };
      rebuild();
      return;
    }
    const node = nodeAt(nodes, at, gp);
    if (node) {
      selectedWire = undefined;
      selection =
        selection.ids.includes(node.id) && !(e.modifiers & (SHIFT | CTRL))
          ? selectionOf(selection.ids, node.id)
          : clicked(selection, node.id, e.modifiers);
      gesture = {
        kind: "move",
        start: gp,
        starts: new Map(selection.ids.map((id) => [id, at(id)])),
        before: { ...(open && placesOf(open.path)) },
        moved: false,
      };
      rebuild();
      return;
    }
    const wire = wireAt(curves(nodes, wires, v), p, WIRE_HIT);
    if (wire) {
      selectedWire = wire;
      selection = NO_SELECTION;
      rebuild();
      return;
    }
    gesture = { kind: "box", start: p, at: p, modifiers: e.modifiers, moved: false };
  }

  function dragTo(e: { readonly x: number; readonly y: number; dx: number; dy: number }) {
    const g = gesture;
    if (!g || !open) return;
    const p = local(e);
    pointer = p;
    const v = view();
    switch (g.kind) {
      case "pan":
        setView({ ...v, x: v.x + e.dx, y: v.y + e.dy });
        break;
      case "move": {
        const [gx, gy] = toGraph(v, p);
        const shown = placesOf(open.path);
        for (const [id, [x, y]] of g.starts) {
          shown[id] = [Math.round(x + gx - g.start[0]), Math.round(y + gy - g.start[1])];
        }
        g.moved = true;
        break;
      }
      case "box":
        g.at = p;
        g.moved ||= Math.hypot(p[0] - g.start[0], p[1] - g.start[1]) > 4;
        break;
      case "connect":
        g.at = p;
        break;
    }
    rebuild();
  }

  function pointerUp(doc: JsonObject) {
    const g = gesture;
    gesture = undefined;
    if (!g) return;
    const v = view();
    const { nodes } = graphOf(doc);
    if (g.kind === "move" && g.moved && open) {
      const path = open.path;
      const after = { ...placesOf(path) };
      show(path, after);
      void undo.group(
        (m) => m.vfx.moveNodes,
        (group) =>
          group.record({
            undo: async () => show(path, g.before),
            redo: async () => show(path, after),
          }),
      );
    }
    if (g.kind === "box") {
      if (g.moved) {
        const [x0, y0] = toGraph(v, g.start);
        const [x1, y1] = toGraph(v, g.at);
        selection = boxed(selection, nodesIn(nodes, at, [x0, y0, x1, y1]), g.modifiers);
        selectedWire = undefined;
      } else if (!(g.modifiers & (SHIFT | CTRL))) {
        selection = NO_SELECTION;
        selectedWire = undefined;
      }
    }
    if (g.kind === "connect") {
      const target = pinAt(nodes, at, toGraph(v, g.at), PIN_HIT / v.zoom);
      const back =
        g.detach !== undefined && target?.node === `${g.detach}:spawn` && target.pin === "trigger";
      if (target && target !== g.from && !back) {
        const base = g.detach === undefined ? doc : disconnected(doc, g.detach);
        const problem = connectProblem(base, g.from, target);
        if (problem) options.status(PROBLEMS[problem]);
        else
          void undo.group(
            (m) => m.vfx.connect,
            (group) => open?.commit(connected(base, g.from, target), group),
          );
      } else if (!target && g.detach !== undefined) {
        const detach = g.detach;
        void undo.group(
          (m) => m.vfx.disconnect,
          (group) => open?.commit(disconnected(doc, detach), group),
        );
      }
    }
    rebuild();
  }

  function sidebar(ctx: BuildContext, doc: JsonObject): UiNode[] {
    const { t, msg } = ctx;
    const id = selection.ids.length === 1 ? selection.active : null;
    const node = id ? graphOf(doc).nodes.find((n) => n.id === id) : undefined;
    if (!node) return [];
    const emitter = emittersOf(doc)[node.emitter] ?? {};
    const rows = PARAMS[node.kind]
      .filter((p) => p.when?.(emitter) ?? true)
      .map((param) => field(ctx, { i: node.emitter, param }));
    return [
      {
        key: "vfx-node",
        role: "group",
        name: msg.vfxNodes[node.kind],
        style: {
          width: SIDEBAR,
          flexShrink: 0,
          flexDirection: "column",
          minHeight: 0,
          overflow: "scroll",
          scrollAxis: "y",
          background: t.color.surface.panel,
          border: { width: [0, 0, 0, t.stroke.hairline], color: t.color.border.subtle },
          padding: [0, 0, t.size.pad.panel, 0],
        },
        children: [
          {
            key: "head",
            style: {
              height: t.size.toolbar,
              flexShrink: 0,
              flexDirection: "row",
              alignItems: "center",
              gap: 6,
              padding: [0, t.size.pad.panel],
              color: t.color.text.primary,
            },
            children: [
              {
                ...icon(ICONS[node.kind], t.size.icon),
                key: "icon",
                style: { color: t.color.text.secondary },
              },
              { key: "title", text: { ...say(t, "body", msg.vfxNodes[node.kind]) } },
              {
                key: "emitter",
                style: { color: t.color.text.tertiary },
                text: verbatim(say(t, "body", String(emitter.name ?? ""))),
              },
            ],
          },
          ...rows,
        ],
      },
    ];
  }

  /** Where a field reads and writes in emitter `i`: at its path, or in item `at` of a list. */
  interface Slot {
    readonly i: number;
    readonly param: Param;
    readonly list?: Optional<{ readonly path: readonly string[]; readonly at: number }>;
  }
  const itemsOf = (i: number, path: readonly string[]): unknown[] => {
    const items = valueAt(emittersOf(open?.file ?? {})[i], path);
    return Array.isArray(items) ? items : [];
  };
  /** The field's value in the file, or what the runtime takes for a value left out. */
  function read({ i, param, list }: Slot): unknown {
    const from = list ? itemsOf(i, list.path)[list.at] : emittersOf(open?.file ?? {})[i];
    const n = Number(param.path[0]);
    const value = !Array.isArray(from)
      ? valueAt(from, param.path)
      : param.kind === "color"
        ? from.slice(n, n + 4)
        : from[n];
    return value ?? param.fallback;
  }
  /** The file with the field set to `value`. */
  function written({ i, param, list }: Slot, value: unknown): JsonObject {
    const doc = open?.file ?? {};
    const v = (param.number?.integer ? Math.round(value as number) : value) as JsonValue;
    if (!list) return withParam(doc, i, param.path, v);
    const n = Number(param.path[0]);
    const items = itemsOf(i, list.path).map((item, j): JsonValue => {
      if (j !== list.at) return item as JsonValue;
      if (!Array.isArray(item)) return { ...(item as JsonObject), [param.path[0] as string]: v };
      const width = param.kind === "color" ? 4 : 1;
      return [
        ...item.slice(0, n),
        ...(width === 4 ? (v as number[]) : [v]),
        ...item.slice(n + width),
      ];
    });
    return withParam(doc, i, list.path, items);
  }

  function field(ctx: BuildContext, slot: Slot): UiNode {
    const { param } = slot;
    if (param.kind === "list") return listField(ctx, slot);
    const label = ctx.msg.vfxParams[param.key];
    const where = slot.list ? [...slot.list.path, slot.list.at, ...param.path] : param.path;
    const key = `vfx/${slot.i}/${where.join(".")}`;
    const value = read(slot);
    const undoLabel = (m: Messages) => m.inspector.change({ field: m.vfxParams[param.key] });
    const onEdit =
      <T>() =>
      (e: FieldEdit<T>) =>
        edit(
          key,
          () => read(slot) as T,
          (v: T) => written(slot, v),
          undoLabel,
          e,
        );
    const number = param.number && { number: param.number };
    switch (param.kind) {
      case "number":
        return fields.number(ctx, {
          key,
          label,
          ...number,
          value: Number(value ?? 0),
          onEdit: onEdit(),
        });
      case "vector": {
        const size = param.size ?? 3;
        const v = Array.isArray(value) ? value.map(Number) : Array<number>(size).fill(0);
        return fields.vector(ctx, { key, label, ...number, value: v, onEdit: onEdit() });
      }
      case "color": {
        const [r = 1, g = 1, b = 1, a = 1] = Array.isArray(value) ? value.map(Number) : [];
        return fields.color(ctx, { key, label, value: [r, g, b, a], onEdit: onEdit() });
      }
      case "toggle":
        return fields.checkbox(ctx, { key, label, value: value === true, onEdit: onEdit() });
      case "choice":
        return fields.dropdown(ctx, {
          key,
          label,
          value: String(value ?? ""),
          options: (param.options ?? []).map((o) => ({ value: o, label: o })),
          onEdit: onEdit(),
        });
      case "text":
        return fields.text(ctx, { key, label, value: String(value ?? ""), onEdit: onEdit() });
      case "asset": {
        const { assets } = options;
        const ref = typeof value === "string" && value !== "" ? value : null;
        const kind = param.assetKind ?? "";
        const asset = ref === null ? undefined : assets.shown(ref);
        const pick = onEdit<Nullable<string>>();
        const node = fields.asset(ctx, {
          key,
          label,
          assetKind: kind,
          look: assets.lookOf(kind),
          value: ref,
          asset,
          onEdit: pick,
          async onPaste(text) {
            const pasted = await assets.refFrom(kind, text);
            if (pasted !== undefined) void pick({ phase: "set", apply: () => pasted });
            else
              options.status((m) =>
                m.inspector.noSuchAsset({ type: assets.lookOf(kind).label(m) }),
              );
          },
          async onPick(anchor) {
            const from = registry?.context("button", true);
            if (!from) return;
            const picked = await assets.pick(from, kind, { current: ref, anchor });
            // The runtime reads an empty reference as none.
            if (picked !== undefined) void pick({ phase: "set", apply: () => picked ?? "" });
          },
        });
        const entries = asset && ref !== null ? assetEntries(asset, ref) : [];
        return entries.length > 0
          ? { ...node, onRightClick: (e) => options.menus.context(entries, e) }
          : node;
      }
    }
  }

  /** A list's items under its name, each with its fields and a remove button, then an add button. */
  function listField(ctx: BuildContext, { i, param }: Slot): UiNode {
    const { t, msg } = ctx;
    const list = param.list as NonNullable<Param["list"]>;
    const items = itemsOf(i, param.path);
    const write = (label: (m: Messages) => string, next: JsonValue[]) =>
      void undo.group(label, (group) =>
        open?.commit(withParam(open.file ?? {}, i, param.path, next), group),
      );
    const listButton = (key: string, glyph: IconName, name: string, press: () => void): UiNode =>
      iconButton(t, {
        key,
        icon: glyph,
        tooltip: { title: name },
        color: t.color.text.tertiary,
        size: t.size.controlSm,
        onClick: press,
      });
    const head = (
      key: string,
      text: UiNode["text"],
      tail: Optional<UiNode>,
      strong: boolean,
    ): UiNode => ({
      key,
      style: {
        height: t.size.fieldRow,
        flexDirection: "row",
        alignItems: "center",
        gap: 4,
        padding: [0, t.size.pad.panel],
        color: strong ? t.color.text.secondary : t.color.text.tertiary,
      },
      children: [
        { key: "label", style: { flexGrow: 1, minWidth: 0 }, ...(text && { text }) },
        ...(tail ? [tail] : []),
      ],
    });
    const full = list.max !== undefined && items.length >= list.max;
    return {
      key: `vfx/${i}/${param.path.join(".")}`,
      style: { flexDirection: "column" },
      children: [
        head(
          "head",
          say(t, "body", msg.vfxParams[param.key]),
          full
            ? undefined
            : listButton("add", "add", list.add(msg), () =>
                write(list.add, [...(items as JsonValue[]), list.fresh(items.at(-1))]),
              ),
          true,
        ),
        ...items.map(
          (_, at): UiNode => ({
            key: `item-${at}`,
            style: { flexDirection: "column", padding: [0, 0, 0, t.size.indent] },
            children: [
              head(
                "head",
                say(t, "caption", list.name(msg, at + 1)),
                listButton("remove", "remove", list.remove(msg), () =>
                  write(
                    list.remove,
                    (items as JsonValue[]).filter((_, j) => j !== at),
                  ),
                ),
                false,
              ),
              ...list.item.map((item) =>
                field(ctx, { i, param: item, list: { path: param.path, at } }),
              ),
            ],
          }),
        ),
      ],
    };
  }

  /** Frames the graph in the view at 100%. */
  function frameAll() {
    const c = canvas();
    const doc = open?.doc;
    if (!c || !doc) return;
    setView(framed(graphOf(doc).nodes, at, [c.width, c.height]));
  }

  // ---- Commands ----

  const needsDoc = () => (open?.file ? undefined : (m: Messages) => m.vfx.requiresAsset);
  const openArgs = schema.object({ path: schema.string() });
  const addArgs = schema.object({
    node: schema.enum("emitter", "collision"),
    emitter: schema.optional(schema.integer()),
  });

  /** The places with the nodes `next` added to `doc` where Tab or a right click asked. */
  function placed(doc: JsonObject, next: JsonObject): Places {
    const to = placeAt;
    placeAt = undefined;
    const shown = { ...(open && placesOf(open.path)) };
    if (!to) return shown;
    const before = new Set(graphOf(doc).nodes.map((n) => n.id));
    const added = graphOf(next).nodes.filter((n) => !before.has(n.id));
    const [ox, oy] = autoPosition(added[0]?.id ?? "0:spawn");
    for (const n of added) {
      const [x, y] = autoPosition(n.id);
      shown[n.id] = [Math.round(to[0] + x - ox), Math.round(to[1] + y - oy)];
    }
    return shown;
  }

  return {
    build(ctx: BuildContext): UiNode {
      tokens = ctx.t;
      const { msg } = ctx;
      if (!open) return empty(ctx, msg.vfx.noAsset, true);
      const name = options.assets.nameOf(open.path);
      if (open.error !== undefined) {
        return empty(ctx, msg.vfx.cantOpen({ name }), true, open.error);
      }
      if (!open.doc) return empty(ctx, msg.vfx.opening({ name }), false);
      return {
        key: "vfx-graph",
        style: { flexGrow: 1, flexDirection: "row", minWidth: 0, minHeight: 0 },
        children: [canvasNode(ctx, open.doc), ...sidebar(ctx, open.doc)],
      };
    },

    /** Once a frame: reads the open asset when due, and fits a newly shown asset in the view. */
    frame(): void {
      // A gesture on the canvas writes the document it began on.
      if (!gesture) open?.frame();
      const c = canvas();
      // A newly shown asset starts framed, at 100%.
      if (open?.doc && !views.has(open.path) && c && c.width > 0) frameAll();
      if (c && sizeOf(c) !== drawnFor) rebuild();
    },

    opened: (): Promise<void> => opened(),

    state(): { readonly path: Nullable<string>; readonly nodes: readonly string[] } {
      return {
        path: open?.path ?? null,
        nodes: open?.file ? graphOf(open.file).nodes.map((n) => n.id) : [],
      };
    },

    register(commands: CommandRegistry): void {
      registry = commands;
      commands.register({
        id: "vfx.open",
        title: (m) => m.vfx.open,
        icon: "vfx",
        params: openArgs,
        async ask(ctx: CommandContext) {
          await options.assets.pull();
          return ctx.quickPick({
            placeholder: (m) => m.vfx.searchAssets,
            items: options.assets.items("icicle.vfx"),
            ...(open && { activeId: open.path }),
          });
        },
        async run(ctx, { path }: SchemaValue<typeof openArgs>) {
          await commands.run(`panel.focus.${PANEL}`, undefined, ctx.source, false);
          load(path);
          return undefined;
        },
      });
      commands.register({
        id: "vfx.add-node",
        title: (m) => m.vfx.addNode,
        icon: "add",
        params: addArgs,
        enabled: needsDoc,
        async ask(ctx: CommandContext) {
          const all = emittersOf(open?.file ?? {});
          const { nodes } = graphOf(open?.file ?? {});
          return ctx.quickPick<SchemaValue<typeof addArgs>>({
            placeholder: (m) => m.vfx.searchNodes,
            items: [
              {
                id: "emitter",
                value: { node: "emitter" },
                label: (m) => m.vfx.emitter,
                icon: "vfx-spawn",
              },
              ...all.flatMap((e, i) =>
                nodes.some((n) => n.id === `${i}:collision`)
                  ? []
                  : [
                      {
                        id: `collision:${i}`,
                        value: { node: "collision" as const, emitter: i },
                        label: (m: Messages) => m.vfx.collisionOf({ emitter: String(e.name ?? i) }),
                        icon: "vfx-collision" as const,
                      },
                    ],
              ),
            ],
            onCancel: () => {
              placeAt = undefined;
            },
          });
        },
        async run(ctx, args: SchemaValue<typeof addArgs>) {
          const doc = open?.file;
          if (!doc) return undefined;
          const i = args.emitter ?? 0;
          if (args.node === "collision" && !emittersOf(doc)[i]) {
            throw new Error(`The asset has no emitter ${i}.`);
          }
          const next = args.node === "emitter" ? withEmitter(doc) : withCollision(doc, i);
          await commitMoved(next, placed(doc, next), ctx.group);
          return undefined;
        },
      });
      const deleteArgs = schema.object({
        nodes: schema.optional(schema.array(schema.string())),
      });
      commands.register({
        id: "vfx.delete",
        title: (m) => m.vfx.delete,
        icon: "delete",
        params: deleteArgs,
        enabled: (ctx) =>
          needsDoc() ??
          (!ctx.interactive ||
          selectedWire?.endsWith(":spawn.trigger") ||
          selection.ids.some(deletable)
            ? undefined
            : (m: Messages) => m.vfx.requiresDeletable),
        async run(ctx, args: SchemaValue<typeof deleteArgs> = {}) {
          const doc = open?.file;
          if (!doc || !open) return undefined;
          if (args.nodes === undefined && selectedWire?.endsWith(":spawn.trigger")) {
            const wire = selectedWire;
            selectedWire = undefined;
            await open.commit(disconnected(doc, emitterOf(wire)), ctx.group, { rejects: true });
            return undefined;
          }
          const ids = args.nodes ?? selection.ids;
          if (!ids.some(deletable)) {
            throw new Error("Requires at least one deletable spawn or collision node.");
          }
          const removed = removedEmitters(doc, ids);
          const shown = placesOf(open.path);
          const moved: Record<string, Vec> = {};
          for (const [id, p] of Object.entries(shown)) {
            const e = emitterOf(id);
            if (removed.has(e)) continue;
            const below = [...removed].filter((r) => r < e).length;
            moved[`${e - below}${id.slice(id.indexOf(":"))}`] = p;
          }
          selection = NO_SELECTION;
          await commitMoved(withoutNodes(doc, ids), moved, ctx.group);
          return undefined;
        },
      });
      const moveNodeArgs = schema.object({
        node: schema.string(),
        x: schema.number(),
        y: schema.number(),
      });
      commands.register({
        id: "vfx.move-node",
        title: (m) => m.vfx.moveNodes,
        palette: false,
        params: moveNodeArgs,
        enabled: needsDoc,
        run(_ctx, { node, x, y }: SchemaValue<typeof moveNodeArgs>) {
          const doc = open?.file;
          if (!doc || !open) return undefined;
          const exists = graphOf(doc).nodes.some((n) => n.id === node);
          if (!exists) throw new Error(`The VFX graph has no node "${node}".`);
          const next = { ...placesOf(open.path), [node]: [Math.round(x), Math.round(y)] as Vec };
          show(open.path, next);
          return undefined;
        },
      });
      const connectArgs = schema.object({
        from: schema.string(),
        to: schema.string(),
      });
      commands.register({
        id: "vfx.connect",
        title: (m) => m.vfx.connect,
        palette: false,
        params: connectArgs,
        enabled: needsDoc,
        async run(ctx, { from, to }: SchemaValue<typeof connectArgs>) {
          const doc = open?.file;
          if (!doc || !open) return undefined;
          const pins = new Map<string, PinInfo>(
            graphOf(doc).nodes.flatMap((n) =>
              n.pins.map((p) => [`${p.node}.${p.pin}`, p] as const),
            ),
          );
          const a = pins.get(from);
          const b = pins.get(to);
          if (!a) throw new Error(`Unknown VFX pin "${from}".`);
          if (!b) throw new Error(`Unknown VFX pin "${to}".`);
          const problem = connectProblem(doc, a, b);
          if (problem) throw new Error(`Cannot connect "${from}" to "${to}": ${problem}.`);
          await open.commit(connected(doc, a, b), ctx.group, { rejects: true });
          return undefined;
        },
      });
      const disconnectArgs = schema.object({ emitter: schema.integer(0) });
      commands.register({
        id: "vfx.disconnect",
        title: (m) => m.vfx.disconnect,
        palette: false,
        params: disconnectArgs,
        enabled: needsDoc,
        async run(ctx, { emitter }: SchemaValue<typeof disconnectArgs>) {
          const doc = open?.file;
          if (!doc || !open) return undefined;
          if (!emittersOf(doc)[emitter]) throw new Error(`The asset has no emitter ${emitter}.`);
          await open.commit(disconnected(doc, emitter), ctx.group, { rejects: true });
          return undefined;
        },
      });
      commands.register({
        id: "vfx.frame-all",
        title: (m) => m.vfx.frameAll,
        icon: "frame-selection",
        enabled: needsDoc,
        run() {
          frameAll();
          return undefined;
        },
      });
    },
  };
}
