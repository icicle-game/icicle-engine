#!/usr/bin/env node
import { parseArgs } from "node:util";
import { serveMcp } from "./mcp.ts";

const { values, positionals } = parseArgs({
  allowPositionals: true,
  options: { "read-only": { type: "boolean" } },
});
const [project, ...extra] = positionals;
if (project === undefined || extra.length > 0) {
  process.stderr.write("Usage: icicle-mcp <projectDir> [--read-only]\n");
  process.exit(2);
}
await serveMcp({ project, readOnly: values["read-only"] ?? false });
