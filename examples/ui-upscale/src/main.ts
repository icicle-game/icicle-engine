import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;

await openProject({
  canvas: (_, window) => (window === "main" ? canvas : undefined),
});
await createInspectionClient(connect()).call("host.create_app", {
  appId: "main",
  mode: "play",
});
