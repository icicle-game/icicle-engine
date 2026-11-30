// node chromium.mjs <root> <runs> <file...>: importAsset in headless Chromium, over a Vite dev server of that copy.
import { copyFileSync, mkdirSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";

const [root, runs, ...files] = process.argv.slice(2);
const req = createRequire(`${root}/package.json`);
const { createServer } = await import(req.resolve("vite"));
const { chromium } = req("playwright");
mkdirSync(`${root}/benchpage/data`, { recursive: true });
for (const f of files) copyFileSync(f, `${root}/benchpage/data/${f.split("/").pop()}`);
writeFileSync(`${root}/benchpage/index.html`, `<!doctype html><script type="module" src="./page.ts"></script>`);
writeFileSync(
  `${root}/benchpage/page.ts`,
  `import { importAsset } from "../packages/core/src/index.ts";
import { gltfImporter, imageImporter, gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } from "../packages/importers/src/index.ts";
(window as any).bench = async (file: string, runs: number) => {
  const bytes = new Uint8Array(await (await fetch("./data/" + file)).arrayBuffer());
  const name = "a/" + file;
  const importer: any = /\\.(png|jpe?g)$/.test(file) ? imageImporter : gltfImporter;
  const read = async (p: string) => {
    if (p === name) return bytes;
    if (p === name + ".import" && /\\.(png|jpe?g)$/.test(file)) return new TextEncoder().encode('usage = "wrap"');
    const e = new Error(p); e.name = "NotFoundError"; throw e;
  };
  const times: number[] = [];
  let digest = "";
  for (let i = 0; i < runs; i++) {
    const t = performance.now();
    const r = await importAsset(importer, name, read, [gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper]);
    times.push(performance.now() - t);
    if (i === 0) {
      let h = 0;
      for (const [n, b] of Object.entries({ ...r.assets, ...(r.chunks ?? {}) })) {
        const d = new Uint8Array(await crypto.subtle.digest("SHA-256", b as any));
        for (const x of d) h = (Math.imul(h, 31) + x + n.length) | 0;
      }
      digest = (h >>> 0).toString(16);
    }
  }
  const s = [...times].sort((a, b) => a - b);
  return file + " med " + s[s.length >> 1].toFixed(0) + " [" + s[0].toFixed(0) + "-" + s[s.length - 1].toFixed(0) + "] out " + digest;
};
(window as any).ready = true;`,
);
const server = await createServer({
  root: `${root}/benchpage`,
  configFile: false,
  logLevel: "error",
  server: { fs: { strict: false }, port: 0, watch: null, hmr: false },
});
await server.listen();
const port = server.httpServer.address().port;
const browser = await chromium.launch({ args: ["--js-flags=--max-old-space-size=8000"] });
const page = await browser.newPage();
page.on("pageerror", (e) => console.log("pageerror", e.message));
await page.goto(`http://localhost:${port}/`);
await page.waitForFunction("window.ready", undefined, { timeout: 60000 });
for (const f of files) console.log(root.split("/").pop().slice(0, 8), await page.evaluate(([n, r]) => window.bench(n, r), [f.split("/").pop(), Number(runs)]));
await browser.close();
await server.close();
process.exit(0);
