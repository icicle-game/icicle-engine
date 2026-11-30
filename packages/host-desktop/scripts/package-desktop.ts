import { parseArgs } from "node:util";
import { packageDesktop } from "../src/package-desktop.ts";

const { values, positionals } = parseArgs({
  allowPositionals: true,
  options: {
    out: { type: "string", default: "dist/desktop" },
    name: { type: "string" },
  },
});

const [projectDir] = positionals;
if (!projectDir) {
  process.stderr.write(
    "Usage: node packages/host-desktop/scripts/package-desktop.ts <projectDir> [--out dir] [--name app]\n",
  );
  process.exit(2);
}

const result = await packageDesktop({ projectDir, outDir: values.out, name: values.name });
process.stdout.write(`${JSON.stringify(result, null, 2)}\n`);
