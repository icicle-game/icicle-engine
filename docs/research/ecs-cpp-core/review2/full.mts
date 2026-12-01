import { builderOf, core } from "./lib.mts";
const m = await core(); const { c, w, h, cmd, k } = m;
const A = c.defineComponent("t.A", { x: c.f32 });
const mk = () => {
  const memory = k.pageMemory();
  const world = w.createWorld(builderOf(m, [A]), { memory });
  return { world, st: new Uint32Array(memory.buffer, k.HEADER, k.H.words) };
};
{
  const { world, st } = mk();
  const a = world.spawn([A, { x: 1 }]), b = world.spawn([A, { x: 2 }]), d = world.spawn([A, { x: 3 }]);
  st[k.H.chunkLimit] = 1;
  const q = cmd.createWordCommands(world); q.insert(b, h.ChildOf, { parent: a });
  try { q.replay(world); } catch (e) { console.log(String(e)); }
  console.log("insert: roots expect", [a, b, d], "got", world.roots());
  world.despawn(b);
  console.log("then despawn(b): roots expect", [a, d], "got", world.roots());
}
{
  const { world, st } = mk();
  const p = world.spawn([A, { x: 1 }]);
  const [x, y, z] = [0, 1, 2].map(() => world.spawn([A, { x: 1 }], [h.ChildOf, { parent: p }]));
  for (let i = 0; i < 255; i++) world.spawn([A, { x: 1 }]);
  st[k.H.chunkLimit] = 2;
  try { world.remove(y, h.ChildOf); } catch (e) { console.log(String(e)); }
  console.log("remove: children expect", [x, y, z], "got", world.children(p), "ChildOf", world.get(y, h.ChildOf));
  world.despawn(y);
  console.log("then despawn(y): children expect", [x, z], "got", world.children(p));
}
{
  // a spare Chunk of the same size is not used at the limit while the block has room
  const { world, st } = mk();
  world.despawn(world.spawn([A]));
  world.spawn([h.ChildOf, { parent: world.spawn() }]);
}
