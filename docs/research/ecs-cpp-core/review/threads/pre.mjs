import { isMainThread } from "node:worker_threads";
if (process.env.NW === "all" || (process.env.NW === "app" && isMainThread)) globalThis.ICICLE_NO_WASM = true;
if (process.env.NW === "workers" && !isMainThread) { const M = WebAssembly.Module; globalThis.WebAssembly.Module = new Proxy(M, { construct(t, a) { const m = new t(...a); if (M.exports(m).some((e) => e.name === "learnList")) throw new Error("CSP"); return m; } }); }
