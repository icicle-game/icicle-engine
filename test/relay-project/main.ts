import { createInspectionClient, startScenePath } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";

// What an Editor page does on load: open the Project and create its Edit App on the start Scene.
const manifest = await openProject();
await createInspectionClient(connect()).call("host.create_app", {
  appId: "edit",
  mode: "edit",
  scene: startScenePath(manifest),
});
