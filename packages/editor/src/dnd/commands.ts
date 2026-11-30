import {
  type Applied,
  type EntityRef,
  type Nullable,
  type Optional,
  schema,
  type WorldOp,
} from "@icicle-engine/core";
import type { CommandContext, CommandRegistry } from "../commands/registry.ts";
import type { EntityIndex } from "../selection/entities.ts";
import { selectionOf } from "../selection/selection.ts";
import {
  dropRecipe,
  type KindTable,
  placedAsset,
  uniqueSceneId,
  type Vec3,
} from "./drop-recipes.ts";

export interface DndCommandOptions {
  /** The App the Editor edits, which Assets place into. */
  readonly edited: string;
  /** The shown App's Entities as of its last structural change. */
  readonly index: () => Promise<EntityIndex>;
}

interface PlaceArgs {
  readonly path: string;
  readonly at?: Optional<readonly number[]>;
  readonly parent?: Optional<Nullable<EntityRef>>;
  readonly before?: Optional<Nullable<EntityRef>>;
}

interface MoveArgs {
  readonly parent: Nullable<EntityRef>;
  readonly before?: Optional<Nullable<EntityRef>>;
  readonly keepWorldTransform?: Optional<boolean>;
}

/** The Asset that `path` places and its kind, by what the edited App's kinds and Importers claim. */
export async function placementOf(
  call: (method: string, params: Record<string, unknown>) => Promise<unknown>,
  path: string,
): Promise<Optional<{ readonly kind: string; readonly path: string }>> {
  const [kinds, importers] = (await Promise.all([
    call("asset.kinds", {}),
    call("asset.importers", {}),
  ])) as [Pick<KindTable, "kinds">, Pick<KindTable, "importers">];
  return placedAsset(path, { ...kinds, ...importers });
}

/** An Entity by Scene Id or number, or null for none. */
const refOrNull = schema.union(
  schema.string(),
  schema.integer(),
  schema.raw<null>({ type: "null" }),
);
const optionalRef = schema.optional(refOrNull);

/**
 * The commands every drag and drop has as its alternative without the pointer: `assets.place`
 * and `entity.move-to`.
 */
export function registerDndCommands(registry: CommandRegistry, options: DndCommandOptions): void {
  const { edited } = options;
  const call = (ctx: CommandContext, method: string, params: Record<string, unknown>) =>
    ctx.call(edited, method, params);

  registry.register({
    id: "assets.place",
    title: (m) => m.dnd.placeAsset,
    icon: "add",
    palette: false,
    params: schema.object({
      path: schema.string(),
      at: schema.optional(schema.array(schema.number())),
      parent: optionalRef,
      before: optionalRef,
    }),
    // A placement writes main, which the Panels do not show while playing.
    enabled: (ctx) =>
      ctx.world === edited ? undefined : (m) => m.commands.availableWhileNotPlaying,
    async run(ctx, { path, at = [0, 0, 0], parent, before }: PlaceArgs) {
      const asset = await placementOf((method, params) => call(ctx, method, params), path);
      const components =
        asset && dropRecipe(asset.kind, asset.path, at.slice(0, 3) as unknown as Vec3);
      if (!asset || !components) {
        const of = asset ? `, an Asset of kind ${asset.kind},` : "";
        throw new Error(`No Drop Recipe places "${path}"${of}; scenes, meshes and effects place.`);
      }
      const sceneId = await uniqueSceneId(asset.path, (id) =>
        call(ctx, "world.get_components", { entity: id, components: [] }).then(
          () => true,
          () => false,
        ),
      );
      const ops: WorldOp[] = [{ op: "spawn", sceneId, components }];
      if (parent !== undefined || before !== undefined) {
        ops.push({
          op: "reparent",
          entity: sceneId,
          parent: parent ?? null,
          before: before ?? null,
          keepWorldTransform: false,
        });
      }
      const applied = (await call(ctx, "world.apply", { ops })) as Applied;
      ctx.selection.set(selectionOf([sceneId]));
      return { entity: applied.results[0]?.entity ?? null, sceneId };
    },
  });

  registry.register({
    id: "assets.apply-material",
    title: (m) => m.dnd.applyMaterial,
    icon: "material",
    palette: false,
    params: schema.object({
      path: schema.string(),
      entity: schema.union(schema.string(), schema.integer()),
    }),
    enabled: (ctx) =>
      ctx.world === edited ? undefined : (m) => m.commands.availableWhileNotPlaying,
    async run(ctx, { path, entity }: { path: string; entity: EntityRef }) {
      const asset = await placementOf((method, params) => call(ctx, method, params), path);
      if (asset?.kind !== "icicle.material") {
        throw new Error(`"${path}" is no Material; only a Material draws an object.`);
      }
      const read = (await call(ctx, "world.get_components", {
        entity,
        components: ["icicle.MeshRenderer"],
      })) as { entity: number; sceneId?: Optional<string>; components: Record<string, unknown> };
      if (read.components["icicle.MeshRenderer"] === undefined) {
        throw new Error(`"${entity}" has no MeshRenderer for a Material to draw.`);
      }
      if ((await options.index()).promoted(read.entity) !== read.entity) {
        throw new Error(
          `"${entity}" is part of a Scene Instance, which its Scene rebuilds on reload; apply the Material in that Scene.`,
        );
      }
      await call(ctx, "world.apply", {
        ops: [
          {
            op: "mutate",
            entity,
            components: { "icicle.MeshRenderer": { material: `icicle.material:${asset.path}` } },
          },
        ],
      });
      if (read.sceneId !== undefined) ctx.selection.set(selectionOf([read.sceneId]));
    },
  });

  /** The Selection in Hierarchy order. */
  const ordered = async (ctx: CommandContext): Promise<string[]> => {
    const index = await options.index();
    const at = (id: string) => {
      const i = index.selectable.indexOf(id);
      return i < 0 ? Number.POSITIVE_INFINITY : i;
    };
    return [...ctx.selection.current.ids].sort((a, b) => at(a) - at(b));
  };
  registry.register({
    id: "entity.move-to",
    title: (m) => m.dnd.moveTo,
    icon: "hierarchy",
    params: schema.object({
      parent: refOrNull,
      before: optionalRef,
      keepWorldTransform: schema.optional(schema.boolean()),
    }),
    enabled: (ctx) =>
      ctx.selection.current.ids.length > 0 ? undefined : (m) => m.dnd.requiresSelection,
    async ask(ctx) {
      const index = await options.index();
      const selected = new Set(ctx.selection.current.ids);
      return ctx.quickPick<MoveArgs>({
        placeholder: (m) => m.dnd.searchParents,
        items: [
          { id: "", label: (m) => m.dnd.sceneRoot, icon: "scene", value: { parent: null } },
          ...index.selectable
            .filter((id) => !selected.has(id))
            .map((id) => ({ id, label: id, icon: "entity" as const, value: { parent: id } })),
        ],
      });
    },
    async run(ctx, { parent, before = null, keepWorldTransform = true }: MoveArgs) {
      const ops = (await ordered(ctx)).map(
        (entity): WorldOp => ({ op: "reparent", entity, parent, before, keepWorldTransform }),
      );
      await ctx.call(ctx.world, "world.apply", { ops });
    },
  });
}
