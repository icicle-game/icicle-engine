/**
 * The Editor's dev server, in an Electron utility process the main process forks with the Project
 * directory (`<dir>`), or with `<dir> --start` for the start screen's server on an empty directory.
 */
// The engine's own `@icicle-engine/*` imports resolve through these hooks; utilityProcess ignores
// --import, and static imports are resolved before any module body runs, so the rest is dynamic.
import "./engine-hooks.ts";
import { homedir } from "node:os";
import { join } from "node:path";

/** From the Editor's main process to its dev server's utility process. */
export type ToServer = { type: "close" };
/** From the dev server's utility process to the main process; the first message answers the fork. */
export type FromServer =
  | { type: "listening"; origin: string }
  | { type: "not-a-project"; dir: string; old: boolean };

const [root = "", flag] = process.argv.slice(2);
const { prepareProject, projectDirState, serveProject } = await import("./server.ts");
const { userConfigDir } = await import("./user-dir.ts");
const send = (message: FromServer) => process.parentPort.postMessage(message);

const state = flag === "--start" ? "project" : projectDirState(root);
if (state !== "project") {
  // No Vite and no file watching on a directory that is no Project, such as the home directory.
  send({ type: "not-a-project", dir: root, old: state === "old" });
  process.exit(0);
}
if (flag !== "--start") {
  // The directory of the user's own Editor files the dev server takes by default: this process
  // has the main process's environment.
  const userDir = join(userConfigDir(process.env, process.platform, homedir()), "editor");
  await prepareProject(root, userDir);
}
const server = await serveProject(root);
process.parentPort.on("message", async ({ data }: { data: ToServer }) => {
  if (data.type !== "close") return;
  // Closing the server removes the Project's Endpoint File.
  await server.close();
  process.exit(0);
});
send({ type: "listening", origin: new URL(String(server.resolvedUrls?.local[0])).origin });
