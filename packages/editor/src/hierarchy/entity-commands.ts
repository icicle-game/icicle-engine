import {
  type JsonObject,
  type Nullable,
  type Optional,
  type SchemaValue,
  schema,
  type WorldOp,
} from "@icicle-engine/core";
import type { UiSurface } from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { CommandContext, CommandRegistry } from "../commands/registry.ts";
import type { Vec3 } from "../dnd/drop-recipes.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { componentIcon } from "../icons.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import type { EntityIndex } from "../selection/entities.ts";
import { entityNumber, selectionId } from "../selection/ids.ts";
import { NO_SELECTION, selectionOf } from "../selection/selection.ts";

export interface EntityCommandOptions {
  /** The shown App. */
  readonly world: () => AppSession;
  readonly surface: () => Optional<UiSurface>;
  readonly menus: Menus;
  /** Where the add menu opens, in window logical pixels, and the world point under it. */
  readonly addPoint: () => Promise<{
    readonly anchor: readonly [number, number];
    readonly at: Vec3;
  }>;
}

/** The `entity.*` Editor Commands that make, copy, order and remove Entities. */
export interface EntityCommands {
  register(registry: CommandRegistry): void;
  /** The Create ▸ items, whose new Entities stand at the world point `at`, if given. */
  createMenu(at?: Vec3): readonly MenuEntry[];
  /** The names of the Components the shown App registers, which Create ▸ offers kinds by. */
  registered: ReadonlySet<string>;
  /** Forgets the copied Entities, as another Project's. */
  opened(): void;
}

/** The kinds of Entity Create ▸ makes, by the Component that makes it one, and how it starts. */
const KINDS: Readonly<
  Record<
    string,
    { readonly label: (m: Messages) => string; readonly stem: string; readonly value: JsonObject }
  >
> = {
  "icicle.Camera": {
    label: (m) => m.hierarchy.camera,
    stem: "camera",
    value: { path: "icicle.forwardPlus" },
  },
  "icicle.MeshRenderer": { label: (m) => m.hierarchy.mesh, stem: "mesh", value: {} },
  "icicle.DirectionalLight": {
    label: (m) => m.hierarchy.directionalLight,
    stem: "directional-light",
    value: {},
  },
  "icicle.PointLight": { label: (m) => m.hierarchy.pointLight, stem: "point-light", value: {} },
  "icicle.SpotLight": { label: (m) => m.hierarchy.spotLight, stem: "spot-light", value: {} },
  "icicle.SkyEnvironment": { label: (m) => m.hierarchy.sky, stem: "sky", value: {} },
  "icicle.PostProcess": {
    label: (m) => m.hierarchy.postProcess,
    stem: "post-process",
    value: {},
  },
  "icicle.ParticleSystem": { label: (m) => m.hierarchy.particles, stem: "particles", value: {} },
  "icicle.Volume": { label: (m) => m.hierarchy.volume, stem: "volume", value: {} },
  "icicle.TriggerVolume": {
    label: (m) => m.hierarchy.triggerVolume,
    stem: "trigger-volume",
    value: {},
  },
  "icicle.KillVolume": { label: (m) => m.hierarchy.killVolume, stem: "kill-volume", value: {} },
  "icicle.PhysicsVolume": {
    label: (m) => m.hierarchy.physicsVolume,
    stem: "physics-volume",
    value: {},
  },
  "icicle.BlockingVolume": {
    label: (m) => m.hierarchy.blockingVolume,
    stem: "blocking-volume",
    value: {},
  },
  "icicle.NavBoundsVolume": {
    label: (m) => m.hierarchy.navBoundsVolume,
    stem: "nav-bounds-volume",
    value: {},
  },
  "icicle.NavModifierVolume": {
    label: (m) => m.hierarchy.navModifierVolume,
    stem: "nav-modifier-volume",
    value: {},
  },
  "icicle.AudioVolume": { label: (m) => m.hierarchy.audioVolume, stem: "audio-volume", value: {} },
  "icicle.LightmapImportanceVolume": {
    label: (m) => m.hierarchy.lightmapImportanceVolume,
    stem: "lightmap-importance-volume",
    value: {},
  },
};

const point = schema.optional(schema.array(schema.number()));
const atArgs = schema.object({ at: point });
const kindArgs = schema.object({ component: schema.enum(...Object.keys(KINDS)), at: point });

/** The sibling order with each of `moving` one place up, or down, until it meets the end. */
function shifted(
  siblings: readonly number[],
  moving: ReadonlySet<number>,
  down: boolean,
): readonly number[] {
  const list = down ? siblings.toReversed() : [...siblings];
  for (let i = 1; i < list.length; i++) {
    const [a, b] = [list[i - 1] as number, list[i] as number];
    if (moving.has(b) && !moving.has(a)) [list[i - 1], list[i]] = [b, a];
  }
  return down ? list.reverse() : list;
}

export function createEntityCommands(options: EntityCommandOptions): EntityCommands {
  const { world, surface } = options;
  /** The Scene Ids of the Entities copied last, in Hierarchy order. */
  let copied: readonly string[] = [];

  const current = () => world().current();
  /** The top-most of the selected Entities, each with whatever is below it, in Hierarchy order. */
  function topMost(index: EntityIndex, ctx: CommandContext): number[] {
    const chosen = new Set(ctx.selection.current.ids.flatMap((id) => index.entityOf(id) ?? []));
    return index.order.flatMap((e) => {
      if (!chosen.has(e)) return [];
      for (let a = index.parentOf(e); a !== undefined; a = index.parentOf(a))
        if (chosen.has(a)) return [];
      return [e];
    });
  }
  const subtree = (index: EntityIndex, e: number): number[] => [
    e,
    ...index.childrenOf(e).flatMap((c) => subtree(index, c)),
  ];
  const place = (
    entity: string | number,
    parent: Nullable<string | number>,
    before: Nullable<number> = null,
  ): WorldOp => ({ op: "reparent", entity, parent, before, keepWorldTransform: true });

  /** Spawns and selects an Entity with these Components at the world point `at`, under `parent`. */
  async function spawn(
    ctx: CommandContext,
    stem: string,
    components: JsonObject,
    at: Optional<readonly number[]>,
    parent?: string,
  ) {
    const sceneId = `${stem}-${crypto.randomUUID().slice(0, 8)}`;
    const transform = at ? { translation: at.slice(0, 3) } : {};
    const ops: WorldOp[] = [
      { op: "spawn", sceneId, components: { "icicle.Transform": transform, ...components } },
    ];
    if (parent !== undefined) {
      // Without a point it stands where its parent does.
      ops.push(at ? place(sceneId, parent) : { op: "reparent", entity: sceneId, parent });
    }
    const applied = await ctx.call(ctx.world, "world.apply", { ops });
    ctx.selection.set(selectionOf([sceneId]));
    return { entity: applied.results[0]?.entity ?? null, sceneId };
  }

  /** The Selection ids of a copy of each of `entities`, beside it. */
  async function duplicates(ctx: CommandContext, entities: readonly (string | number)[]) {
    const copies: string[] = [];
    for (const entity of entities) {
      const copy = await ctx.call(ctx.world, "world.duplicate", { entity });
      copies.push(selectionId(copy.entity, copy.sceneId));
    }
    return copies;
  }

  /** Selects new copies of the copied Entities, the last children of what `parentOf` gives. */
  async function paste(
    ctx: CommandContext,
    parentOf: (index: EntityIndex, active: number) => Optional<number>,
  ) {
    const index = await current();
    const { active } = ctx.selection.current;
    const at = active === null ? undefined : index.entityOf(active);
    const parent = (at === undefined ? undefined : parentOf(index, at)) ?? null;
    const there = copied.filter((id) => index.entityOf(id) !== undefined);
    if (there.length === 0) throw new Error("None of the copied Entities are there any more.");
    const copies = await duplicates(ctx, there);
    // Moved once all are made, so a copy that goes under a copied Entity is not copied again.
    const ops = copies.map((id) => place(id, parent));
    await ctx.call(ctx.world, "world.apply", { ops });
    ctx.selection.set(selectionOf(copies));
    return { entities: copies };
  }

  /** The middle of the box `roots` and the Entities below them draw, else of where they stand. */
  async function middle(
    ctx: CommandContext,
    index: EntityIndex,
    roots: readonly number[],
  ): Promise<number[]> {
    const entities = roots.flatMap((e) => subtree(index, e));
    const box = await ctx.call(ctx.world, "render.bounds", { entities }).catch(() => null);
    const points: (readonly number[])[] = box ? [box.min, box.max] : [];
    if (!box) {
      const name = "icicle.GlobalTransform";
      for (const entity of roots) {
        const read = await ctx.call(ctx.world, "world.get_components", {
          entity,
          components: [name],
        });
        const matrix = (read.components[name] as Optional<{ matrix: number[] }>)?.matrix;
        if (matrix) points.push([3, 7, 11].map((k) => matrix[k] as number));
      }
    }
    if (points.length === 0) return [0, 0, 0];
    return [0, 1, 2].map((k) => {
      const along = points.map((p) => p[k] as number);
      return (Math.min(...along) + Math.max(...along)) / 2;
    });
  }

  const needsSelection = (ctx: CommandContext) =>
    ctx.selection.current.ids.length === 0
      ? (m: Messages) => m.commands.requiresSelection
      : undefined;
  const sceneIds = (ctx: CommandContext) =>
    ctx.selection.current.ids.filter((id) => entityNumber(id) === undefined);
  const needsSceneId = (ctx: CommandContext) =>
    needsSelection(ctx) ??
    (sceneIds(ctx).length === 0 ? (m: Messages) => m.commands.requiresSceneId : undefined);
  const needsCopied = () =>
    copied.length === 0 ? (m: Messages) => m.commands.requiresCopiedEntity : undefined;

  const entityCommands: EntityCommands = {
    registered: new Set(),

    opened() {
      copied = [];
    },

    createMenu(at) {
      const args = at ? { at: [...at] } : {};
      return [
        { command: "entity.create-empty", args },
        { command: "entity.create-child", args },
        "-",
        ...kinds().map(([component, { label }]) => ({
          command: "entity.create",
          key: component,
          label,
          icon: componentIcon(component),
          args: { component, ...args },
        })),
      ];
    },

    register(registry) {
      registry.register({
        id: "entity.create-empty",
        title: (m) => m.commands.entityCreateEmpty,
        icon: "entity",
        params: atArgs,
        run: (ctx, { at }: SchemaValue<typeof atArgs>) => spawn(ctx, "entity", {}, at),
      });
      registry.register({
        id: "entity.create-child",
        title: (m) => m.commands.entityCreateChild,
        icon: "entity",
        params: atArgs,
        enabled: needsSelection,
        run: (ctx, { at }: SchemaValue<typeof atArgs>) =>
          spawn(ctx, "entity", {}, at, ctx.selection.current.active as string),
      });
      registry.register({
        id: "entity.create",
        title: (m) => m.commands.entityCreate,
        icon: "entity",
        params: kindArgs,
        ask: (ctx) =>
          ctx.quickPick<SchemaValue<typeof kindArgs>>({
            placeholder: (m) => m.commands.searchEntityKinds,
            items: kinds().map(([component, { label }]) => ({
              id: component,
              label,
              icon: componentIcon(component),
              value: { component },
            })),
          }),
        run(ctx, { component, at }: SchemaValue<typeof kindArgs>) {
          const { stem, value } = KINDS[component] as (typeof KINDS)[string];
          return spawn(ctx, stem, { [component]: value }, at);
        },
      });
      registry.register({
        id: "entity.add-menu",
        title: (m) => m.commands.entityAddMenu,
        icon: "add",
        async run() {
          const { anchor, at } = await options.addPoint();
          const entries = entityCommands.createMenu(at);
          options.menus.open({ entries, anchor, keyboard: true, source: "context-menu" });
        },
      });
      registry.register({
        id: "entity.delete",
        title: (m) => m.commands.entityDelete,
        icon: "delete",
        enabled: needsSelection,
        async run(ctx) {
          const index = await current();
          const ops = topMost(index, ctx).map((entity) => ({ op: "despawn" as const, entity }));
          await ctx.call(ctx.world, "world.apply", { ops });
          ctx.selection.set(NO_SELECTION);
        },
      });
      registry.register({
        id: "entity.duplicate",
        title: (m) => m.commands.entityDuplicate,
        enabled: needsSelection,
        async run(ctx) {
          const copies = await duplicates(ctx, topMost(await current(), ctx));
          ctx.selection.set(selectionOf(copies));
          return { entities: copies };
        },
      });
      registry.register({
        id: "entity.copy",
        title: (m) => m.commands.entityCopy,
        icon: "copy",
        enabled: needsSceneId,
        async run(ctx) {
          const index = await current();
          const ids = topMost(index, ctx).flatMap((e) => index.sceneIdOf(e) ?? []);
          copied = ids;
          surface()?.copy(ids.join("\n"));
          ctx.status((m) => m.commands.copiedEntities({ n: ids.length }));
          return { entities: ids };
        },
      });
      registry.register({
        id: "entity.paste",
        title: (m) => m.commands.entityPaste,
        icon: "paste",
        enabled: needsCopied,
        run: (ctx) => paste(ctx, (index, active) => index.parentOf(index.promoted(active))),
      });
      registry.register({
        id: "entity.paste-as-child",
        title: (m) => m.commands.entityPasteAsChild,
        icon: "paste",
        enabled: (ctx) => needsCopied() ?? needsSelection(ctx),
        run: (ctx) => paste(ctx, (_index, active) => active),
      });
      registry.register({
        id: "entity.copy-scene-id",
        title: (m) => m.commands.entityCopySceneId,
        icon: "copy",
        enabled: needsSceneId,
        run(ctx) {
          const text = sceneIds(ctx).join("\n");
          surface()?.copy(text);
          ctx.status((m) => m.inspector.copied({ name: m.hierarchy.rename }));
          return { text };
        },
      });
      registry.register({
        id: "entity.group",
        title: (m) => m.commands.entityGroup,
        icon: "hierarchy",
        enabled: needsSelection,
        async run(ctx) {
          const index = await current();
          const roots = topMost(index, ctx);
          const parents = new Set(roots.map((e) => index.parentOf(e)));
          const [parent = null] = parents.size === 1 ? parents : [];
          const sceneId = `group-${crypto.randomUUID().slice(0, 8)}`;
          const translation = await middle(ctx, index, roots);
          await ctx.call(ctx.world, "world.apply", {
            ops: [
              { op: "spawn", sceneId, components: { "icicle.Transform": { translation } } },
              // In the first one's place, when they are all siblings.
              place(sceneId, parent, parents.size === 1 ? roots[0] : null),
              ...roots.map((e) => place(e, sceneId)),
            ],
          });
          ctx.selection.set(selectionOf([sceneId]));
          return { sceneId };
        },
      });
      registry.register({
        id: "entity.unparent",
        title: (m) => m.commands.entityUnparent,
        enabled: needsSelection,
        async run(ctx) {
          const index = await current();
          const ops = topMost(index, ctx)
            .filter((e) => index.parentOf(e) !== undefined)
            .map((e) => place(e, null));
          if (ops.length > 0) await ctx.call(ctx.world, "world.apply", { ops });
        },
      });
      for (const down of [false, true]) {
        registry.register({
          id: down ? "entity.move-down" : "entity.move-up",
          title: (m) => (down ? m.commands.entityMoveDown : m.commands.entityMoveUp),
          enabled: needsSelection,
          burst: (ctx) => `entity.move ${ctx.selection.current.ids.join()}`,
          async run(ctx) {
            const index = await current();
            const moving = new Set(topMost(index, ctx));
            const ops: WorldOp[] = [];
            for (const parent of new Set([...moving].map((e) => index.parentOf(e)))) {
              const siblings =
                parent === undefined
                  ? index.order.filter((e) => index.parentOf(e) === undefined)
                  : index.childrenOf(parent);
              const to = shifted(siblings, moving, down);
              // The last first, so the sibling each goes before is in its own place by then.
              for (let i = to.length - 1; i >= 0; i--) {
                const entity = to[i] as number;
                if (!moving.has(entity) || siblings[i] === entity) continue;
                ops.push({
                  op: "reparent",
                  entity,
                  parent: parent ?? null,
                  before: to[i + 1] ?? null,
                });
              }
            }
            if (ops.length > 0) await ctx.call(ctx.world, "world.apply", { ops });
          },
        });
      }
    },
  };
  /** The kinds the shown App has the Component of. */
  function kinds() {
    return Object.entries(KINDS).filter(([c]) => entityCommands.registered.has(c));
  }
  return entityCommands;
}
