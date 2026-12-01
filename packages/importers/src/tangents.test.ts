// biome-ignore-all lint/style/noNonNullAssertion: fixtures index arrays within their lengths.
import { generateTangents } from "mikktspace";
import { describe, expect, test } from "vitest";
import { random } from "./corpus.fixture.ts";
import { cornerTangents, type GenerateTangents } from "./tangents.ts";

interface Corners {
  readonly positions: Float32Array;
  readonly normals: Float32Array;
  readonly uvs: Float32Array;
}

/** Triangles of three corners of a position, a normal and a uv each. */
function corners(count: number, triangle: (t: number) => readonly (readonly number[])[]): Corners {
  const out = {
    positions: new Float32Array(count * 9),
    normals: new Float32Array(count * 9),
    uvs: new Float32Array(count * 6),
  };
  for (let t = 0; t < count; t++) {
    for (const [c, values] of triangle(t).entries()) {
      out.positions.set(values.slice(0, 3), (t * 3 + c) * 3);
      out.normals.set(values.slice(3, 6), (t * 3 + c) * 3);
      out.uvs.set(values.slice(6, 8), (t * 3 + c) * 2);
    }
  }
  return out;
}

const on = (t: number, count: number) => {
  const angle = (t / count) * 2 * Math.PI;
  return [Math.cos(angle), Math.sin(angle)] as const;
};
const up = [0, 1, 0];
const right = [1, 0, 0];

/** A dome of `count` triangles around one point, whose uvs are its plan, mirrored at x = 0 or not. */
const dome = (count: number, mirrored = false): Corners =>
  corners(count, (t) => {
    const middle = t + 0.5 < count * 0.75 && t + 0.5 > count * 0.25 ? -1 : 1;
    const at = (i: number) => {
      const [x, z] = on(i % count, count);
      const normal = [x * 0.6, 0.8, z * 0.6];
      return [x, -0.5, z, ...normal, (mirrored ? middle : 1) * x, z];
    };
    return [[0, 0, 0, ...up, 0, 0], at(t + 1), at(t)];
  });

/** The tangents, and how many triangles MikkTSpace was given. */
function tangentsOf({ positions, normals, uvs }: Corners) {
  let given = 0;
  const generate: GenerateTangents = (...streams) => {
    given += streams[0].length / 9;
    return generateTangents(...streams);
  };
  const tangents = cornerTangents(generate, positions, normals, uvs);
  return { tangents, given };
}

function mikkTSpace({ positions, normals, uvs }: Corners): Float32Array {
  return generateTangents(positions, normals, uvs).map((v, i) => (i % 4 === 3 ? -v : v));
}

describe("what MikkTSpace takes the square of their count for is not given to it", () => {
  test.each<[string, Corners]>([
    ["triangles around one point", dome(70_000)],
    [
      "triangles whose corners at one point all differ",
      corners(70_000, (t) => {
        const [x, z] = on(t, 70_000);
        const [x1, z1] = on(t + 1, 70_000);
        return [
          [0, 1, 0, ...up, t / 70_000, 1],
          [x1, 0, z1, ...up, (t + 1) / 70_000, 0],
          [x, 0, z, ...up, t / 70_000, 0],
        ];
      }),
    ],
    [
      "triangles that share an edge",
      corners(70_000, (t) => {
        const [x, z] = on(t, 70_000);
        return [
          [0, 0, 0, ...right, 0, 0],
          [0, 1, 0, ...right, 0, 1],
          [x, 0, z, ...right, 1, 0],
        ];
      }),
    ],
    [
      "many points of many triangles each",
      corners(600_000, (t) => {
        const fan = Math.floor(t / 600);
        const [x, z] = on(t % 600, 600);
        const [x1, z1] = on((t + 1) % 600, 600);
        return [
          [fan * 3, 0, 0, ...up, 0, 0],
          [fan * 3 + x1, 0, z1, ...up, x1, z1],
          [fan * 3 + x, 0, z, ...up, x, z],
        ];
      }),
    ],
  ])("%s", (_, mesh) => {
    const { tangents, given } = tangentsOf(mesh);
    expect(given).toBe(0);
    let wrong = 0;
    for (let c = 0; c < tangents.length / 4; c++) {
      const [x, y, z, w] = tangents.subarray(c * 4, c * 4 + 4) as unknown as number[];
      const [nx, ny, nz] = mesh.normals.subarray(c * 3, c * 3 + 3) as unknown as number[];
      const length = Math.hypot(x!, y!, z!);
      const dot = x! * nx! + y! * ny! + z! * nz!;
      if (!(Math.abs(length - 1) < 1e-5 && Math.abs(dot) < 1e-5 && Math.abs(w!) === 1)) wrong++;
    }
    expect(wrong).toBe(0);
    expect(tangentsOf(mesh).tangents).toEqual(tangents);
  });

  test("but for triangles of no area, which take the tangents it makes of others", () => {
    const count = 400;
    const next = random(7);
    const some = dome(count);
    const copied = Array.from({ length: 9000 }, () => {
      const t = next() % count;
      return [t * 3 + (next() % 3), t * 3 + (next() % 3)] as const;
    });
    const lone = [9, 9, 9, ...up, 0, 0];
    const corner = (c: number) => [
      ...some.positions.subarray(c * 3, c * 3 + 3),
      ...some.normals.subarray(c * 3, c * 3 + 3),
      ...some.uvs.subarray(c * 2, c * 2 + 2),
    ];
    const mesh = corners(count + copied.length, (t) => {
      if (t % 2 === 0 && t / 2 < count) return [0, 1, 2].map((c) => corner((t / 2) * 3 + c));
      const [a, b] = copied[t < count * 2 ? t >> 1 : t - count]!;
      return t % 5 === 0 ? [lone, lone, corner(a)] : [corner(a), corner(b), corner(a)];
    });
    const { tangents, given } = tangentsOf(mesh);
    expect(given).toBe(count);
    const expected = mikkTSpace(mesh);
    // What is at no triangle of an area gets a tangent of its own.
    const isLone = (c: number) => mesh.positions[c * 3] === 9;
    for (let c = 0; c < expected.length / 4; c++) {
      if (isLone(c)) expected.set([1, 0, 0, 1], c * 4);
    }
    expect(tangents).toEqual(expected);
  });
});

test.each([false, true])(
  "a point of many triangles has about the tangents that MikkTSpace gives (mirrored: %s)",
  (mirrored) => {
    const [few, many] = [4000, 70_000];
    const expected = mikkTSpace(dome(few, mirrored));
    expect(tangentsOf(dome(few, mirrored)).tangents).toEqual(expected);
    const { tangents } = tangentsOf(dome(many, mirrored));
    for (let t = 0; t < few; t++) {
      const at = Math.floor(((t + 0.5) / few) * many) * 12;
      for (let k = 0; k < 12; k++) {
        expect(Math.abs(tangents[at + k]! - expected[t * 12 + k]!)).toBeLessThan(0.01);
      }
    }
  },
);
