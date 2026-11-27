import type { Optional } from "@icicle-engine/types";
import { decodeInlineAsset } from "./asset.ts";
import { changeFeed } from "./change-feed.ts";
import { type AnyComponent, ComponentKind, type Entity, type JsonValue } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import type { InspectionMethod } from "./inspection.ts";
import { restoreInvalidPreview } from "./pose-preview-state.ts";
import {
  type ComponentValues,
  IcicleError,
  type InspectionMethods,
  type WorldOp,
} from "./protocol-client.ts";
import { closest } from "./registry.ts";
import {
  assetsOf,
  coverage,
  decodeFields,
  isObject,
  mapLeaves,
  migrated,
  noEntities,
  refersToEntities,
  SceneError,
  SceneId,
  sceneIds,
  sceneValueJson,
  sceneValueSchema,
  versioned,
} from "./scene.ts";
import { schema } from "./schema.ts";
import { parseDocument, TomlValueError, tomlText } from "./toml.ts";
import type { WorldData } from "./world.ts";
import { applyOps, entityRef, resolveEntity, worldOp } from "./world-methods.ts";

type Params<M extends keyof InspectionMethods> = InspectionMethods[M]["params"];
type Result<M extends keyof InspectionMethods> = InspectionMethods[M]["result"];

const snippetFormat = "icicle.components@1";

const invalid = (
  path: string,
  message: string,
  extra: { candidates?: readonly string[]; hint?: string } = {},
): IcicleError =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${path}" ${message}.`, {
    path,
    ...extra,
  });

const fromSceneError = (e: SceneError): IcicleError =>
  invalid(e.path, e.message.slice(e.path.length + 1), {
    ...(e.candidates && { candidates: e.candidates }),
    ...(e.hint !== undefined && { hint: e.hint }),
  });

const copyComponents: InspectionMethod<
  Params<"scene.copy_components">,
  Result<"scene.copy_components">
> = {
  id: "scene.copy_components",
  summary:
    "Writes an Entity's Components as a Component Snippet, Scene-encoded text that scene.paste_components reads; by default every Component a Scene saves but icicle.SceneId and icicle.ChildOf.",
  effect: "read",
  params: schema.object({
    entity: entityRef,
    components: schema.optional(schema.array(schema.string())),
  }),
  result: schema.object({
    text: schema.string(),
    components: schema.array(schema.string()),
    unresolved: schema.array(schema.string()),
  }),
  handle({ entity, components: names }, app) {
    const w = app.world as WorldData;
    const e = resolveEntity(w, entity, "entity");
    const [archetype] = w.locate(e);
    const saved = coverage(w.registry).components.filter((c) => c !== SceneId);
    const registered = w.registry.entries(ComponentKind).map((x) => x.value);
    const named = (id: string, i: number): AnyComponent => {
      const path = `components[${i}]`;
      const c = registered.find((x) => x.id === id);
      if (!c) {
        throw invalid(path, "is not a registered Component", {
          candidates: closest(
            id,
            registered.map((x) => x.id),
          ),
        });
      }
      if (!saved.includes(c)) throw invalid(path, "is not state a Scene saves");
      if (!archetype.has(c)) throw invalid(path, `is not on Entity ${e}`);
      return c;
    };
    const chosen =
      names === undefined
        ? saved.filter((c) => c !== ChildOf && archetype.has(c))
        : [...new Set(names.map(named))].sort((a, b) => (a.id < b.id ? -1 : 1));

    const unresolved: string[] = [];
    const idOf = (t: Entity, at: string): JsonValue => {
      if (!w.alive(t)) return null;
      if (w.locate(t)[0].has(SceneId)) return w.get(t, SceneId) as string;
      unresolved.push(at);
      return null;
    };
    try {
      const values = chosen.map((c) => [
        c.id,
        sceneValueJson(w, c, w.get(e, c as never), `components.${c.id}`, idOf),
      ]);
      const text = tomlText(
        {
          format: snippetFormat,
          versions: Object.fromEntries(chosen.map((c) => [c.id, c.version])),
          components: Object.fromEntries(values),
        },
        {
          properties: {
            format: {},
            versions: {},
            components: {
              properties: Object.fromEntries(
                chosen.map((c) => [c.id, sceneValueSchema(w.registry, c)]),
              ),
            },
          },
        },
      );
      return { text, components: chosen.map((c) => c.id), unresolved };
    } catch (e) {
      if (!(e instanceof SceneError || e instanceof TomlValueError)) throw e;
      throw new IcicleError("icicle.bad_state", `The Components cannot be copied: ${e.message}.`, {
        path: e.path,
      });
    }
  },
};

/**
 * The snippet's values to insert, as `world.apply` takes them, by Component id in id order;
 * Entity fields resolve here by Scene Id. Throws SceneError at a path under `text`.
 */
function snippetValues(
  w: WorldData,
  doc: Record<string, unknown>,
  names: Optional<readonly string[]>,
  unresolved: string[],
): [string, JsonValue][] {
  const found = versioned(
    doc.versions,
    "text.versions",
    coverage(w.registry).components.filter((c) => c !== SceneId),
  );
  const given = doc.components ?? {};
  if (!isObject(given)) throw new SceneError("text.components", "must be a table");
  for (const id of Object.keys(given)) {
    if (!found.has(id))
      throw new SceneError(`text.components.${id}`, "is not in the versions table");
  }
  const ids = names ?? Object.keys(given);
  names?.forEach((id, i) => {
    if (!(id in given)) throw invalid(`components[${i}]`, "is not in the Component Snippet");
  });
  const live = sceneIds(w);
  const assets = () => assetsOf(w);
  return [...new Set(ids)].sort().map((id) => {
    const [x, version] = found.get(id) as [AnyComponent, number];
    const path = `text.components.${id}`;
    const json = migrated(x, version, given[id]);
    if (x.object) return [id, json as JsonValue];
    const value = decodeFields(
      x.fields,
      json,
      path,
      (v, at) => {
        if (v === null || v === "") return null;
        if (typeof v !== "string") throw new SceneError(at, "must be a Scene Id");
        const t = live.get(v);
        if (t === undefined) unresolved.push(at.slice("text.".length));
        return t ?? null;
      },
      (ref, at, kind) => {
        if (ref === null) return null;
        try {
          if (typeof ref === "string") return assets().canonical(ref);
          const inline = decodeInlineAsset(w.registry, assets().canonical, kind, ref);
          assets().loadInline(inline);
          return inline.ref;
        } catch (e) {
          throw new SceneError(at, (e as Error).message);
        }
      },
    );
    // A snippet names an Entity only by its Scene Id, so a field of Entities it leaves out has none.
    for (const [name, field] of Object.entries(x.fields)) {
      if (!(name in value) && refersToEntities(field)) {
        value[name] = mapLeaves(field, noEntities(field), () => null);
      }
    }
    return [id, value as JsonValue];
  });
}

const pasteComponents: InspectionMethod<
  Params<"scene.paste_components">,
  Result<"scene.paste_components">
> = {
  id: "scene.paste_components",
  summary:
    "Inserts a Component Snippet's Components, or the named ones, into every given Entity in one all-or-nothing write; each replaces the whole value, so fields the snippet leaves out go back to their default.",
  effect: "write",
  params: schema.object({
    entities: schema.array(entityRef),
    text: schema.string(),
    components: schema.optional(schema.array(schema.string())),
  }),
  result: schema.object({
    inverse: schema.array(worldOp),
    cursor: schema.string(),
    unresolved: schema.array(schema.string()),
  }),
  handle({ entities, text, components: names }, app) {
    const w = app.world as WorldData;
    if (entities.length === 0) throw invalid("entities", "must name at least one Entity");
    const targets = entities.map((ref, i) => resolveEntity(w, ref, `entities[${i}]`));
    let doc: JsonValue;
    try {
      doc = parseDocument(text);
    } catch (e) {
      throw invalid("text", `is not a Component Snippet: ${(e as Error).message}`);
    }
    if (!isObject(doc)) throw invalid("text", "is not a Component Snippet");
    if (doc.format !== snippetFormat) throw invalid("text.format", `must be "${snippetFormat}"`);
    const unresolved: string[] = [];
    let values: [string, JsonValue][];
    try {
      values = snippetValues(w, doc, names, unresolved);
    } catch (e) {
      if (e instanceof SceneError) throw fromSceneError(e);
      throw e;
    }
    const ops = targets.flatMap((entity) =>
      values.map(
        ([id, value]): WorldOp => ({
          op: "insert",
          entity,
          components: { [id]: value } as ComponentValues,
        }),
      ),
    );
    const { inverse } = applyOps(w, ops, () => "text");
    restoreInvalidPreview(w);
    return { inverse, cursor: changeFeed(w).cursor(), unresolved };
  },
};

/** `scene.copy_components` and `scene.paste_components`. */
export const componentSnippetMethods: readonly InspectionMethod<never, unknown>[] = [
  copyComponents,
  pasteComponents,
] as never;
