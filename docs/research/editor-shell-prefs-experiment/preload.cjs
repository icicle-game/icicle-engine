const { contextBridge } = require("electron");
contextBridge.exposeInMainWorld("icicleShell", { hello: () => "hi" });
