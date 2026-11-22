/**
 * The Electron main process: one window on the Editor page of a Project's dev server. It holds no
 * World and speaks no protocol; the page does everything else. Run as `electron electron-main.ts <url>`.
 */
import { app, BrowserWindow } from "electron";

const url = new URL(process.argv.at(-1) ?? "");

// Chromium keeps only the last --enable-features, so ours joins any given on the command line.
// WebGPU on Linux needs Vulkan.
const features = [app.commandLine.getSwitchValue("enable-features"), "Vulkan"].filter(Boolean);
app.commandLine.appendSwitch("enable-features", features.join(","));
if (process.env.ICICLE_EDITOR_UNSAFE_WEBGPU === "1") {
  app.commandLine.appendSwitch("enable-unsafe-webgpu");
}

app.on("window-all-closed", () => app.quit());
// Not a top-level await: Electron becomes ready only after the main module has finished loading.
void app.whenReady().then(() => {
  const window = new BrowserWindow({ width: 1280, height: 800, title: "icicle editor" });
  const { webContents } = window;
  // The window shows the dev server and nothing else.
  webContents.on("will-navigate", (event, target) => {
    if (new URL(target).origin !== url.origin) event.preventDefault();
  });
  webContents.setWindowOpenHandler(() => ({ action: "deny" }));
  webContents.on("render-process-gone", () => webContents.reload());
  return window.loadURL(url.href);
});
