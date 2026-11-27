/** What the viewport shows, from how far the Project got opening and the Host's Apps. */
import type { HostApp, Optional } from "@icicle-engine/core/protocol-client";

/** Whether the Edit App has been listed yet, or why the Project did not open. */
export type Opening = "opening" | "opened" | { readonly failed: string };

export type ViewportState =
  | { readonly kind: "opening" }
  | { readonly kind: "failed"; readonly message: string }
  /** The App shown was listed once and is gone, as when an agent disposed of it. */
  | { readonly kind: "gone" }
  | { readonly kind: "edit" }
  | { readonly kind: "play"; readonly status: "running" | "paused" };

export function viewportState(
  opening: Opening,
  apps: readonly HostApp[],
  shown: string,
): ViewportState {
  const app = apps.find((a) => a.appId === shown);
  if (app) return app.mode === "play" ? { kind: "play", status: app.status } : { kind: "edit" };
  if (typeof opening === "object") return { kind: "failed", message: opening.failed };
  return { kind: opening === "opening" ? "opening" : "gone" };
}

/** The shown App's last error, none where it has none. */
export function shownError(
  apps: readonly HostApp[],
  shown: string,
): Optional<{ readonly appId: string; readonly message: string }> {
  const message = apps.find((a) => a.appId === shown)?.lastError;
  return message === undefined ? undefined : { appId: shown, message };
}
