import { type Fields, type Layout, layoutOf } from "@icicle-engine/core";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

export interface ShadingModelOptions<S extends Fields> {
  /** `<namespace>.<name>`, e.g. `icicle.pbr`. */
  readonly id: string;
  /** Raised, with a params migration, whenever the Material Schema changes its layout. */
  readonly version: number;
  /** The module defining `surface`, `direct`, `indirect`, `resolve` and any optional shading functions. */
  readonly shader: { readonly library: ShaderLibrary; readonly module: string };
  readonly schema: S;
}

export interface ShadingModel<S extends Fields = Fields> extends ShadingModelOptions<S> {
  /** Where each param sits in the Material's record of the Material Table. */
  readonly layout: Layout;
}

export function defineShadingModel<const S extends Fields>(
  options: ShadingModelOptions<S>,
): ShadingModel<S> {
  return { ...options, layout: layoutOf(options.schema) };
}
