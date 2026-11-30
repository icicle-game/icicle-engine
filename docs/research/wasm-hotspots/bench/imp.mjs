// node imp.mjs <file> [runs] [setting json]: median import time of one source file, with a digest of its output.
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";

const R =
  process.env.ICICLE ??
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const { importAsset } = await import(`${R}/packages/core/src/index.ts`);
const { gltfImporter, imageImporter, gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } =
  await import(`${R}/packages/importers/src/index.ts`);
const [file, runsArg = "5", settings] = process.argv.slice(2);
const bytes = new Uint8Array(readFileSync(file));
const name = `a/${file.split("/").pop()}`;
const importer = /\.(png|jpe?g)$/.test(file) ? imageImporter : gltfImporter;
const read = async (p) => {
  if (p === name) return bytes;
  if (p === `${name}.import` && settings) return new TextEncoder().encode(settings);
  const e = new Error(p);
  e.name = "NotFoundError";
  throw e;
};
const times = [];
let digest = "";
for (let i = 0; i < Number(runsArg); i++) {
  const t = performance.now();
  const r = await importAsset(importer, name, read, [gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper]);
  times.push(performance.now() - t);
  if (i === 0) {
    const h = createHash("sha256");
    for (const [n, b] of Object.entries({ ...r.assets, ...(r.chunks ?? {}) })) h.update(n).update(b);
    digest = h.digest("hex").slice(0, 12);
  }
}
const s = [...times].sort((a, b) => a - b);
console.log(
  `${file.split("/").pop()} med ${s[s.length >> 1].toFixed(0)} min ${s[0].toFixed(0)} max ${s.at(-1).toFixed(0)} first ${times[0].toFixed(0)} ms  out ${digest}  rss ${(process.memoryUsage().rss / 1e6) | 0}MB`,
);
