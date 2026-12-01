const [root] = process.argv.slice(2);
const C = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
let pm: any; try { ({ pageMemory: pm } = await import(`${root}/packages/core/src/kernels.ts`)); } catch {}
const apps: any[] = []; let wasm = 0;
try { for (let i = 0; i < +process.argv[3]; i++) { const a = C.createApp({ plugins: [C.TransformPlugin], executor: "single" }); if (a.world.kernels) wasm++; apps.push(a); } } catch (e) { console.log("threw", String(e)); }
console.log(apps.length, "apps,", wasm, "with wasm; VSZ/RSS", (await import("node:fs")).readFileSync("/proc/self/status", "utf8").match(/Vm(Size|RSS):.*/g));
