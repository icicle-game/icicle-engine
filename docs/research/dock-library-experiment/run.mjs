// Drives page.html in headless Chromium: moves a canvas whose control went to a Worker, and checks it still shows frames.
import { createServer } from "node:http";
import { readFileSync } from "node:fs";
import { chromium } from "playwright";

const dir = new URL(".", import.meta.url).pathname;
const mode = process.argv[2] ?? "2d";
const server = createServer((req, res) => {
  const file = new URL(req.url, "http://x").pathname.slice(1) || "page.html";
  res.setHeader("Cross-Origin-Opener-Policy", "same-origin");
  res.setHeader("Cross-Origin-Embedder-Policy", "require-corp");
  res.setHeader("Content-Type", file.endsWith(".js") ? "text/javascript" : "text/html");
  try { res.end(readFileSync(dir + file)); } catch { res.statusCode = 404; res.end(); }
}).listen(0);
const port = server.address().port;

const flags = ["--enable-unsafe-webgpu", "--enable-features=Vulkan", "--use-angle=swiftshader", "--use-vulkan=swiftshader"];
const browser = await chromium.launch({ args: flags });
const context = await browser.newContext({ viewport: { width: 400, height: 400 } });
const page = await context.newPage();
const decoder = await context.newPage();
page.on("console", (m) => console.log("console:", m.text()));
await page.goto(`http://localhost:${port}/page.html?mode=${mode}`);
console.log("mode", mode, "crossOriginIsolated", await page.evaluate(() => state.isolated), "worker:", JSON.stringify(await page.evaluate(() => ready)));

/** The centre pixel of `p`'s canvas as it appears on screen, or "not visible". */
async function pixel(p, sel = "canvas") {
  const box = await p.locator(sel).boundingBox().catch(() => null);
  if (!box || box.width < 2) return "not visible";
  const png = (await p.screenshot({ clip: box })).toString("base64");
  return decoder.evaluate(async (b64) => {
    const img = new Image();
    img.src = `data:image/png;base64,${b64}`;
    await img.decode();
    const c = new OffscreenCanvas(img.width, img.height);
    const g = c.getContext("2d");
    g.drawImage(img, 0, 0);
    return Array.from(g.getImageData(img.width >> 1, img.height >> 1, 1, 1).data.slice(0, 3)).join(",");
  }, png);
}
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
async function step(name, p = page) {
  const f0 = await page.evaluate(() => count());
  await wait(500);
  const f1 = await page.evaluate(() => count());
  const a = await pixel(p);
  await wait(200);
  const b = await pixel(p);
  console.log(`${name}: frames +${f1 - f0} in 500ms, pixel ${a} then ${b}`);
}

await wait(500);
await step("1 initial");
await page.evaluate(() => document.getElementById("b").append(state.canvas));
await step("2 moved to another parent (appendChild)");
await page.evaluate(() => state.canvas.remove());
const fa = await page.evaluate(() => count());
await wait(500);
const fb = await page.evaluate(() => count());
console.log(`3a detached: frames +${fb - fa} in 500ms while out of the DOM`);
await page.evaluate(() => document.getElementById("a").append(state.canvas));
await step("3b reattached after detach");
await page.evaluate(() => { state.canvas.style.display = "none"; });
const fc = await page.evaluate(() => count());
await wait(500);
const fd = await page.evaluate(() => count());
console.log(`4a display:none: frames +${fd - fc} in 500ms`);
await page.evaluate(() => { state.canvas.style.display = ""; });
await step("4b display restored");
console.log("5 second transferControlToOffscreen:", await page.evaluate(() => { try { state.canvas.transferControlToOffscreen(); return "ok"; } catch (e) { return `${e.name}: ${e.message}`; } }));

// A popout: same-origin window.open, then move the canvas into its document.
const [popup] = await Promise.all([
  context.waitForEvent("page"),
  page.evaluate(() => { window.pop = window.open("", "pop", "popup,width=300,height=300"); return !!window.pop; }),
]);
await popup.setViewportSize({ width: 300, height: 300 });
console.log("6 popup opener access:", await page.evaluate(() => { try { return String(!!pop.document.body); } catch (e) { return `${e.name}: ${e.message}`; } }));
await page.evaluate(() => {
  const host = pop.document.createElement("div");
  host.style.cssText = "width:240px;height:180px";
  pop.document.body.style.margin = "0";
  pop.document.body.append(host);
  host.append(state.canvas); // adopts the canvas into the popup's document
  state.canvas.style.width = "100%"; state.canvas.style.height = "100%";
});
await page.evaluate(() => { window.popRo = new pop.ResizeObserver((es) => { for (const e of es) state.resizes.push([e.contentRect.width, e.contentRect.height, "popup-realm RO"]); }); popRo.observe(state.canvas); });
console.log("  canvas.ownerDocument is popup:", await page.evaluate(() => state.canvas.ownerDocument === pop.document));
await step("6 moved into popup", popup);
await page.evaluate(() => { state.canvas.parentElement.style.width = "120px"; });
await wait(300);
console.log("  ResizeObserver entries so far:", JSON.stringify(await page.evaluate(() => state.resizes)));
await page.evaluate(() => document.getElementById("a").append(state.canvas));
await step("7 moved back from popup to main");
await page.evaluate(() => { const c = state.canvas; pop.document.body.append(c); pop.close(); });
await wait(300);
await page.evaluate(() => document.getElementById("a").append(state.canvas));
await step("8 canvas left in popup, popup closed, canvas moved back");

await browser.close();
server.close();
