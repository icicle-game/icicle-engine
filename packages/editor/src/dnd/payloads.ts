import type { Optional } from "@icicle-engine/core";
import type { UiDragPayload } from "@icicle-engine/ui";

/** Entities of the edited App by Scene Id, in Hierarchy order. */
export interface EntitiesData {
  readonly sceneIds: readonly string[];
}

/** Assets by Asset Path, each with its Asset Kind. */
export interface AssetsData {
  readonly paths: readonly string[];
  readonly kinds: readonly string[];
}

/** A dragged Panel tab. */
export interface TabData {
  readonly panel: string;
}

/** Files dropped from the system, by absolute path. */
export interface FilesData {
  readonly paths: readonly string[];
}

/** The file a path names, without the folders or a sub-Asset's `#name`: what a preview shows. */
export const fileName = (path: string): string =>
  path.split("#", 1)[0]?.split(/[\\/]/).pop() ?? path;

export const entitiesPayload = (sceneIds: readonly string[], label: string): UiDragPayload => ({
  kind: "entities",
  data: { sceneIds: [...sceneIds] },
  label,
});

export const assetsPayload = (data: AssetsData): UiDragPayload => ({
  kind: "assets",
  data: { paths: [...data.paths], kinds: [...data.kinds] },
  label: fileName(data.paths[0] ?? ""),
});

export const tabPayload = (panel: string, label: string): UiDragPayload => ({
  kind: "tab",
  data: { panel },
  label,
});

const strings = (v: unknown): v is string[] =>
  Array.isArray(v) && v.every((s) => typeof s === "string");
const field = (payload: UiDragPayload, kind: string, key: string): unknown =>
  payload.kind === kind && payload.data !== null && typeof payload.data === "object"
    ? (payload.data as Record<string, unknown>)[key]
    : undefined;

export function entitiesOf(payload: UiDragPayload): Optional<EntitiesData> {
  const sceneIds = field(payload, "entities", "sceneIds");
  return strings(sceneIds) ? { sceneIds } : undefined;
}

export function assetsOf(payload: UiDragPayload): Optional<AssetsData> {
  const paths = field(payload, "assets", "paths");
  const kinds = field(payload, "assets", "kinds");
  return strings(paths) && strings(kinds) && paths.length === kinds.length
    ? { paths, kinds }
    : undefined;
}

export function tabOf(payload: UiDragPayload): Optional<TabData> {
  const panel = field(payload, "tab", "panel");
  return typeof panel === "string" ? { panel } : undefined;
}

export function filesOf(payload: UiDragPayload): Optional<FilesData> {
  const paths = field(payload, "files", "paths");
  return strings(paths) ? { paths } : undefined;
}

/** How many things a payload carries, for the `+N` of its preview. */
export function countOf(payload: UiDragPayload): number {
  return (
    entitiesOf(payload)?.sceneIds.length ??
    assetsOf(payload)?.paths.length ??
    filesOf(payload)?.paths.length ??
    1
  );
}
