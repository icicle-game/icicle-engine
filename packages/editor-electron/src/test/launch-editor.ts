import { fileURLToPath } from "node:url";
import type { Nullable, Optional } from "@icicle-engine/core";
import { _electron, type ElectronApplication, type Page } from "playwright";
import { electronTestArgs } from "../electron-test-args.ts";

const main = fileURLToPath(new URL("../electron-main.ts", import.meta.url));

/**
 * Opens `project` (the start screen without one) in the Editor the way `icicle-editor <project>`
 * does: its main process serves it from a utility process. `base` is the dev server's origin, once
 * the window shows the Editor page.
 */
export async function launchEditor(
  options: {
    project?: string;
    /** Added to the Editor page's query, such as `record&locale=en-US`. */
    pageQuery?: string;
    /** The user's config directory; the test file's own by default. */
    configDir?: string;
    /** The packaged binary; Electron on electron-main.ts by default. */
    executable?: string;
    args?: string[];
    /** Playwright emulates a light OS by default; `null` leaves the theme to the Shell. */
    colorScheme?: Nullable<"light" | "dark" | "no-preference">;
    /** Extra environment variables for the Electron process. */
    env?: Record<string, Optional<string>>;
  } = {},
): Promise<{ editor: ElectronApplication; page: Page; base: string }> {
  const {
    project,
    pageQuery,
    configDir,
    executable,
    args = electronTestArgs(),
    colorScheme,
    env,
  } = options;
  const launchEnv: Record<string, string> = {};
  for (const [k, v] of Object.entries({
    ...process.env,
    ...env,
    ...(configDir && { ICICLE_CONFIG_DIR: configDir }),
  })) {
    if (v !== undefined) launchEnv[k] = v;
  }
  const editor = await _electron.launch({
    ...(executable && { executablePath: executable }),
    ...(colorScheme !== undefined && { colorScheme }),
    args: [
      ...args,
      ...(pageQuery ? [`--page-query=${pageQuery}`] : []),
      ...(executable ? [] : [main]),
      ...(project ? [project] : []),
    ],
    env: launchEnv,
  });
  const page = await editor.firstWindow();
  // The window opens before its dev server listens.
  await page.waitForURL(/^http:/);
  return { editor, page, base: new URL(page.url()).origin };
}
