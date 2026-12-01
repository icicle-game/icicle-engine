import { readFileSync } from "node:fs";
const s=performance.now();
const k:any = await import(process.argv[2]+"/packages/core/src/index.ts");
const i=performance.now();
const a=k.createApp({plugins:[k.TransformPlugin]});await a.start();a.step(1/60);
const e=performance.now();
console.log("import",(i-s).toFixed(0),"app",(e-i).toFixed(1),readFileSync("/proc/self/status","utf8").match(/Vm(Size|RSS|Peak|HWM):\s+\d+/g)!.join(" "));
