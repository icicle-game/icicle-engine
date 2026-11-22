import { definePlugin, type Plugin } from "@icicle-engine/core";
import { loaded } from "./thrower.ts";

/** A Game whose module fails to load: a module it imports throws. */
const game: Plugin = definePlugin({ name: "throws", build: () => void loaded });
export default game;
