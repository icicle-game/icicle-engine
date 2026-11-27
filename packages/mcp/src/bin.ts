#!/usr/bin/env node
import { parseArgs } from "node:util";
import { parseAppInputs, serveAppFlags } from "@icicle-engine/host-node";
import { type McpOptions, serveMcp } from "./mcp.ts";

const usage = `Usage: icicle-mcp <projectDir | game.ts> [--read-only] [--timeout ms] [app flags]
       icicle-mcp --url <endpoint> [projectDir | game.ts] [--read-only] [--timeout ms] [app flags]
--url auto (or auto/<appId>) reads the endpoint from the Project's .icicle/endpoint.json.
App flags, as icicle serve takes them: [--mode edit|play] [--scene f] [--seed N] [--assets dir]
  [--without p]... [--config <plugin>=<JSON>]... [--executor e] [--threads N]
`;

/** The command line as serveMcp's options; exits 2 with the usage on a bad one. */
function options(): McpOptions {
  try {
    const { values, positionals } = parseArgs({
      allowPositionals: true,
      options: {
        ...serveAppFlags,
        url: { type: "string" },
        "read-only": { type: "boolean" },
        timeout: { type: "string" },
      },
    });
    const { url, "read-only": readOnly = false, timeout: ms, ...flags } = values;
    if (ms !== undefined && !/^\d+$/.test(ms))
      throw new Error(`--timeout must be a whole number of milliseconds, not "${ms}".`);
    const timeout = ms === undefined ? {} : { timeout: Number(ms) };
    const [project, ...extra] = positionals;
    if (extra.length > 0) throw new Error(`Unexpected arguments: ${extra.join(" ")}.`);
    if (project === undefined) {
      if (url === undefined) throw new Error("Name the Project, or a running App's --url.");
      if (Object.keys(flags).length > 0) throw new Error("App flags need the Project.");
      return { url, readOnly, ...timeout };
    }
    const { game: _, ...app } = parseAppInputs(flags, project);
    return { project, ...(url !== undefined && { url }), readOnly, ...timeout, app };
  } catch (e) {
    process.stderr.write(`${(e as Error).message}\n${usage}`);
    process.exit(2);
  }
}

await serveMcp(options());
