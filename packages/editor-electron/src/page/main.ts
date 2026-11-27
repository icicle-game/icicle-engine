import type { Optional } from "@icicle-engine/core";
import {
  type LoggedCall,
  logCalls,
  matchLocale,
  type PickScene,
  parseLanguagePreference,
  type StartError,
  type StartProjects,
  type StartShell,
  setLocale,
  showStartScreen,
  startEditor,
  type Theme,
  type UserFileStore,
  userFiles,
  type Viewport,
} from "@icicle-engine/editor";
import { connect, openProject, writeProjectFile } from "@icicle-engine/host-browser";

// The URL keeps the open Scene file, and after a crash, the main process adds `recover`.
const url = new URL(location.href);
// With `record`, `icicleEditorCalls` holds every call the Editor makes, for an agent to replay.
const calls: Optional<LoggedCall[]> = url.searchParams.has("record") ? [] : undefined;
Object.assign(window, { icicleEditorCalls: calls });
// Next to the page, whatever its query.
const userFile = (name: string) => new URL(`user/${name}`, location.href);
// The dev server keeps them in the user's config directory.
const userFileStore: UserFileStore = {
  async load(name) {
    const response = await fetch(userFile(name), { cache: "no-store" });
    if (response.status === 404) return undefined;
    // A file there but not read must not be taken for none, and written over.
    if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
    return response.text();
  },
  async save(name, text) {
    const response = await fetch(userFile(name), { method: "PUT", body: text });
    if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
  },
};
// The Editor reports a settings.toml it can't read when it reads the theme there.
const settings = await userFiles(userFileStore, () => {}).read("settings.toml");
const language = {
  preference: parseLanguagePreference(settings.locale),
  system: navigator.languages,
};
// The UI's language: `?locale=` (en-XA for the pseudo locale), the user's, or the system's.
await setLocale(
  matchLocale([
    url.searchParams.get("locale"),
    language.preference === "system" ? null : language.preference,
    ...language.system,
  ]),
);
// The preload's Shell channel; absent in a plain browser.
const shell = (
  window as {
    icicleShell?: StartShell & {
      pickScene: PickScene;
      openProject(dir?: string): Promise<void>;
      toggleDevTools(): void;
      setTheme(theme: Theme): void;
    };
  }
).icicleShell;

if (url.searchParams.has("start")) {
  // No Project: the main process says why with `error` and what it names.
  const param = (name: string) => url.searchParams.get(name) ?? "";
  const error = param("error");
  const recentUrl = (path?: string) => {
    const target = new URL("recent", location.href);
    if (path !== undefined) target.searchParams.set("path", path);
    return target;
  };
  const projects: StartProjects = {
    async recent() {
      const response = await fetch(recentUrl(), { cache: "no-store" });
      if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
      return response.json();
    },
    async forget(path) {
      const response = await fetch(recentUrl(path), { method: "DELETE" });
      if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
    },
    async create(request) {
      const response = await fetch(new URL("new-project", location.href), {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(request),
      });
      const body: unknown = await response.json().catch(() => undefined);
      if (body && typeof body === "object" && ("dir" in body || "error" in body)) {
        return body as Awaited<ReturnType<StartProjects["create"]>>;
      }
      return { error: "failed", message: `${response.status} ${response.statusText}` };
    },
  };
  showStartScreen(document.body, {
    projects,
    shell,
    error: (error === "server-exited"
      ? { error, code: Number(param("code")) }
      : error === "not-a-project" || error === "old-project"
        ? { error, path: param("path") }
        : undefined) satisfies Optional<StartError>,
    userFiles: userFileStore,
    setTheme: shell?.setTheme,
  });
} else {
  // This page is the Project's Host; the Editor drives it only through Inspection clients.
  let viewport: Optional<Viewport>;
  // A Window the viewport has no place for renders to a texture of its own.
  await openProject({ canvas: (appId, window) => viewport?.canvas(appId, window) });
  // Kept with the Project, on this machine, like the Editor's other files under `.icicle/`.
  const layoutFile = ".icicle/editor/layout.toml";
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
    userFiles: userFileStore,
    language,
    // The dev server's page for it, the only window the Electron main process lets the page open.
    popoutUrl: new URL("popout.html", location.href).pathname,
    pickScene: shell?.pickScene,
    pickProject: shell?.pickProject,
    openProject: shell?.openProject,
    toggleDevTools: shell?.toggleDevTools,
    setTheme: shell?.setTheme,
    // The editor package reads no `navigator`: the page says which platform it runs on.
    platform: /^Mac/.test(navigator.platform) ? "mac" : "other",
    scene: url.searchParams.get("scene") ?? undefined,
    recover: url.searchParams.has("recover")
      ? true
      : async (path) => {
          const response = await fetch(new URL(path, location.origin), { cache: "no-store" });
          const html = response.headers.get("content-type")?.includes("text/html");
          return response.ok && !html;
        },
    sceneChanged(path) {
      if (path === undefined) url.searchParams.delete("scene");
      else url.searchParams.set("scene", path);
      url.searchParams.delete("recover");
      history.replaceState(null, "", url);
    },
  });
}
