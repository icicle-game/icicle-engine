import { createRequire } from "node:module"; import { readFileSync, readdirSync } from "node:fs"; import { pathToFileURL } from "node:url";
const W = "/home/loki/Workspace/icicle-game/icicle-ecs-core"; const req = createRequire(W + "/package.json");
const { createServer } = await import(pathToFileURL(req.resolve("vite")).href); const pw = await import(pathToFileURL(req.resolve("playwright")).href);
const here = new URL(".", import.meta.url).pathname;
const [engine, iso, ...todo] = process.argv.slice(2);
const p = (process.env.ROOT ?? W) + "/packages/";
const smol = createRequire(p + "core/package.json").resolve("smol-toml");
const server = await createServer({ root: here, configFile: false, define: { __P: JSON.stringify(p) }, cacheDir: here + ".vite-" + engine + iso, logLevel: "error", resolve: { alias: [ ...(process.env.HOSTX ? [{ find: "@w/host-browser/src/host.ts", replacement: here + process.env.HOSTX }] : []), ...(process.env.ROOT ? ["core/src/commands.ts", "core/src/kernels.ts", "core/src/ecs-random.fixture.ts"].map((f) => ({ find: "@w/" + f, replacement: here + "stub.ts" })) : []),
  { find: /^@icicle-engine\/core\/protocol-client$/, replacement: p + "core/src/protocol-client.ts" }, { find: /^@icicle-engine\/([\w-]+)$/, replacement: p + "$1/src/index.ts" }, { find: /^@w\//, replacement: p }, { find: "node:crypto", replacement: here + "crypto-shim.ts" } ] },
  plugins: [{ name: "fix", enforce: "pre", transform(code, id) { if (process.env.FIX && id.includes("core/src/task-worker.ts")) return code.replace("rest = () => port1.postMessage(0);", "rest = () => setTimeout(rested, 0);"); } }, { name: "h", configureServer(s) { s.middlewares.use((q, r, n) => { delete q.headers["if-none-match"]; r.setHeader("Cross-Origin-Resource-Policy", "cross-origin"); if (iso === "iso") { r.setHeader("Cross-Origin-Opener-Policy", "same-origin"); r.setHeader("Cross-Origin-Embedder-Policy", "require-corp"); } n(); }); } }], optimizeDeps: { noDiscovery: true, include: [] }, server: { port: 0, hmr: false, ws: false, watch: null, fs: { strict: false }, headers: iso === "iso" ? { "Cross-Origin-Opener-Policy": "same-origin", "Cross-Origin-Embedder-Policy": "require-corp" } : {} } });
await server.listen(); const port = server.httpServer.address().port;
const b = await (pw.default ?? pw)[engine].launch(engine === "chromium" ? { args: ["--js-flags=--expose-gc"] } : {}); const page = await b.newPage(); page.on("console", (m) => !/[vV]ite|WebSocket|ws:|Embedder/.test(m.text()) && console.log("  [console]", m.type(), m.text().slice(0, 300))); page.on("pageerror", (e) => !/WebSocket/.test(e.message) && console.log("  [pageerror]", e.message));
page.on("crash", () => console.log("  [CRASH]"));
await page.goto(`http://localhost:${port}/`); 
await page.waitForFunction(() => window.ready || window.werr, null, { timeout: 60000 }); const we = await page.evaluate(() => window.werr); if (we) console.log("werr", we);
console.log(engine, b.version(), iso);
const kids = () => { const out = [process.pid]; for (let i = 0; i < out.length; i++) for (const d of readdirSync("/proc").filter((d) => /^\d+$/.test(d))) try { if (+readFileSync(`/proc/${d}/stat`, "utf8").split(") ")[1].split(" ")[1] === out[i]) out.push(+d); } catch {} return out.slice(1); };
const cpu = () => kids().reduce((n, p) => { try { const s = readFileSync(`/proc/${p}/stat`, "utf8").split(") ")[1].split(" "); return n + +s[11] + +s[12]; } catch { return n; } }, 0);
const mem = () => kids().map((p) => { try { const s = readFileSync(`/proc/${p}/status`, "utf8"); return [+(s.match(/VmSize:\s+(\d+)/)?.[1] ?? 0) / 2 ** 20 | 0, +(s.match(/VmRSS:\s+(\d+)/)?.[1] ?? 0) / 1024 | 0]; } catch { return [0, 0]; } }).sort((a, b) => b[0] - a[0])[0];
for (const t of todo) {
  let [where, name, arg] = t.split(":"); arg = arg ? JSON.parse(arg) : undefined;
  const t0 = Date.now();
  if (name === "cpu") { const c = cpu(); await new Promise((r) => setTimeout(r, 4000)); console.log("cpu % over 4 s", (cpu() - c) / 4); continue; }
  const r = await Promise.race([page.evaluate(([w, n, a]) => (w === "page" ? window.onPage : w === "mounts" ? window.onMounts : window.onWorker)(n, a), [where, name, arg]).catch((e) => "EVAL " + e.message.slice(0, 300)), new Promise((r) => setTimeout(() => r("TIMEOUT"), 120000))]);
  console.log(t, JSON.stringify(r), Date.now() - t0 + "ms", "max proc [VmGiB, RssMiB]", mem());
}
await b.close(); await server.close(); process.exit(0);
