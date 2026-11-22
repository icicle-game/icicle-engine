import { openProject } from "@icicle-engine/host-browser";

// The Project's Host with no Editor and no App: agents create and drive its Apps through the
// Relay. Each App presents to a canvas of its own, as in the Editor's viewport.
await openProject({
  canvas: () => document.body.appendChild(document.createElement("canvas")),
});
