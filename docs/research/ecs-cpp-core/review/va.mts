import { readFileSync } from "node:fs";
const vm = () => readFileSync("/proc/self/status", "utf8").match(/Vm(Size|RSS):\s+\d+/g)!.join(" ");
console.log(vm());
const a: any[] = []; let n = 0;
try { for (; n < Number(process.argv[2]); n++) a.push(new (SharedArrayBuffer as any)(65560, { maxByteLength: 2 ** 28 + 24 })); } catch (e) { console.log("failed at", n, (e as Error).message); }
console.log(n, vm());
for (const b of a) b.grow(130000);
console.log("grown", vm());
