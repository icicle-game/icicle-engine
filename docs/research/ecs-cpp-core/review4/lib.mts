export const root = process.argv[2]!;
export const C: any = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
const { createRegistryBuilder } = await import(`${root}/packages/core/src/registry.ts`);
const { ComponentKind } = await import(`${root}/packages/core/src/component.ts`);
export const CM: any = await import(`${root}/packages/core/src/commands.ts`);
export const { added, removed } = await import(`${root}/packages/core/src/message.ts`) as any;
export function mk(all: any[], opt: any = {}) { const b = createRegistryBuilder(); for (const c of all) b.add(c.id.split(".")[0], ComponentKind, c); const w: any = createWorld(b.build(), opt); return w; }
export const cw = (w: any) => w.kernels ? CM.createWordCommands(w) : CM.createCommandBuffer();
