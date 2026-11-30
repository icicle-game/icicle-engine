// node mkproj.mjs <entities> <out>: the 3D template with a Scene of that many extra Entities.
import { cpSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";

const R =
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const [n, out] = process.argv.slice(2);
rmSync(out, { recursive: true, force: true });
cpSync(`${R}/templates/3d`, out, { recursive: true });
const find = (d) =>
  readdirSync(d, { withFileTypes: true }).flatMap((e) =>
    e.isDirectory() ? find(`${d}/${e.name}`) : e.name.endsWith(".scene") ? [`${d}/${e.name}`] : [],
  );
const [scene] = find(out);
let text = readFileSync(scene, "utf8");
const add = [];
for (let i = 0; i < Number(n) / 10; i++) {
  add.push(`\n[[entities]]\nid = "Group${i}"\n\n[entities.components."icicle.Transform"]\ntranslation = [${i % 50}.0, 0.5, ${(i / 50) | 0}.0]\n${process.env.MESH ? `\n[entities.components."game.Spin"]\nspeed = 1.0\n` : ""}`);
  for (let k = 0; k < 9; k++)
    add.push(`\n[[entities]]\nid = "Group${i}/Item${k}"\n\n[entities.components."icicle.ChildOf"]\nparent = "Group${i}"\n\n[entities.components."icicle.Transform"]\ntranslation = [${k}.0, 1.0, 0.0]\n${process.env.MESH ? `\n[entities.components."icicle.MeshRenderer"]\nmesh = "icicle.mesh:w97938tygd#mesh/Cube"\n` : ""}`);
}
if (!/icicle.ChildOf/.test(text)) text = text.replace(/\[components\]\n/, '[components]\n"icicle.ChildOf" = 1\n');
writeFileSync(scene, text + add.join(""));
console.log(scene);
