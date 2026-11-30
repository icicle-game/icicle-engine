import { definePlugin, type Plugin, TransformPlugin } from "@icicle-engine/core";

/** A Game of nothing but Transforms, as an Editor needs to place Entities. */
const game: Plugin = definePlugin({ name: "game", requires: [TransformPlugin] });
export default game;
