import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view") ?? undefined;
const show = (text: string) => {
  if (status) status.textContent = text;
};

// Hosts the Project and runs its Game on the start Scene; agents reach it through the Relay.
try {
  const manifest = await openProject({
    canvas: (_, window) => (window === "main" ? canvas : undefined),
  });
  await createInspectionClient(connect()).call("host.create_app", {
    appId: "main",
    mode: "play",
    scene: manifest.startScenePath,
  });
  canvas?.focus();
  show("With the picture focused, Up and Down change the size.");
} catch (e) {
  show(String(e));
  throw e;
}
