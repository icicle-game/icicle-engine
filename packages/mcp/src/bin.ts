#!/usr/bin/env bun
// First: a Project outside the engine's workspace imports @icicle-engine/* from the Bundled Engine.
import "@icicle-engine/host-node/engine-hooks";
import { parseArgs } from "node:util";
import {
  flagsUsage,
  parseAppInputs,
  startFlags,
  usageError,
  wholeNumber,
} from "@icicle-engine/host-node";
import { type McpOptions, serveMcp } from "./mcp.ts";

const ownFlags = {
  url: {
    type: "string",
    value: "<endpoint>",
    help: "A running App's endpoint; auto or auto/<appId> reads it from the Project's .icicle/endpoint.json",
  },
  "read-only": { type: "boolean", help: "Refuses write and control methods" },
  timeout: { type: "string", value: "<ms>", help: "How long to wait for each answer" },
} as const;

const usage = `Usage: icicle-mcp <projectDir | game.ts> [flags]
       icicle-mcp --url <endpoint> [projectDir | game.ts] [flags]
${flagsUsage({ ...ownFlags, ...startFlags })}
`;

/** The command line as serveMcp's options; exits 2 with the usage on a bad one. */
function options(): McpOptions {
  try {
    const { values, positionals } = parseArgs({
      allowPositionals: true,
      options: { ...startFlags, ...ownFlags },
    });
    const { url, "read-only": readOnly = false, timeout: ms, ...flags } = values;
    const timeout = { timeout: wholeNumber("timeout", ms) };
    const [project, ...extra] = positionals;
    if (extra.length > 0) throw usageError(`Unexpected arguments: ${extra.join(" ")}.`);
    if (project === undefined) {
      if (url === undefined) throw usageError("Name the Project, or a running App's --url.");
      if (Object.keys(flags).length > 0) throw usageError("App flags need the Project.");
      return { url, readOnly, ...timeout };
    }
    const { game: _, ...app } = parseAppInputs(flags, project);
    return { project, ...(url !== undefined && { url }), readOnly, ...timeout, app };
  } catch (e) {
    process.stderr.write(`${(e as Error).message}\n${usage}`);
    process.exit(2);
  }
}

if (process.argv.includes("--help")) process.stdout.write(usage);
else await serveMcp(options());
