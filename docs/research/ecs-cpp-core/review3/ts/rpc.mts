import { k, t } from "./lib.mts";
import { createHash } from "node:crypto";
let s = 1; const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor(s / 4294967296 * n); };
for (let seed = 1; seed <= 30; seed++) await t("seed " + seed, async () => {
  s = seed * 99991;
  const H = k.defineComponent("g.H", { hp: k.f32.default(5), max: k.u32 }), M = k.defineComponent("g.M", { mood: k.enumOf("calm", "angry") }), T = k.defineComponent("g.T", { of: k.entity }), B = k.defineComponent("g.B", { at: k.vec3f }, { requires: [H], track: true }), L = k.defineComponent("g.L", { text: k.fixedString(8) }), O = k.defineObjectComponent("g.O", { serialize: { save: (v: any) => v ?? null, load: (v: any) => v } }), R = k.defineResource("g.R", { n: k.u32, e: k.entity });
  const log: any[] = []; let cmdSeed = 0;
  const sys = k.defineSystem({ id: "g.sys", on: k.Update, params: { q: k.query([k.read(H), k.opt(T)]), ch: k.query([k.write(H)], { changed: [B] }), cmd: k.commands(), a: k.readMessages(k.added(B)), r: k.readMessages(k.removed(B)), res: k.resMut(R) }, run({ q, ch, cmd, a, r, res }: any) {
    log.push([...a].map((x: any) => x.entity), [...r].map((x: any) => x.entity)); let n = 0; res.n++;
    q.forEach((h: any, tt: any, e: number) => { const z = (e * 7 + cmdSeed * 3 + n++) % 23; if (z === 0) cmd.despawn(e); else if (z === 1) cmd.insert(e, B, { at: [e, n, 0] }); else if (z === 2) cmd.remove(e, B); else if (z === 3 && n < 40) { const c = cmd.spawn([H, { hp: n }], [T, { of: e }]); cmd.insert(c, M, { mood: "angry" }); if (e % 2) cmd.insert(c, k.ChildOf, { parent: e }); } else if (z === 4) cmd.insert(e, O, { z: n }); else if (z === 5) cmd.insert(e, L, { text: "t" + n }); });
    ch.forEach((h: any) => { h.hp += 0.5; }); cmdSeed++; } });
  const p = k.definePlugin({ name: "g", register: [H, M, T, B, L, O, R, sys] });
  const app = k.createApp({ plugins: [k.InspectionPlugin, p] }); await app.start(); const c = k.createInspectionClient(k.serveInspection(app));
  const h = createHash("md5"); const undo: any[] = []; let scene: any, cursor: any; const hist: string[] = [];
  const call = async (m: string, x?: any) => { let o: any; try { o = await c.call(m, x); } catch (e) { o = "ERR " + (e as Error).message; } h.update(m + JSON.stringify(o)); hist.push(m + (typeof o === "string" ? o : "")); return o; };
  const ents = () => app.world.archetypes.flatMap((a: any) => a.chunks.flatMap((x: any) => [...x.entities.subarray(0, x.length)]));
  const pick = () => { const e = ents(); return e.length ? e[rnd(e.length)] : 0; };
  for (let i = 0; i < 120; i++) { const o = rnd(16); let r: any;
    const comps = () => ({ ...(rnd(2) && { "g.H": { hp: rnd(9) } }), ...(rnd(3) === 0 && { "g.B": { at: [1, rnd(4), 3] } }), ...(rnd(3) === 0 && { "g.T": { of: pick() } }), ...(rnd(4) === 0 && { "g.O": { a: rnd(5) } }) });
    if (o < 3) r = await call("world.spawn_entity", { ...(rnd(2) && { sceneId: "s" + rnd(20) }), components: comps() });
    else if (o === 3) r = await call("world.despawn_entity", { entity: pick() });
    else if (o === 4) r = await call("world.insert_components", { entity: pick(), components: comps() });
    else if (o === 5) r = await call("world.remove_components", { entity: pick(), components: ["g.B", "g.T"].slice(rnd(2)) });
    else if (o === 6) r = await call("world.mutate_components", { entity: pick(), components: { "g.H": { hp: rnd(50) } } });
    else if (o === 7) r = await call("world.reparent_entity", { entity: pick(), parent: rnd(3) ? pick() : null, ...(rnd(3) === 0 && { before: pick() }) });
    else if (o === 8 && undo.length) { await call("world.apply", { ops: undo.pop() }); }
    else if (o === 9) await call("world.duplicate", { entities: [pick()] });
    else if (o === 10) { await call("world.query", { with: ["g.H"], select: "all", names: true }); await call("world.hierarchy", {}); }
    else if (o === 11) { const x = await call("world.changes", cursor ? { cursor } : {}); cursor = x?.cursor ?? cursor; }
    else if (o === 12) { const x = await call("scene.save", {}); scene = x?.scene ?? scene; }
    else if (o === 13 && scene) await call("scene.load", { scene, mode: rnd(2) ? "replace" : "add" });
    else if (o === 14) r = await call("world.insert_resources", { resources: { "g.R": { n: rnd(9), e: pick() } } });
    else { try { app.step(0.016); } catch (e) { h.update((e as Error).message); } }
    if (r?.inverse) undo.push(r.inverse); await call("world.hash"); }
  h.update(JSON.stringify(log)); const errs = hist.filter((x) => x.includes("ERR")); await app.dispose();
  return [h.digest("hex"), ents.length, errs.length, hist.length, errs.slice(0, 2)];
});
