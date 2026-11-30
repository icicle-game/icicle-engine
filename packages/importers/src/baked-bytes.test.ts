// biome-ignore-all lint/style/noNonNullAssertion: fixtures index arrays within their lengths.
import {
  type Accessor,
  Document,
  type Primitive,
  type TypedArray,
  WebIO,
} from "@gltf-transform/core";
import { importAsset, memoryAssetSource } from "@icicle-engine/core";
import { decodeBakedMesh } from "@icicle-engine/render";
import { MeshoptClusterizer } from "meshoptimizer/clusterizer";
import { MeshoptSimplifier } from "meshoptimizer/simplifier";
import { afterEach, expect, test, vi } from "vitest";
import { bakeMesh, type MeshBakeOptions, type MeshSource } from "./bake-mesh.ts";
import { gltfImporter } from "./gltf-importer.ts";
import { gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } from "./material-mappers.ts";

// Digests pin Baked Data: the same source bakes to the same bytes whatever the Importer does inside.

type Floats = Float32Array<ArrayBuffer>;

/** A bumpy n×n quad grid, shifted by `z`; only IEEE-exact arithmetic, so every engine builds the same one. */
function surface(n: number, z = 0) {
  const at = (x: number, y: number) => y * (n + 1) + x;
  const count = (n + 1) ** 2;
  const positions: Floats = new Float32Array(count * 3);
  const normals: Floats = new Float32Array(count * 3);
  const uvs: Floats = new Float32Array(count * 2);
  for (let y = 0; y <= n; y++) {
    for (let x = 0; x <= n; x++) {
      const u = (2 * x) / n - 1;
      const v = (2 * y) / n - 1;
      const bump = ((x * 7 + y * 13) % 5) / 40;
      positions.set([u * 4, u * u * v - v * v + bump, v * 4 + z], at(x, y) * 3);
      const normal = [-u * v, 2, v - (u * u) / 2];
      const length = Math.sqrt(normal[0]! ** 2 + normal[1]! ** 2 + normal[2]! ** 2);
      normals.set(
        normal.map((c) => c / length),
        at(x, y) * 3,
      );
      // Mirrored at the middle, so tangents flip along it.
      uvs.set([Math.abs(u), v / 2 + 0.5], at(x, y) * 2);
    }
  }
  const list: number[] = [];
  for (let y = 0; y < n; y++) {
    for (let x = 0; x < n; x++) {
      list.push(at(x, y), at(x, y + 1), at(x + 1, y));
      list.push(at(x + 1, y), at(x, y + 1), at(x + 1, y + 1));
    }
  }
  return { positions, normals, uvs, indices: new Uint32Array(list) };
}

/** Two strips of axis-aligned quads mirrored at a shared line, whose tangents hold 0 and -0. */
function quads(n: number) {
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  for (let i = 0; i <= n; i++) {
    for (const side of [-1, 0, 1]) {
      positions.push(i, 0, side);
      normals.push(0, 1, 0);
      uvs.push(i / n, side === 0 ? 0 : 1);
    }
  }
  for (let i = 0; i < n; i++) {
    for (const s of [0, 1]) {
      const a = i * 3 + s;
      indices.push(a, a + 1, a + 3, a + 3, a + 1, a + 4);
    }
  }
  return {
    positions: new Float32Array(positions),
    normals: new Float32Array(normals),
    uvs: new Float32Array(uvs),
    indices: new Uint32Array(indices),
  };
}

const png = Uint8Array.from(
  atob(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==",
  ),
  (c) => c.charCodeAt(0),
);

async function sha256(parts: BlobPart[]): Promise<string> {
  const digest = await crypto.subtle.digest("SHA-256", await new Blob(parts).arrayBuffer());
  return Array.from(new Uint8Array(digest, 0, 8), (b) => b.toString(16).padStart(2, "0")).join("");
}

/** A one-Mesh glTF document under construction. */
class Source {
  readonly doc = new Document();
  readonly buffer = this.doc.createBuffer();
  readonly mesh = this.doc.createMesh("M");
  readonly node = this.doc.createNode("N").setMesh(this.mesh);

  constructor() {
    this.doc.createScene().addChild(this.node);
  }

  accessor(size: number, array: TypedArray, normalized = false): Accessor {
    return this.doc
      .createAccessor()
      .setType(size === 1 ? "SCALAR" : (`VEC${size}` as "VEC3"))
      .setArray(array)
      .setNormalized(normalized)
      .setBuffer(this.buffer);
  }

  primitive(
    attributes: Record<string, readonly [size: number, array: TypedArray, normalized?: boolean]>,
    indices?: Uint32Array<ArrayBuffer>,
  ): Primitive {
    const p = this.doc.createPrimitive();
    for (const [name, [size, array, normalized]] of Object.entries(attributes)) {
      p.setAttribute(name, this.accessor(size, array, normalized));
    }
    if (indices) p.setIndices(this.accessor(1, indices));
    this.mesh.addPrimitive(p);
    return p;
  }

  normalMap(p: Primitive, texCoord = 0): void {
    const image = this.doc.createTexture().setImage(png).setMimeType("image/png");
    const material = this.doc.createMaterial("Bumpy").setNormalTexture(image);
    material.getNormalTextureInfo()!.setTexCoord(texCoord);
    p.setMaterial(material);
  }

  async import(settings = "") {
    const files = {
      "m.glb": await new WebIO().writeBinary(this.doc),
      "m.glb.import": `sdfResolution = 0\n${settings}`,
    };
    return importAsset(gltfImporter, "m.glb", memoryAssetSource("t", files).read, [
      gltfPbrMapper,
      gltfUnlitMapper,
      vrmMToonMapper,
    ]);
  }

  async digest(settings = ""): Promise<string> {
    const { assets, chunks } = await this.import(settings);
    return sha256(
      Object.entries({ ...assets, ...chunks }).flatMap(([name, data]) => [
        `${name} ${data.length} `,
        data as Uint8Array<ArrayBuffer>,
      ]),
    );
  }
}

const outlines = "outlineNormals = true\n";

afterEach(() => {
  vi.restoreAllMocks();
  vi.doUnmock("mikktspace");
});

test("a smooth surface bakes to the same streamed bytes", async () => {
  const { positions, normals, uvs, indices } = surface(64);
  const source = new Source();
  source.primitive(
    { POSITION: [3, positions], NORMAL: [3, normals], TEXCOORD_0: [2, uvs] },
    indices,
  );
  expect([await source.digest(), await source.digest(outlines)]).toMatchInlineSnapshot(`
    [
      "301e5139e9de6c42",
      "73c781572b940816",
    ]
  `);
});

test("a surface without normals or uvs bakes to the same flat-shaded bytes", async () => {
  const { positions, indices } = surface(40);
  const source = new Source();
  source.primitive({ POSITION: [3, positions] }, indices);
  expect(await source.digest(outlines)).toMatchInlineSnapshot(`"706143045d0a0632"`);
});

test("normal-mapped surfaces bake to the same generated tangents and corner splits", async () => {
  const digests: string[] = [];
  for (const { positions, normals, uvs, indices } of [surface(40), quads(30)]) {
    const base = { POSITION: [3, positions], TEXCOORD_0: [2, uvs] } as const;
    const smooth = new Source();
    smooth.normalMap(smooth.primitive({ ...base, NORMAL: [3, normals] }, indices));
    digests.push(await smooth.digest(outlines));
    const flat = new Source();
    flat.normalMap(flat.primitive(base, indices));
    digests.push(await flat.digest());
    const uv1 = new Source();
    const swapped = uvs.map((_, i) => uvs[i ^ 1]!);
    uv1.normalMap(
      uv1.primitive({ ...base, NORMAL: [3, normals], TEXCOORD_1: [2, swapped] }, indices),
      1,
    );
    digests.push(await uv1.digest());
    const provided = new Source();
    const tangents = new Float32Array((positions.length / 3) * 4).map((_, i) =>
      i % 4 === 0 ? 1 : i % 4 === 3 ? (i % 8) - 4 : -0,
    );
    provided.normalMap(
      provided.primitive({ ...base, NORMAL: [3, normals], TANGENT: [4, tangents] }, indices),
    );
    digests.push(await provided.digest());
  }
  expect(digests).toMatchInlineSnapshot(`
    [
      "4263db6cebd4532a",
      "0248656d130b91a0",
      "035b07642fa2f3c4",
      "e43b6bb5e2712d5f",
      "29a377d18e2c673a",
      "6cba07d592107592",
      "4f2e7a920255fe8b",
      "8fdd04f5184e026d",
    ]
  `);
});

test("corners whose tangents differ only in a zero's sign share a vertex with the first one's", async () => {
  for (const first of [0, -0]) {
    const tangents = [first, -first].flatMap((x) => [x, 0, 1, -1, x, 0, 1, -1, x, 0, 1, -1]);
    vi.doMock("mikktspace", () => ({ generateTangents: () => new Float32Array(tangents) }));
    const source = new Source();
    source.normalMap(
      source.primitive(
        {
          POSITION: [3, Float32Array.of(0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0)],
          NORMAL: [3, Float32Array.of(0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1)],
          TEXCOORD_0: [2, new Float32Array(8)],
        },
        Uint32Array.of(0, 1, 2, 2, 1, 3),
      ),
    );
    const { assets } = await source.import();
    const { normals } = decodeBakedMesh(assets["mesh/M"]!);
    expect(normals.length / 7).toBe(4);
    expect([0, 1, 2, 3].map((v) => normals[v * 7 + 3])).toEqual([first, first, first, -first]);
  }
});

/** Two sets of four influences per vertex, between one and eight of them nonzero. */
function influences(count: number) {
  const joints = [0, 1].map((s) =>
    Uint8Array.from({ length: count * 4 }, (_, i) => (i * 5 + s * 3) % 3),
  );
  const weights = [0, 1].map((s) =>
    Float32Array.from({ length: count * 4 }, (_, i) =>
      (i >> 2) % 3 < s || (i + s) % 4 > (i >> 2) % 5 ? 0 : ((i * 11 + s) % 17) + 1,
    ),
  );
  for (let v = 0; v < count; v++) weights[0]![v * 4] = 1;
  return { joints, weights };
}

test("skinned surfaces bake to the same joints and weights", async () => {
  const { positions, normals, uvs, indices } = surface(24);
  const { joints, weights } = influences(positions.length / 3);
  const source = new Source();
  source.primitive(
    {
      POSITION: [3, positions],
      NORMAL: [3, normals],
      TEXCOORD_0: [2, uvs],
      JOINTS_0: [4, joints[0]!],
      WEIGHTS_0: [4, weights[0]!],
      JOINTS_1: [4, joints[1]!],
      WEIGHTS_1: [4, weights[1]!],
    },
    indices,
  );
  const coat = surface(6, 20);
  const coatInfluences = influences(coat.positions.length / 3);
  source.primitive(
    {
      POSITION: [3, coat.positions],
      JOINTS_0: [4, coatInfluences.joints[1]!],
      WEIGHTS_0: [4, Uint8Array.from(coatInfluences.weights[0]!), true],
    },
    coat.indices,
  );
  const rigid = surface(5, 40);
  source.primitive({ POSITION: [3, rigid.positions] }, rigid.indices);
  const skin = source.doc.createSkin();
  for (const name of ["a", "b", "c"]) {
    const joint = source.doc.createNode(name);
    skin.addJoint(joint);
    source.node.addChild(joint);
  }
  source.node.setSkin(skin);
  expect(await source.digest(outlines)).toMatchInlineSnapshot(`"c92dea2c175fcdde"`);
});

test("Morph Targets bake to the same sparse deltas", async () => {
  const { positions, normals, uvs, indices } = surface(24);
  const source = new Source();
  const smooth = source.primitive(
    { POSITION: [3, positions], NORMAL: [3, normals], TEXCOORD_0: [2, uvs] },
    indices,
  );
  const small = surface(8, 20);
  const flat = source.primitive({ POSITION: [3, small.positions] }, small.indices);
  for (const p of [smooth, flat]) {
    const own = p.getAttribute("POSITION")!.getArray() as Floats;
    const deltas = (scale: number, every: number) =>
      source.accessor(
        3,
        own.map((c, i) => (Math.floor(i / 3) % every === 0 ? c * scale : 0)),
      );
    const target = (name: string) => {
      const made = source.doc.createPrimitiveTarget(name);
      p.addTarget(made);
      return made;
    };
    target("both").setAttribute("POSITION", deltas(0.25, 3)).setAttribute("NORMAL", deltas(-2, 4));
    target("normal only").setAttribute("NORMAL", deltas(0.125, 5));
    target("nothing");
    // The second Section has fewer Morph Targets than the Mesh.
    if (p === flat) continue;
    const quantized = Int8Array.from(own, (c) => c * 20);
    target("smooth only").setAttribute("POSITION", source.accessor(3, quantized, true));
  }
  source.mesh.setWeights([0.5, 0, 0.25]);
  expect(await source.digest()).toMatchInlineSnapshot(`"53f171e27e54e7df"`);
});

test("Sections of every triangle mode and attribute layout bake to the same bytes", async () => {
  const source = new Source();
  // Neighbours share the positions of one border, so the seam between them stays locked.
  const [a, b, c] = [surface(20), surface(20, 8), surface(20, 16)];
  const count = a.positions.length / 3;
  const rgba = Uint8Array.from({ length: count * 4 }, (_, i) => (i * 37) % 256);
  const rgb = Float32Array.from({ length: count * 3 }, (_, i) => (i % 9) / 8 - 0.0625);
  const full = { POSITION: [3, a.positions], NORMAL: [3, a.normals] } as const;
  source
    .primitive({ ...full, TEXCOORD_0: [2, a.uvs], COLOR_0: [4, rgba, true] }, a.indices)
    .setMaterial(source.doc.createMaterial("A"));
  source
    .primitive(
      {
        POSITION: [3, b.positions],
        NORMAL: [3, b.normals],
        TEXCOORD_1: [2, Uint16Array.from(b.uvs, (v) => v * 65535), true],
        COLOR_0: [3, rgb],
      },
      b.indices,
    )
    .setMaterial(source.doc.createMaterial("B"));
  source.primitive({ POSITION: [3, c.positions] }, c.indices);
  source.primitive(full).setMode(5);
  source.primitive({ POSITION: [3, b.positions] }).setMode(5);
  source.primitive(full).setMode(6);
  source.normalMap(source.primitive({ ...full, TEXCOORD_0: [2, a.uvs] }).setMode(6));
  expect(await source.digest(outlines)).toMatchInlineSnapshot(`"932bf543c83350d6"`);
});

test("quantized attributes bake to the same decoded bytes", async () => {
  const { positions, normals, uvs, indices } = surface(32);
  const digests: string[] = [];
  for (const normalized of [true, false]) {
    for (const withNormals of [true, false]) {
      const source = new Source();
      source.normalMap(
        source.primitive(
          {
            POSITION: [3, Int16Array.from(positions, (v) => v * 6000), normalized],
            TEXCOORD_0: [2, Uint16Array.from(uvs, (v) => v * 65535), true],
            ...(withNormals && {
              NORMAL: [3, Int8Array.from(normals, (v) => v * 127), true] as const,
            }),
          },
          indices,
        ),
      );
      digests.push(await source.digest(outlines));
    }
  }
  expect(digests).toMatchInlineSnapshot(`
    [
      "714678385d2addbb",
      "81f37eff1f0dad3f",
      "fbde51a07d748921",
      "bee9e8450c4f5d08",
    ]
  `);
});

test("degenerate sources bake to the same bytes", async () => {
  const digests: Record<string, string> = {};
  type Change = (s: ReturnType<typeof surface>) => void;
  const variants: Record<string, Change> = {
    "repeated corners": ({ indices: i }) => {
      for (let k = 0; k < i.length; k += 15) i[k + 1] = i[k]!;
    },
    "triangles listed twice": ({ indices }) => void indices.copyWithin(300, 0, 600),
    "one point": ({ positions }) => void positions.fill(1),
    "signed zeros": ({ positions: p }) => {
      for (let k = 0; k < p.length; k++) {
        if (k % 3 !== 1) p[k] = Math.round(p[k]! / 2) * (k % 2 ? 2 : -2);
      }
    },
    "a line": ({ positions: p }) => {
      for (let k = 0; k < p.length; k += 3) p.fill(k % 2 ? -0 : 0, k + 1, k + 3);
    },
    "no uv extent": ({ uvs }) => void uvs.fill(0.5),
    "normals without length": ({ normals }) => void normals.fill(0),
    "huge and tiny": ({ positions: p }) => {
      for (let k = 0; k < p.length; k++) p[k]! *= k % 2 ? 1e12 : 1e-20;
    },
    "not a number": ({ positions, normals }) => {
      positions[33] = Number.NaN;
      normals[66] = Number.NaN;
    },
  };
  for (const [name, change] of Object.entries(variants)) {
    for (const withNormals of [true, false]) {
      const s = surface(20);
      change(s);
      const source = new Source();
      const p = source.primitive(
        {
          POSITION: [3, s.positions],
          TEXCOORD_0: [2, s.uvs],
          ...(withNormals && { NORMAL: [3, s.normals] as const }),
        },
        s.indices,
      );
      // MikkTSpace traps on a Mesh with NaN or without any triangle area.
      if (!["one point", "a line", "not a number"].includes(name)) source.normalMap(p);
      digests[withNormals ? name : `${name}, flat`] = await source.digest(outlines);
    }
  }
  expect(digests).toMatchInlineSnapshot(`
    {
      "a line": "f46ae2192583234d",
      "a line, flat": "6a20dcb4a987a335",
      "huge and tiny": "cd1d2988c6655dbb",
      "huge and tiny, flat": "cebf643cb0e4fe69",
      "no uv extent": "f7766e25a55457aa",
      "no uv extent, flat": "0bf47614274cea7d",
      "normals without length": "4fac53726906d450",
      "normals without length, flat": "b5e41754d91d4b6b",
      "not a number": "1de54127c17d26b2",
      "not a number, flat": "a5ec128e1ee19fd6",
      "one point": "f3490c0197899d05",
      "one point, flat": "dc2edabe1b7a492d",
      "repeated corners": "65ca1c2c7d5a5390",
      "repeated corners, flat": "a84040f91189e4ab",
      "signed zeros": "4d0c93239a9936f0",
      "signed zeros, flat": "d6ea25f9f007d04f",
      "triangles listed twice": "c0fc6031267d2909",
      "triangles listed twice, flat": "b7a3619990de5abe",
    }
  `);
});

async function bakedDigest(source: MeshSource, options: MeshBakeOptions = {}): Promise<string> {
  const mesh = await bakeMesh(source, { ...options, sdfResolution: 0 });
  const parts: BlobPart[] = [];
  const add = (value: unknown) => {
    if (ArrayBuffer.isView(value)) parts.push(value as Uint8Array<ArrayBuffer>);
    else if (typeof value === "object" && value !== null) {
      for (const [k, v] of Object.entries(value)) {
        parts.push(k);
        add(v);
      }
    } else parts.push(String(value));
  };
  add(mesh);
  return sha256(parts);
}

test("shared, unused and loose vertices bake to the same Cluster DAG", async () => {
  const { positions, indices } = surface(60);
  const total = indices.length / 3;
  const section = (from: number, to: number, step = 1) => ({
    material: `${from}`,
    indices: indices.filter((_, i) => {
      const t = Math.floor(i / 3);
      return t >= from && t < to && t % step === 0;
    }),
  });
  const split = { positions, sections: [section(0, total / 2), section(total / 2, total)] };
  const paged = { streaming: true, pageClusterTarget: 8, rootPageClusterLimit: 4 };
  // Every other vertex is of no triangle, and the triangles run backwards through the rest.
  const last = (positions.length / 3) * 2 - 1;
  const sparse = new Float32Array((last + 1) * 3);
  for (let v = 0; v * 3 < positions.length; v++) {
    sparse.set(positions.subarray(v * 3, v * 3 + 3), (last - v * 2) * 3);
  }
  const reversed = [{ material: "m", indices: indices.map((i) => last - i * 2) }];
  const loose = [section(0, total, 5), section(1, total, 3)];
  const large = surface(120);
  // Five sheets that meet in one line of positions, each with its own vertices there.
  const sheet = surface(24);
  const sheetSize = sheet.positions.length;
  const fins = new Float32Array(sheetSize * 5);
  for (let i = 0; i < fins.length; i += 3) {
    const [x, y, z] = sheet.positions.subarray(i % sheetSize, (i % sheetSize) + 3);
    const turn = Math.floor(i / sheetSize) - 2;
    fins.set([x! + 4, y! * 0.1 + (x! + 4) * turn, z!], i);
  }
  for (let i = 0; i < fins.length; i += 3) if (fins[i] === 0) fins[i + 1] = 0;
  const finIndices = Uint32Array.from(
    { length: sheet.indices.length * 5 },
    (_, i) =>
      sheet.indices[i % sheet.indices.length]! +
      (Math.floor(i / sheet.indices.length) * sheetSize) / 3,
  );
  const none = [{ material: "m", indices: new Uint32Array(0) }];
  expect({
    split: await bakedDigest(split),
    paged: await bakedDigest(split, paged),
    half: await bakedDigest({ positions, sections: [section(0, total, 2)] }),
    large: await bakedDigest({
      positions: large.positions,
      sections: [{ material: "m", indices: large.indices }],
    }),
    fins: await bakedDigest({
      positions: fins,
      sections: [{ material: "m", indices: finIndices }],
    }),
    loose: await bakedDigest({ positions, sections: loose }, { outlineNormals: true }),
    reversed: await bakedDigest(
      { positions: sparse, sections: reversed },
      { ...paged, outlineNormals: true },
    ),
    "no triangles": await bakedDigest({ positions, sections: none }, { outlineNormals: true }),
    "no vertices": await bakedDigest({ positions: new Float32Array(0), sections: [] }),
  }).toMatchInlineSnapshot(`
    {
      "fins": "9e1ba60cfe292590",
      "half": "e6f723a561cb8749",
      "large": "0d08fc7648ac1b30",
      "loose": "a9ea3928ca9e84b0",
      "no triangles": "a0f64cc25950093e",
      "no vertices": "01f8b54e84d4c141",
      "paged": "7af07bb1a7ab6db1",
      "reversed": "409f44ae6e2bb35a",
      "split": "e0f95dd7e5ec157f",
    }
  `);
});

test("no simplification or Cluster build is handed vertices its triangles do not use", async () => {
  const given: [used: number, vertices: number][] = [];
  const note = (indices: Iterable<number>, positions: Float32Array) =>
    given.push([new Set(indices).size, positions.length / 3]);
  const { simplifyWithAttributes } = MeshoptSimplifier;
  vi.spyOn(MeshoptSimplifier, "simplifyWithAttributes").mockImplementation((...args) => {
    note(args[0], args[1]);
    return simplifyWithAttributes(...args);
  });
  const { buildMeshletsFlex, computeMeshletBounds } = MeshoptClusterizer;
  vi.spyOn(MeshoptClusterizer, "buildMeshletsFlex").mockImplementation((...args) => {
    note(args[0], args[1]);
    return buildMeshletsFlex(...args);
  });
  vi.spyOn(MeshoptClusterizer, "computeMeshletBounds").mockImplementation((...args) => {
    note(args[0].vertices, args[1]);
    return computeMeshletBounds(...args);
  });
  const { positions, indices } = surface(40);
  await bakeMesh({ positions, sections: [{ material: "m", indices }] }, { sdfResolution: 0 });
  expect(given.length).toBeGreaterThan(20);
  for (const [used, vertices] of given) expect(vertices).toBe(used);
});
