import { k, app } from "./lib.mts";
const A = k.defineComponent("g.A", { p: k.vec4f, q: k.vec4f, r: k.vec4f });
let n = 0; const s = k.defineSystem({ id: "g.m", params: { cmd: k.commands() }, run({ cmd }: any) { for (let i = 0; i < n; i++) cmd.spawn([A, { p: [i, 0, 0, 0] }]); } });
const a = await app([A], { [k.Update]: [s] });
const st = () => { globalThis.gc?.(); const w: any = a.world; const m = w.kernels?.memory.buffer.byteLength ?? w.pageBuffers(0).reduce((x: number, b: any) => x + b.byteLength, 0); return `pages ${(m / 2 ** 20) | 0} MiB rss ${(process.memoryUsage().rss / 2 ** 20) | 0}`; };
console.log("start", st()); n = 1000000; a.step(0); n = 0; for (let i = 0; i < 4; i++) a.step(0); await new Promise((r) => setTimeout(r, 500)); console.log("after 1M", st());
