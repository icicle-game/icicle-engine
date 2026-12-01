import { mk, k, t } from "./lib.mts";
const A = k.defineComponent("g.A", { x: k.f32 });
await t("observer despawns another while a subtree goes", () => { const w = mk([A, k.ChildOf]); const other = w.spawn([A]); const p = w.spawn([A]); for (let i = 0; i < 63; i++) w.spawn([A], [k.ChildOf, { parent: p }]);
  w.observe = (kind: string, e: number) => { if (kind === "despawn" && e === p) w.despawn(other); }; w.despawn(p); w.observe = undefined;
  const es = Array.from({ length: 65 }, () => w.spawn([A])); return { spawned: es.length, distinct: new Set(es).size }; });
