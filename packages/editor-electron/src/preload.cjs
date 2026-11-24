// The Editor page's Shell channel to the main process: native dialogs, developer tools and the
// theme, never engine calls.
// CommonJS: a sandboxed preload cannot be an ES module.
const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("icicleShell", {
  pickScene: (purpose, text) => ipcRenderer.invoke("icicle-editor:pick-scene", purpose, text),
  toggleDevTools: () => ipcRenderer.send("icicle-editor:toggle-dev-tools"),
  setTheme: (theme) => ipcRenderer.send("icicle-editor:set-theme", theme),
});
