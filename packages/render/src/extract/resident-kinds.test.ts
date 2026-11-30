import type { AssetHandle, Logger } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { Placements, type ResidentKind } from "./resident-kinds.ts";

const [a, b, c, d] = [1, 2, 3, 4];
const refs = ["", "acme.rock:a", "acme.rock:b", "acme.rock:c", "acme.sound:d"];

/** A kind with room for `room` Assets, which are resident as `placedAs` says. */
function setup(room: number, placedAs: ResidentKind["place"] = () => ({ placement: "resident" })) {
  const held = new Set<AssetHandle>();
  const calls: string[] = [];
  const rocks: ResidentKind = {
    id: "acme.rock",
    place(asset, ref, data) {
      calls.push(`place ${ref} ${data}`);
      if (held.size === room) throw new RangeError("The quarry is full.");
      held.add(asset);
      return placedAs(asset, ref, data);
    },
    remove(asset, ref, released) {
      calls.push(`remove ${ref} ${released ? "released" : "failed"}`);
      held.delete(asset);
    },
  };
  const placements = new Placements(
    { info: (asset) => ({ ref: refs[asset] as string }), get: (asset) => `data ${asset}` },
    [rocks],
  );
  return (...events: (readonly [AssetHandle, string])[]) => {
    const warnings: unknown[] = [];
    const log = { warn: (...args: unknown[]) => void warnings.push(args) };
    placements.apply(
      events.map(([asset, event]) => ({ asset, event })),
      log as unknown as Logger,
    );
    return { calls: calls.splice(0), warnings, now: [...placements] };
  };
}

test("an Asset of a resident kind is placed when its load takes effect and taken off when it fails or is released; one of another kind is left alone", () => {
  const apply = setup(3);
  expect(apply([a, "loaded"], [d, "loaded"])).toEqual({
    calls: ["place acme.rock:a data 1"],
    warnings: [],
    now: [[a, { ref: "acme.rock:a", placement: "resident" }]],
  });
  expect(apply([a, "released"], [b, "failed"], [d, "released"])).toEqual({
    calls: ["remove acme.rock:a released", "remove acme.rock:b failed"],
    warnings: [],
    now: [
      [a, { ref: "acme.rock:a", placement: "placeholder" }],
      [b, { ref: "acme.rock:b", placement: "placeholder" }],
    ],
  });
});

test("an Asset there is no room for is refused with a warning, and a reload tries again in the room there is then", () => {
  const apply = setup(1);
  const reason = "The quarry is full.";
  const refused = [b, { ref: "acme.rock:b", placement: "refused", reason }];
  expect(apply([a, "loaded"], [b, "loaded"])).toMatchObject({
    calls: ["place acme.rock:a data 1", "place acme.rock:b data 2", "remove acme.rock:b failed"],
    warnings: [[`acme.rock:b is not resident: ${reason}`, { ref: "acme.rock:b", reason }]],
    now: [[a, { placement: "resident" }], refused],
  });
  // Room alone does not bring it back.
  expect(apply([a, "released"]).now[1]).toEqual(refused);
  expect(apply([b, "reloaded"])).toEqual({
    calls: ["place acme.rock:b data 2"],
    warnings: [],
    now: [expect.anything(), [b, { ref: "acme.rock:b", placement: "resident" }]],
  });
});

test("an Asset resident in a smaller size, or without a part, is warned about with why", () => {
  const reason = "There is little stone.";
  const apply = setup(3, (asset) =>
    asset === c
      ? { placement: "downgraded", size: 2, from: 3, reason }
      : { placement: "resident", reason },
  );
  expect(apply([c, "loaded"], [a, "loaded"])).toMatchObject({
    warnings: [
      [
        `acme.rock:c is resident at 2×2 instead of 3×3: ${reason}`,
        { ref: "acme.rock:c", size: 2, from: 3, reason },
      ],
      [`acme.rock:a is resident only in part: ${reason}`, { ref: "acme.rock:a", reason }],
    ],
    now: [
      [c, { ref: "acme.rock:c", placement: "downgraded", size: 2, from: 3, reason }],
      [a, { ref: "acme.rock:a", placement: "resident", reason }],
    ],
  });
});

test("an error that is not about room is thrown on", () => {
  const apply = setup(1, () => {
    throw new TypeError("broken");
  });
  expect(() => apply([a, "loaded"])).toThrow(new TypeError("broken"));
});
