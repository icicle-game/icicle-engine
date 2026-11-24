// The Editor page's Shell channel to the main process: native dialogs, which Project the window
// shows, developer tools and the theme, never engine calls.
// CommonJS: a sandboxed preload cannot be an ES module.
const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("icicleShell", {
  pickScene: (purpose, text) => ipcRenderer.invoke("icicle-editor:pick-scene", purpose, text),
  // Picks a Project in a native dialog filtered to Project Manifests; resolves to its directory.
  pickProject: (text) => ipcRenderer.invoke("icicle-editor:pick-project", text), // ({ title, filterName })
  // Picks a directory, such as where to create a Project.
  pickFolder: (text) => ipcRenderer.invoke("icicle-editor:pick-folder", text), // ({ title })
  // Closes this Project's dev server and opens `dir` in this window; the start screen without one.
  openProject: (dir) => ipcRenderer.invoke("icicle-editor:open-project", dir),
  toggleDevTools: () => ipcRenderer.send("icicle-editor:toggle-dev-tools"),
  setTheme: (theme) => ipcRenderer.send("icicle-editor:set-theme", theme),
});
