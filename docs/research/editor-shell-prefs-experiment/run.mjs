// Serves web/ with Vite + the Solid plugin + virtual:dockview.css, then runs electron-main.mjs.
import { spawn } from "node:child_process";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";
import solid from "@solidjs/vite-plugin";
import { createServer } from "vite";

const here = fileURLToPath(new URL(".", import.meta.url));
const require = createRequire(import.meta.url);
const dockviewCss = {
  name: "dockview-css",
  resolveId: (s) => (s === "virtual:dockview.css" ? "\0virtual:dockview.css" : undefined),
  load(s) {
    if (s !== "\0virtual:dockview.css") return;
    const umd = require.resolve("dockview-core/dist/dockview-core.js");
    const css = /s\.textContent = ("(?:[^"\\]|\\.)*");/.exec(readFileSync(umd, "utf8"))[1];
    return JSON.parse(css);
  },
};
const server = await createServer({
  root: `${here}web`,
  configFile: false,
  logLevel: "warn",
  plugins: [dockviewCss, ...solid({ performanceTracks: false, refresh: false })],
  server: { host: "127.0.0.1", port: 0 },
});
await server.listen();
const url = server.resolvedUrls.local[0];
const electron = require("electron");
const extra = process.argv.slice(2);
const child = spawn(
  electron,
  ["--no-sandbox", "--ozone-platform=headless", ...extra, `${here}electron-main.mjs`, url],
  { stdio: "inherit" },
);
child.on("exit", async (code) => {
  await server.close();
  process.exit(code ?? 1);
});
