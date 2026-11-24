/**
 * The Electron main process: one window on the Editor page of a Project's dev server, with the
 * popout windows its Dock opens, and the native dialogs that pick its Scene files, its developer
 * tools and its native theme. It holds no World, speaks no
 * protocol and reads or writes no file; the page does everything else. Run as `electron electron-main.ts <url>`, with
 * the Project directory in ICICLE_EDITOR_PROJECT (the current directory by default).
 */
import { isAbsolute, relative } from "node:path";
import { fileURLToPath } from "node:url";
import {
  app,
  BrowserWindow,
  dialog,
  ipcMain,
  Menu,
  nativeTheme,
  screen,
  type WebContents,
} from "electron";
import { onScreen, popoutOpen } from "./popout-window.ts";

const url = new URL(process.argv.at(-1) ?? "");
const project = process.env.ICICLE_EDITOR_PROJECT ?? process.cwd();

// Chromium keeps only the last --enable-features, so ours joins any given on the command line.
// WebGPU on Linux needs Vulkan.
const features = [app.commandLine.getSwitchValue("enable-features"), "Vulkan"].filter(Boolean);
app.commandLine.appendSwitch("enable-features", features.join(","));
if (process.env.ICICLE_EDITOR_UNSAFE_WEBGPU === "1") {
  app.commandLine.appendSwitch("enable-unsafe-webgpu");
}

// The page's Shell channel: a Scene file picked in a native dialog, as a Project path. The page
// gives the dialog's text in its own language, and says what a file outside the Project means.
ipcMain.handle(
  "icicle-editor:pick-scene",
  async (event, purpose: "open" | "save", text: { title: string; filter: string }) => {
    const window = BrowserWindow.fromWebContents(event.sender);
    if (!window) return undefined;
    const options = {
      title: String(text.title),
      defaultPath: project,
      filters: [{ name: String(text.filter), extensions: ["json"] }],
    };
    const picked =
      purpose === "open"
        ? (await dialog.showOpenDialog(window, { ...options, properties: ["openFile"] }))
            .filePaths[0]
        : (await dialog.showSaveDialog(window, options)).filePath;
    if (!picked) return undefined;
    const path = relative(project, picked);
    if (path.startsWith("..") || isAbsolute(path)) return { outside: picked };
    return { path: path.split("\\").join("/") };
  },
);

ipcMain.on("icicle-editor:toggle-dev-tools", (event) => event.sender.toggleDevTools());

// The page has its own menus and key chords. macOS keeps the system's App, Edit and Window menus:
// copy and paste in text fields and the system's own chords go through them.
Menu.setApplicationMenu(
  process.platform === "darwin"
    ? Menu.buildFromTemplate([{ role: "appMenu" }, { role: "editMenu" }, { role: "windowMenu" }])
    : null,
);
// The native title bar, menus and the page's `prefers-color-scheme` follow the page's theme: dark
// until the page reads the one the user chose.
nativeTheme.themeSource = "dark";
ipcMain.on("icicle-editor:set-theme", (_, theme: unknown) => {
  if (theme === "system" || theme === "dark" || theme === "light") nativeTheme.themeSource = theme;
});

app.on("window-all-closed", () => app.quit());
// Not a top-level await: Electron becomes ready only after the main module has finished loading.
void app.whenReady().then(() => {
  const window = new BrowserWindow({
    width: 1280,
    height: 800,
    // Below it the viewport and the panels beside it no longer all fit.
    minWidth: 960,
    minHeight: 600,
    title: "icicle editor",
    webPreferences: { preload: fileURLToPath(new URL("./preload.cjs", import.meta.url)) },
  });
  const { webContents } = window;
  // The window shows the dev server and nothing else, and so do the Dock's popout windows.
  const sameOrigin = (contents: WebContents) =>
    contents.on("will-navigate", (event, target) => {
      if (new URL(target).origin !== url.origin) event.preventDefault();
    });
  sameOrigin(webContents);
  webContents.setWindowOpenHandler(({ url: target }) => popoutOpen(target, url));
  webContents.on("did-create-window", (popout) => {
    sameOrigin(popout.webContents);
    popout.webContents.setWindowOpenHandler(() => ({ action: "deny" }));
    // A Layout saved with a display since gone would open it out of sight.
    const workAreas = screen.getAllDisplays().map((d) => d.workArea);
    popout.setBounds(onScreen(popout.getBounds(), workAreas, window.getBounds()));
  });
  // The page offers to recover its World when loaded with `recover`.
  webContents.on("render-process-gone", () => {
    const page = new URL(webContents.getURL() || url.href);
    page.searchParams.set("recover", "");
    void webContents.loadURL(page.href);
  });
  return window.loadURL(url.href);
});
