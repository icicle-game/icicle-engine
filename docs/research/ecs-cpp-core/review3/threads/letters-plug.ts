const root = decodeURIComponent(new URL(import.meta.url).searchParams.get("r")!);
const k: any = await import(`${root}/packages/core/src/index.ts`);
const s = k.defineSystem({ id: "l.s", on: k.Update, params: { q: k.parallelQuery([k.write(k.Transform)]) }, run: ({ q }: any) => q.forEach((t: any) => { t.translation[0] += 1; }) });
export const P = k.definePlugin({ name: "l", requires: [k.TransformPlugin], register: [s] });
