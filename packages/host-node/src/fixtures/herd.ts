import {
  type ComponentOf,
  commands,
  defineComponent,
  definePlugin,
  defineResource,
  defineSystem,
  f32,
  type Plugin,
  parallelQuery,
  query,
  type ResourceOf,
  read,
  res,
  resMut,
  Startup,
  Time,
  Update,
  u32,
  world,
  write,
} from "@icicle-engine/core";

export const Place: ComponentOf<{ x: number }> = defineComponent("herd.Place", {
  x: f32.default(3),
});
export const Young: ComponentOf<{ age: number }> = defineComponent("herd.Young", { age: u32 });
/** What a Slice of `herd.look` saw: 1 a moved Place, 2 a Young, 4 a moved Place of a Young. */
export const Seen: ComponentOf<{ last: number; all: number }> = defineComponent("herd.Seen", {
  last: u32,
  all: u32.default(7),
});
/** What `herd.cull` saw before it spawned a Young, after that, and after it despawned it: a bit each. */
export const Culled: ResourceOf<{ last: number }> = defineResource("herd.Culled", { last: u32 });

const seed = defineSystem({
  id: "herd.seed",
  on: Startup,
  params: { cmd: commands() },
  run({ cmd }) {
    for (let i = 0; i < 2000; i++) cmd.spawn([Seen]);
    for (let i = 0; i < 600; i++) cmd.spawn([Place, { x: i }]);
  },
});

/** Moves one Place every third frame; a Young is born in frames 4, 10, ... and gone two frames later. */
const live = defineSystem({
  id: "herd.live",
  on: Update,
  params: {
    places: query([write(Place)]),
    young: query([read(Young)]),
    cmd: commands(),
    time: res(Time),
  },
  run({ places, young, cmd, time: { frame } }) {
    if (frame % 3 === 0) {
      const place = places.row(Place);
      let done = false;
      places.forEachChunk((chunk) => {
        if (done) return;
        done = true;
        place.load(chunk, 7);
        place.f32[place.at.x] = frame / 2;
        place.store(chunk, 7);
      });
    }
    if (frame % 6 === 4) cmd.spawn([Place], [Young]);
    if (frame % 6 === 0)
      young.forEach((_, e) => {
        cmd.despawn(e);
      });
  },
});

const look = defineSystem({
  id: "herd.look",
  on: Update,
  after: [live],
  params: {
    seen: parallelQuery([write(Seen)]),
    moved: query([], { changed: [Place] }),
    young: query([read(Young)]),
    movedYoung: query([read(Young)], { changed: [Place] }),
  },
  run({ seen, moved, young, movedYoung }) {
    const bits = Number(moved.any()) + 2 * Number(young.any()) + 4 * Number(movedYoung.any());
    const row = seen.row(Seen);
    seen.forEachChunk((chunk, from, to) => {
      for (let i = from; i < to; i++) {
        row.load(chunk, i);
        row.u32[row.at.last] = bits;
        row.u32[row.at.all] = Math.imul(row.u32[row.at.all] as number, 31) + bits;
        row.store(chunk, i);
      }
    });
  },
});

const cull = defineSystem({
  id: "herd.cull",
  on: Update,
  after: [look],
  params: {
    w: world(),
    fresh: query([read(Young)], { changed: [Young] }),
    culled: resMut(Culled),
  },
  run({ w, fresh, culled }) {
    let bits = Number(fresh.any());
    const e = w.spawn([Young]);
    bits += 2 * Number(fresh.any());
    w.despawn(e);
    culled.last = bits + 4 * Number(fresh.any());
  },
});

/** A herd whose Systems ask `any` again and again: in Slices, after Commands, and while the World changes. */
export const HerdPlugin: Plugin = definePlugin({
  name: "herd",
  register: [Place, Young, Seen, Culled, seed, live, look, cull],
});
