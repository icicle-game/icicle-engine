#!/usr/bin/env node
/**
 * `icicle-editor <projectDir> [electron switches…]`: serves the Project with the Editor page from a
 * dev server in this Node process, then opens it in an Electron window; closing the window stops both.
 */
import { spawn } from "node:child_process";
import { createRequire } from "node:module";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { editorPath, serveProject } from "./server.ts";

// `pnpm … dev -- <projectDir>` passes the `--` on.
const [dir = ".", ...switches] = process.argv.slice(2).filter((arg) => arg !== "--");
// Under `pnpm … dev`, the directory is relative to where pnpm was run.
const server = await serveProject(resolve(process.env.INIT_CWD ?? ".", dir));
const url = new URL(editorPath, String(server.resolvedUrls?.local[0])).href;
console.log(`Editor page: ${url}`);
const electron = createRequire(import.meta.url)("electron") as string;
const main = fileURLToPath(new URL("./electron-main.ts", import.meta.url));
spawn(electron, [...switches, main, url], { stdio: "inherit" }).on("exit", (code) => {
  void server.close().then(() => process.exit(code ?? 0));
});
