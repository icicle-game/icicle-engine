/** What the Editor window shows when no Project is open: open one, or why the last one closed. */
import "../theme/theme.css";
import { render } from "@solidjs/web";
import { Show } from "solid-js";
import { locale, m } from "../i18n/i18n.ts";
import { editorTheme, type Theme } from "../theme/choice.ts";
import { themeCss } from "../theme/tokens.ts";
import { Banner } from "../ui/banner.tsx";
import { Button } from "../ui/button.tsx";
import { type UserFileStore, userFiles } from "../user-files.ts";

/** The Shell's calls the start screen makes. */
export interface StartShell {
  /** A Project picked by its Project Manifest in a native dialog: its directory, none if cancelled. */
  pickProject(text: { title: string; filterName: string }): Promise<string | undefined>;
  /** Shows `dir`'s Project in this window in place of the start screen. */
  openProject(dir: string): Promise<void>;
}

/** Why the start screen shows in place of the Project the Editor was to open. */
export type StartError =
  | { error: "not-a-project" | "old-project"; path: string }
  | { error: "server-exited"; code: number };

/** A name, the same in every language. */
const productName = "icicle editor";

const css = `
.icicle-start {
  position: fixed; inset: 0; display: flex; flex-direction: column; align-items: center;
  justify-content: center; gap: var(--space-12); background: var(--bg-frame);
}
.icicle-start h1 { margin: 0; font-size: var(--font-lg); font-weight: var(--weight-medium); }
.icicle-start .icicle-banner { max-width: 640px; }
`;

/** Shows the start screen in `root`, in the theme the user chose; without a Shell, it opens nothing. */
export function showStartScreen(
  root: HTMLElement,
  options: {
    shell?: StartShell | undefined;
    error?: StartError | undefined;
    userFiles: UserFileStore;
    /** Tells the Shell the theme, as the Editor does. */
    setTheme?: ((theme: Theme) => void) | undefined;
  },
): void {
  const { shell, error } = options;
  const doc = root.ownerDocument;
  doc.documentElement.lang = locale();
  void editorTheme(doc, userFiles(options.userFiles, console.warn), options.setTheme).load();
  async function open(shell: StartShell) {
    const dir = await shell.pickProject({
      title: m().start.pickProjectTitle,
      filterName: m().start.projectFilter,
    });
    if (dir) await shell.openProject(dir);
  }
  const message = (e: StartError) =>
    e.error === "server-exited"
      ? m().start.serverExited({ code: e.code })
      : e.error === "old-project"
        ? m().start.oldProject({ path: e.path })
        : m().start.notAProject({ path: e.path });
  render(
    () => (
      <main class="icicle-start">
        <style>
          {themeCss()}
          {css}
        </style>
        <h1 translate="no">{productName}</h1>
        <Show when={error}>{(e) => <Banner tone="error">{message(e())}</Banner>}</Show>
        <Show when={shell}>
          {(s) => (
            <Button variant="primary" onClick={() => void open(s())}>
              {m().start.openProject}
            </Button>
          )}
        </Show>
      </main>
    ),
    root,
  );
}
