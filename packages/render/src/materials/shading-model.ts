import { type Fields, type Layout, layoutOf } from "@icicle-engine/core";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { paramsLibrary, snakeCase, wgslTypeOf } from "./material-schema.ts";

export interface ShadingModelOptions<S extends Fields> {
  /** `<namespace>.<name>`, e.g. `icicle.pbr`. */
  readonly id: string;
  /** Raised, with a params migration, whenever the Material Schema changes its layout. */
  readonly version: number;
  /** The module defining `surface`, `direct`, `indirect`, `resolve` and any optional shading functions. */
  readonly shader: { readonly library: ShaderLibrary; readonly module: string };
  readonly schema: S;
  /** Boolean link conditions a Material picks values for; each combination is its own Shader Variant. */
  readonly switches?: readonly string[];
  /** Optional shading functions the module defines, such as `coverage` or `deform`. */
  readonly functions?: readonly string[];
}

export interface ShadingModel<S extends Fields = Fields> extends ShadingModelOptions<S> {
  readonly switches: readonly string[];
  readonly functions: readonly string[];
  /** Where each param sits in the Material's record of the Material Table. */
  readonly layout: Layout;
  /** Generated `<id>_params` library; register it like any other Shader Library. */
  readonly params: ShaderLibrary;
}

const maxSwitchCombinations = 8;

export function defineShadingModel<const S extends Fields>(
  options: ShadingModelOptions<S>,
): ShadingModel<S> {
  const { id, schema, switches = [], functions = [] } = options;
  const byWgslName = new Map<string, string>();
  for (const [name, field] of Object.entries(schema)) {
    if (!wgslTypeOf(field)) {
      throw new Error(
        `Param "${name}" of ${id} must be a scalar, vector, enum or texture field to fit a Material Schema.`,
      );
    }
    const other = byWgslName.get(snakeCase(name));
    if (other) {
      throw new Error(
        `Params "${other}" and "${name}" of ${id} both become "${snakeCase(name)}" in WGSL.`,
      );
    }
    byWgslName.set(snakeCase(name), name);
  }
  if (2 ** switches.length > maxSwitchCombinations) {
    throw new Error(
      `${id} declares ${switches.length} switches, which make ${2 ** switches.length} combinations; at most ${maxSwitchCombinations} are allowed.`,
    );
  }
  const layout = layoutOf(schema);
  return { ...options, switches, functions, layout, params: paramsLibrary(id, schema, layout) };
}
