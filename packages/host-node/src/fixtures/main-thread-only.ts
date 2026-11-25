import { isMainThread } from "node:worker_threads";
import { definePlugin, type Plugin } from "@icicle-engine/core";

if (!isMainThread) throw new Error("This module loads on the main thread only.");

/** A Plugin whose module throws as a Task Pool Worker imports it. */
export const MainThreadOnlyPlugin: Plugin = definePlugin({ name: "mainonly", build() {} });
