process.env.ROOT = process.argv[2];
import { k, dump } from "./lib.mts";
import { createHash } from "node:crypto";
const { nodeHost } = await import(`${process.argv[2]}/packages/host-node/src/index.ts`);
const P: any = await import("./plug.ts");
const which = process.argv[4] ?? "single", n0 = +(process.argv[5] ?? 900), steps = +(process.argv[6] ?? 60);
const p = await k.importPlugin({ module: new URL("./plug.ts", import.meta.url).href, export: "Fz" });
const app = k.createApp({ plugins: [p], ...(which === "single" ? {} : { executor: "parallel", host: nodeHost(), workers: +which }) });
await app.start();
for (let i = 1; i <= n0; i++) app.world.spawn([P.A, { id: i * 7919 }], [P.tags[i & 3]]);
for (let s = 1; s <= steps; s++) {
  app.world.insertResource(P.Plan, { step: s, fail: s % 5 === 0 ? (() => { let id = 0; let j = 0; app.world.query(k.query([k.read(P.A)])).forEach((a: any) => { if (j++ === 500) id = a.id; }); return id; })() : 0 });
  let err = ""; try { app.step(1 / 60); } catch (e) { err = (e as Error).message.replace(/ on Task Pool Worker \d+/, "").replace(/^System "[^"]*" failed: /, ""); }
  const w = app.world; const ds = dump(w);
  const live = ds.flatMap((a: any) => a[1].flatMap((c: any) => c[0])); const same = new Set(live.map((e: number) => e % 2 ** 32)).size;
  console.log(s, live.length, live.length === same ? "" : "DUP", ds.length, err, createHash("md5").update(JSON.stringify([ds, w.roots(), live.map((e: number) => w.children(e)), live.map((e: number) => w.get(e, P.O))])).digest("hex").slice(0, 12));
}
await app.dispose();
