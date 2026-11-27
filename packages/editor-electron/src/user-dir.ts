import { posix, win32 } from "node:path";
import type { Optional } from "@icicle-engine/core";

/**
 * The user's icicle config directory, for files that follow the user rather than a Project:
 * `ICICLE_CONFIG_DIR` when set, else where the platform keeps an application's settings.
 */
export function userConfigDir(
  env: Readonly<Record<string, Optional<string>>>,
  platform: NodeJS.Platform,
  home: string,
): string {
  if (env.ICICLE_CONFIG_DIR) return env.ICICLE_CONFIG_DIR;
  if (platform === "win32")
    return win32.join(env.APPDATA || win32.join(home, "AppData", "Roaming"), "icicle");
  if (platform === "darwin") return posix.join(home, "Library", "Application Support", "icicle");
  return posix.join(env.XDG_CONFIG_HOME || posix.join(home, ".config"), "icicle");
}
