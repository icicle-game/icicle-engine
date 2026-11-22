import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;

// Hosts the Project and runs its Game on the start Scene; agents reach it through the Relay.
try {
  const { startScene } = await openProject({ canvas: () => canvas });
  await createInspectionClient(connect()).call("host.create_app", {
    appId: "main",
    mode: "play",
    scene: startScene,
  });
  if (status) status.textContent = "Running.";
} catch (e) {
  if (status) status.textContent = String(e);
  throw e;
}
