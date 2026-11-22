export type {
  BakedMesh,
  BakedSection,
  MeshBakeOptions,
  MeshSource,
  MeshSourceSection,
} from "./bake-mesh.ts";
export { bakeMesh } from "./bake-mesh.ts";
export { type ImageSettings, type ImageSlice, imageImporter } from "./image-importer.ts";
export { ImportersPlugin } from "./importers-plugin.ts";
export { decodeOctahedral, encodeOctahedral } from "./outline-normals.ts";
