import { defineComponent, definePlugin, defineSystem, defineResource, parallelQuery, res, write, Update, u32 } from "@icicle-engine/core";
export const D: any = defineComponent("d.D", { n: u32 }); export const Cfg: any = defineResource("d.Cfg", { how: u32 });
let did = 0;
const s = defineSystem({ id: "d.s", on: Update, params: { q: parallelQuery([write(D)]), cfg: res(Cfg) }, run: ({ q, cfg }: any) => { const worker = typeof document === "undefined" && (self as any).name?.startsWith("icicle.task"); q.forEach((d: any, e: number) => { d.n++; }); if (worker && cfg.how && did !== cfg.how) { did = cfg.how; if (cfg.how === 1) close(); if (cfg.how === 2) Promise.reject(new Error("rej")); if (cfg.how === 3) setTimeout(() => { throw new Error("late"); }, 0); if (cfg.how === 4) throw new Error("plain"); } } });
export const P = definePlugin({ name: "d", register: [D, Cfg, s] as any });
