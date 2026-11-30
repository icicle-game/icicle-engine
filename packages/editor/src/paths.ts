/** The file or folder name at the end of a path, an Asset Path or one of the system's. */
export const baseName = (path: string): string =>
  path.split(/[\\/]/).filter(Boolean).at(-1) ?? path;

/** The folder an Asset Path is in; `""` for the asset root. */
export const folderOf = (path: string): string => path.slice(0, Math.max(0, path.lastIndexOf("/")));

/** The file an Asset Path is in: itself, without a sub-Asset's `#name`. */
export const fileOf = (path: string): string => path.split("#", 1)[0] as string;

/** What a reference `<Asset Kind>:<Asset Path>` by path names. */
export const refPath = (ref: string): string => ref.slice(ref.indexOf(":") + 1);

/** `models/cube.glb#mesh/Cube` as `cube.glb › Cube`. */
export function assetText(path: string): string {
  const [file = "", name] = path.split("#", 2);
  return name === undefined ? baseName(file) : `${baseName(file)} › ${baseName(name)}`;
}
