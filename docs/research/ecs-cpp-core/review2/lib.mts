export const R = process.env.ROOT ?? "/home/loki/Workspace/icicle-game/icicle-wasm-ecs";
export const core = async () => {
  const p = R + "/packages/core/src/";
  const [c, w, r, h, cmd] = await Promise.all(["component", "world", "registry", "hierarchy", "commands"].map((m) => import(p + m + ".ts")));
  let k; try { k = await import(p + "kernels.ts"); } catch {}
  return { c, w, r, h, cmd, k } as any;
};
export const builderOf = ({ c, r, h }: any, comps: any[], childOf = true) => {
  const b = r.createRegistryBuilder();
  if (childOf) b.add("icicle", c.ComponentKind, h.ChildOf);
  for (const x of comps) b.add("t", c.ComponentKind, x);
  return b.build();
};
