import { createApp, importPlugin } from "@icicle-engine/core";
import { nodeHost } from "../node-host.ts";

// A whole process: one Step of the swarm on a Task Pool of one Worker, then the App is disposed.
const swarm = { module: new URL("./swarm.ts", import.meta.url).href, export: "SwarmPlugin" };
const app = createApp({ plugins: [await importPlugin(swarm)], host: nodeHost(), workers: 1 });
await app.start();
app.step(1 / 60);
await app.dispose();
console.log(app.threads);
