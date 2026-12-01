const root = decodeURIComponent(new URL(import.meta.url).searchParams.get("r")!); const k: any = await import(`${root}/packages/core/src/index.ts`);
export const T = k.defineComponent("t.T", { timers: k.u32 }); let timers = 0, started = false;
const s = k.defineSystem({ id: "t.s", on: k.Update, params: { q: k.parallelQuery([k.write(T)]) }, run: ({ q }: any) => { if (!started) { started = true; setInterval(() => timers++, 1); } q.forEach((o: any) => { o.timers = timers; }); } });
export const P = k.definePlugin({ name: "t", register: [T, s] });
