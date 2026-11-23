#!/usr/bin/env node
import { parseArgs } from "node:util";
import { serveAppFlags, serveAppInputs } from "@icicle-engine/cli";
import { serveMcp } from "./mcp.ts";

const usage = `Usage: icicle-mcp <projectDir | game.ts> [--read-only] [--mode edit|play] [--scene f] [--seed N]
                  [--assets dir] [--without p]... [--config <plugin>=<JSON>]... [--executor e] [--threads N]
`;

/** The command line as serveMcp's options; exits 2 with the usage on a bad one. */
function options() {
  try {
    const { values, positionals } = parseArgs({
      allowPositionals: true,
      options: { ...serveAppFlags, "read-only": { type: "boolean" } },
    });
    const [project, ...extra] = positionals;
    if (project === undefined || extra.length > 0) throw new Error("Name one Project.");
    const { game: _, ...app } = serveAppInputs(values, project);
    return { project, readOnly: values["read-only"] ?? false, app };
  } catch (e) {
    process.stderr.write(`${(e as Error).message}\n${usage}`);
    process.exit(2);
  }
}

await serveMcp(options());
