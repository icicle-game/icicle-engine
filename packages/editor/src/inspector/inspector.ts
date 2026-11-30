import {
  type JsonObject,
  type JsonValue,
  type Nullable,
  type Optional,
  schema,
  type WorldOp,
} from "@icicle-engine/core";
import {
  type IconName,
  icon,
  type UiColor,
  type UiInteractionController,
  type UiNode,
  type UiTree,
} from "@icicle-engine/ui";
import { assetRefs } from "../assets/refs.ts";
import { createThumbnails, thumbnailRef } from "../assets/thumbnails.ts";
import type { BuildContext } from "../build-context.ts";
import type { CommandContext, CommandRegistry } from "../commands/registry.ts";
import { type FieldEdit, type Fields, MIXED, type Mixed } from "../fields/fields.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import {
  entityRef,
  NO_SELECTION,
  type Selection,
  selectionOf,
  withRefs,
} from "../selection/selection.ts";
import { createMaterialFiles, materialFile, PREVIEW_SIZE, withShadingModel } from "./material.ts";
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
const ICONS: Readonly<Record<string, IconName>> = {
  "icicle.Transform": "transform",
  "icicle.MeshRenderer": "mesh",
  "icicle.Camera": "camera",
  "icicle.Sprite": "sprite",
  "icicle.DirectionalLight": "light-directional",
  "icicle.PointLight": "light-point",
  "icicle.SpotLight": "light-spot",
};
/** The order an Entity's icon is picked in: what draws it first. */
const ENTITY_ICONS = ["icicle.MeshRenderer", "icicle.Sprite", "icicle.Camera"];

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
  /** `id` is the Asset Path of a `.imaterial` file. */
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

/** `icicle.mesh:models/cube.glb#mesh/Cube` as `cube.glb › Cube`. */
export function assetText(ref: string): string {
  const path = ref.slice(ref.indexOf(":") + 1);
  const [file = "", name] = path.split("#", 2);
  const base = file.slice(file.lastIndexOf("/") + 1);
  return name === undefined ? base : `${base} › ${name.slice(name.lastIndexOf("/") + 1)}`;
}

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
  /** Calls a method of the shown App, for reads: the edited App, or the Play App while playing. */
  readonly call: (method: string, params: Record<string, unknown>) => Promise<unknown>;
  /** Calls a method of the edited App, whose Asset files a Material edit writes, even while playing. */
  readonly files: (method: string, params: Record<string, unknown>) => Promise<unknown>;
  readonly selection: () => Selection;
  /** The Asset Path of the Active Asset while the Asset Selection changed after the Selection. */
  readonly asset: () => Optional<string>;
  readonly fields: Fields;
  readonly menus: Menus;
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
  readonly rebuild: () => void;
  /** Milliseconds of the UI frame clock. */
  readonly now: () => number;
  /** Where card collapse and the scale lock are kept; none keeps them in memory. */
  readonly preferences?: Optional<UserPreferenceStore>;
  /** The open Scene's name, which titles the Scene's settings; none without a Project. */
  readonly sceneName?: Optional<(msg: Messages) => Optional<string>>;
}

/**
 * The Inspector Panel: the Components of the Selection, or of the Entities it is locked on, as
 * cards of fields driven by `registry.schema`; with nothing selected, the Scene's Resources; or the
 * Asset the Assets Panel selected last, a Material as its preview and params by its Shading
 * Model's schema. Every read and write is a protocol call to the shown App, each edit gesture one
 * Undo Group (Play's own while playing).
 */
export function createInspector(options: InspectorOptions) {
  const { call, fields, rebuild } = options;
  let registry: Optional<CommandRegistry>;
  let schemas: Optional<Schemas>;
  let locked: Optional<Selection | { readonly asset: string }>;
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
  /** The values each target had when a field's drag began, by field key. */
  const starts = new Map<string, Map<string, unknown>>();
  let burst = { key: "", at: Number.NEGATIVE_INFINITY, id: 0 };
  let keyBurst = 500;
  let copied: Optional<{ readonly component: string; readonly text: string }>;
  let nameDraft: Optional<string>;
  /** The latest ops of a drag not yet sent, and the sends under way. */
  let pending: Optional<readonly WorldOp[]>;
  let pumping: Optional<Promise<void>>;

  const context = (): Optional<CommandContext> => registry?.context("button", true);
  const materials = createMaterialFiles({
    call: options.files,
    context,
    rebuild,
    now: options.now,
  });
  const thumbnails = createThumbnails(options.files, rebuild);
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
    if (asset !== undefined) return materialFile(`icicle.material:${asset}`);
    const { ids } = target();
    const renderer = ids.length === 1 ? data.get(ids[0] as string)?.[MESH_RENDERER] : undefined;
    return materialFile((renderer as Optional<JsonObject>)?.material);
  };
  const valuesOf = (owner: Owner, id: string): unknown =>
    owner.kind === "resource"
      ? resources[owner.id]
      : owner.kind === "material"
        ? materials.doc(owner.id)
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
    const sel = target();
    const key = JSON.stringify(sel.ids);
    if (reading || (!stale && key === shown)) return;
    reading = true;
    stale = false;
    const since = writes;
    try {
      schemas ??= (await call("registry.schema", {})) as Schemas;
      if (sel.ids.length === 0) {
        const read = (await call("world.get_resources", {})) as { resources: Values };
        if (since === writes) resources = read.resources;
      } else {
        const read = await Promise.all(
          sel.ids.map((id) =>
            call("world.get_components", { entity: entityRef(id) }).then(
              (r) => [id, (r as { components: Values }).components] as const,
              () => undefined,
            ),
          ),
        );
        if (since === writes) data = new Map(read.filter((r) => r !== undefined));
      }
      if (since === writes) shown = key;
      else stale = true;
    } catch {
      stale = true;
    } finally {
      reading = false;
      rebuild();
    }
  }

  /** Writes `ops` to the shown App inside the open Undo Group, telling of a failure with a Toast. */
  const send = async (ops: readonly WorldOp[], label: (m: Messages) => string) => {
    const ctx = context();
    if (!ctx || ops.length === 0) return;
    try {
      await ctx.call(ctx.world, "world.apply", { ops: withRefs(ops) });
    } catch (e) {
      stale = true;
      ctx.toast({
        kind: "error",
        text: (m) => m.commands.failed({ title: label(m) }),
        detail: e instanceof Error ? e.message : String(e),
      });
    }
  };
  /** Sends a drag's latest ops, one batch at a time. */
  const push = (ops: readonly WorldOp[], label: (m: Messages) => string) => {
    pending = ops;
    pumping ??= (async () => {
      while (pending) {
        const next = pending;
        pending = undefined;
        await send(next, label);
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

  /** The join key of a key step on field `key`: steps within `keyBurst` of each other share one. */
  const burstOf = (key: string) => {
    const at = options.now();
    if (burst.key !== key || at - burst.at >= keyBurst) {
      burst = { key, at, id: burst.id + 1 };
    } else burst.at = at;
    return `${key}#${burst.id}`;
  };

  /**
   * What a Material field's edits do: a drag previews in the running App and writes the file when
   * it ends, any other edit writes at once; each gesture one Undo Group.
   */
  function materialEditOf<T>(f: Bound & { owner: { id: string } }, shape: FieldShape) {
    const { show, wire } = viewOf(shape);
    const label = (m: Messages) => m.inspector.change({ field: f.label });
    const file = f.owner.id;
    const now = () => show(valueAt(f, file)) as T;
    const next = (from: T, e: FieldEdit<T>) =>
      setIn(materials.doc(file), f.path, wire(e.apply(from))) as JsonObject;
    return (e: FieldEdit<T>): Optional<Promise<void>> => {
      const undo = context()?.undo;
      if (!undo || !materials.doc(file)) return;
      if (e.phase === "set" || e.phase === "step") {
        const join = e.phase === "step" ? burstOf(f.key) : undefined;
        return undo.group(label, () => materials.write(file, next(now(), e), label), join);
      } else if (e.phase === "cancel") {
        if (!starts.delete(f.key)) return;
        void materials.revert(file).then(() => undo.cancel());
      } else {
        let began = starts.get(f.key);
        if (!began) {
          began = new Map([[file, now()]]);
          starts.set(f.key, began);
          undo.begin(label);
        }
        const doc = next(began.get(file) as T, e);
        if (e.phase === "drag") materials.preview(file, doc);
        else {
          starts.delete(f.key);
          void materials.write(file, doc, label).then(() => undo.end());
        }
      }
    };
  }

  /** What a field's edits do: each gesture one Undo Group, key steps in a burst joining one. */
  function editOf<T>(bound: Bound, shape: FieldShape) {
    const { owner } = bound;
    if (owner.kind === "material") return materialEditOf<T>({ ...bound, owner }, shape);
    const f = { ...bound, owner };
    const { show, wire } = viewOf(shape);
    const label = (m: Messages) => m.inspector.change({ field: f.label });
    const now = (id: string) => show(getIn(valuesOf(f.owner, id), f.path)) as T;
    return (e: FieldEdit<T>): Optional<Promise<void>> => {
      const undo = context()?.undo;
      if (!undo) return;
      const to = (from: (id: string) => T) => (id: string) => wire(e.apply(from(id)));
      let done: Optional<Promise<void>>;
      if (e.phase === "set") {
        done = undo.group(label, () => send(opsOf(f, to(now)), label));
      } else if (e.phase === "step") {
        const join = burstOf(f.key);
        void undo.group(label, () => send(opsOf(f, to(now)), label), join);
      } else if (e.phase === "cancel") {
        const began = starts.get(f.key);
        starts.delete(f.key);
        if (!began) return;
        pending = undefined;
        void (async () => {
          await pumping;
          await undo.cancel().catch(() => {});
          stale = true;
          rebuild();
        })();
      } else {
        let began = starts.get(f.key);
        if (!began) {
          began = new Map(idsOf(f.owner).map((id) => [id, now(id)]));
          starts.set(f.key, began);
          undo.begin(label);
        }
        const from = began;
        push(
          opsOf(
            f,
            to((id) => from.get(id) as T),
          ),
          label,
        );
        if (e.phase === "end") {
          starts.delete(f.key);
          void (async () => {
            await pumping;
            undo.end();
          })();
        }
      }
      rebuild();
      return done;
    };
  }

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
    return {
      ...node,
      onRightClick: (e) =>
        options.menus.open({
          entries: [
            { command: "inspector.reset-value", args },
            { command: "inspector.copy-value", args },
            { command: "inspector.paste-value", args },
            { command: "inspector.copy-field-path", args },
          ],
          anchor: [e.x, e.y],
          placement: "bottom-start",
          offset: 4,
          keyboard: e.keyboard === true,
          source: "context-menu",
        }),
    };
  }

  /** The control of one field: its value merged across the targets, edited through `editOf`. */
  function fieldControl(ctx: BuildContext, f: SchemaField, owner: Owner, path: string[]): UiNode {
    const key = `${owner.id}/${path.join("/")}`;
    const bound: Bound = { key, label: f.label, owner, path, default: f.default };
    const shape = f.shape;
    const { show } = viewOf(shape);
    const value = merged(idsOf(owner).map((id) => show(valueAt(bound, id))));
    const base = { key, label: f.label };
    const on = <T>() => editOf<T>(bound, shape);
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
        const drawn = ref && thumbnailRef(shape.assetKind, ref.slice(ref.indexOf(":") + 1));
        return fields.asset(ctx, {
          ...base,
          onEdit: on<Nullable<string>>(),
          // An unset field reads as no value at all; it is at its default, None.
          value: value === MIXED ? MIXED : ref || null,
          default: null,
          text: ref ? assetText(ref) : ctx.msg.inspector.none,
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
                style: {
                  family: "ui",
                  size: t.type.body.fontSize,
                  lineHeight: t.type.body.lineHeight,
                },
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
    const refs = await assetRefs(call, kind).catch(() => []);
    const picked = await ctx.quickPick<Nullable<string>>({
      placeholder: (m) => m.inspector.searchAssets,
      anchor: from,
      ...(typeof current === "string" && { activeId: current }),
      items: [
        { id: "", label: (m) => m.inspector.none, value: null },
        ...refs.map((ref) => ({ id: ref, label: ref.slice(ref.indexOf(":") + 1), value: ref })),
      ],
    });
    if (picked === undefined) return;
    editOf<Nullable<string>>(f, { kind: "asset", assetKind: kind })({
      phase: "set",
      apply: () => picked,
    });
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
  ): UiNode {
    const { t, msg } = ctx;
    const open = !collapsed.has(id);
    const toggle = () => {
      if (!collapsed.delete(id)) collapsed.add(id);
      void options.preferences?.writeSetting("inspector", "collapsed", [...collapsed]);
      rebuild();
    };
    const openMenu = (anchor: string | readonly [number, number], keyboard: boolean) =>
      menu &&
      options.menus.open({
        entries: menu,
        anchor,
        placement: "bottom-end",
        offset: 4,
        keyboard,
        source: "context-menu",
      });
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
          ...(menu && { onRightClick: (e) => openMenu([e.x, e.y], e.keyboard === true) }),
          children: [
            {
              key: "toggle",
              role: "button",
              name: title,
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
                    style: {
                      family: "ui",
                      size: t.type.bodyStrong.fontSize,
                      lineHeight: t.type.bodyStrong.lineHeight,
                      weight: 500,
                    },
                  }),
                },
              ],
            },
            ...(menu
              ? [
                  {
                    key: "more",
                    role: "button" as const,
                    name: msg.inspector.componentActions,
                    tooltip: { title: msg.inspector.componentActions },
                    style: {
                      width: 20,
                      height: 20,
                      flexShrink: 0,
                      radius: t.radius.sm,
                      alignItems: "center" as const,
                      justifyContent: "center" as const,
                      color: t.color.text.secondary,
                    },
                    variants: {
                      hover: { background: t.color.state.hover, color: t.color.text.primary },
                    },
                    onClick: (e: { nodeId: string }) => openMenu(e.nodeId, false),
                    children: [{ ...icon("more", t.size.icon), key: "icon" }],
                  },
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
    const glyph = ENTITY_ICONS.find((c) => first[c] !== undefined);
    const hidden = merged(
      ids.map(
        (id) => (data.get(id)?.[VISIBILITY] as Optional<{ mode: string }>)?.mode === "hidden",
      ),
    );
    const visibility = schemas?.components[VISIBILITY] !== undefined;
    const body = { family: "ui", size: t.type.body.fontSize, lineHeight: t.type.body.lineHeight };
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
          ...icon(glyph ? (ICONS[glyph] ?? "entity") : "entity", t.size.icon),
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
                key: "visibility",
                role: "button" as const,
                name: msg.inspector.visibility,
                states: { checked: hidden === MIXED ? ("mixed" as const) : hidden !== true },
                tooltip: { title: msg.inspector.visibility },
                style: {
                  width: t.size.control,
                  height: t.size.control,
                  flexShrink: 0,
                  radius: t.radius.sm,
                  alignItems: "center" as const,
                  justifyContent: "center" as const,
                  color: hidden === true ? t.color.text.tertiary : t.color.text.secondary,
                },
                variants: {
                  hover: { background: t.color.state.hover, color: t.color.text.primary },
                },
                onClick() {
                  const ctx = context();
                  const mode = hidden === true ? "inherited" : "hidden";
                  const label = (m: Messages) =>
                    m.inspector.change({ field: m.inspector.visibility });
                  // An insert, as an Entity that was never hidden has no Visibility yet.
                  const ops: WorldOp[] = ids.map((entity) => ({
                    op: "insert",
                    entity,
                    components: { [VISIBILITY]: { mode } },
                  }));
                  void ctx?.undo.group(label, async () => {
                    writes++;
                    await send(ops, label);
                    stale = true;
                  });
                },
                children: [
                  { ...icon(hidden === true ? "hidden" : "visible", t.size.icon), key: "icon" },
                ],
              },
            ]
          : []),
      ],
    };
  }

  /** Gives the Entity `from` the Scene Id `to`, and keeps it selected and locked on. */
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
    if (locked && !("asset" in locked)) {
      const { ids, active } = locked;
      const swap = (id: string) => (id === from ? to : id);
      locked = selectionOf(ids.map(swap), active === null ? null : swap(active));
    }
    stale = true;
    rebuild();
  }

  function sceneHeader(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const scene = options.sceneName?.(msg);
    const style = {
      family: "ui",
      size: t.type.bodyStrong.fontSize,
      lineHeight: t.type.bodyStrong.lineHeight,
      weight: 500,
    };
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
            style: {
              family: "ui",
              size: t.type.caption.fontSize,
              lineHeight: t.type.caption.lineHeight,
            },
          },
        },
      ],
    };
  }

  /** A line of caption text, such as why there is nothing to show. */
  function caption(ctx: BuildContext, key: string, content: string, data = false): UiNode {
    const { t } = ctx;
    const style = {
      family: "ui",
      size: t.type.caption.fontSize,
      lineHeight: t.type.caption.lineHeight,
    };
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

  /** The Asset's file name, and its Asset Path with whether the file holds what shows. */
  function assetHeader(ctx: BuildContext, path: string): UiNode {
    const { t, msg } = ctx;
    const material = materialFile(`icicle.material:${path}`) !== undefined;
    const state = materials.state(path);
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
          style: { flexDirection: "row", alignItems: "center", gap: 8 },
          children: [
            {
              ...icon(material ? "material" : "file", t.size.icon),
              key: "icon",
              style: { flexShrink: 0, color: t.color.text.secondary },
            },
            {
              key: "name",
              name: path.slice(path.lastIndexOf("/") + 1),
              style: { minWidth: 0, color: t.color.text.primary },
              text: verbatim({
                content: path.slice(path.lastIndexOf("/") + 1),
                style: {
                  family: "ui",
                  size: t.type.bodyStrong.fontSize,
                  lineHeight: t.type.bodyStrong.lineHeight,
                  weight: 500,
                },
              }),
            },
          ],
        },
        {
          key: "path",
          style: { flexDirection: "row", gap: 6 },
          children: [
            caption(ctx, "path", path, true),
            ...(material ? [caption(ctx, "saved", saved)] : []),
          ],
        },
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
    const doc = materials.doc(path);
    if (!doc) {
      const error = materials.error(path);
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
          const undo = context()?.undo;
          if (e.phase === "cancel" || !picked || picked.id === current || !undo) return;
          void undo.group(label, () => materials.write(path, withShadingModel(doc, picked), label));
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
    children: materialFile(`icicle.material:${path}`)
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
                style: {
                  family: "ui",
                  size: t.type.bodyStrong.fontSize,
                  lineHeight: t.type.bodyStrong.lineHeight,
                  weight: 500,
                },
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
    if (ops.length > 0) await ctx.call(ctx.world, "world.apply", { ops: withRefs(ops) });
    stale = true;
    rebuild();
    return undefined;
  };

  // ---- The field commands: on the field `field` names, else the focused one ----

  const fieldArgs = schema.object({ field: schema.optional(schema.string()) });
  /** The field shown under the key `field`, else the one with the focus, if any. */
  function fieldOf(field: Optional<string>) {
    const focused = options.surface()?.controller.state.focusedId ?? "";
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
  function parsed(shape: FieldShape, label: string, text: string): unknown {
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
        return t.startsWith(`${shape.assetKind}:`)
          ? t
          : fail(`it takes a reference to a ${shape.assetKind} Asset`);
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
              ICONS[id] ?? "component",
              () => schemaFields(s).map((f) => fieldNode(ctx, f, owner, [f.key])),
              cardMenu(id),
            ),
          );
        }
        const material = shownMaterial();
        if (material !== undefined) {
          const name = material.slice(material.lastIndexOf("/") + 1);
          const body = () => materialBody(ctx, material);
          cards.push(card(ctx, `material:${material}`, name, "material", body, undefined));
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
      const { t } = ctx;
      const on = locked !== undefined;
      return [
        {
          key: "inspector-lock",
          role: "button",
          name: ctx.msg.commands.inspectorToggleLock,
          states: { checked: on },
          tooltip: ctx.commandTooltip("inspector.toggle-lock"),
          style: {
            width: t.size.control,
            height: t.size.control,
            radius: t.radius.sm,
            alignItems: "center",
            justifyContent: "center",
            color: on ? t.color.accent.base : t.color.text.secondary,
            ...(on && { background: t.color.state.press }),
          },
          variants: {
            hover: {
              background: t.color.state.hover,
              color: on ? t.color.accent.base : t.color.text.primary,
            },
          },
          onClick: () => void registry?.run("inspector.toggle-lock", undefined, "button", false),
          children: [{ ...icon("lock", t.size.icon), key: "icon" }],
        },
      ];
    },

    /** Once a frame: reads the targets again when they changed or the shown App did. */
    frame(): void {
      void read();
      materials.frame(shownMaterial());
    },

    /** The shown App changed: the next frame reads the targets again. */
    stale(): void {
      stale = true;
      materials.stale();
    },

    /** Takes the stored card collapse and scale lock from the settings' `[inspector]` table. */
    load(settings: JsonObject): void {
      const table = settings.inspector as Optional<JsonObject>;
      for (const id of Array.isArray(table?.collapsed) ? table.collapsed : []) {
        if (typeof id === "string") collapsed.add(id);
      }
      scaleLock = table?.scaleLock === true;
    },

    /** Draws the Thumbnails of the files at `paths` again, which changed. */
    filesChanged(paths: readonly string[]): void {
      thumbnails.forget(paths);
      rebuild();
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
              icon: ICONS[id] ?? "component",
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
          const { text } = (await ctx.call(ctx.world, "scene.copy_components", {
            entity: entityRef(entity),
            components: [component],
          })) as { text: string };
          copied = { component, text };
          options.surface()?.controller.copy(text);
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
          const result = (await ctx.call(ctx.world, "scene.paste_components", {
            entities: having(component).map(entityRef),
            text: snippet,
            components: [component],
          })) as { inverse: readonly WorldOp[] };
          ctx.undo.record(result);
          stale = true;
          rebuild();
        },
      });
      commands.register({
        id: "inspector.toggle-lock",
        title: (m) => m.commands.inspectorToggleLock,
        icon: "lock",
        checked: () => locked !== undefined,
        run() {
          const asset = options.asset();
          locked = locked ? undefined : asset !== undefined ? { asset } : options.selection();
          stale = true;
          rebuild();
        },
      });
      /** Puts `text` on the clipboard with a receipt, and answers it. */
      const copy = (ctx: CommandContext, label: string, text: string) => {
        options.surface()?.controller.copy(text);
        ctx.status((m) => m.inspector.copied({ name: label }));
        return { text };
      };
      commands.register({
        id: "inspector.reset-value",
        title: (m) => m.commands.inspectorResetValue,
        icon: "reset",
        palette: false,
        params: fieldArgs,
        async run(_ctx, { field }: { field?: Optional<string> }) {
          const f = fieldOf(field);
          if (!f) return undefined;
          const value = viewOf(f.shape).show(f.bound.default);
          await editOf(f.bound, f.shape)({ phase: "set", apply: () => value });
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
        async run(_ctx, { field, text }: { field?: Optional<string>; text?: Optional<string> }) {
          const f = fieldOf(field);
          if (!f) return undefined;
          const pasted = text ?? (await options.surface()?.controller.paste()) ?? "";
          const value = parsed(f.shape, f.bound.label, pasted);
          await editOf(f.bound, f.shape)({ phase: "set", apply: () => value });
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

export type Inspector = ReturnType<typeof createInspector>;
