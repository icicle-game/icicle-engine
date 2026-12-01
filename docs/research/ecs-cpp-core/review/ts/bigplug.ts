const k: any = await import(`${process.env.ROOT}/packages/core/src/index.ts`);
export const Big = k.defineComponent("b.Big", { s: k.fixedString(1024), n: k.u32 });
export const BigP = k.definePlugin({ name: "b", register: [Big, k.defineSystem({ id: "b.big", on: k.Update, params: { cmd: k.commands() }, run({ cmd }: any) { for (let i = 0; i < 70000; i++) cmd.insert(0, Big, { n: i }); } }), k.defineSystem({ id: "b.wait", on: k.Update, pinned: true, params: {}, run() {} })] });
