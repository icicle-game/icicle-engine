import type { Optional } from "@icicle-engine/types";
import { assetIdOf, derivedAssetId, newAssetId, withAssetId } from "./asset-id.ts";
import type { AssetIndex } from "./asset-index.ts";
import { refParts, rewriteStrings } from "./asset-ref.ts";
import { assetIdSuffix, importSettingsSuffix } from "./protocol-client.ts";
import { parseToml } from "./toml.ts";

export interface AssignIdsOptions {
  /** Only these files; every file by default. */
  readonly paths?: Optional<readonly string[]>;
  /** Gives new ids, as to files just brought in, rather than ones every checkout would give. */
  readonly random?: Optional<boolean>;
  /** Gives the ids without writing them. */
  readonly dryRun?: Optional<boolean>;
  /** Of files with one id none of which is known to have had it first, the one with the shortest path keeps it. */
  readonly fix?: Optional<boolean>;
}

/** A file that got an Asset Id. */
export interface AssignedId {
  readonly path: string;
  readonly id: string;
  /** The file it was a copy of, whose id its text had. */
  readonly copyOf?: string;
  /** Whether the id is the one the file had before its line was lost. */
  readonly restored?: true;
}

/** A file that keeps an Asset Id from being found or given. */
export interface AssetIdProblem {
  readonly path: string;
  readonly problem: string;
}

export interface AssignIdsResult {
  readonly assigned: readonly AssignedId[];
  readonly problems: readonly AssetIdProblem[];
}

/** The files to give ids. */
export interface AssignAccess {
  readonly index: AssetIndex;
  /** Every file's Asset Path. */
  readonly files: readonly string[];
  /** The file whose text holds the id of the file `path`; undefined for one that gets no id. */
  holder(path: string): Optional<string>;
  readRaw(path: string): Promise<Uint8Array>;
  /** Writes the text of the `holder` of the file `path`, whose id it changes to `id`. */
  write(path: string, id: string, text: string): Promise<void>;
  random?: Optional<(bytes: Uint8Array<ArrayBuffer>) => Uint8Array>;
}

const utf8 = new TextDecoder("utf-8", { ignoreBOM: true });
const conflictMark = /^<{7} /m;
const lfsPointer = "version https://git-lfs";

/** Why TOML text cannot take an Asset Id. */
export function idProblem(
  text: string,
): Optional<{ readonly why: "conflict" | "id" | "toml"; readonly problem: string }> {
  if (conflictMark.test(text)) return { why: "conflict", problem: "holds merge conflict markers" };
  try {
    if (!("id" in parseToml(text)) || assetIdOf(text) !== undefined) return undefined;
  } catch (e) {
    return { why: "toml", problem: `is not TOML: ${(e as Error).message}` };
  }
  return { why: "id", problem: "has an id that is no Asset Id at its start; remove its line" };
}

const folderOf = (path: string) => path.slice(0, path.lastIndexOf("/") + 1);
const commonLength = (a: string, b: string) => {
  let n = 0;
  while (n < a.length && a[n] === b[n]) n++;
  return n;
};

/**
 * Gives each copy an id of its own and each file without one its lost or derived one, and tells of
 * the files whose ids it cannot settle.
 */
export async function assignIds(
  access: AssignAccess,
  { paths, random, dryRun, fix }: AssignIdsOptions = {},
): Promise<AssignIdsResult> {
  const { index, files, holder } = access;
  const listed = new Set(files);
  const only = paths && new Set(paths);
  const wanted = (path: string) => only === undefined || only.has(path);
  const assigned: AssignedId[] = [];
  const problems: AssetIdProblem[] = [];
  const given = new Set<string>();
  const fresh = () => newAssetId((x) => used(x) || index.knows(x), access.random);
  const used = (id: string) => given.has(id) || index.holdersOf(id).length > 0;
  // Read even when not listed: its name may be there in another letter case.
  const textOf = (path: string) =>
    access.readRaw(path).then(
      (bytes) => utf8.decode(bytes),
      (e) => {
        if ((e as Optional<Error>)?.name === "NotFoundError") return "";
        throw e;
      },
    );
  const tell = (path: string, problem: string) => void problems.push({ path, problem });

  /** The text of the file's holder, when it can take an id. */
  const openText = async (path: string, at: string): Promise<Optional<string>> => {
    const bytes = await access.readRaw(path);
    if (utf8.decode(bytes.subarray(0, lfsPointer.length)) === lfsPointer) {
      tell(path, "is a Git LFS pointer, whose file is not here");
      return undefined;
    }
    const text = at === path ? utf8.decode(bytes) : await textOf(at);
    const bad = idProblem(text);
    if (!bad) return text;
    tell(at, bad.problem);
    return undefined;
  };
  const write = async (path: string, id: string, text: string): Promise<boolean> => {
    given.add(id);
    if (dryRun) return true;
    try {
      await access.write(path, id, text);
      return true;
    } catch (e) {
      tell(path, `cannot get an Asset Id: ${(e as Error).message}`);
      return false;
    }
  };

  const copies: { path: string; at: string; id: string; was: string; copyOf: string }[] = [];
  for (const was of index.duplicates()) {
    const holders = index.holdersOf(was).filter((p) => holder(p) !== undefined);
    if (!holders.some(wanted)) continue;
    const shortest = [...holders].sort((a, b) => a.length - b.length || (a < b ? -1 : 1))[0];
    const first = index.pathOf(was) ?? (fix ? shortest : undefined);
    if (first === undefined) {
      const names = index.holdersOf(was).map((p) => `"${p}"`);
      tell(
        names.length > 0 ? (index.holdersOf(was)[0] as string) : "",
        `has the Asset Id "${was}" that ${names.slice(1).join(" and ")} has too`,
      );
      continue;
    }
    for (const path of holders) {
      if (path === first || !wanted(path)) continue;
      // Not a random one, so two Apps of one Project that see the copy give it the same.
      const id = derivedAssetId(path, await access.readRaw(path), used);
      given.add(id);
      copies.push({ path, at: holder(path) as string, id, was, copyOf: first });
    }
  }
  /** The id a reference in the copy `from` to the id `was` means: that of the copy made beside it. */
  const copied = (from: string, was: string): Optional<string> => {
    let best: Optional<(typeof copies)[number]>;
    let length = -1;
    for (const c of copies) {
      if (c.was !== was) continue;
      const n = commonLength(folderOf(c.path), folderOf(from));
      if (n > length) [best, length] = [c, n];
    }
    return best?.id;
  };
  for (const { path, at, id, copyOf } of copies) {
    const text = await openText(path, at);
    if (text === undefined) continue;
    const own = withAssetId(text, id);
    let next: Optional<string>;
    try {
      next = rewriteStrings(own, (s) => {
        const ref = refParts(s);
        const to = ref && copied(path, ref.target);
        return to && `${ref.kind}:${to}${ref.name}`;
      });
    } catch (e) {
      tell(at, `keeps its references to the files it was copied with: ${(e as Error).message}`);
    }
    if (await write(path, id, next ?? own)) assigned.push({ path, id, copyOf });
  }

  for (const path of files) {
    const at = holder(path);
    if (at === undefined || !wanted(path) || index.heldBy(path) !== undefined) continue;
    let text: Optional<string>;
    let content: Uint8Array;
    try {
      text = await openText(path, at);
      content = await access.readRaw(path);
    } catch (e) {
      if ((e as Optional<Error>)?.name !== "NotFoundError") {
        tell(path, `cannot be read: ${(e as Error).message}`);
      }
      continue;
    }
    if (text === undefined) continue;
    if (assetIdOf(text) !== undefined) {
      // It came meanwhile, or the file system takes any letter case.
      if (!listed.has(at)) tell(at, "is there in another letter case; name it as its source file");
      continue;
    }
    const lost = index.lostAt(path);
    const id = random
      ? fresh()
      : lost !== undefined && !used(lost)
        ? lost
        : derivedAssetId(path, content, used);
    if (await write(path, id, withAssetId(text, id))) {
      assigned.push({ path, id, ...(id === lost && { restored: true as const }) });
    }
  }

  for (const path of files) {
    const suffix = [importSettingsSuffix, assetIdSuffix].find((s) => path.endsWith(s));
    if (suffix === undefined || only) continue;
    const source = path.slice(0, -suffix.length);
    if (listed.has(source)) continue;
    tell(
      path,
      `has no source file "${source}"; move it beside the file it belongs to or delete it`,
    );
  }
  return { assigned, problems };
}
