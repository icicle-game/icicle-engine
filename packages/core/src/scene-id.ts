import { defineObjectComponent, type ObjectComponent } from "./component.ts";

/**
 * An Entity's stable name, valid across runs, made of `[A-Za-z0-9_.:/-]`.
 * Unique within a World; Scenes refer to Entities by it. Change it with spawn, insert and remove,
 * not in a Chunk: finding an Entity by it follows only those.
 */
export const SceneId: ObjectComponent<string> = defineObjectComponent<string>("icicle.SceneId", {
  serialize: { save: (id) => id, load: (json) => json as string },
});

export const sceneIdPattern: RegExp = /^[A-Za-z0-9_.:/-]+$/;
