import type { Optional } from "@icicle-engine/core/protocol-client";
import { state } from "../state.ts";
import type { UserFiles } from "../user-files.ts";

export const themes = ["system", "dark", "light"] as const;
/** Which colors the Editor shows: the OS's preference, or dark or light whatever it prefers. */
export type Theme = (typeof themes)[number];

export interface EditorTheme {
  /** Reactive. */
  readonly get: () => Theme;
  /** Shows `theme`, tells the Shell, and keeps it in `settings.toml`. */
  choose(theme: Theme): Promise<void>;
  /** Shows the theme `settings.toml` names: dark where it names none it knows. */
  load(): Promise<void>;
}

/**
 * The theme of the Editor on `doc`, shown as `data-theme` on its root element, and none to follow
 * the OS. `setTheme` tells the Shell, so that what it draws natively follows.
 */
export function editorTheme(
  doc: Document,
  prefs: UserFiles,
  setTheme: Optional<(theme: Theme) => void>,
): EditorTheme {
  const current = state<Theme>("dark");
  const show = (theme: Theme) => {
    current.set(theme);
    if (theme === "system") doc.documentElement.removeAttribute("data-theme");
    else doc.documentElement.dataset.theme = theme;
    setTheme?.(theme);
  };
  return {
    get: current.get,
    choose(theme) {
      show(theme);
      return prefs.update("settings.toml", (settings) => {
        settings.theme = theme;
      });
    },
    async load() {
      const { theme } = await prefs.read("settings.toml");
      show(themes.find((t) => t === theme) ?? "dark");
    },
  };
}
