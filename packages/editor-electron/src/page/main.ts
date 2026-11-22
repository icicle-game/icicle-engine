import { startEditor } from "@icicle-engine/editor";
import { connect, openProject } from "@icicle-engine/host-browser";

// This page is the Project's Host; the Editor drives it only through Inspection clients.
const viewport = document.createElement("canvas");
await openProject({ canvas: (appId) => (appId === "edit" ? viewport : undefined) });
startEditor(document.body, { connect, viewport });
