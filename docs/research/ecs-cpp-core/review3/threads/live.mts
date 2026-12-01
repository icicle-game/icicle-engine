import v8 from "node:v8"; import vm from "node:vm";
const [root, mode] = process.argv.slice(2);
const k: any = await import(`${root}/packages/core/src/index.ts`); const { nodeHost } = await import(`${root}/packages/host-node/src/node-host.ts`);
const P = await k.importPlugin({ module: new URL("./letters-plug.ts?r=" + encodeURIComponent(root), import.meta.url).href, export: "P" });
const refs: any[] = [];
const mk = async () => { const a = k.createApp({ plugins: [P], host: nodeHost(), ...(mode === "par" ? { executor: "parallel", workers: 2 } : { executor: "single" }) }); await a.start(); a.world.spawn([k.Transform]); a.step(1 / 60); refs.push(new WeakRef(a.world)); await a.dispose(); };
for (let i = 0; i < 12; i++) await mk();
v8.setFlagsFromString("--expose-gc"); const gc = vm.runInNewContext("gc");
for (let i = 0; i < 8; i++) { await new Promise((r) => setTimeout(r, 200)); gc(); }
console.log(root.slice(-12), mode, "alive", refs.filter((r) => r.deref()).length, "of 12"); process.exit(0);
