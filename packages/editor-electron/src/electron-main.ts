/**
 * The Electron main process: one window on the Editor page, with the popout windows its Dock
 * opens, the Project's dev server in a utility process it forks, the native dialogs the page asks
 * for and its native theme. It holds no World, speaks no protocol and reads or writes no Project
 * file; the page does everything else. Run as `electron electron-main.ts [<projectDir>]`, or
 * packaged as `icicle-editor [<projectDir>]`; without a Project, the window shows the start screen.
 */
import { mkdirSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, isAbsolute, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import type { Optional } from "@icicle-engine/core";
import {
  app,
  BrowserWindow,
  dialog,
  ipcMain,
  Menu,
  nativeTheme,
  screen,
  type UtilityProcess,
  utilityProcess,
  type WebContents,
} from "electron";
import { editorUrl, projectArg, type StartReason } from "./open-project.ts";
import { onScreen, popoutOpen } from "./popout-window.ts";
import type { FromServer, ToServer } from "./server-process.ts";
import { userConfigDir } from "./user-dir.ts";

const configDir = join(userConfigDir(process.env, process.platform, homedir()), "editor");
// Chromium's own data sits beside the user's Editor files, the same in development and packaged.
app.setPath("userData", join(configDir, "electron"));
// The start screen's dev server serves this empty directory.
const startRoot = join(configDir, "start");
const serverProcess = fileURLToPath(new URL("./server-process.ts", import.meta.url));
// `--page-query=<query>`, such as `record&locale=en-US`, is added to the page's query.
const pageQuery = app.commandLine.getSwitchValue("page-query");

// Chromium keeps only the last --enable-features, so ours joins any given on the command line.
// WebGPU on Linux needs Vulkan.
const features = [app.commandLine.getSwitchValue("enable-features"), "Vulkan"].filter(Boolean);
app.commandLine.appendSwitch("enable-features", features.join(","));
// GPU timestamps to the nanosecond, not rounded to 100 µs: the Editor shows GPU frame and pass
// times, and it loads only its Project's own pages, so coarse timers protect nothing. Joined like
// --enable-features.
const dawnOff = [app.commandLine.getSwitchValue("disable-dawn-features"), "timestamp_quantization"];
app.commandLine.appendSwitch("disable-dawn-features", dawnOff.filter(Boolean).join(","));
// Unsafe WebGPU features stay on unless ICICLE_EDITOR_UNSAFE_WEBGPU=0 turns them off: the Editor
// loads only its Project's own pages, so a T2-capable GPU uses the same Capability Tier as tests.
if (process.env.ICICLE_EDITOR_UNSAFE_WEBGPU !== "0") {
  app.commandLine.appendSwitch("enable-unsafe-webgpu");
}

let window: Optional<BrowserWindow>;
/** The dev server's utility process, while the main process has not asked it to close. */
let server: Optional<UtilityProcess>;
/** The open Project's directory; undefined on the start screen. */
let project: Optional<string>;
/** The origin of the dev server the window shows. */
let origin: Optional<string>;
/**
 * Start screen servers in a row that exited unasked once they had answered. One the Editor closed
 * as it asked, as when a Project opens, starts the count over.
 */
let startCrashes = 0;

/**
 * Closes the current dev server, which removes the Project's Endpoint File, then serves `dir` and
 * shows its Editor page; without `dir`, or when it is no Project, the start screen (and why).
 */
async function openProject(dir: Optional<string>, start: StartReason = {}): Promise<void> {
  await closeServer();
  if (!dir) mkdirSync(startRoot, { recursive: true });
  const child = utilityProcess.fork(serverProcess, dir ? [dir] : [startRoot, "--start"], {
    serviceName: "icicle-dev-server",
    stdio: "inherit",
  });
  server = child;
  let answered = false;
  child.on("exit", (code) => {
    if (server !== child) return;
    server = undefined;
    // Not asked to close: the window goes back to the start screen, on a new server, and says so.
    if (dir || (answered && ++startCrashes <= 3))
      return void openProject(undefined, { error: "server-exited", code });
    // A start screen's server that never answered, or that keeps dying, would only fail again.
    dialog.showErrorBox("icicle editor", `The start screen's server exited with code ${code}.`);
    app.quit();
  });
  const reply = await new Promise<FromServer>((resolve) => child.once("message", resolve));
  answered = true;
  if (reply.type === "not-a-project") {
    const error = reply.old ? "old-project" : "not-a-project";
    return openProject(undefined, { error, path: reply.dir });
  }
  project = dir;
  origin = reply.origin;
  await window?.loadURL(editorUrl(reply.origin, dir ? undefined : start, pageQuery));
}

/** Asks the dev server to close, and kills it when it has not exited in 5 s. */
async function closeServer(): Promise<void> {
  const child = server;
  server = undefined;
  // An exited utility process has no pid.
  if (child?.pid === undefined) return;
  startCrashes = 0;
  const exited = new Promise((resolve) => child.once("exit", resolve));
  child.postMessage({ type: "close" } satisfies ToServer);
  const timer = setTimeout(() => child.kill(), 5000);
  await exited;
  clearTimeout(timer);
}

// The page's Shell channel: a Scene file picked in a native dialog, as a Project path. The page
// gives the dialog's text in its own language, and says what a file outside the Project means.
ipcMain.handle(
  "icicle-editor:pick-scene",
  async (event, purpose: "open" | "save", text: { title: string; filter: string }) => {
    const window = BrowserWindow.fromWebContents(event.sender);
    if (!window || !project) return undefined;
    const options = {
      title: String(text.title),
      defaultPath: project,
      filters: [{ name: String(text.filter), extensions: ["iscene"] }],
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

// A Project picked by its Project Manifest, as the directory it is in.
ipcMain.handle(
  "icicle-editor:pick-project",
  async (event, text: { title: string; filterName: string }) => {
    const window = BrowserWindow.fromWebContents(event.sender);
    if (!window) return undefined;
    const { filePaths } = await dialog.showOpenDialog(window, {
      title: String(text.title),
      properties: ["openFile"],
      filters: [{ name: String(text.filterName), extensions: ["iproject"] }],
    });
    return filePaths[0] && dirname(filePaths[0]);
  },
);

ipcMain.handle("icicle-editor:pick-folder", async (event, text: { title: string }) => {
  const window = BrowserWindow.fromWebContents(event.sender);
  if (!window) return undefined;
  const { filePaths } = await dialog.showOpenDialog(window, {
    title: String(text.title),
    properties: ["openDirectory", "createDirectory"],
  });
  return filePaths[0];
});

// Another Project, or the start screen without one; anything else from the page is ignored. Not
// awaited: the page that asked is replaced.
ipcMain.handle("icicle-editor:open-project", (_, dir: unknown) => {
  if (dir === undefined || (typeof dir === "string" && isAbsolute(dir))) void openProject(dir);
});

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
// The dev server closes first, so that the Project's Endpoint File goes with it.
app.on("before-quit", (event) => {
  if (!server) return;
  event.preventDefault();
  void closeServer().then(() => app.quit());
});
// Not a top-level await: Electron becomes ready only after the main module has finished loading.
void app.whenReady().then(() => {
  window = new BrowserWindow({
    width: 1280,
    height: 800,
    // Below it the viewport and the panels beside it no longer all fit.
    minWidth: 960,
    minHeight: 600,
    title: "icicle editor",
    // Linux shows it on the window and in the taskbar; Windows takes the exe's own.
    icon: fileURLToPath(new URL("../assets/icon.png", import.meta.url)),
    webPreferences: { preload: fileURLToPath(new URL("./preload.cjs", import.meta.url)) },
  });
  const { webContents } = window;
  // The window shows the current dev server and nothing else, and so do the Dock's popout windows.
  const sameOrigin = (contents: WebContents) =>
    contents.on("will-navigate", (event, target) => {
      if (new URL(target).origin !== origin) event.preventDefault();
    });
  sameOrigin(webContents);
  webContents.setWindowOpenHandler(({ url: target }) =>
    origin ? popoutOpen(target, new URL(origin)) : { action: "deny" },
  );
  const main = window;
  webContents.on("did-create-window", (popout) => {
    sameOrigin(popout.webContents);
    popout.webContents.setWindowOpenHandler(() => ({ action: "deny" }));
    // A Layout saved with a display since gone would open it out of sight.
    const workAreas = screen.getAllDisplays().map((d) => d.workArea);
    popout.setBounds(onScreen(popout.getBounds(), workAreas, main.getBounds()));
  });
  // The page offers to recover its World when loaded with `recover`.
  webContents.on("render-process-gone", () => {
    const page = new URL(webContents.getURL());
    page.searchParams.set("recover", "");
    void webContents.loadURL(page.href);
  });
  const cwd = process.env.INIT_CWD ?? process.cwd();
  return openProject(projectArg(process.argv, process.defaultApp, cwd));
});
