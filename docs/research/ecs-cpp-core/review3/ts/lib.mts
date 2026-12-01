const root = process.argv[2]!;
if (process.argv[3] === "nowasm") (globalThis as any).ICICLE_NO_WASM = true;
export const k: any = await import(`${root}/packages/core/src/index.ts`);
export const regs: any = await import(`${root}/packages/core/src/registry.ts`);
export const W: any = await import(`${root}/packages/core/src/world.ts`);
export const CM: any = await import(`${root}/packages/core/src/commands.ts`);
let pm: any; try { pm = (await import(`${root}/packages/core/src/kernels.ts`)).pageMemory } catch {}
export function mk(cs: any[], opt: any = {}) {
  const b = regs.createRegistryBuilder();
  for (const c of cs) b.add(c.id.split(".")[0], k.ComponentKind, c);
  const m = undefined as any;
  const world = W.createWorld(b.build(), { ...opt, ...(m && { memory: m }) });
  return world;
}
export const cb = (w: any) => w.kernels ? CM.createWordCommands(w) : CM.createCommandBuffer();
export const dump = (w: any) => w.archetypes.map((a: any) => [a.components.map((c: any) => c.id), a.chunks.map((c: any) => [[...c.entities.subarray(0, c.length)], [...c.ticks], [...c.slots.values()].map((s: any) => c.columnAt ? c.columnAt(s) : c.columns[s]).map((x: any) => x ? [...x.u32.subarray(0, x.stride * c.length)] : 0)])]);
export async function app(cs: any[], schedules: any, opt: any = {}) {
  const p = k.definePlugin({ name: "g", build(a: any) { for (const c of cs) a.add(k.ComponentKind, c); for (const [s, l] of Object.entries(schedules)) a.addSystems(s, l); } });
  const a = k.createApp({ plugins: [p], ...opt }); await a.start(); return a;
}
export function t(name: string, f: () => unknown) {
  let out; try { out = f(); } catch (e) { out = "THROW " + (e as Error).message; }
  if (out instanceof Promise) return out.then((o) => console.log(name, JSON.stringify(o)), (e) => console.log(name, "THROW " + e.message));
  console.log(name, JSON.stringify(out));
}
export default k;
