// PROTOTYPE: serves the repo root and screenshots every screen with headless Chromium.
// Run: node prototypes/editor-studio/shoot.mjs <outDir> [filter]
import { createReadStream, existsSync, mkdirSync, statSync } from "node:fs";
import { createServer } from "node:http";
import { extname, join, resolve } from "node:path";
import { chromium } from "playwright";

const root = resolve(new URL("../..", import.meta.url).pathname);
const out = resolve(process.argv[2] ?? join(root, ".icicle/scratch/shots"));
const filter = process.argv[3];
mkdirSync(out, { recursive: true });
const types = { ".html": "text/html", ".js": "text/javascript", ".css": "text/css", ".png": "image/png", ".ttf": "font/ttf" };
const server = createServer((req, res) => {
  const path = join(root, decodeURIComponent(new URL(req.url, "http://x").pathname));
  if (!path.startsWith(root) || !existsSync(path) || statSync(path).isDirectory()) { res.writeHead(404).end(); return; }
  res.writeHead(200, { "content-type": types[extname(path)] ?? "application/octet-stream" });
  createReadStream(path).pipe(res);
}).listen(0, "127.0.0.1");
await new Promise((r) => server.once("listening", r));
const port = server.address().port;

const shots = [];
for (const s of ["default", "menu", "palette", "play", "start", "theme-editor"]) shots.push({ name: `glacier-${s}`, screen: s, theme: "glacier" });
for (const t of ["glacier-light", "basalt", "glacier-contrast"]) shots.push({ name: `${t}-default`, screen: "default", theme: t });
shots.push({ name: "zh-CN-glacier-default", screen: "default", theme: "glacier", locale: "zh-CN" });
shots.push({ name: "glacier-default-2560x1440", screen: "default", theme: "glacier", w: 2560, h: 1440 });

const browser = await chromium.launch({ args: ["--font-render-hinting=none"] });
for (const s of shots) {
  if (filter && !s.name.includes(filter)) continue;
  const w = s.w ?? 1600;
  const h = s.h ?? 900;
  const page = await browser.newPage({ viewport: { width: w, height: h }, deviceScaleFactor: 1 });
  const errors = [];
  page.on("pageerror", (e) => errors.push(e.message));
  const qs = new URLSearchParams({ screen: s.screen, theme: s.theme, locale: s.locale ?? "en-US", w, h });
  await page.goto(`http://127.0.0.1:${port}/prototypes/editor-studio/index.html?${qs}`);
  await page.waitForSelector("body[data-ready]", { timeout: 15000 }).catch(() => errors.push("not ready"));
  await page.waitForTimeout(150);
  await page.screenshot({ path: join(out, `${s.name}.png`) });
  const off = await page.evaluate(() => {
    const bad = [];
    for (const el of document.querySelectorAll("#root div")) {
      const r = el.getBoundingClientRect();
      if (r.width === 0) continue;
      if ([r.x, r.y, r.width, r.height].some((v) => Math.abs(v - Math.round(v)) > 0.01)) bad.push(`${el.className || el.tagName} ${r.x},${r.y} ${r.width}x${r.height}`);
    }
    return bad;
  });
  if (off.length) console.log(`  off-pixel boxes: ${off.length}\n    ${off.slice(0, 8).join("\n    ")}`);
  console.log(`${s.name}.png${errors.length ? ` ERRORS ${errors.join("; ")}` : ""}`);
  await page.close();
}
await browser.close();
server.close();
