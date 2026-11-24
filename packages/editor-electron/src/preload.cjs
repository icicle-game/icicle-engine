// The Editor page's Shell channel to the main process: native dialogs only, never engine calls.
// CommonJS: a sandboxed preload cannot be an ES module.
const { contextBridge, ipcRenderer } = require("electron");

contextBridge.exposeInMainWorld("icicleShell", {
  pickScene: (purpose, text) => ipcRenderer.invoke("icicle-editor:pick-scene", purpose, text),
});
