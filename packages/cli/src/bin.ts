#!/usr/bin/env node
// First: a Project outside the engine's workspace imports @icicle-engine/* from the Bundled Engine.
import "@icicle-engine/host-node/engine-hooks";
import { main } from "./cli.ts";

process.exitCode = await main(process.argv.slice(2), process);
