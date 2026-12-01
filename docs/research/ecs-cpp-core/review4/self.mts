import { C, mk, cw } from "./lib.mts";
const w = mk([C.ChildOf]); const c = cw(w);
c.spawn([C.ChildOf]); // its parent is Entity 0, which is itself
c.replay(w);
console.log("children(0)", w.children(0), "roots", w.roots());
setTimeout(() => {}, 0);
if (process.argv[3] === "cmd") { c.despawn(0); c.replay(w); } else w.despawn(0);
console.log("alive", w.alive(0));
