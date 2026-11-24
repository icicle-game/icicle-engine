// Drives the popout experiment and prints what it found as JSON.
import { fileURLToPath } from "node:url";
import { inflateSync } from "node:zlib";
import { app, BrowserWindow, nativeTheme } from "electron";

const url = new URL(process.argv.at(-1));
const out = { versions: { electron: process.versions.electron, chrome: process.versions.chrome } };
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
const js = (wc, code) => wc.executeJavaScript(code, true);
const exp = (wc, code) => js(wc, `(async () => { const exp = window.exp; return ${code}; })()`);

async function cdp(wc) {
  if (!wc.debugger.isAttached()) wc.debugger.attach("1.3");
  return (method, params) => wc.debugger.sendCommand(method, params);
}
// Trusted input through the DevTools protocol, as Playwright sends it.
async function click(wc, { x, y }) {
  const send = await cdp(wc);
  await send("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
  await send("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", clickCount: 1 });
  await send("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", clickCount: 1 });
  await wait(150);
}
async function type(wc, text) {
  const send = await cdp(wc);
  for (const ch of text) {
    const code = `Key${ch.toUpperCase()}`;
    await send("Input.dispatchKeyEvent", { type: "keyDown", key: ch, code, text: ch, windowsVirtualKeyCode: ch.toUpperCase().charCodeAt(0) });
    await send("Input.dispatchKeyEvent", { type: "keyUp", key: ch, code, windowsVirtualKeyCode: ch.toUpperCase().charCodeAt(0) });
  }
  await wait(150);
}

let openPolicy = "deny";
const children = [];

app.on("window-all-closed", () => {});
app.whenReady().then(async () => {
  try {
    const win = new BrowserWindow({
      width: 1000,
      height: 700,
      show: true,
      webPreferences: { preload: fileURLToPath(new URL("./preload.cjs", import.meta.url)) },
    });
    const wc = win.webContents;
    wc.setWindowOpenHandler(({ url: target, frameName, features }) => {
      out.openRequests ??= [];
      out.openRequests.push({ target, frameName, features, policy: openPolicy });
      const t = new URL(target);
      if (openPolicy === "allow" && t.origin === url.origin && t.pathname === "/popout.html") {
        return {
          action: "allow",
          overrideBrowserWindowOptions: { autoHideMenuBar: true, backgroundColor: "#1c1c1c" },
        };
      }
      return { action: "deny" };
    });
    wc.on("did-create-window", (child, details) => {
      children.push(child);
      out.childOptions ??= [];
      out.childOptions.push({
        url: details.url,
        frameName: details.frameName,
        webPreferences: details.options.webPreferences,
        width: details.options.width,
        height: details.options.height,
      });
    });
    wc.on("console-message", (e) => {
      if (e.level === "error" || e.level === "warning") (out.console ??= []).push(e.message);
    });
    await win.loadURL(url.href);
    for (let i = 0; i < 100 && !(await js(wc, "!!window.exp?.ready")); i++) await wait(100);

    // 0. Input reaches the main window at all?
    await js(wc, `window.__dbg = []; for (const t of ["pointerdown","mousedown","click","keydown"]) document.addEventListener(t, (e) => __dbg.push(t + " " + (e.target.id || e.target.tagName)), true);`);
    const r0 = await exp(wc, "exp.rect('a', 'button')");
    out.mainProbe = { rect: r0, hit: await js(wc, `document.elementFromPoint(${r0.x}, ${r0.y})?.id || document.elementFromPoint(${r0.x}, ${r0.y})?.tagName`), size: win.getContentSize(), inner: await js(wc, "[innerWidth, innerHeight]") };
    win.focus(); wc.focus();
    await click(wc, r0);
    out.mainProbe.events = await js(wc, "__dbg");
    out.mainProbe.counters = await exp(wc, "JSON.parse(JSON.stringify(exp.counters))");

    // 1. The current Editor's handler: deny.
    out.deny = {
      result: await exp(wc, "exp.popout('a')"),
      failures: await exp(wc, "exp.failures"),
      location: await exp(wc, "exp.location('a')"),
    };

    // 2. Allow same-origin /popout.html.
    openPolicy = "allow";
    out.popoutResult = await exp(wc, "exp.popout('a')");
    await wait(500);
    const child = children.at(-1);
    out.afterPopout = {
      popouts: await exp(wc, "exp.popouts()"),
      location: await exp(wc, "exp.location('a')"),
      contentDoc: await exp(wc, "exp.contentDoc('a')"),
      events: await exp(wc, "exp.popoutEvents"),
      snapshot: await exp(wc, "exp.snapshot('a')"),
      log: await exp(wc, "exp.log"),
      childUrl: child?.webContents.getURL(),
      childTitle: child?.getTitle(),
      sameRendererProcess: child?.webContents.getOSProcessId() === wc.getOSProcessId(),
    };

    // 3. Input before any fix: Solid's delegation is on the main root.
    const cwc = child.webContents;
    child.focus();
    cwc.focus();
    await click(cwc, await exp(wc, "exp.rect('a', 'button')"));
    await click(cwc, await exp(wc, "exp.rect('a', 'input')"));
    await type(cwc, "ab");
    out.beforeFix = {
      counters: await exp(wc, "JSON.parse(JSON.stringify(exp.counters))"),
      snapshot: await exp(wc, "exp.snapshot('a')"),
      focusedWindowIsChild: BrowserWindow.getFocusedWindow() === child,
    };

    // 4. The fix: register the popout body as a delegated root, keymap on its document.
    await exp(wc, "exp.fix('a')");
    await click(cwc, await exp(wc, "exp.rect('a', 'button')"));
    await click(cwc, await exp(wc, "exp.rect('a', 'input')"));
    await type(cwc, "cd");
    out.afterFix = {
      counters: await exp(wc, "JSON.parse(JSON.stringify(exp.counters))"),
      snapshot: await exp(wc, "exp.snapshot('a')"),
      realm: await exp(wc, "JSON.parse(JSON.stringify(exp.realm))"),
    };

    // 5. Reactivity from the main window, theme change after popout, Portal opened in the popout.
    await exp(wc, "exp.tick()");
    await exp(wc, "exp.setTheme('light')");
    await click(cwc, await exp(wc, "exp.rect('a', '#portal-a')"));
    await wait(100);
    out.afterThemeTickPortal = await exp(wc, "exp.snapshot('a')");

    // 6. ResizeObserver from either realm, on resizing the popout window.
    await exp(wc, "exp.observe('a')");
    await wait(300);
    const before = await exp(wc, "exp.ro()");
    child.setSize(700, 500);
    await wait(800);
    out.resizeObserver = { before, after: await exp(wc, "exp.ro()") };

    // 7. Serialization while popped out.
    const json = await exp(wc, "exp.toJSON()");
    out.serializedPopoutGroups = json.popoutGroups;

    // 8. The canvas panel, its OffscreenCanvas painted by a worker, popped out.
    // One pixel of a page through the DevTools protocol, as [r, g, b].
    const pixel = async (target, at) => {
      const send = await cdp(target);
      const { data } = await send("Page.captureScreenshot", {
        format: "png",
        clip: { x: at.x, y: at.y, width: 1, height: 1, scale: 1 },
      });
      const png = Buffer.from(data, "base64");
      const idat = [];
      for (let pos = 8; pos < png.length; ) {
        const n = png.readUInt32BE(pos);
        if (png.toString("latin1", pos + 4, pos + 8) === "IDAT") idat.push(png.subarray(pos + 8, pos + 8 + n));
        pos += 12 + n;
      }
      return [...inflateSync(Buffer.concat(idat)).subarray(1, 4)];
    };
    const inMain = await exp(wc, "exp.rect('canvas', '#offscreen')");
    out.canvasHit = { inMain, hit: await js(wc, `document.elementFromPoint(${inMain.x}, ${inMain.y})?.id`), frames: await exp(wc, "exp.realm.workerFrames") };
    const cap = async (target, at) => {
      const img = await target.capturePage({ x: at.x, y: at.y, width: 1, height: 1 });
      const b = img.toBitmap();
      return [b[2], b[1], b[0]];
    };
    out.plainMain = await cap(wc, await exp(wc, "exp.rect('canvas', '#plain')")).catch(String);
    out.capturePageMain = [await cap(wc, inMain).catch(String)];
    await wait(300);
    out.capturePageMain.push(await cap(wc, inMain).catch(String));
    const m1 = await pixel(wc, inMain).catch(String);
    await wait(300);
    const m2 = await pixel(wc, inMain).catch(String);
    out.canvasPopout = await exp(wc, "exp.popout('canvas')");
    await wait(800);
    const cchild = children.at(-1);
    const r = await exp(wc, "exp.rect('canvas', '#offscreen')");
    const f1 = await exp(wc, "exp.realm.workerFrames");
    const p1 = await pixel(cchild.webContents, r).catch(String);
    await wait(300);
    const p2 = await pixel(cchild.webContents, r).catch(String);
    out.capturePagePopout = [await cap(cchild.webContents, r).catch(String)];
    await wait(300);
    out.capturePagePopout.push(await cap(cchild.webContents, r).catch(String));
    const f2 = await exp(wc, "exp.realm.workerFrames");
    out.canvas = {
      where: await exp(wc, "exp.contentDoc('canvas')"),
      workerFrames: [f1, f2],
      mainPixels: [m1, m2],
      popoutPixels: [p1, p2],
    };

    // 9. The user closes the popout window of 'a'.
    child.close();
    await wait(800);
    out.afterClose = {
      popouts: await exp(wc, "exp.popouts()"),
      location: await exp(wc, "exp.location('a')"),
      contentDoc: await exp(wc, "exp.contentDoc('a')"),
      events: await exp(wc, "exp.popoutEvents"),
      log: await exp(wc, "exp.log"),
      snapshot: await exp(wc, "exp.snapshot('a')"),
    };
    win.focus();
    wc.focus();
    const countersBefore = await exp(wc, "JSON.parse(JSON.stringify(exp.counters))");
    await click(wc, await exp(wc, "exp.rect('a', 'button')"));
    out.afterCloseClick = {
      before: countersBefore["solid-click-a"],
      after: (await exp(wc, "JSON.parse(JSON.stringify(exp.counters))"))["solid-click-a"],
    };

    // 10. Restoring a Layout that holds a popout, with no user gesture.
    const windowsBefore = BrowserWindow.getAllWindows().length;
    out.restore = {
      popouts: await exp(wc, `exp.restore(${JSON.stringify(json)})`),
      windowsBefore,
      windowsAfter: BrowserWindow.getAllWindows().length,
      log: await exp(wc, "exp.log"),
      contentDoc: await exp(wc, "exp.contentDoc('a')"),
      snapshot: await exp(wc, "exp.snapshot('a')"),
    };

    // 11. Closing the main window takes the popouts with it.
    const open = () => BrowserWindow.getAllWindows().filter((w) => !w.isDestroyed()).length;
    // 12. nativeTheme drives prefers-color-scheme in every window, the popout too.
    const mq = (target) => js(target, "matchMedia('(prefers-color-scheme: dark)').matches");
    const pop = children.at(-1).webContents;
    out.nativeTheme = { system: { shouldUseDark: nativeTheme.shouldUseDarkColors, main: await mq(wc), popout: await mq(pop) } };
    await js(wc, `window.__mqChanges = 0; matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => __mqChanges++);`);
    for (const source of ["dark", "light"]) {
      nativeTheme.themeSource = source;
      await wait(300);
      out.nativeTheme[source] = { shouldUseDark: nativeTheme.shouldUseDarkColors, main: await mq(wc), popout: await mq(pop) };
    }
    out.nativeTheme.changeEvents = await js(wc, "__mqChanges");
    out.beforeMainClose = open();
    win.close();
    await wait(800);
    out.afterMainClose = open();
  } catch (e) {
    out.error = String(e?.stack ?? e);
  }
  console.log(`RESULT ${JSON.stringify(out, null, 2)}`);
  app.exit(0);
});
