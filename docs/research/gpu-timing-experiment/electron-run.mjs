// node electron-run.mjs <electronBinary> <label> [switches...]
import { spawn } from "node:child_process";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { serve } from "./serve.mjs";

const dir = dirname(fileURLToPath(import.meta.url));
const [bin, label, ...switches] = process.argv.slice(2);
const server = await serve(18766);
const child = spawn(bin, [...switches, join(dir, "electron-main.cjs"), "18766", label], {
  stdio: ["ignore", "pipe", "ignore"],
  env: process.env,
});
let out = "";
child.stdout.on("data", (d) => (out += d));
const timer = setTimeout(() => child.kill("SIGKILL"), 110_000);
child.on("exit", () => {
  clearTimeout(timer);
  const line = out.split("\n").find((l) => l.startsWith("{"));
  console.log(line ?? JSON.stringify({ label, failed: true }));
  server.close();
});
