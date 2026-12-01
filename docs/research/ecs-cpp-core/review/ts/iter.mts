import { mk, cb, k, t, app } from "./lib.mts";
const A = k.defineComponent("g.A", { x: k.f32 }), B = k.defineComponent("g.B", { y: k.u32 }), O = k.defineObjectComponent("g.O");
for (const kind of ["despawnTail", "despawnTailThenSpawnB", "despawnAll", "insertAll", "spawnGrow","removeAllB"]) {
  await t("iter " + kind, async () => {
    const seen: any[] = [];
    const sys = k.defineSystem({ id: "g.x", params: { w: k.world(), q: k.query([k.write(A)]) }, run({ w, q }: any) {
      const es: number[] = []; w.query(k.query([k.read(A)])).forEach((_: any, e: number) => es.push(e));
      let first = true, n = 0;
      q.forEach((a: any, e: number) => {
        n++; if (n > 3000) return;
        seen.push([e, a.x]);
        if (!first) return; first = false;
        const R = es.length;
        if (kind === "despawnTail") for (let i = R - 1; i >= 512; i--) w.despawn(es[i]);
        if (kind === "despawnTailThenSpawnB") { for (let i = R - 1; i >= 256; i--) w.despawn(es[i]); for (let i = 0; i < 600; i++) w.spawn([B, { y: i + 1 }]); }
        if (kind === "despawnAll") for (const e of es) w.despawn(e);
        if (kind === "insertAll") for (const e of es) w.insert(e, B, { y: 7 });
        if (kind === "spawnGrow") for (let i = 0; i < 1000; i++) w.spawn([A, { x: i }]);
        if (kind === "removeAllB") for (const e of es) { w.insert(e, B, { y: 1 }); w.remove(e, A); }
      });
      seen.push(n);
    } });
    const a = await app([A, B], { [k.Update]: [sys] });
    for (let i = 0; i < 700; i++) a.world.spawn([A, { x: i }]);
    a.step(0);
    const r: any[] = []; a.world.query(k.query([k.read(B)])).forEach((b: any, e: number) => r.push(b.y));
    return [seen.length, seen.at(-1), JSON.stringify(seen).length, seen.slice(-4), r.length, r.slice(0, 3), r.reduce((s, x) => s + x, 0), (await import("node:crypto")).createHash("md5").update(JSON.stringify([seen, r])).digest("hex")];
  });
}
