export type {
  ClusteredMesh,
  ClusteredSection,
  MeshBakeOptions,
  MeshSource,
  MeshSourceSection,
} from "./bake-mesh.ts";
export { bakeMesh } from "./bake-mesh.ts";
export { type GltfSettings, gltfImporter } from "./gltf-importer.ts";
export { type ImageSettings, type ImageSlice, imageImporter } from "./image-importer.ts";
export { ImportersPlugin } from "./importers-plugin.ts";
export { gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } from "./material-mappers.ts";
export { decodeOctahedral, encodeOctahedral } from "./outline-normals.ts";
