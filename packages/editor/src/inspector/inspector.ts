import {
  type JsonObject,
  type JsonValue,
  type Nullable,
  type Optional,
  schema,
  type WorldOp,
} from "@icicle-engine/core";
import { type IconName, icon, type UiColor, type UiNode, type UiSurface } from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { AssetCatalogue } from "../assets/catalogue.ts";
import { assetEntries } from "../assets/reference-menu.ts";
import { createThumbnails, thumbnailRef } from "../assets/thumbnails.ts";
import type { BuildContext } from "../build-context.ts";
import type { CommandContext, CommandRegistry } from "../commands/registry.ts";
import { iconButton, textStyle } from "../controls/controls.ts";
import { type FieldEdit, type Fields, MIXED, type Mixed } from "../fields/fields.ts";
import { createFieldGestures, type FieldTarget } from "../fields/gesture.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import { componentIcon, entityIcon } from "../icons.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import { entityNumber } from "../selection/ids.ts";
import { NO_SELECTION, type Selection, selectionOf, withRenamed } from "../selection/selection.ts";
import type { UndoLabel, UndoRecorder } from "../undo.ts";
import { createMaterialFiles, isMaterialFile, PREVIEW_SIZE, withShadingModel } from "./material.ts";
import {
  componentTitle,
  eulerOf,
  type FieldShape,
  merged,
  quaternionOf,
  type SchemaField,
  schemaFields,
} from "./schema.ts";

/** Components the Inspector shows elsewhere or not at all: the name, the parent and visibility. */
const HIDDEN = new Set(["icicle.SceneId", "icicle.ChildOf", "icicle.Visibility"]);
/** The Plugin of what every App has, such as its clock and random state: no Scene settings. */
const APP_PLUGIN = "icicle.app";
const VISIBILITY = "icicle.Visibility";
const MESH_RENDERER = "icicle.MeshRenderer";

type Values = Readonly<Record<string, JsonValue>>;
type WorldOwner = Exclude<Owner, { readonly kind: "material" }>;
type Schemas = {
  readonly components: Readonly<Record<string, JsonObject>>;
  readonly resources: Readonly<Record<string, JsonObject>>;
};

/** Where a field's value lives: a Component of each target Entity, a Resource, or a Material file. */
type Owner =
  | { readonly kind: "component"; readonly id: string; readonly entities: readonly string[] }
  | { readonly kind: "resource"; readonly id: string }
  /** `id` is the Asset Path of a `.material` file. */
  | { readonly kind: "material"; readonly id: string };

interface Bound {
  /** Unique among the fields shown, such as `icicle.Transform/scale`. */
  readonly key: string;
  readonly label: string;
  readonly owner: Owner;
  readonly path: readonly string[];
  /** What a Material file that leaves the field out means. */
  readonly default: JsonValue;
}

const getIn = (value: unknown, path: readonly string[]): unknown =>
  path.reduce<unknown>(
    (v, k) => (v !== null && typeof v === "object" ? (v as Record<string, unknown>)[k] : undefined),
    value,
  );

/** `value` with what is at `path` replaced; an array stays an array. */
function setIn(value: unknown, path: readonly string[], to: JsonValue): JsonValue {
  const [head, ...rest] = path;
  if (head === undefined) return to;
  const next = setIn(getIn(value, [head]), rest, to);
  if (Array.isArray(value)) return value.map((v, i) => (String(i) === head ? next : v));
  return { ...((value ?? {}) as JsonObject), [head]: next };
}

/** A JSON Merge Patch that sets `path` to `to`; an array item is patched by its index. */
const patchOf = (path: readonly string[], to: JsonValue): JsonValue =>
  path.reduceRight<JsonValue>((v, k) => ({ [k]: v }), to);

const toSrgb = (c: number) => (c <= 0.0031308 ? 12.92 * c : 1.055 * c ** (1 / 2.4) - 0.055);
const toLinear = (c: number) => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);

/**
 * The Euler angles each written quaternion was made from, by its 32-bit value, so a typed 90°
 * reads back as 90° rather than what the stored floats give near the poles.
 * shortcut: grows with every rotation edit of the session; bound it if sessions get long.
 */
const eulers = new Map<string, number[]>();
const quaternionKey = (q: readonly number[]) => JSON.stringify(q.map(Math.fround));

/** How a field's stored value shows, and back. */
function viewOf(shape: FieldShape): {
  show: (wire: unknown) => unknown;
  wire: (shown: unknown) => JsonValue;
} {
  if (shape.kind === "rotation") {
    return {
      show(value) {
        const q = (value as Optional<number[]>) ?? [0, 0, 0, 1];
        return eulers.get(quaternionKey(q)) ?? eulerOf(q);
      },
      wire(e) {
        const q = quaternionOf(e as number[]);
        eulers.set(quaternionKey(q), [...(e as number[])]);
        return q;
      },
    };
  }
  if (shape.kind === "color") {
    const convert = (f: (c: number) => number) => (c: number, i: number) => (i < 3 ? f(c) : c);
    return {
      show: (v) => {
        const c = ((v as Optional<number[]>) ?? [0, 0, 0, 1]).map(
          convert(shape.linear ? toSrgb : (x) => x),
        );
        return shape.alpha ? c : [...c, 1];
      },
      wire: (c) => {
        const out = (c as number[]).map(convert(shape.linear ? toLinear : (x) => x));
        return shape.alpha ? out : out.slice(0, 3);
      },
    };
  }
  return { show: (v) => v, wire: (v) => v as JsonValue };
}

export interface InspectorOptions {
  /** The edited App, whose Asset files a Material edit writes even while playing. */
  readonly main: AppSession;
  readonly assets: AssetCatalogue;
  /** The shown App: the edited App, or the Play App while playing. */
  readonly world: () => AppSession;
  readonly selection: () => Selection;
  /** The Asset Path of the Active Asset while the Asset Selection changed after the Selection. */
  readonly asset: () => Optional<string>;
  readonly fields: Fields;
  readonly menus: Menus;
  readonly surface: () => Optional<UiSurface>;
  readonly rebuild: () => void;
  /** Milliseconds of the UI frame clock. */
  readonly now: () => number;
  /** Where card collapse and the scale lock are kept; none keeps them in memory. */
  readonly preferences?: Optional<UserPreferenceStore>;
  /** The open Scene's name, which titles the Scene's settings; none without a Project. */
  readonly sceneName?: Optional<(msg: Messages) => Optional<string>>;
}

/** What the Inspector is locked on: Entities, none for the Scene, or an Asset. */
type Lock = Selection | { readonly asset: string };
const followedLock = (lock: Lock, follow: (s: Selection) => Selection): Lock =>
  "asset" in lock ? lock : follow(lock);
/** `lock` in another App, where an Entity's number is another one's; none when that leaves no Entity. */
function lockElsewhere(lock: Optional<Lock>): Optional<Lock> {
  if (!lock || "asset" in lock || lock.ids.length === 0) return lock;
  const left = lock.ids.filter((id) => entityNumber(id) === undefined);
  return left.length === 0 ? undefined : selectionOf(left, lock.active);
}

/**
 * The Inspector Panel: the Components of the Selection, or of the Entities it is locked on, as
 * cards of fields driven by `registry.schema`; with nothing selected, the Scene's Resources; or the
 * Asset the Assets Panel selected last, a Material as its preview and params by its Shading
 * Model's schema. Every read and write is a protocol call to the shown App, each edit gesture one
 * Undo Group (Play's own while playing).
 */
export function createInspector(options: InspectorOptions) {
  const { fields, rebuild, main } = options;
  let registry: Optional<CommandRegistry>;
  let schemas: Optional<Schemas>;
  let locked: Optional<Lock>;
  /** The lock as it was in main, unless it was toggled since, while the Play App shows. */
  let mainLock: Optional<Lock>;
  /** The App shown as of the last frame. */
  let inspected: Optional<AppSession>;
  /** The target Entities' Components by Scene Id, as last read or written. */
  let data = new Map<string, Values>();
  let resources: Values = {};
  /** The target the data was read for. */
  let shown = "";
  let stale = true;
  let reading = false;
  /** Counts writes, so a read that started before one is dropped. */
  let writes = 0;
  const collapsed = new Set<string>();
  const openGroups = new Set<string>();
  let scaleLock = false;
  let keyBurst = 500;
  const gestures = createFieldGestures({ now: options.now, keyBurst: () => keyBurst });
  let copied: Optional<{ readonly component: string; readonly text: string }>;
  let nameDraft: Optional<string>;
  /** The send of a drag's latest ops not yet under way, and those that are. */
  let pending: Optional<() => Promise<void>>;
  let pumping: Optional<Promise<void>>;

  const context = (): Optional<CommandContext> => registry?.context("button", true);
  const materials = createMaterialFiles({
    main,
    nameOf: options.assets.nameOf,
    toast: (toast) => context()?.toast(toast),
    rebuild,
    now: options.now,
  });
  options.assets.onChanged(materials.changed);
  const thumbnails = createThumbnails(main, options.assets, rebuild);
  /** The fields the last build showed, by key, for the field commands. */
  let shownFields = new Map<string, { readonly bound: Bound; readonly shape: FieldShape }>();
  /** The Asset shown, by its Asset Path; none while Entities or the Scene are. */
  const inspectedAsset = (): Optional<string> =>
    locked ? ("asset" in locked ? locked.asset : undefined) : options.asset();
  /** The Entities shown; none while an Asset is. */
  const target = (): Selection =>
    inspectedAsset() !== undefined
      ? NO_SELECTION
      : ((locked as Optional<Selection>) ?? options.selection());
  /** The Material file the Inspector shows: the Asset's, or the one Entity's MeshRenderer's. */
  const shownMaterial = (): Optional<string> => {
    const asset = inspectedAsset();
    if (asset !== undefined) return isMaterialFile(asset) ? asset : undefined;
    const { ids } = target();
    const renderer = ids.length === 1 ? data.get(ids[0] as string)?.[MESH_RENDERER] : undefined;
    const ref = (renderer as Optional<JsonObject>)?.material;
    const path = typeof ref === "string" ? options.assets.pathOf(ref) : undefined;
    return path !== undefined && isMaterialFile(path) ? path : undefined;
  };
  const valuesOf = (owner: Owner, id: string): unknown =>
    owner.kind === "resource"
      ? resources[owner.id]
      : owner.kind === "material"
        ? materials.at(owner.id).doc
        : data.get(id)?.[owner.id];
  const idsOf = (owner: Owner): readonly string[] =>
    owner.kind === "component" ? owner.entities : [owner.id];
  /** The field's value on target `id`; what a Material file leaves out is the default. */
  const valueAt = (f: Pick<Bound, "owner" | "path" | "default">, id: string): unknown =>
    getIn(valuesOf(f.owner, id), f.path) ?? (f.owner.kind === "material" ? f.default : undefined);

  /** The Components every target has, in the Active Entity's order. */
  const common = (): string[] => {
    const { ids, active } = target();
    const first = data.get(active ?? ids[0] ?? "");
    if (!first) return [];
    return Object.keys(first).filter((c) => ids.every((id) => data.get(id)?.[c] !== undefined));
  };
  const shownComponents = () =>
    common().filter(
      (c) =>
        !HIDDEN.has(c) &&
        schemas?.components[c] !== undefined &&
        (schemas.components[c]?.["x-icicle"] as Optional<JsonObject>)?.derived !== true &&
        (schemas.components[c]?.["x-icicle"] as Optional<JsonObject>)?.object !== true,
    );

  async function read() {
    const app = options.world();
    const sel = target();
    const key = JSON.stringify(sel.ids);
    if (reading || (!stale && key === shown)) return;
    reading = true;
    stale = false;
    const since = writes;
    try {
      const read = await app.once("registry.schema");
      if (sel.ids.length === 0) {
        const { resources: values } = await app.call("world.get_resources", {});
        if (since === writes) resources = values as Values;
      } else {
        const read = await Promise.all(
          sel.ids.map((id) =>
            app.call("world.get_components", { entity: id }).then(
              (r) => [id, r.components as Values] as const,
              () => undefined,
            ),
          ),
        );
        if (since === writes) data = new Map(read.filter((r) => r !== undefined));
      }
      schemas = read;
      if (since === writes) shown = key;
      else stale = true;
    } catch {
      stale = true;
    } finally {
      reading = false;
      rebuild();
    }
  }

  /** Writes `ops` to `app` inside `group`, telling of a failure with a Toast. */
  const send = async (
    app: AppSession,
    ops: readonly WorldOp[],
    label: UndoLabel,
    group: UndoRecorder,
  ) => {
    if (ops.length === 0) return;
    try {
      group.record(await app.call("world.apply", { ops }));
    } catch (e) {
      stale = true;
      context()?.toast({
        kind: "error",
        text: (m) => m.commands.failed({ title: label(m) }),
        detail: e instanceof Error ? e.message : String(e),
      });
    }
  };
  /** Makes a drag's latest `batch` the next one sent, one at a time. */
  const push = (batch: () => Promise<void>) => {
    pending = batch;
    pumping ??= (async () => {
      while (pending) {
        const next = pending;
        pending = undefined;
        await next();
      }
    })().finally(() => {
      pumping = undefined;
    });
  };

  /** The ops that set the field on each target to `to(id)`, kept in the local data at once. */
  function opsOf(f: Bound & { owner: WorldOwner }, to: (id: string) => JsonValue): WorldOp[] {
    writes++;
    const { owner, path } = f;
    if (owner.kind === "resource") {
      const value = setIn(resources[owner.id], path, to(owner.id));
      resources = { ...resources, [owner.id]: value };
      return [{ op: "set_resource", resource: owner.id, value }];
    }
    return owner.entities.map((entity) => {
      const v = to(entity);
      const was = data.get(entity) ?? {};
      data.set(entity, { ...was, [owner.id]: setIn(was[owner.id], path, v) });
      return { op: "mutate", entity, components: { [owner.id]: patchOf(path, v) } };
    });
  }

  /**
   * A Material field's edit: a drag previews in the running App and writes the file when it ends,
   * any other edit writes at once.
   */
  async function editMaterial<T>(
    f: Bound & { owner: { id: string } },
    shape: FieldShape,
    e: FieldEdit<T>,
    into?: UndoRecorder,
  ): Promise<void> {
    const { show, wire } = viewOf(shape);
    const label = (m: Messages) => m.inspector.change({ field: f.label });
    const document = materials.at(f.owner.id);
    if (!document.file) return;
    const target: FieldTarget<T, T, JsonObject> = {
      key: f.key,
      label,
      undo: main.undo,
      start: () => show(getIn(document.file, f.path) ?? f.default) as T,
      next: (from, apply) => setIn(document.file, f.path, wire(apply(from))) as JsonObject,
      preview: document.preview,
      write: document.commit,
      revert: document.revert,
    };
    return gestures.edit(target, e, into);
  }

  /** A field's edit, of the World shown when its gesture began; a command's, in its group `into`. */
  async function edit<T>(
    bound: Bound,
    shape: FieldShape,
    e: FieldEdit<T>,
    into?: UndoRecorder,
  ): Promise<void> {
    const { owner } = bound;
    if (owner.kind === "material") return editMaterial({ ...bound, owner }, shape, e, into);
    const world = options.world();
    const f = { ...bound, owner };
    const { show, wire } = viewOf(shape);
    const label = (m: Messages) => m.inspector.change({ field: f.label });
    const target: FieldTarget<T, ReadonlyMap<string, T>, readonly WorldOp[]> = {
      key: f.key,
      label,
      undo: world.undo,
      start: () =>
        new Map(idsOf(owner).map((id) => [id, show(getIn(valuesOf(owner, id), f.path)) as T])),
      next: (from, apply) => opsOf(f, (id) => wire(apply(from.get(id) as T))),
      preview: (ops, group) => push(() => send(world, ops, label, group)),
      async write(ops, group) {
        pending = undefined;
        await pumping;
        await send(world, ops, label, group);
      },
      async revert() {
        pending = undefined;
        await pumping;
        stale = true;
        rebuild();
      },
    };
    const done = gestures.edit(target, e, into);
    rebuild();
    return done;
  }

  /** The reference a field shows; none when the targets differ. */
  const shownAt = (owner: Owner, path: string[]): unknown =>
    merged(idsOf(owner).map((id) => valueAt({ owner, path, default: null }, id)));

  /** One field's row, with its context menu of the field commands; a group's has none. */
  function fieldNode(ctx: BuildContext, f: SchemaField, owner: Owner, path: string[]): UiNode {
    const node = fieldControl(ctx, f, owner, path);
    if (f.shape.kind === "group") return node;
    const key = `${owner.id}/${path.join("/")}`;
    shownFields.set(key, {
      bound: { key, label: f.label, owner, path, default: f.default },
      shape: f.shape,
    });
    const args = { field: key };
    const entries = (): MenuEntry[] => {
      const fieldEntries = {
        reset: { command: "inspector.reset-value", args },
        paste: { command: "inspector.paste-value", args },
        path: { command: "inspector.copy-field-path", args },
      };
      const ref = f.shape.kind === "asset" ? shownAt(owner, path) : undefined;
      if (typeof ref !== "string" || ref === "") {
        const { reset, paste, path } = fieldEntries;
        return [reset, { command: "inspector.copy-value", args }, paste, path];
      }
      return [
        fieldEntries.reset,
        fieldEntries.paste,
        "-",
        ...assetEntries(options.assets.shown(ref), ref),
        "-",
        fieldEntries.path,
      ];
    };
    return { ...node, onRightClick: (e) => options.menus.context(entries(), e) };
  }

  /** The control of one field: its value merged across the targets, edited through `edit`. */
  function fieldControl(ctx: BuildContext, f: SchemaField, owner: Owner, path: string[]): UiNode {
    const key = `${owner.id}/${path.join("/")}`;
    const bound: Bound = { key, label: f.label, owner, path, default: f.default };
    const shape = f.shape;
    const { show } = viewOf(shape);
    const value = merged(idsOf(owner).map((id) => show(valueAt(bound, id))));
    const base = { key, label: f.label };
    const on =
      <T>() =>
      (e: FieldEdit<T>) =>
        edit(bound, shape, e);
    const def = show(f.default);
    switch (shape.kind) {
      case "number":
        return fields.number(ctx, {
          ...base,
          onEdit: on<number>(),
          value: value as number | Mixed,
          default: def as number,
          number: shape.spec,
        });
      case "vector":
      case "rotation": {
        const n = shape.kind === "vector" ? shape.size : 3;
        const scale = owner.id === "icicle.Transform" && f.key === "scale";
        return fields.vector(ctx, {
          ...base,
          onEdit: on<readonly number[]>(),
          value: Array.isArray(value) ? value : Array.from({ length: n }, () => MIXED),
          default: def as number[],
          number: shape.kind === "vector" ? shape.spec : { unit: "°" },
          ...(scale && {
            lock: {
              on: scaleLock,
              onToggle() {
                scaleLock = !scaleLock;
                void options.preferences?.writeSetting("inspector", "scaleLock", scaleLock);
                rebuild();
              },
            },
          }),
        });
      }
      case "color":
        return fields.color(ctx, {
          ...base,
          onEdit: on<UiColor>(),
          value: (Array.isArray(value) && !value.includes(MIXED) ? value : MIXED) as
            | UiColor
            | Mixed,
          default: def as UiColor,
        });
      case "enum":
        return fields.dropdown(ctx, {
          ...base,
          onEdit: on<string>(),
          value: value as string | Mixed,
          default: def as string,
          options: shape.options.map((o) => ({ value: o, label: o })),
        });
      case "bool":
        return fields.checkbox(ctx, {
          ...base,
          onEdit: on<boolean>(),
          value: value as boolean | Mixed,
        });
      case "string":
        return fields.text(ctx, {
          ...base,
          onEdit: on<string>(),
          value: value as string | Mixed,
          default: def as string,
        });
      case "asset": {
        const ref = typeof value === "string" ? value : undefined;
        const asset = ref ? options.assets.shown(ref) : undefined;
        const drawn =
          asset?.path !== undefined && !asset.missing && thumbnailRef(shape.assetKind, asset.path);
        return fields.asset(ctx, {
          ...base,
          assetKind: shape.assetKind,
          look: options.assets.lookOf(shape.assetKind),
          asset,
          onEdit: on<Nullable<string>>(),
          // An unset field reads as no value at all; it is at its default, None.
          value: value === MIXED ? MIXED : ref || null,
          default: null,
          thumbnail: drawn ? thumbnails.get(drawn) : undefined,
          onPick: (from) => void pick(bound, shape.assetKind, value, from),
        });
      }
      case "group":
        return group(ctx, f, shape.fields, owner, path);
      default:
        return fields.text(ctx, {
          key,
          label: f.label,
          value: value === MIXED ? MIXED : JSON.stringify(value ?? null),
          disabled: ctx.msg.inspector.notEditable,
          onEdit: () => {},
        });
    }
  }

  /** An object's fields or an array's items under a row that opens and closes them. */
  function group(
    ctx: BuildContext,
    f: SchemaField,
    items: readonly SchemaField[],
    owner: Owner,
    path: string[],
  ): UiNode {
    const { t } = ctx;
    const key = `${owner.id}/${path.join("/")}`;
    const open = openGroups.has(key);
    return {
      key,
      style: { flexDirection: "column" },
      children: [
        {
          key: "head",
          role: "button",
          name: f.label,
          states: { expanded: open },
          style: {
            height: t.size.fieldRow,
            flexDirection: "row",
            alignItems: "center",
            gap: 4,
            padding: [0, t.size.pad.panel, 0, t.size.pad.panel - 4],
            color: t.color.text.secondary,
          },
          variants: { hover: { color: t.color.text.primary } },
          onClick() {
            if (!openGroups.delete(key)) openGroups.add(key);
            rebuild();
          },
          children: [
            {
              ...icon(open ? "chevron-down" : "chevron-right", t.size.iconSm),
              key: "chevron",
              style: { flexShrink: 0, color: t.color.text.tertiary },
            },
            {
              key: "label",
              text: verbatim({
                content: f.label,
                style: textStyle(t.type.body),
              }),
            },
          ],
        },
        ...(open
          ? [
              {
                key: "items",
                style: {
                  flexDirection: "column" as const,
                  padding: [0, 0, 0, t.size.indent] as const,
                },
                children: items.map((item) => fieldNode(ctx, item, owner, [...path, item.key])),
              },
            ]
          : []),
      ],
    };
  }

  /** A Quick Pick of the Assets an asset field can refer to, and none; the pick is one Undo Group. */
  async function pick(f: Bound, kind: string, current: unknown, from: string) {
    const ctx = context();
    if (!ctx) return;
    const picked = await options.assets.pick(ctx, kind, {
      current: typeof current === "string" ? current : null,
      anchor: from,
    });
    if (picked === undefined) return;
    await edit<Nullable<string>>(
      f,
      { kind: "asset", assetKind: kind },
      { phase: "set", apply: () => picked },
    );
  }

  function cardMenu(component: string): MenuEntry[] {
    const args = { component };
    return [
      { command: "inspector.reset-component", args },
      { command: "inspector.copy-component", args },
      {
        command: "inspector.paste-component-values",
        args,
        ...(copied?.component !== component && {
          disabledReason: (m: Messages) => m.inspector.noCopiedValues,
        }),
      },
      "-",
      { command: "inspector.remove-component", args },
    ];
  }

  function card(
    ctx: BuildContext,
    id: string,
    title: string,
    glyph: IconName,
    body: () => readonly UiNode[],
    menu: Optional<readonly MenuEntry[]>,
    asset?: Pick<UiNode, "name" | "tooltip">,
  ): UiNode {
    const { t, msg } = ctx;
    const open = !collapsed.has(id);
    const toggle = () => {
      if (!collapsed.delete(id)) collapsed.add(id);
      void options.preferences?.writeSetting("inspector", "collapsed", [...collapsed]);
      rebuild();
    };
    return {
      key: `card-${id}`,
      style: { flexDirection: "column" },
      children: [
        {
          key: "head",
          style: {
            height: t.size.fieldRow,
            margin: [8, 8, 4, 8],
            radius: t.radius.sm,
            background: t.color.surface.raised,
            flexDirection: "row",
            alignItems: "center",
            gap: 4,
            padding: [0, 4],
          },
          ...(menu && { onRightClick: (e) => options.menus.context(menu, e) }),
          children: [
            {
              key: "toggle",
              role: "button",
              name: title,
              ...asset,
              states: { expanded: open },
              style: {
                flexGrow: 1,
                minWidth: 0,
                height: "100%",
                flexDirection: "row",
                alignItems: "center",
                gap: 4,
              },
              onClick: toggle,
              children: [
                {
                  ...icon(open ? "chevron-down" : "chevron-right", t.size.iconSm),
                  key: "chevron",
                  style: { width: 16, flexShrink: 0, color: t.color.text.tertiary },
                },
                {
                  ...icon(glyph, t.size.icon),
                  key: "icon",
                  style: { flexShrink: 0, margin: [0, 4, 0, 0], color: t.color.text.secondary },
                },
                {
                  key: "title",
                  style: { flexGrow: 1, minWidth: 0, color: t.color.text.primary },
                  text: verbatim({
                    content: title,
                    style: textStyle(t.type.bodyStrong),
                  }),
                },
              ],
            },
            ...(menu
              ? [
                  iconButton(t, {
                    key: "more",
                    icon: "more",
                    tooltip: { title: msg.inspector.componentActions },
                    size: t.size.controlSm,
                    ...options.menus.button(() => menu),
                  }),
                ]
              : []),
          ],
        },
        ...(open ? body() : []),
      ],
    };
  }

  /** The Entity's icon and name, or how many are selected, and its visibility. */
  function header(ctx: BuildContext, sel: Selection): UiNode {
    const { t, msg } = ctx;
    const ids = sel.ids;
    const single = ids.length === 1 ? ids[0] : undefined;
    const first = data.get(sel.active ?? ids[0] ?? "") ?? {};
    const hidden = merged(
      ids.map(
        (id) => (data.get(id)?.[VISIBILITY] as Optional<{ mode: string }>)?.mode === "hidden",
      ),
    );
    const visibility = schemas?.components[VISIBILITY] !== undefined;
    const body = textStyle(t.type.body);
    const commit = (text: string) => {
      nameDraft = undefined;
      if (single === undefined || text === single) return;
      void rename(single, text);
    };
    return {
      key: "inspector-head",
      style: {
        flexShrink: 0,
        flexDirection: "row",
        alignItems: "center",
        gap: 8,
        padding: [4, 8, 8, 12],
      },
      children: [
        {
          ...icon(entityIcon(Object.keys(first)), t.size.icon),
          key: "icon",
          style: { flexShrink: 0, color: t.color.text.secondary },
        },
        single !== undefined
          ? {
              key: "name",
              role: "textbox",
              name: msg.inspector.name,
              textInput: {
                value: single,
                style: body,
                selectionColor: t.color.selection.focused,
                onChange: (text) => {
                  nameDraft = text;
                },
                onSubmit: commit,
              },
              onBlur() {
                if (nameDraft !== undefined) commit(nameDraft);
              },
              style: {
                flexGrow: 1,
                minWidth: 0,
                height: t.size.control,
                padding: [0, 8],
                radius: t.radius.sm,
                background: t.color.surface.input,
                border: { width: t.stroke.hairline, color: t.color.border.default },
                color: t.color.text.primary,
              },
              variants: {
                hover: { border: { width: t.stroke.hairline, color: t.color.border.strong } },
                focusVisible: {
                  outline: { width: t.stroke.focus, offset: 1, color: t.color.focus.ring },
                },
              },
            }
          : {
              key: "count",
              style: { flexGrow: 1, minWidth: 0, color: t.color.text.secondary, padding: [0, 8] },
              text: {
                content: msg.inspector.selected({ count: ids.length }),
                style: body,
              },
            },
        ...(visibility
          ? [
              {
                ...iconButton(t, {
                  key: "visibility",
                  icon: hidden === true ? "hidden" : "visible",
                  tooltip: { title: msg.inspector.visibility },
                  ...(hidden === true && { color: t.color.text.tertiary }),
                  onClick() {
                    const app = options.world();
                    const mode = hidden === true ? "inherited" : "hidden";
                    const label = (m: Messages) =>
                      m.inspector.change({ field: m.inspector.visibility });
                    // An insert, as an Entity that was never hidden has no Visibility yet.
                    const ops: WorldOp[] = ids.map((entity) => ({
                      op: "insert",
                      entity,
                      components: { [VISIBILITY]: { mode } },
                    }));
                    void app.undo.group(label, async (group) => {
                      writes++;
                      await send(app, ops, label, group);
                      stale = true;
                    });
                  },
                }),
                states: { checked: hidden === MIXED ? ("mixed" as const) : hidden !== true },
              },
            ]
          : []),
      ],
    };
  }

  /** `app`'s Entities have other ids, which `follow` gives a Selection of them. */
  function renamed(app: AppSession, follow: (s: Selection) => Selection): void {
    if (app !== options.world()) {
      if (app === main) mainLock = mainLock && followedLock(mainLock, follow);
      return;
    }
    const { ids } = target();
    // What shows goes on showing until it is read under the new ids.
    follow(target()).ids.forEach((id, i) => {
      const was = data.get(ids[i] as string);
      if (was) data.set(id, was);
    });
    locked = locked && followedLock(locked, follow);
  }

  /** Gives the Entity `from` the Scene Id `to`, and keeps it selected. */
  async function rename(from: string, to: string) {
    const outcome = await registry?.run(
      "entity.rename",
      { entity: from, name: to },
      "button",
      false,
    );
    if (!outcome?.ok) return;
    writes++;
    const was = data.get(from);
    if (was) data.set(to, was);
    renamed(options.world(), (s) => withRenamed(s, (id) => (id === from ? to : id)));
    stale = true;
    rebuild();
  }

  function sceneHeader(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const scene = options.sceneName?.(msg);
    const style = textStyle(t.type.bodyStrong);
    return {
      key: "inspector-head",
      style: { flexShrink: 0, flexDirection: "column", gap: 2, padding: [4, 12, 8, 12] },
      children: [
        {
          key: "title",
          style: {
            flexDirection: "row",
            alignItems: "center",
            gap: 8,
            color: t.color.text.primary,
          },
          children: [
            {
              ...icon("scene", t.size.icon),
              key: "icon",
              style: { flexShrink: 0, color: t.color.text.secondary },
            },
            {
              key: "name",
              style: { minWidth: 0 },
              text:
                scene === undefined
                  ? { content: msg.inspector.scene, style }
                  : verbatim({ content: scene, style }),
            },
          ],
        },
        {
          key: "hint",
          style: { color: t.color.text.tertiary },
          text: {
            content: msg.inspector.noSelection,
            style: textStyle(t.type.caption),
          },
        },
      ],
    };
  }

  /** A line of caption text, such as why there is nothing to show. */
  function caption(ctx: BuildContext, key: string, content: string, data = false): UiNode {
    const { t } = ctx;
    const style = textStyle(t.type.caption);
    return {
      key,
      style: { color: t.color.text.tertiary, minWidth: 0 },
      text: data ? verbatim({ content, style }) : { content, style },
    };
  }

  const padded = (node: UiNode): UiNode => ({
    key: `${node.key}-row`,
    style: { padding: [0, 12] },
    children: [node],
  });

  /** The accessible name of the Asset at `path` and the Tooltip that tells its type, path and Asset Id. */
  function assetName({ msg }: BuildContext, path: string) {
    const { assets } = options;
    const name = assets.nameOf(path);
    const type = assets.lookOf(assets.kindOf(path)).label(msg);
    return {
      name: msg.assets.typed({ name, type }),
      tooltip: {
        title: name,
        description: type,
        data: [path, assets.idOf(path)].filter((line) => line !== undefined),
      },
    };
  }

  /** The Asset's name and type, its folder with whether the file holds what shows, and its Asset Id. */
  function assetHeader(ctx: BuildContext, path: string): UiNode {
    const { t, msg } = ctx;
    const { assets } = options;
    const kind = assets.kindOf(path);
    const look = assets.lookOf(kind);
    const name = assets.nameOf(path);
    const id = assets.idOf(path);
    const { state } = materials.at(path);
    const saved =
      state === "previewing"
        ? msg.inspector.previewing
        : state === "failed"
          ? msg.inspector.notSaved
          : msg.inspector.saved;
    return {
      key: "inspector-head",
      style: { flexShrink: 0, flexDirection: "column", gap: 2, padding: [4, 12, 8, 12] },
      children: [
        {
          key: "title",
          ...assetName(ctx, path),
          style: { flexDirection: "row", alignItems: "center", gap: 8 },
          children: [
            {
              key: "stripe",
              style: {
                width: 3,
                height: t.size.icon,
                flexShrink: 0,
                radius: t.radius.xs,
                background: t.color.assetType[look.hue],
              },
            },
            {
              ...icon(look.icon, t.size.icon),
              key: "icon",
              style: { flexShrink: 0, color: t.color.text.secondary },
            },
            {
              key: "name",
              style: { minWidth: 0, color: t.color.text.primary },
              text: verbatim({
                content: name,
                style: textStyle(t.type.bodyStrong),
                overflow: "ellipsis-middle",
                maxLines: 1,
              }),
            },
          ],
        },
        {
          key: "type",
          style: { flexDirection: "row", gap: 6 },
          children: [
            caption(ctx, "type", assets.whereOf(msg, kind, path)),
            ...(isMaterialFile(path) ? [caption(ctx, "saved", saved)] : []),
          ],
        },
        ...(id === undefined
          ? []
          : [
              {
                key: "id",
                style: { flexDirection: "row", alignItems: "center", gap: 6 },
                children: [
                  caption(ctx, "label", msg.inspector.id),
                  {
                    ...caption(ctx, "id", id, true),
                    style: { color: t.color.text.secondary, minWidth: 0 },
                  },
                  iconButton(t, {
                    key: "copy-id",
                    icon: "copy",
                    tooltip: ctx.commandTooltip("assets.copy-id"),
                    color: t.color.text.tertiary,
                    size: t.size.controlSm,
                    glyph: t.size.iconXs,
                    onClick: () =>
                      void registry?.run(
                        "assets.copy-id",
                        { ref: assets.refOf(kind, path) },
                        "button",
                        false,
                      ),
                  }),
                ],
              } satisfies UiNode,
            ]),
      ],
    };
  }

  /** The Material drawn on a sphere in the edited App's Thumbnail studio, once it has been. */
  function preview(ctx: BuildContext, path: string): UiNode {
    const { t, msg } = ctx;
    const drawn = materials.thumbnail(path);
    return {
      key: "material-preview",
      style: {
        flexShrink: 0,
        height: PREVIEW_SIZE + 16,
        margin: [4, 8, 4, 8],
        radius: t.radius.md,
        background: t.color.surface.app,
        alignItems: "center",
        justifyContent: "center",
      },
      children: drawn
        ? [
            {
              key: "image",
              role: "image",
              name: msg.inspector.preview,
              image: { source: { pixels: drawn.pixels, cacheKey: `material/${drawn.key}` } },
              style: { width: PREVIEW_SIZE, height: PREVIEW_SIZE },
            },
          ]
        : [],
    };
  }

  /** The Material's preview, Shading Model and fields by that model's Material JSON Schema. */
  function materialBody(ctx: BuildContext, path: string): UiNode[] {
    const { msg } = ctx;
    const document = materials.at(path);
    const { doc, error } = document;
    if (!doc) {
      return error === undefined ? [] : [padded(caption(ctx, "material-error", error, true))];
    }
    const models = materials.models();
    const name = (id: unknown) => String(id).split("@")[0];
    // shortcut: a file at an older version of its Shading Model shows the current schema's params
    // and keeps its version, which the App migrates on load; right while no migration renames a param.
    const model = models.find((m) => name(m.id) === name(doc.shadingModel));
    const current = model?.id ?? String(doc.shadingModel);
    const properties = (model?.schema.properties ?? {}) as Readonly<Record<string, JsonObject>>;
    const owner: Owner = { kind: "material", id: path };
    const label = (m: Messages) => m.inspector.change({ field: m.inspector.shadingModel });
    const sections = schemaFields({
      properties: {
        renderState: properties.renderState ?? {},
        switches: properties.switches ?? {},
      },
    }).filter((f) => f.shape.kind === "group" && f.shape.fields.length > 0);
    return [
      preview(ctx, path),
      fields.dropdown(ctx, {
        key: `${path}/shadingModel`,
        label: msg.inspector.shadingModel,
        value: current,
        options: models.map((m) => ({ value: m.id, label: name(m.id) ?? m.id })),
        onEdit(e) {
          const picked = models.find((m) => m.id === e.apply(current));
          const { file } = document;
          if (e.phase === "cancel" || !picked || picked.id === current || !file) return;
          void main.undo.group(label, (group) =>
            document.commit(withShadingModel(file, picked), group),
          );
        },
      }),
      ...schemaFields(properties.params ?? {}).map((f) =>
        fieldNode(ctx, f, owner, ["params", f.key]),
      ),
      ...sections.map((f) => fieldNode(ctx, f, owner, [f.key])),
    ];
  }

  /** The Asset the Inspector shows: a Material's preview and fields, or that it has none. */
  const assetView = (ctx: BuildContext, path: string): UiNode => ({
    key: `asset-${path}`,
    style: { flexDirection: "column", padding: [0, 0, 8, 0] },
    children: isMaterialFile(path)
      ? materialBody(ctx, path)
      : [padded(caption(ctx, "nothing", ctx.msg.inspector.nothingToEdit))],
  });

  /** The Add Component button last pressed, which its Quick Pick opens below. */
  let addFrom: Optional<string>;
  function addButton(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const b = t.component.button;
    return {
      key: "add-component",
      style: { flexDirection: "column", padding: 12 },
      children: [
        {
          key: "button",
          role: "button",
          name: msg.common.addComponent,
          tooltip: ctx.commandTooltip("inspector.add-component"),
          style: {
            height: t.size.control,
            padding: [0, 12],
            radius: t.radius.sm,
            background: b.fill,
            flexDirection: "row",
            alignItems: "center",
            justifyContent: "center",
            gap: 6,
            color: t.color.text.primary,
          },
          variants: { hover: { background: b.hover }, press: { background: b.press } },
          onClick(e) {
            addFrom = e.nodeId;
            void registry?.run("inspector.add-component", undefined, "button", true);
          },
          children: [
            {
              ...icon("add", t.size.icon),
              key: "icon",
              style: { color: t.color.text.secondary },
            },
            {
              key: "label",
              text: {
                content: msg.common.addComponent,
                style: textStyle(t.type.bodyStrong),
              },
            },
          ],
        },
      ],
    };
  }

  /** The targets that have, or lack, Component `id`. */
  const having = (id: string, has = true) =>
    target().ids.filter((e) => (data.get(e)?.[id] !== undefined) === has);
  const componentArgs = schema.object({ component: schema.string() });
  const needsTarget = () =>
    target().ids.length === 0 ? (m: Messages) => m.commands.requiresSelection : undefined;
  /** Writes `ops` as part of a command's run, then reads the targets again. */
  const applied = async (ctx: CommandContext, ops: readonly WorldOp[]): Promise<undefined> => {
    writes++;
    if (ops.length > 0) await ctx.call(ctx.world, "world.apply", { ops });
    stale = true;
    rebuild();
    return undefined;
  };

  // ---- The field commands: on the field `field` names, else the focused one ----

  const fieldArgs = schema.object({ field: schema.optional(schema.string()) });
  /** The field shown under the key `field`, else the one with the focus, if any. */
  function fieldOf(field: Optional<string>) {
    const focused = options.surface()?.state.focusedId ?? "";
    const key =
      field ??
      [...shownFields.keys()]
        .filter((k) => focused.includes(`/${k}/`))
        .sort((a, b) => b.length - a.length)[0];
    const found = key === undefined ? undefined : shownFields.get(key);
    if (!found && field !== undefined) throw new Error(`The Inspector shows no field "${field}".`);
    return found;
  }
  /** The field's value as shown, the same on every target. */
  function shownValue({ bound, shape }: NonNullable<ReturnType<typeof fieldOf>>): unknown {
    const { show } = viewOf(shape);
    const value = merged(idsOf(bound.owner).map((id) => show(valueAt(bound, id))));
    if (value === MIXED || (Array.isArray(value) && value.includes(MIXED))) {
      throw new Error(`${bound.label} differs across the selected Entities.`);
    }
    return value;
  }
  /** A value as text: numbers to 7 significant digits, vectors and colors as `1, 2, 3`. */
  const valueText = (value: unknown): string => {
    const one = (v: unknown) => (typeof v === "number" ? String(Number(v.toPrecision(7))) : v);
    if (Array.isArray(value)) return value.map(one).join(", ");
    if (value === null) return "";
    return typeof value === "object" ? JSON.stringify(value) : String(one(value));
  };
  /** The value `text` stands for in a field of `shape`; throws when it stands for none. */
  async function parsed(shape: FieldShape, label: string, text: string): Promise<unknown> {
    const t = text.trim();
    const fail = (why: string): never => {
      throw new Error(`"${t}" can't go in ${label}: ${why}.`);
    };
    const numbers = (n: number) => {
      const list = t.split(",").map((s) => Number(s.trim()));
      if (list.length !== n || list.some((v) => !Number.isFinite(v))) {
        fail(`it takes ${n} numbers separated by commas`);
      }
      return list;
    };
    switch (shape.kind) {
      case "number":
        return numbers(1)[0];
      case "vector":
        return numbers(shape.size);
      case "rotation":
        return numbers(3);
      case "color":
        return t.split(",").length === 3 ? [...numbers(3), 1] : numbers(4);
      case "bool":
        return t === "true" ? true : t === "false" ? false : fail("it takes true or false");
      case "enum":
        return shape.options.includes(t) ? t : fail(`it takes one of ${shape.options.join(", ")}`);
      case "string":
        return text;
      case "asset":
        if (t === "") return null;
        return (
          (await options.assets.refFrom(shape.assetKind, t)) ??
          fail(`it takes the Asset Id or path of a ${shape.assetKind} Asset, or a reference to one`)
        );
      default:
        return fail("the field is not editable");
    }
  }

  return {
    build(ctx: BuildContext): UiNode {
      keyBurst = ctx.t.motion.delay.keyBurst;
      shownFields = new Map();
      const asset = inspectedAsset();
      const sel = target();
      const none = sel.ids.length === 0;
      const cards: UiNode[] = [];
      if (asset !== undefined) cards.push(assetView(ctx, asset));
      else if (none) {
        for (const [id, value] of Object.entries(resources)) {
          const s = schemas?.resources[id];
          const meta = s?.["x-icicle"] as Optional<JsonObject>;
          if (!s || meta?.object === true || meta?.state !== true || value === null) continue;
          if (meta.plugin === APP_PLUGIN) continue;
          const list = schemaFields(s);
          if (list.length === 0) continue;
          const owner: Owner = { kind: "resource", id };
          cards.push(
            card(
              ctx,
              id,
              componentTitle(id),
              "resource",
              () => list.map((f) => fieldNode(ctx, f, owner, [f.key])),
              undefined,
            ),
          );
        }
      } else {
        for (const id of shownComponents()) {
          const s = schemas?.components[id] as JsonObject;
          const owner: Owner = { kind: "component", id, entities: sel.ids };
          cards.push(
            card(
              ctx,
              id,
              componentTitle(id),
              componentIcon(id),
              () => schemaFields(s).map((f) => fieldNode(ctx, f, owner, [f.key])),
              cardMenu(id),
            ),
          );
        }
        const material = shownMaterial();
        if (material !== undefined) {
          const name = options.assets.nameOf(material);
          const body = () => materialBody(ctx, material);
          cards.push(
            card(
              ctx,
              `material:${material}`,
              name,
              options.assets.lookOf("icicle.material").icon,
              body,
              undefined,
              assetName(ctx, material),
            ),
          );
        }
      }
      return {
        key: "inspector",
        style: { flexGrow: 1, minHeight: 0, flexDirection: "column" },
        children: [
          asset !== undefined
            ? assetHeader(ctx, asset)
            : none
              ? sceneHeader(ctx)
              : header(ctx, sel),
          {
            key: "inspector-body",
            style: {
              flexGrow: 1,
              flexBasis: 0,
              minHeight: 0,
              overflow: "scroll",
              scrollAxis: "y",
              flexDirection: "column",
            },
            children: [...cards, ...(none ? [] : [addButton(ctx)])],
          },
        ],
      };
    },

    /** The lock on the tab strip: while on, the Inspector stays on the Entities it shows. */
    actions(ctx: BuildContext): readonly UiNode[] {
      return [
        iconButton(ctx.t, {
          key: "inspector-lock",
          icon: "lock",
          tooltip: ctx.commandTooltip("inspector.toggle-lock"),
          on: locked !== undefined,
          onClick: () => void registry?.run("inspector.toggle-lock", undefined, "button", false),
        }),
      ];
    },

    /** Reads the targets again when they changed or the shown App did. */
    frame(): void {
      const world = options.world();
      if (world !== inspected) {
        const was = locked;
        locked = (world === main ? mainLock : undefined) ?? lockElsewhere(locked);
        mainLock = world === main ? undefined : was;
        inspected = world;
      }
      void read();
      materials.frame(shownMaterial());
    },

    /** The shown App changed: the next frame reads the targets again. */
    stale(): void {
      stale = true;
    },

    /** `app` is another App now. */
    replaced(app: AppSession): void {
      if (app === options.world()) locked = lockElsewhere(locked);
      else if (app === main) mainLock = lockElsewhere(mainLock);
    },

    renamed: (app: AppSession, follow: (s: Selection) => Selection): void => renamed(app, follow),

    /** Another Project's Entities are not those it was locked on, though one has the same Scene Id. */
    opened(): void {
      locked = mainLock = undefined;
      nameDraft = undefined;
      stale = true;
    },

    /** Takes the card collapse and scale lock from the settings' `[inspector]` table. */
    configure(settings: JsonObject): void {
      const table = settings.inspector as Optional<JsonObject>;
      collapsed.clear();
      for (const id of Array.isArray(table?.collapsed) ? table.collapsed : []) {
        if (typeof id === "string") collapsed.add(id);
      }
      scaleLock = table?.scaleLock === true;
      rebuild();
    },

    /** Whether the Inspector is currently locked onto a target. */
    isLocked(): boolean {
      return locked !== undefined;
    },

    register(commands: CommandRegistry): void {
      registry = commands;
      commands.register({
        id: "inspector.add-component",
        title: (m) => m.commands.inspectorAddComponent,
        icon: "add",
        params: componentArgs,
        enabled: needsTarget,
        ask(ctx) {
          const present = new Set(common());
          const addable = Object.entries(schemas?.components ?? {}).filter(([id, s]) => {
            const meta = s["x-icicle"] as Optional<JsonObject>;
            return (
              !present.has(id) && !HIDDEN.has(id) && meta?.derived !== true && meta?.object !== true
            );
          });
          return ctx.quickPick({
            placeholder: (m) => m.inspector.searchComponents,
            ...(ctx.source === "button" && addFrom !== undefined && { anchor: addFrom }),
            items: addable.map(([id]) => ({
              id,
              label: componentTitle(id),
              icon: componentIcon(id),
              value: { component: id },
            })),
          });
        },
        run: (ctx, { component }: { component: string }) =>
          applied(
            ctx,
            having(component, false).map((entity) => ({
              op: "insert",
              entity,
              components: { [component]: {} },
            })),
          ),
      });
      commands.register({
        id: "inspector.remove-component",
        title: (m) => m.commands.inspectorRemoveComponent,
        icon: "remove",
        palette: false,
        params: componentArgs,
        run: (ctx, { component }: { component: string }) =>
          applied(
            ctx,
            having(component).map((entity) => ({ op: "remove", entity, components: [component] })),
          ),
      });
      commands.register({
        id: "inspector.reset-component",
        title: (m) => m.commands.inspectorResetComponent,
        icon: "reset",
        palette: false,
        params: componentArgs,
        run: (ctx, { component }: { component: string }) =>
          applied(
            ctx,
            having(component).map((entity) => ({
              op: "insert",
              entity,
              components: { [component]: {} },
            })),
          ),
      });
      commands.register({
        id: "inspector.copy-component",
        title: (m) => m.commands.inspectorCopyComponent,
        icon: "copy",
        palette: false,
        params: componentArgs,
        async run(ctx, { component }: { component: string }) {
          const { ids, active } = target();
          const entity = active ?? ids[0];
          if (entity === undefined) throw new Error("Nothing is selected to copy a Component of.");
          const { text } = await ctx.call(ctx.world, "scene.copy_components", {
            entity,
            components: [component],
          });
          copied = { component, text };
          options.surface()?.copy(text);
          ctx.status((m) => m.inspector.copied({ name: componentTitle(component) }));
          return { text };
        },
      });
      commands.register({
        id: "inspector.paste-component-values",
        title: (m) => m.commands.inspectorPasteComponentValues,
        icon: "paste",
        palette: false,
        params: schema.object({
          component: schema.string(),
          text: schema.optional(schema.string()),
        }),
        async run(ctx, { component, text }: { component: string; text?: Optional<string> }) {
          const snippet = text ?? (copied?.component === component ? copied.text : undefined);
          if (snippet === undefined) throw new Error(`No values of ${component} were copied.`);
          writes++;
          await ctx.call(ctx.world, "scene.paste_components", {
            entities: having(component),
            text: snippet,
            components: [component],
          });
          stale = true;
          rebuild();
        },
      });
      commands.register({
        id: "inspector.toggle-lock",
        title: (m) => m.commands.inspectorToggleLock,
        icon: "lock",
        params: schema.object({ locked: schema.optional(schema.boolean()) }),
        checked: () => locked !== undefined,
        run(_ctx, args: { locked?: Optional<boolean> } = {}) {
          const want = args.locked ?? locked === undefined;
          if (!want) {
            locked = undefined;
          } else if (locked === undefined) {
            const asset = options.asset();
            locked = asset !== undefined ? { asset } : options.selection();
          }
          mainLock = undefined;
          stale = true;
          rebuild();
        },
      });
      /** Puts `text` on the clipboard with a receipt, and answers it. */
      const copy = (ctx: CommandContext, label: string, text: string) => {
        options.surface()?.copy(text);
        ctx.status((m) => m.inspector.copied({ name: label }));
        return { text };
      };
      commands.register({
        id: "inspector.reset-value",
        title: (m) => m.commands.inspectorResetValue,
        icon: "reset",
        palette: false,
        params: fieldArgs,
        async run(ctx, { field }: { field?: Optional<string> }) {
          const f = fieldOf(field);
          if (!f) return undefined;
          const value = viewOf(f.shape).show(f.bound.default);
          await edit(f.bound, f.shape, { phase: "set", apply: () => value }, ctx.group);
          return undefined;
        },
      });
      commands.register({
        id: "inspector.copy-value",
        title: (m) => m.commands.inspectorCopyValue,
        icon: "copy",
        params: fieldArgs,
        run(ctx, { field }: { field?: Optional<string> }) {
          const f = fieldOf(field);
          return f && copy(ctx, f.bound.label, valueText(shownValue(f)));
        },
      });
      commands.register({
        id: "inspector.paste-value",
        title: (m) => m.commands.inspectorPasteValue,
        icon: "paste",
        params: schema.object({
          field: schema.optional(schema.string()),
          text: schema.optional(schema.string()),
        }),
        async run(ctx, { field, text }: { field?: Optional<string>; text?: Optional<string> }) {
          const f = fieldOf(field);
          if (!f) return undefined;
          const pasted = text ?? (await options.surface()?.paste()) ?? "";
          const value = await parsed(f.shape, f.bound.label, pasted);
          await edit(f.bound, f.shape, { phase: "set", apply: () => value }, ctx.group);
          return undefined;
        },
      });
      commands.register({
        id: "inspector.copy-field-path",
        title: (m) => m.commands.inspectorCopyFieldPath,
        icon: "copy",
        palette: false,
        params: fieldArgs,
        run(ctx, { field }: { field?: Optional<string> }) {
          const f = fieldOf(field);
          return f && copy(ctx, f.bound.label, [f.bound.owner.id, ...f.bound.path].join("."));
        },
      });
    },
  };
}
