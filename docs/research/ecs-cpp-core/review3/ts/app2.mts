import { k, t, app, dump } from "./lib.mts";
const A = k.defineComponent("g.A", { x: k.f32 }), B = k.defineComponent("g.B", { y: k.u32, e: k.entity }), T = k.defineTag("g.T"), Tr = k.defineComponent("g.Tr", { x: k.f32 }, { track: true }), O = k.defineObjectComponent("g.O");
const all = [A, B, T, Tr, O];
const sysw = (id: string, params: any, run: any, x: any = {}) => k.defineSystem({ id, params, run, ...x });
const one = (name: string, f: (ctx: any) => void, after?: (a: any) => any, steps = 1) => t(name, async () => {
  const log: any[] = []; let n = 0;
  const s = sysw("g.s", { cmd: k.commands(), w: k.world() }, (p: any) => f({ ...p, n: ++n, log }));
  const a = await app(all, { [k.Update]: [s] }); for (let i = 0; i < 5; i++) a.world.spawn([A, { x: i }]);
  let err; for (let i = 0; i < steps; i++) try { a.step(0.016); } catch (e) { err = (e as Error).message; }
  return [err, log, a.world.archetypes.map((x: any) => [x.components.map((c: any) => c.id), x.chunks.map((c: any) => [...c.entities.subarray(0, c.length)])]), [...a.world.sceneIds.keys()].map((id) => [id, a.world.sceneIds.get(id)]), a.world.roots(), after?.(a)];
});
await one("error mid-step then next step", ({ cmd, n }) => { cmd.spawn([A, { x: n }]); if (n === 1) throw new Error("boo"); }, undefined, 3);
await one("caught mid record", ({ cmd }) => { const e = cmd.spawn([A]); try { cmd.insert(e, A, { get x(): number { throw new Error("g"); } }); } catch {} cmd.insert(e, B, { y: 3, e }); });
await one("world change after record", ({ cmd, w }) => { cmd.insert(0, B, { y: 1, e: 1 }); w.despawn(0); cmd.insert(1, B, { y: 2, e: cmd.spawn([T]) }); w.spawn([T]); });
await one("world change reuses index", ({ cmd, w }) => { w.despawn(0); cmd.insert(0, B, { y: 1 }); const e = w.spawn([A]); cmd.despawn(0); cmd.insert(e, T); });
await one("scene ids", ({ cmd, w, n }) => { cmd.insert(0, k.SceneId, "a" + n); cmd.insert(1, k.SceneId, "a1"); cmd.spawn([k.SceneId, "b"]); cmd.remove(0, k.SceneId); cmd.insert(0, k.SceneId, "c"); }, undefined, 2);
await one("object in temp", ({ cmd }) => { const e = cmd.spawn([A]); cmd.insert(e, O, { a: 1 }); cmd.insert(e, B, { e, y: 4 }); cmd.remove(e, A); cmd.spawn([O, { e }], [B, { e }]); }, (a) => { const r: any[] = []; a.world.query(k.query([k.read(B)])).forEach((b: any, e: number) => r.push([e, b.e, a.world.get(e, O)])); return r; });
await one("slow rows move in fast archetypes", ({ cmd }) => { for (let i = 0; i < 5; i++) cmd.insert(i, i % 2 ? Tr : T); cmd.despawn(2); for (let i = 0; i < 5; i++) cmd.remove(i, i % 2 ? Tr : T); });
await one("cycle", ({ cmd }) => { cmd.insert(0, k.ChildOf, { parent: 1 }); cmd.insert(1, k.ChildOf, { parent: 0 }); cmd.spawn([A]); });
await one("child of gone", ({ cmd }) => { cmd.despawn(1); cmd.insert(0, k.ChildOf, { parent: 1 }); const e = cmd.spawn([A], [k.ChildOf, { parent: 1 }]); cmd.insert(e, B); });
await one("child omitted", ({ cmd }) => { cmd.insert(2, k.ChildOf, {}); cmd.insert(3, k.ChildOf); cmd.spawn([k.ChildOf]); }, (a) => [a.world.children(0)]);
await one("two commands", ({ cmd, log }) => { log.push(cmd.spawn(), cmd.spawn()); });
await t("two commands params", async () => { const s = sysw("g.s", { c1: k.commands(), c2: k.commands() }, ({ c1, c2 }: any) => { const a = c1.spawn([A]), b = c2.spawn([B]); c2.insert(b, T); c1.insert(a, T); }); const a = await app(all, { [k.Update]: [s] }); a.step(0); a.step(0); return dump(a.world); });
await t("added messages order", async () => { const log: any[] = []; const s = sysw("g.s", { cmd: k.commands() }, ({ cmd }: any) => { const e = cmd.spawn([Tr, { x: 1 }]); cmd.remove(e, Tr); cmd.insert(e, Tr); cmd.spawn([Tr]); cmd.despawn(e); }); const r = sysw("g.r", { a: k.readMessages(k.added(Tr)), r: k.readMessages(k.removed(Tr)) }, ({ a, r }: any) => { log.push([...a].map((x: any) => x.entity), "|", [...r].map((x: any) => x.entity)); }); const a = await app(all, { [k.Update]: [s], [k.PostUpdate]: [r] }); a.step(0); a.step(0); return log; });
await t("resources + world hash", async () => { const R = k.defineResource("g.R", { v: k.vec3f.default([1, 2, 3]), e: k.entity }); const p = k.definePlugin({ name: "g", register: [A, B, T, Tr, R] }); const a = k.createApp({ plugins: [p] }); await a.start(); const h: any[] = []; for (let i = 0; i < 4; i++) { a.world.spawn([A, { x: i }], [B, { y: i, e: i }]); a.world.insertResource(R, { e: i }); h.push(JSON.stringify(k.worldHash(a.world)), a.world.resource(R)); a.step(0.1); } return h; });
await t("detached", async () => { const w = (await app(all, {})).world; w.spawn([A]); const { column, objects } = w.archetypes[0].chunks[0]; const { has } = w.archetypes[0]; return [typeof column(A), (() => { try { return has(A); } catch (e) { return String(e); } })()]; });
await t("spread chunk", async () => { const w = (await app(all, {})).world; w.spawn([A]); const c = { ...w.archetypes[0].chunks[0] }; return [c.length, typeof c.entities, typeof c.column]; });
await t("json chunk", async () => { const w = (await app(all, {})).world; w.spawn([A]); return JSON.stringify(w.archetypes[0].chunks[0]).length > 10; });
