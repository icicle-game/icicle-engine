import type { Optional } from "@icicle-engine/core/protocol-client";
/** Asset Refs, `"<Asset Kind>:<Asset Path>"`, and Asset Paths, `"<file>[#<name>]"`, taken apart. */

export const assetRef = (kind: string, path: string): string => `${kind}:${path}`;

/** The Asset Path of an Asset Ref. */
export const refPath = (ref: string): string => ref.slice(ref.indexOf(":") + 1);

/** The source file of an Asset Path: all before its `#` name. */
export const fileOf = (path: string): string => path.split("#", 1)[0] as string;

/** The name after an Asset Path's `#`; none for a file's own Asset. */
export const nameOf = (path: string): Optional<string> => {
  const hash = path.indexOf("#");
  return hash < 0 ? undefined : path.slice(hash + 1);
};

/** The last segment of a `/`-separated path. */
export const baseName = (path: string): string => path.slice(path.lastIndexOf("/") + 1);

/** The folder holding the file or folder at `path`, "" for the root. */
export const parentOf = (path: string): string => path.slice(0, Math.max(path.lastIndexOf("/"), 0));

/** A file name split at its extension's dot, the extension "" for none. */
export const splitExt = (name: string): [stem: string, ext: string] => {
  const dot = name.lastIndexOf(".");
  return dot > 0 ? [name.slice(0, dot), name.slice(dot)] : [name, ""];
};
