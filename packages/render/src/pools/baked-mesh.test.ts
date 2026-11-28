import { expect, test } from "vitest";
import {
  type BakedMesh,
  type BakedMeshPage,
  decodeBakedMesh,
  decodeMeshPage,
  encodeBakedMesh,
  encodeMeshPage,
} from "./baked-mesh.ts";

const triangle: BakedMesh = {
  bounds: new Float32Array([0, 0, 0, 1, 1, 0]),
  sections: [{ material: "icicle.material:a.glb#material/Red", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 3, 1]),
  clusterBounds: new Float32Array([0.5, 0.5, 0, 0.8, 0, 0, 1, 0.5]),
  clusterVertices: new Uint32Array([0, 1, 2]),
  clusterTriangles: new Uint8Array([0, 1, 2]),
  positions: new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]),
  normals: new Float32Array(21).fill(0.5),
  attributes: new Uint32Array([0, 0, 0xffffffff, 0, 0, 0xffffffff, 0, 0, 0xffffffff]),
};

test("a Baked Mesh reads back as it was written, every stream and Section", () => {
  expect(decodeBakedMesh(encodeBakedMesh(triangle))).toEqual(triangle);
});

test("optional skin, Morph Target and Outline Normal streams read back too", () => {
  const full: BakedMesh = {
    ...triangle,
    outlineNormals: new Uint32Array([1, 2, 3]),
    joints: new Uint16Array(12).fill(7),
    weights: new Uint16Array(12).fill(65535),
    morphTargets: [
      { name: "Blink", weight: 0.25, positions: new Float32Array(9).fill(0.1) },
      { name: "Smile", weight: 0, positions: new Float32Array(9), normals: new Float32Array(9) },
    ],
  };
  const decoded = decodeBakedMesh(encodeBakedMesh(full));
  expect(decoded).toEqual(full);
  // Each stream is its own copy, aligned so it can back a typed array.
  expect(decoded.joints?.byteOffset).toBe(0);
});

test("streaming metadata and individual Mesh pages round-trip cleanly", () => {
  const streamed: BakedMesh = {
    ...triangle,
    streaming: {
      pages: [
        { section: 0, clusterOffset: 0, clusterCount: 1, vertexCount: 3, deps: [], chunkId: "" },
        {
          section: 0,
          clusterOffset: 1,
          clusterCount: 2,
          vertexCount: 5,
          deps: [0],
          chunkId: "mesh/0/page-1.bin",
        },
      ],
    },
  };
  expect(decodeBakedMesh(encodeBakedMesh(streamed))).toEqual(streamed);

  const page: BakedMeshPage = {
    positions: new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]),
    normals: new Float32Array(21).fill(0.25),
    outlineNormals: new Uint32Array([11, 22, 33]),
    attributes: new Uint32Array([0, 0, 0xffffffff, 0, 0, 0xffffffff, 0, 0, 0xffffffff]),
    uv1: new Float32Array([0.1, 0.2, 0.3, 0.4, 0.5, 0.6]),
    clusterVertices: new Uint32Array([0, 1, 2]),
    clusterTriangles: new Uint8Array([0, 1, 2]),
    clusterOffsets: new Uint32Array([0, 0, 3, 1]),
  };
  const decodedPage = decodeMeshPage(encodeMeshPage(page));
  expect(decodedPage).toEqual(page);
  expect(decodedPage.positions.byteOffset).toBe(0);
  expect(decodedPage.clusterOffsets.byteOffset).toBe(0);
});
