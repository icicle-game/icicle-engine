// node prof.mjs x.cpuprofile [n]: self time by function, and by file.
import { readFileSync } from "node:fs";

const p = JSON.parse(readFileSync(process.argv[2], "utf8"));
const n = Number(process.argv[3] ?? 30);
const byId = new Map(p.nodes.map((x) => [x.id, x]));
const self = new Map();
const total = new Map();
const parent = new Map();
for (const x of p.nodes) for (const c of x.children ?? []) parent.set(c, x.id);
let sum = 0;
const key = (x) => {
  const f = x.callFrame;
  const url = f.url.replace(/.*\/(packages|node_modules)\//, "").replace(/.*\//, (m) => (m.length > 40 ? "" : m));
  return `${f.functionName || "(anon)"} ${url}:${f.lineNumber + 1}`;
};
p.samples.forEach((id, i) => {
  const dt = p.timeDeltas[i + 1] ?? 0;
  const x = byId.get(id);
  if (/^\(idle\)|^\(program\)/.test(x.callFrame.functionName)) return;
  sum += dt;
  self.set(key(x), (self.get(key(x)) ?? 0) + dt);
  const seen = new Set();
  for (let a = id; a !== undefined; a = parent.get(a)) {
    const k = key(byId.get(a));
    if (seen.has(k)) continue;
    seen.add(k);
    total.set(k, (total.get(k) ?? 0) + dt);
  }
});
const show = (m, title) => {
  console.log(`-- ${title} (sum ${(sum / 1000).toFixed(0)} ms)`);
  for (const [k, v] of [...m].sort((a, b) => b[1] - a[1]).slice(0, n))
    console.log(`${((100 * v) / sum).toFixed(1).padStart(5)}% ${(v / 1000).toFixed(0).padStart(7)} ms  ${k}`);
};
show(self, "self");
if (process.argv[4]) show(total, "total");
