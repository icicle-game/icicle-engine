// Drives dv.html: dockview-core moves a panel holding a Worker-controlled canvas through tab switch, regroup, float, popout.
import { createServer } from "node:http";
import { readFileSync } from "node:fs";
import { chromium } from "playwright";

const dir = new URL(".", import.meta.url).pathname;
const [mode = "webgpu", renderer = "always"] = process.argv.slice(2);
const server = createServer((req, res) => {
  let file = new URL(req.url, "http://x").pathname.slice(1) || "dv.html";
  res.setHeader("Cross-Origin-Opener-Policy", "same-origin");
  res.setHeader("Cross-Origin-Embedder-Policy", "require-corp");
  res.setHeader("Content-Type", file.endsWith(".js") ? "text/javascript" : "text/html");
  if (file === "popout.html") return res.end("<!doctype html><title>popout</title><body></body>");
  try { res.end(readFileSync(dir + file)); } catch { res.statusCode = 404; res.end(); }
}).listen(0);
const port = server.address().port;

const flags = ["--enable-unsafe-webgpu", "--enable-features=Vulkan", "--use-angle=swiftshader", "--use-vulkan=swiftshader"];
const browser = await chromium.launch({ args: flags, channel: process.env.CH || undefined });
const context = await browser.newContext({ viewport: { width: 800, height: 500 } });
const page = await context.newPage();
const decoder = await context.newPage();
page.on("console", (m) => console.log("console:", m.text()));
page.on("pageerror", (e) => console.log("pageerror:", e.message));
await page.goto(`http://localhost:${port}/dv.html?mode=${mode}&renderer=${renderer}`);
console.log("mode", mode, "renderer", renderer, "isolated", await page.evaluate(() => state.isolated), "worker", JSON.stringify(await page.evaluate(() => ready)));

async function pixel(p) {
  const box = await p.evaluate(() => {
    const c = (window.opener?.state ?? window.state).canvas;
    if (c.ownerDocument !== document) return null;
    const r = c.getBoundingClientRect();
    return r.width < 2 || r.height < 2 ? null : { x: r.x, y: r.y, width: r.width, height: r.height };
  });
  if (!box) return "not visible here";
  await p.bringToFront();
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
  await wait(400);
  const f0 = await page.evaluate(() => count());
  await wait(300);
  const f1 = await page.evaluate(() => count());
  const info = await page.evaluate(() => ({
    connected: state.canvas.isConnected,
    doc: state.canvas.ownerDocument === document ? "main" : "other",
    size: [state.canvas.clientWidth, state.canvas.clientHeight],
    created: state.created.join(","),
    disposed: state.disposed.join(","),
  }));
  console.log(`${name}: frames +${f1 - f0}/300ms, pixel ${await pixel(p)}, ${JSON.stringify(info)}`);
}

await step("1 initial");
await page.evaluate(() => { state.api.addPanel({ id: "scene", component: "text", title: "Scene", position: { referencePanel: "viewport" } }); });
await step("2 another tab active in the viewport's group");
await page.evaluate(() => state.api.getPanel("viewport").api.setActive());
await step("3 viewport tab active again");
await page.evaluate(() => state.api.getPanel("viewport").api.moveTo({ group: state.api.getPanel("inspector").api.group, position: "center" }));
await step("4 moved into the Inspector's group");
await page.evaluate(() => state.api.getPanel("viewport").api.moveTo({ group: state.api.getPanel("inspector").api.group, position: "bottom" }));
await step("5 split to a new group below");
await page.evaluate(() => state.api.addFloatingGroup(state.api.getPanel("viewport"), { position: { left: 50, top: 50, width: 300, height: 200 } }));
await step("6 floating group");
await page.evaluate(() => state.api.getPanel("viewport").api.moveTo({ group: state.api.getPanel("console").api.group, position: "left" }));
await step("7 docked back");
console.log("  location", await page.evaluate(() => JSON.stringify(state.api.getPanel("viewport").api.group.api.location))); await page.evaluate(() => state.api.getPanel("viewport").api.group.api.maximize());
await step("8 maximized");
await page.evaluate(() => state.api.exitMaximizedGroup());
const json = await page.evaluate(() => JSON.stringify(state.api.toJSON()).length);
console.log("  toJSON length", json);

const popupPromise = context.waitForEvent("page");
const opened = await page.evaluate(() => state.api.addPopoutGroup(state.api.getPanel("viewport"), { popoutUrl: "/popout.html" }));
console.log("9 addPopoutGroup resolved", opened);
const popup = await popupPromise;
await popup.setViewportSize({ width: 400, height: 300 });
await step("9 popout window", popup);
await page.evaluate(() => state.api.getPanel("viewport").api.moveTo({ group: state.api.getPanel("console").api.group, position: "right" }));
await step("10 docked back from popout");

await browser.close();
server.close();
