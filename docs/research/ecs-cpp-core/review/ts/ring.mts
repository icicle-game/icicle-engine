import { mk, cb, k, t } from "./lib.mts";
t("ring", () => {
  const A = k.defineComponent("g.A", { x: k.f32 });
  const w = mk([A, k.ChildOf]); w.tick = 1;
  const parent = w.spawn([A, { x: 1 }]);
  for (let i = 0; i < 63; i++) w.spawn([A, { x: i }], [k.ChildOf, { parent }]);
  const leafs = [1, 2, 3, 4, 5].map((x) => w.spawn([A, { x }]));
  const c = cb(w); c.despawn(parent); for (const l of leafs) c.despawn(l);
  c.replay(w); w.tick = 2;
  const es: number[] = []; for (let i = 0; i < 75; i++) es.push(w.spawn([A, { x: i + 100 }]));
  return { distinct: new Set(es).size, of: es.length, idx: es.slice(0, 8).map((e) => e >>> 0), wrong: es.filter((e, i) => w.get(e, A).x !== i + 100).length };
});
