const root=process.argv[2]!;
const t0=performance.now();
const core=await import(root+"/packages/core/src/index.ts");
const node=await import(root+"/packages/host-node/src/index.ts");
console.log(Object.keys(node).join(" "));
console.log("import",performance.now()-t0);
