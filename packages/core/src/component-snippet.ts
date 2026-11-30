import type { Optional } from "@icicle-engine/types";
import { type AnyComponent, ComponentKind, type Entity, type JsonValue } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { type DefinedMethod, defineMethod } from "./inspection-method.ts";
import {
  checkChildOf,
  checkMove,
  commitWrite,
  prepareWrite,
  resolveEntity,
  type WriteSource,
} from "./prepared-write.ts";
import { IcicleError } from "./protocol-client.ts";
import { closest } from "./registry.ts";
import { schema } from "./schema.ts";
import { parseDocument, TomlValueError, tomlText } from "./toml.ts";
import {
  asInvalidParams,
  coverage,
  isObject,
  migrated,
  NO_ENTITY,
  SceneError,
  SceneId,
  sceneIds,
  sceneValueJson,
  sceneValueSchema,
  versioned,
} from "./value-codec.ts";
import type { WorldData } from "./world.ts";
import { type ApplyOp, applyOps, entityRef, worldOp } from "./world-methods.ts";

const snippetFormat = "icicle.components@1";

const invalid = (
  path: string,
  message: string,
  extra: { candidates?: readonly string[] } = {},
): IcicleError =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${path}" ${message}.`, {
    path,
    ...extra,
  });

const copyComponents = defineMethod({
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
});

/** A Component and its value for every target, or for an Object Component, for each. */
type SnippetEntry = readonly [c: AnyComponent, values: readonly unknown[]];

/**
 * Prepares the snippet's Component values without touching the World or AssetStore; Entity fields
 * resolve here by Scene Id. Throws SceneError at a path under `text`.
 */
function prepareSnippet(
  w: WorldData,
  doc: Record<string, unknown>,
  names: Optional<readonly string[]>,
  targetCount: number,
  unresolved: string[],
): SnippetEntry[] {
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
  const source: WriteSource = {
    inlineAssets: true,
    entity(id, at) {
      if (typeof id !== "string") throw new SceneError(at, "must be a Scene Id");
      const t = live.get(id);
      if (t === undefined) unresolved.push(at.slice("text.".length));
      return t ?? NO_ENTITY;
    },
  };
  return [...new Set(ids)].sort().map((id): SnippetEntry => {
    const [x, version] = found.get(id) as [AnyComponent, number];
    const path = `text.components.${id}`;
    const json = migrated(x, version, given[id]);
    const values = Array.from({ length: x.object ? targetCount : 1 }, () =>
      prepareWrite(w, x, json, path, source),
    );
    return [x, values];
  });
}

const pasteComponents = defineMethod({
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
    const { entries, toRoot } = asInvalidParams(() => {
      const all = prepareSnippet(w, doc, names, targets.length, unresolved);
      const parent = (all.find(([c]) => c === ChildOf)?.[1][0] as Optional<ChildOf>)?.parent;
      // A ChildOf that names no Entity leaves each target without a parent.
      const toRoot = parent === NO_ENTITY;
      const entries = all.filter(([c]) => c !== ChildOf || !toRoot);
      targets.forEach((e, t) => {
        const at = `entities[${t}]`;
        if (toRoot) checkMove(w, e, undefined, at, "text");
        else if (parent !== undefined) {
          checkChildOf(w, e, [[ChildOf, { parent }]], at, "text.components");
        }
      });
      return {
        toRoot,
        entries: entries.map(
          ([c, values]): SnippetEntry => [c, values.map((v) => commitWrite(w, c, v))],
        ),
      };
    });
    const ops = targets.flatMap((entity, t): ApplyOp[] => [
      {
        op: "insert_prepared",
        entity,
        entries: entries.map(([c, values]) => [c, values[c.object ? t : 0]]),
      },
      ...(toRoot ? [{ op: "remove" as const, entity, components: [ChildOf.id] }] : []),
    ]);
    const { inverse, cursor } = applyOps(w, ops, () => "text");
    return { inverse, cursor, unresolved };
  },
});

/** `scene.copy_components` and `scene.paste_components`. */
export const componentSnippetMethods: readonly DefinedMethod[] = [
  copyComponents,
  pasteComponents,
] as never;
