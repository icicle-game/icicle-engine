import { type PickScene, startEditor } from "@icicle-engine/editor";
import { connect, openProject } from "@icicle-engine/host-browser";

// This page is the Project's Host; the Editor drives it only through Inspection clients.
const viewport = document.createElement("canvas");
await openProject({ canvas: (appId) => (appId === "edit" ? viewport : undefined) });
// The URL keeps the open Scene file, and after a crash, the main process adds `recover`.
const url = new URL(location.href);
// The preload's Shell channel; absent in a plain browser.
const shell = (window as { icicleShell?: { pickScene: PickScene } }).icicleShell;
startEditor(document.body, {
  connect,
  viewport,
  pickScene: shell?.pickScene,
  scene: url.searchParams.get("scene") ?? undefined,
  recover: url.searchParams.has("recover"),
  sceneChanged(path) {
    if (path === undefined) url.searchParams.delete("scene");
    else url.searchParams.set("scene", path);
    url.searchParams.delete("recover");
    history.replaceState(null, "", url);
  },
});
