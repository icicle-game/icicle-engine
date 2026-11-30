/** Every Asset of `kind` the Project has, as reference strings: its own files and what imports to it. */
export async function assetRefs(
  call: (method: string, params: Record<string, unknown>) => Promise<unknown>,
  kind: string,
): Promise<string[]> {
  const [{ paths }, { kinds }, { importers }] = (await Promise.all([
    call("asset.list", {}),
    call("asset.kinds", {}),
    call("asset.importers", {}),
  ])) as [
    { paths: string[] },
    { kinds: { id: string; extensions: string[] }[] },
    { importers: { produces: string[]; extensions: string[] }[] },
  ];
  const own = kinds.find((k) => k.id === kind)?.extensions ?? [];
  const imported = importers.filter((i) => i.produces.includes(kind)).flatMap((i) => i.extensions);
  const refs = await Promise.all(
    paths.map(async (path): Promise<string[]> => {
      if (own.some((e) => path.endsWith(e))) return [`${kind}:${path}`];
      if (!imported.some((e) => path.endsWith(e))) return [];
      const file = (await call("asset.file", { path }).catch(() => ({ assets: [] }))) as {
        assets: { path: string; kind: string }[];
      };
      return file.assets.filter((a) => a.kind === kind).map((a) => `${kind}:${a.path}`);
    }),
  );
  return refs.flat();
}
