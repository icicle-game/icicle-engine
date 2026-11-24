// Drives page.html in headless Chromium: one Worker presents to N transferred canvases on one GPUDevice.
// usage: PLAYWRIGHT=<path to playwright/index.mjs> node run.mjs [n=2] [submit=one|each]
// WEBGPU_ADAPTER=swiftshader picks the CPU adapter; otherwise the real GPU through Vulkan.
import { readFileSync } from "node:fs";
import { createServer } from "node:http";

const { chromium } = await import(process.env.PLAYWRIGHT ?? "playwright");
const dir = new URL(".", import.meta.url).pathname;
const n = Number(process.argv[2] ?? 2);
const submit = process.argv[3] ?? "one";
const server = createServer((req, res) => {
  const file = new URL(req.url, "http://x").pathname.slice(1) || "page.html";
  res.setHeader("Cross-Origin-Opener-Policy", "same-origin");
  res.setHeader("Cross-Origin-Embedder-Policy", "require-corp");
  res.setHeader("Content-Type", file.endsWith(".js") ? "text/javascript" : "text/html");
  try {
    res.end(readFileSync(dir + file));
  } catch {
    res.statusCode = 404;
    res.end();
  }
}).listen(0);
const port = server.address().port;

const flags = [
  "--enable-unsafe-webgpu",
  "--enable-features=Vulkan",
  ...(process.env.WEBGPU_ADAPTER === "swiftshader"
    ? ["--use-angle=swiftshader", "--use-vulkan=swiftshader"]
    : ["--use-angle=vulkan", "--disable-gpu-rasterization"]),
];
const browser = await chromium.launch({ args: flags });
const context = await browser.newContext({ viewport: { width: 800, height: 600 } });
const page = await context.newPage();
const decoder = await context.newPage();
page.on("console", (m) => console.log("console:", m.text()));
page.on("pageerror", (e) => console.log("pageerror:", e.message));
await page.goto(`http://localhost:${port}/page.html?n=${n}&submit=${submit}`);
await page.waitForFunction(() => globalThis.ready, null, { timeout: 15000 });
console.log(
  `chromium ${browser.version()} n=${n} submit=${submit} crossOriginIsolated=${await page.evaluate(() => state.isolated)} ready=${JSON.stringify(await page.evaluate(() => ready))}`,
);
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
const ask = (msg) => page.evaluate((m) => ask(m), msg);

/** Centre pixel of every canvas in one page screenshot, as [r, g, b]. */
async function pixels() {
  const boxes = await page.evaluate(() =>
    state.canvases.map((c) => {
      const r = c.getBoundingClientRect();
      return { x: r.x + r.width / 2, y: r.y + r.height / 2, w: r.width, h: r.height };
    }),
  );
  const png = (await page.screenshot()).toString("base64");
  const values = await decoder.evaluate(
    async ({ b64, boxes }) => {
      const img = new Image();
      img.src = `data:image/png;base64,${b64}`;
      await img.decode();
      const c = new OffscreenCanvas(img.width, img.height);
      const g = c.getContext("2d");
      g.drawImage(img, 0, 0);
      return boxes.map((b) => Array.from(g.getImageData(Math.floor(b.x), Math.floor(b.y), 1, 1).data.slice(0, 3)));
    },
    { b64: png, boxes },
  );
  return { values, boxes };
}

await wait(500);
// 1. Do all canvases present the same frame? Red is the frame number on every canvas.
let same = 0;
const shots = Number(process.env.SHOTS ?? 10);
const reds = [];
for (let s = 0; s < shots; s++) {
  const { values } = await pixels();
  const r = values.map((v) => v[0]);
  reds.push(r.join("/"));
  if (r.every((x) => x === r[0])) same++;
  await wait(37);
}
console.log(`1 sync: ${same}/${shots} screenshots show the same frame on all ${n} canvases; red per shot: ${reds.join("  ")}`);
console.log(`  green per canvas (canvas index * 40): ${(await pixels()).values.map((v) => v[1]).join(",")}`);

// 2. Throughput: frames per second, CPU ms per frame spent recording and submitting.
await ask({ type: "reset" });
await wait(2000);
const c = await ask({ type: "count" });
console.log(`2 rate: ${(c.frame / 2).toFixed(1)} frames/s, ${(c.cpu / c.frame).toFixed(3)} ms CPU per frame for ${n} canvases`);

if (n >= 2) {
  // 3. Skip canvas 1 (no getCurrentTexture): does it keep its last image while the others update?
  const before = (await pixels()).values[1];
  await ask({ type: "skip", index: 1, on: true });
  const d0 = (await ask({ type: "count" })).drawn;
  await wait(500);
  const d1 = (await ask({ type: "count" })).drawn;
  const p1 = (await pixels()).values;
  await wait(200);
  const p2 = (await pixels()).values;
  console.log(
    `3 skip canvas 1: drawn +${d1[0] - d0[0]} on canvas 0, +${d1[1] - d0[1]} on canvas 1 in 500ms; canvas 1 pixel before ${before} then ${p1[1]} then ${p2[1]}; canvas 0 ${p1[0]} then ${p2[0]}`,
  );
  await ask({ type: "skip", index: 1, on: false });

  // 4. Resize canvas 1 from the Worker: the placeholder's natural size follows; content keeps updating.
  const size0 = (await pixels()).boxes[1];
  const r = await ask({ type: "resize", index: 1, width: 320, height: 120 });
  await wait(300);
  const q1 = await pixels();
  await wait(200);
  const q2 = await pixels();
  console.log(
    `4 resize canvas 1 to ${r.width}x${r.height} in the Worker: layout box ${size0.w}x${size0.h} -> ${q1.boxes[1].w}x${q1.boxes[1].h}; pixel ${q1.values[1]} then ${q2.values[1]}`,
  );
}

await browser.close();
server.close();
