import type { Call } from "../app-session.ts";

/** Every Asset of `kind` the Project has, as reference strings: its own files and what imports to it. */
export async function assetRefs(call: Call, kind: string): Promise<string[]> {
  const [{ paths }, { kinds }, { importers }] = await Promise.all([
    call("asset.list"),
    call("asset.kinds"),
    call("asset.importers"),
  ]);
  const own = kinds.find((k) => k.id === kind)?.extensions ?? [];
  const imported = importers.filter((i) => i.produces.includes(kind)).flatMap((i) => i.extensions);
  const refs = await Promise.all(
    paths.map(async (path): Promise<string[]> => {
      if (own.some((e) => path.endsWith(e))) return [`${kind}:${path}`];
      if (!imported.some((e) => path.endsWith(e))) return [];
      const file = await call("asset.file", { path }).catch(() => ({ assets: [] }));
      return file.assets.filter((a) => a.kind === kind).map((a) => `${kind}:${a.path}`);
    }),
  );
  return refs.flat();
}
