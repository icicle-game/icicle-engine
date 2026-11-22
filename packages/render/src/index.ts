export {
  type Material,
  MaterialError,
  type MaterialIssue,
  materialJsonSchema,
  type RenderState,
  readMaterial,
} from "./materials/material.ts";
export { drawBucket, type MaterialPass, MaterialPassKind } from "./materials/material-pass.ts";
export {
  type MaterialParams,
  type ParamOptions,
  param,
  texture,
} from "./materials/material-schema.ts";
export {
  MaterialTable,
  type MaterialTableOptions,
  materialTableLibrary,
} from "./materials/material-table.ts";
export {
  defineShadingModel,
  type ShadingModel,
  ShadingModelKind,
  type ShadingModelOptions,
} from "./materials/shading-model.ts";
export type {
  LinkedShader,
  ShaderLibrary,
  ShaderSourceLocation,
  ShaderVariant,
} from "./shaders/link-shader.ts";
export { ShaderLibraries } from "./shaders/shader-libraries.ts";
export {
  type TexturePageGroup,
  TexturePages,
  type TexturePagesOptions,
} from "./textures/texture-pages.ts";
export {
  type SamplerKind,
  TextureTable,
  type TextureTableEntry,
  type UvRect,
} from "./textures/texture-table.ts";
