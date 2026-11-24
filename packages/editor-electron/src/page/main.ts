import {
  type LoggedCall,
  logCalls,
  matchLocale,
  type PickScene,
  setLocale,
  startEditor,
  type Viewport,
} from "@icicle-engine/editor";
import { connect, openProject, writeProjectFile } from "@icicle-engine/host-browser";

// This page is the Project's Host; the Editor drives it only through Inspection clients.
let viewport: Viewport | undefined;
// The Viewport holds one canvas per App, so another Window renders to a texture of its own.
await openProject({
  canvas: (appId, window) => (window === "main" ? viewport?.canvas(appId) : undefined),
});
// The URL keeps the open Scene file, and after a crash, the main process adds `recover`.
const url = new URL(location.href);
// With `record`, `icicleEditorCalls` holds every call the Editor makes, for an agent to replay.
const calls: LoggedCall[] | undefined = url.searchParams.has("record") ? [] : undefined;
Object.assign(window, { icicleEditorCalls: calls });
// The UI's language: `?locale=` (en-XA for the pseudo locale), or else the browser's.
await setLocale(matchLocale([url.searchParams.get("locale"), ...navigator.languages]));
// The preload's Shell channel; absent in a plain browser.
const shell = (window as { icicleShell?: { pickScene: PickScene; toggleDevTools(): void } })
  .icicleShell;
// Kept with the Project, on this machine, like the Editor's other files under `.icicle/`.
const layoutFile = ".icicle/editor/layout.json";
viewport = startEditor(document.body, {
  connect: calls ? logCalls(connect, calls) : connect,
  layout: {
    async load() {
      const response = await fetch(new URL(layoutFile, location.origin), { cache: "no-store" });
      // No file comes back as a 404, or as the page that stands in for any path.
      const html = response.headers.get("content-type")?.includes("text/html");
      return response.ok && !html ? response.text() : undefined;
    },
    save: (text) => writeProjectFile(layoutFile, text),
  },
  pickScene: shell?.pickScene,
  toggleDevTools: shell?.toggleDevTools,
  // The editor package reads no `navigator`: the page says which platform it runs on.
  platform: /^Mac/.test(navigator.platform) ? "mac" : "other",
  scene: url.searchParams.get("scene") ?? undefined,
  recover: url.searchParams.has("recover"),
  sceneChanged(path) {
    if (path === undefined) url.searchParams.delete("scene");
    else url.searchParams.set("scene", path);
    url.searchParams.delete("recover");
    history.replaceState(null, "", url);
  },
});
