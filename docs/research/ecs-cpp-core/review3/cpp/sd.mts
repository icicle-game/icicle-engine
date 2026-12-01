// Structure fuzz: other shapes. Env: NT tags, STEPS, MAX live, BIG
import { createHash } from "node:crypto";
const [root, from, to] = process.argv.slice(2);
const C = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
const { createRegistryBuilder } = await import(`${root}/packages/core/src/registry.ts`);
const { ComponentKind } = await import(`${root}/packages/core/src/component.ts`);
const cm = await import(`${root}/packages/core/src/commands.ts`);
const { added, removed } = await import(`${root}/packages/core/src/message.ts`);
const { SceneId } = await import(`${root}/packages/core/src/scene-id.ts`);
const isNew = !!cm.createWordCommands;
const NT = +(process.env.NT ?? 20), STEPS = +(process.env.STEPS ?? 40), MAX = +(process.env.MAX ?? 3000);
const dbg:any[]=[]; for (let seed = +from; seed <= +to; seed++) {
  let s = seed * 2654435761 % 4294967296;
  const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
  const fs = [C.f32, C.f32.default(2.5), C.u32, C.i32.default(-7), C.vec2f, C.vec3f.default([1,-0,3]), C.vec4f, C.entity, C.mat3x3f, C.mat4x4f, C.array(C.vec3f, 5), C.array(C.f32, 40), C.fixedString(12), C.vec3u, C.enumOf("p", "q", "r")];
  const vals: any[] = [()=>[1,NaN,-0,1e39,Infinity,undefined,-1e-46][rnd(7)], ()=>[2.5,0,-0,NaN][rnd(4)], ()=>rnd(5)*1e9, ()=>rnd(9)-4, ()=>[rnd(3),NaN], ()=>[1,-0,rnd(4)], ()=>[1,2,3,rnd(2)], ()=>pick(), ()=>Array.from({length:9},()=>rnd(3)), ()=>Array.from({length:16},()=>rnd(3)), ()=>Array.from({length:5},()=>[1,2,rnd(3)]), ()=>Array.from({length:40},()=>rnd(2)), ()=>"abcé".slice(rnd(4)), ()=>[1,2,rnd(4)], ()=>"pqr"[rnd(3)]];
  const pods: any[] = []; const kinds: number[][] = [];
  const nPods = 4 + rnd(30);
  for (let i = 0; i < nPods; i++) {
    const ks = Array.from({ length: 1 + rnd(4) }, () => rnd(fs.length));
    const req = i && rnd(4) === 0 ? [pods[rnd(i)], ...(rnd(2) ? [pods[rnd(i)]] : [])] : [];
    pods.push(C.defineComponent(`s.P${i}`, Object.fromEntries(ks.map((k, j) => [`f${j}`, fs[k]])), { requires: req, track: rnd(12) === 0 }));
    kinds.push(ks);
  }
  const big = process.env.BIG ? [C.defineComponent("s.Big", { a: C.array(C.mat4x4f, 1 + rnd(300)) })] : [];
  const tags = Array.from({ length: NT }, (_, i) => C.defineTag(`s.T${i}`, i % 9 === 3 ? { requires: [pods[rnd(nPods)]] } : {}));
  const O = C.defineObjectComponent("s.O");
  const all = [...pods, ...tags, ...big, ...(rnd(2) ? [O] : [])];
  // registration order shuffled
  const order = [...all, C.ChildOf, SceneId, ...(all.includes(O) ? [] : [O])]; for (let i = order.length - 1; i > 0; i--) { const j = rnd(i + 1); [order[i], order[j]] = [order[j], order[i]]; }
  const builder = createRegistryBuilder();
  for (const c of order) builder.add(c.id.split(".")[0], ComponentKind, c);
  const world: any = createWorld(builder.build(), { chunkRows: 2 ** rnd(10), pageBytes: [16, 48, 1024, 65536, 2 ** 20][rnd(5)] });
  if (isNew && process.env.WRAP) { const { H, HEADER } = await import(`${root}/packages/core/src/kernels.ts`); const st = new Uint32Array(world.kernels.memory.buffer, HEADER, H.words); st[H.freeHead] = st[H.freeTail] = 2 ** 32 - 1 - rnd(300); }
  { const ch=(n:string)=>{const o=world[n].bind(world); world[n]=(...a:any[])=>{ let r:any,er:any; try{ r=o(...a);}catch(e){er=e;} dbg.push([n, n==='spawn'?a.map((p:any)=>[p[0].id,p[0]===C.ChildOf?p[1]:0]):[a[0],a[1]?.id,a[1]===C.ChildOf?a[2]:0], r, er?.message]); let ok=true; let rs:any; try { rs=world.roots(); const seen=new Set(rs); const go=(x:number,d=0):void=>{ if(d>5000) ok=false; for(const c of world.children(x)) {if(seen.has(c)) {ok=false;return;} seen.add(c); go(c,d+1);} }; for (const x of rs) go(x);} catch{ok=false} if(!ok){ console.log("CORRUPT",seed); for(const d of dbg.slice(-60)) if (['spawn','despawn'].includes(d[0])||JSON.stringify(d).includes('ChildOf')) console.log(JSON.stringify(d)); process.exit(1);} if(er) throw er; return r; } }; ['spawn','insert','remove','despawn'].forEach(ch); }
  const h = createHash("sha256"); const log: unknown[] = [];
  let live: number[] = [];
  const pick = () => live.length ? live[rnd(live.length)] : 0;
  const val = (c: any) => { if (rnd(4) === 0) return undefined; if (c === O) return { o: rnd(9) }; if (c === SceneId) return `s${rnd(6)}`; const i = pods.indexOf(c); if (i < 0) return c === big[0] && rnd(2) ? {} : undefined; const o: any = {}; kinds[i].forEach((k, j) => { if (rnd(3)) { const v = vals[k](); if (v !== undefined) o[`f${j}`] = v; } }); return o; };
  const lists = Array.from({ length: 1 + rnd(40) }, () => Array.from({ length: rnd(8) ? rnd(7) : rnd(60) }, () => all[rnd(all.length)]));
  for (let step = 0; step < STEPS; step++) {
    world.tick = [step + 1, 2 ** 31 - 20 + step, 2 ** 32 - 20 + step > 4294967295 ? step : 2 ** 32 - 20 + step][seed % 3];
    if (seed % 7 === 0) world.observe = step % 4 === 0 ? (k: string, e: number, cs: any[]) => log.push([k, e, cs.map((c) => c.id)]) : undefined;
    const direct = rnd(6) === 0;
    const cmd: any = direct ? world : isNew ? cm.createWordCommands(world) : cm.createCommandBuffer();
    const temps: number[] = [];
    const burst = rnd(4) === 0; const spawnHeavy = live.length < MAX && rnd(2);
    for (let k = burst ? rnd(MAX) : rnd(60); k > 0; k--) {
      try {
        const e = !direct && temps.length && rnd(3) === 0 ? temps[rnd(temps.length)] : pick(); const op = spawnHeavy ? rnd(12) : 3 + rnd(9);
        if (op < 4 && live.length + temps.length < MAX * 2) { const list = rnd(6) ? lists[rnd(lists.length)] : Array.from({ length: rnd(5) }, () => all[rnd(all.length)]); const pairs: any[] = list.map((c) => [c, val(c)]); if (rnd(8) === 0 && live.length) pairs.push([C.ChildOf, { parent: !direct && temps.length && rnd(2) ? temps[rnd(temps.length)] : pick() }]); if (rnd(20) === 0) pairs.push([SceneId, val(SceneId)]); if (rnd(50)===0 && pairs.length) pairs.push(pairs[0]); const made = cmd.spawn(...pairs); if (!direct) temps.push(made); }
        else if (op < 6) cmd.despawn(e);
        else if (op < 8) cmd.remove(e, order[rnd(order.length)]);
        else if (op === 8 && rnd(3) === 0) { const p = !direct && temps.length && rnd(2) ? temps[rnd(temps.length)] : pick(); if (p !== e) cmd.insert(e, C.ChildOf, { parent: p }); }
        else { const c = all[rnd(all.length)]; cmd.insert(e, c, val(c)); }
      } catch (err) { log.push(String((err as Error).message)); }
    }
    if (!direct) try { cmd.replay(world); } catch (err) { log.push(String((err as Error).message)); }
    live = world.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)]));
    if (new Set(live).size !== live.length) { console.log("DUP", seed, step); break; }
    const cols = (c: any) => [...c.slots.values()].map((s: any) => c.columnAt ? c.columnAt(s) : c.columns[s]);
    h.update(JSON.stringify([log.splice(0), live, world.roots(), live.map((e) => world.children(e).length && world.children(e)), live.map((e) => { const r = world.locate(e); return [r[0].id, r[0].chunks.indexOf(r[1]), r[2]]; }), world.archetypes.map((a: any) => [a.components.map((c: any) => c.id), a.chunks.map((c: any) => [c.length, [...c.ticks], [...c.slots.values()].map((s: any) => c.held[s]).map((x: any) => x ? x.slice(0, c.length) : 0)])]), [...world.sceneIds.keys()].map((k) => [k, world.sceneIds.get(k)]), [C.ChildOf, ...pods.filter((p) => p.track)].flatMap((c) => [added(c), removed(c)]).map((m) => [...world.messages.read(m, ...world.messages.live(m))])]));
    for (const a of world.archetypes) for (const c of a.chunks) for (const x of cols(c)) if (x) h.update(new Uint8Array(x.u32.buffer, x.u32.byteOffset, x.stride * c.length * 4).slice());
    if (process.env.STEP) console.log(seed, step, h.copy().digest("hex").slice(0, 16), live.length);
  }
  console.log(seed, live.length, world.archetypes.length, h.digest("hex").slice(0, 24));
}
process.exit(0);
