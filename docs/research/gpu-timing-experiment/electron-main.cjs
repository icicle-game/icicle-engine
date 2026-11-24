// electron electron-main.cjs <port> <label>
const { app, BrowserWindow } = require("electron");

const features = [app.commandLine.getSwitchValue("enable-features"), "Vulkan"].filter(Boolean);
app.commandLine.appendSwitch("enable-features", features.join(","));
if (process.env.ICICLE_EDITOR_UNSAFE_WEBGPU === "1") app.commandLine.appendSwitch("enable-unsafe-webgpu");

const port = process.argv.at(-2);
const label = process.argv.at(-1);
app.whenReady().then(async () => {
  const win = new BrowserWindow({ width: 1000, height: 700, show: true });
  await win.loadURL(`http://127.0.0.1:${port}/page.html`);
  const r = await win.webContents.executeJavaScript("window.__run()");
  const gpuInfo = await app.getGPUInfo("basic").catch(() => null);
  process.stdout.write(
    `${JSON.stringify({ label, electron: process.versions.electron, chrome: process.versions.chrome, args: process.argv.slice(1), ...r, gpuDevice: gpuInfo?.gpuDevice?.[0] })}\n`,
  );
  app.exit(0);
});
