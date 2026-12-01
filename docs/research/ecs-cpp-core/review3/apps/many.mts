import { readFileSync } from "node:fs";
const k:any = await import(process.argv[2]+"/packages/core/src/index.ts");
const st=()=>readFileSync("/proc/self/status","utf8").match(/Vm(Size|RSS|Peak):\s+\d+/g)!.join(" ");
console.log("start",st());
let t=performance.now();
for(let i=1;i<=+process.argv[3];i++){const a=k.createApp({plugins:[k.TransformPlugin]});await a.start();a.step(1/60);await a.dispose();
 if(i===1||i%200===0){console.log(i,(performance.now()-t).toFixed(0)+"ms",st(), readFileSync("/proc/self/maps","utf8").split("\n").length);}}
