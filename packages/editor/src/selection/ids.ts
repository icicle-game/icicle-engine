import type { Optional } from "@icicle-engine/core";

/** An Entity's Selection id: its Scene Id, or `#<entity>` without one, as one the Game spawned. */
export const selectionId = (entity: number, sceneId: Optional<string>): string =>
  sceneId ?? `#${entity}`;

/** The Entity number a Selection id gives in place of a Scene Id, which holds in one App only. */
export const entityNumber = (id: string): Optional<number> =>
  /^#\d+$/.test(id) ? Number(id.slice(1)) : undefined;

/** The params of the Inspection Methods, and the fields of a `world.apply` op, that take an Entity. */
const REFS = ["entity", "entities", "camera", "parent", "before"];

const entityRef = (id: unknown): unknown =>
  Array.isArray(id) ? id.map(entityRef) : typeof id === "string" ? (entityNumber(id) ?? id) : id;

/** The params of an Inspection Method, each Entity a Selection id names named as the protocol does. */
export function withEntityRefs(params: unknown): unknown {
  if (params === null || typeof params !== "object") return params;
  const to: Record<string, unknown> = { ...params };
  for (const key of REFS) if (key in to) to[key] = entityRef(to[key]);
  if (Array.isArray(to.ops)) to.ops = to.ops.map(withEntityRefs);
  return to;
}
