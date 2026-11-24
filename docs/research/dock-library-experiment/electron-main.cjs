// Same experiment as run.mjs, in Electron: popout via window.open (allowed by setWindowOpenHandler), canvas moved into it.
const { app, BrowserWindow } = require("electron");
const { createServer } = require("node:http");
const { readFileSync } = require("node:fs");
const path = require("node:path");

const mode = process.env.MODE || "webgpu";
const server = createServer((req, res) => {
  const file = new URL(req.url, "http://x").pathname.slice(1) || "page.html";
  res.setHeader("Cross-Origin-Opener-Policy", "same-origin");
  res.setHeader("Cross-Origin-Embedder-Policy", "require-corp");
  res.setHeader("Content-Type", file.endsWith(".js") ? "text/javascript" : "text/html");
  try { res.end(readFileSync(path.join(__dirname, file))); } catch { res.statusCode = 404; res.end(); }
}).listen(0);

const wait = (ms) => new Promise((r) => setTimeout(r, ms));
let opener;
async function pixel(wc) {
  const rect = await opener.executeJavaScript(`(() => { const r = state.canvas.getBoundingClientRect(); return { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2), w: r.width }; })()`);
  if (rect.w < 2) return "not visible";
  const img = await wc.capturePage({ x: rect.x, y: rect.y, width: 1, height: 1 });
  const bmp = img.toBitmap();
  return bmp.length ? [bmp[2], bmp[1], bmp[0]].join(",") : "empty capture";
}

app.whenReady().then(async () => {
  const win = new BrowserWindow({ width: 400, height: 400, show: true });
  let child;
  opener = win.webContents;
  win.webContents.setWindowOpenHandler(() => ({ action: "allow", overrideBrowserWindowOptions: { width: 300, height: 300, show: true } }));
  win.webContents.on("did-create-window", (w) => { child = w; });
  await win.loadURL(`http://localhost:${server.address().port}/page.html?mode=${mode}`);
  const js = (s) => win.webContents.executeJavaScript(s);
  console.log("mode", mode, "isolated", await js("state.isolated"), "worker", JSON.stringify(await js("ready")));
  await wait(500);
  console.log("1 main:", await pixel(win.webContents), "then", (await wait(200), await pixel(win.webContents)));
  await js(`document.getElementById("b").append(state.canvas)`);
  await wait(300);
  console.log("2 moved in main:", await pixel(win.webContents));
  console.log("3 open popup:", await js(`(() => { window.pop = window.open("", "pop"); return String(!!pop && !!pop.document.body); })()`));
  await wait(500);
  console.log("  child BrowserWindow created:", !!child, "same renderer process:", child && child.webContents.getOSProcessId() === win.webContents.getOSProcessId());
  await js(`(() => { const host = pop.document.createElement("div"); host.style.cssText = "width:240px;height:180px"; pop.document.body.style.margin = "0"; pop.document.body.append(host); host.append(state.canvas); window.popRo = new pop.ResizeObserver((es) => { for (const e of es) state.resizes.push([e.contentRect.width, e.contentRect.height, "popup-realm RO"]); }); popRo.observe(state.canvas); })()`);
  const f0 = await js("count()");
  await wait(500);
  const f1 = await js("count()");
  console.log(`4 in popup: frames +${f1 - f0} in 500ms, pixel`, await pixel(child.webContents), "then", (await wait(200), await pixel(child.webContents)));
  console.log("  resizes:", JSON.stringify(await js("state.resizes")));
  await js(`document.getElementById("a").append(state.canvas)`);
  await wait(300);
  console.log("5 back in main:", await pixel(win.webContents), "then", (await wait(200), await pixel(win.webContents)));
  server.close();
  app.quit();
});
