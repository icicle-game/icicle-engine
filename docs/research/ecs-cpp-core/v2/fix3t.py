p='src/ecs-core.test.ts'; t=open(p).read()
a=t.index('  test("a Cursor as a value gives')
t=t[:a]+'''  test("Commands that a value's getter records come before the Command with that value", () => {
    const { world } = app;
    const doomed = world.spawn([B, { y: 9 }]);
    const held = world.spawn();
    step((cmd) => {
      const first = cmd.spawn([B, { y: 1 }]);
      cmd.spawn([
        A,
        {
          get x() {
            const inner = cmd.spawn([
              A,
              {
                get x() {
                  cmd.spawn([B, { y: 2 }]);
                  return 1;
                },
              },
            ]);
            cmd.insert(inner, Link, { to: inner });
            cmd.despawn(doomed);
            cmd.remove(first, B);
            return 2;
          },
        },
      ]);
      cmd.insert(held, A, {
        get x() {
          cmd.spawn([B, { y: 4 }]);
          return 3;
        },
      });
      cmd.spawn([B, { y: 5 }]);
    });
    expect(world.alive(doomed)).toBe(false);
    expect(rows(A).sort()).toEqual([1, 2, 3]);
    expect(rows(B).sort()).toEqual([2, 4, 5]);
    const links: number[] = [];
    world.query(query([read(Link), read(A)])).forEach(({ to }, a, e) => {
      links.push(to - (e as number), a.x);
    });
    expect(links).toEqual([0, 1]);
  });

  test("a getter may record a value of the Component that it is in", () => {
    const e = app.world.spawn();
    step((cmd) => {
      cmd.spawn([
        Wide,
        {
          n: 1,
          get d() {
            cmd.insert(e, Wide, { n: 7, d: 8 });
            return 2;
          },
        },
      ]);
    });
    const found: number[][] = [];
    app.world.query(query([read(Wide)])).forEach(({ n, d }) => {
      found.push([n, d]);
    });
    expect(found.sort()).toEqual([
      [1, 2],
      [7, 8],
    ]);
  });

  test("a getter's Commands stay when its Command's value then throws, and it runs once", () => {
    let ran = 0;
    step((cmd) => {
      expect(() =>
        cmd.spawn([
          Kind,
          {
            get kind(): "a" {
              cmd.spawn([B, { y: 1 }]);
              return "bad" as "a";
            },
          },
        ]),
      ).toThrow("bad");
      cmd.spawn([B, { y: 2 }]);
      const a = {
        get x() {
          return ++ran;
        },
      };
      cmd.spawn([A, a], [Held as never, 3 as never]);
    });
    expect(rows(B)).toEqual([1, 2]);
    expect(ran).toBe(1);
    expect(rows(A)).toEqual([1]);
  });

'''+t[a:]
a=t.index('test("more Archetypes than a World')
t=t[:a]+'''/** A World in shared memory of at most so many pages of 64 KiB, and its Header. */
async function small(components: readonly AnyComponent[], maximum = 1024) {
  const { createWorld } = await import("./world.ts");
  const { createRegistryBuilder } = await import("./registry.ts");
  const { ComponentKind } = await import("./component.ts");
  const { H, HEADER } = await import("./kernels.ts");
  const builder = createRegistryBuilder();
  for (const c of components) builder.add("core", ComponentKind, c);
  const memory = new WebAssembly.Memory({ initial: 256, maximum, shared: true });
  const w = createWorld(builder.build(), { memory, pageBytes: 65536 });
  return { w, header: () => new Uint32Array(memory.buffer, HEADER, H.words), H };
}

test("a parent that there is no room to give or take leaves the Entity among its siblings", async () => {
  const { w, header, H } = await small([ChildOf, A]);
  const roots = [1, 2, 3].map((x) => w.spawn([A, { x }]));
  const [parent, e] = roots as [Entity, Entity, Entity];
  header()[H.chunkLimit] = 1;
  expect(() => w.insert(e, ChildOf, { parent })).toThrow("full");
  expect(w.roots()).toEqual(roots);
  header()[H.chunkLimit] = 2;
  const kids = [1, 2, 3].map((x) => w.spawn([A, { x }], [ChildOf, { parent }]));
  for (let i = 3; i < 256; i++) w.spawn([A, { x: i }]);
  expect(() => w.remove(kids[1] as Entity, ChildOf)).toThrow("full");
  expect(w.children(parent)).toEqual(kids);
  w.despawn(kids[1] as Entity);
  expect(w.children(parent)).toEqual([kids[0], kids[2]]);
});

test("an Archetype that there is no room for is not there the next time", async () => {
  const tags = Array.from({ length: 60 }, (_, i) => defineTag(`core.S${i}`));
  const { w } = await small([A, ...tags], 257);
  const of = (n: number) => tags.filter((_, i) => n & (1 << i)).map((t) => [t] as const);
  let n = 0;
  expect(() => {
    for (; ; n++) w.spawn(...(of(n) as never[]));
  }).toThrow("full");
  for (let k = 0; k < 3; k++) {
    expect(() => w.spawn(...(of(n) as never[]))).toThrow("full");
    expect(w.archetypes.length).toBe(n);
  }
});

test("a subtree whose indices there is no room to keep is not despawned in part", async () => {
  const { w, header, H } = await small([ChildOf, A], 256);
  const parent = w.spawn();
  const kids = Array.from({ length: 100 }, () => w.spawn([ChildOf, { parent }]));
  const heap = header()[H.heap] as number;
  header()[H.heap] = 2 ** 24 - 64;
  expect(() => w.despawn(parent)).toThrow("full");
  expect(w.alive(parent)).toBe(true);
  expect(w.children(parent)).toEqual(kids);
  expect(w.roots()).toEqual([parent]);
  header()[H.heap] = heap;
  w.despawn(parent);
  expect(w.roots()).toEqual([]);
  expect(kids.some((k) => w.alive(k))).toBe(false);
});

test("at the limit a spare Chunk of another Archetype is used while there is room for a new one", async () => {
  const { w, header, H } = await small([A, B]);
  w.despawn(w.spawn([A, { x: 1 }]));
  header()[H.chunkLimit] = 1;
  expect(w.get(w.spawn([B, { y: 2 }]), B)).toEqual({ y: 2 });
});

'''+t[a:]
if 'type Entity' not in t: pass
open(p,'w').write(t)
