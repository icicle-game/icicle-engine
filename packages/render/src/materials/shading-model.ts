import {
  type DefinedEntry,
  defineKind,
  type Fields,
  type Kind,
  type Layout,
  layoutOf,
  type Migration,
  type Optional,
} from "@icicle-engine/core";
import type { GiSurfaceMaterial } from "../gi/gi-material-table.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import {
  baseOf,
  type MaterialParams,
  paramsLibrary,
  snakeCase,
  wgslTypeOf,
} from "./material-schema.ts";

/** How far a Hull Outline reaches past its Mesh: `world` in meters, then `screen` in screen heights. */
export interface OutlineReach {
  readonly world: number;
  readonly screen: number;
}

export interface ShadingModelOptions<S extends Fields> {
  /** `<namespace>.<name>`, e.g. `icicle.pbr`. */
  readonly id: string;
  /** Raised, with a params migration, whenever the Material Schema changes its layout; 1 by default. */
  readonly version?: Optional<number>;
  /** Turns the params of Material JSON at a version into those of the next, keyed by the older version. */
  readonly migrate?: Optional<Readonly<Record<number, Migration>>>;
  /** The module defining `surface`, `direct`, `indirect`, `resolve` and any optional shading functions. */
  readonly shader: { readonly library: ShaderLibrary; readonly module: string };
  readonly schema: S;
  /** Boolean link conditions a Material picks values for; each combination is its own Shader Variant. */
  readonly switches?: Optional<readonly string[]>;
  /** Optional shading functions the module defines, such as `coverage` or `deform`. */
  readonly functions?: Optional<readonly string[]>;
  /** Whether a Material with these params takes part in a Material Pass; all do when left out. */
  participates?(pass: string, params: MaterialParams<S>): boolean;
  /**
   * The most `outline_extent` gives any vertex of a Material with these params, per space. Without
   * it, the Hull Outline of a Shading Model with `outline_extent` may reach anywhere on screen.
   */
  outlineReach?(params: MaterialParams<S>): OutlineReach;
  /** Optional GI surface summary extractor for Global SDF voxel injection. */
  giSurface?(params: MaterialParams<S>): Partial<GiSurfaceMaterial>;
}

export interface ShadingModel<S extends Fields = Fields> extends ShadingModelOptions<S> {
  readonly version: number;
  readonly migrate: Readonly<Record<number, Migration>>;
  readonly switches: readonly string[];
  readonly functions: readonly string[];
  /** Where each param sits in the Material's record of the Material Table. */
  readonly layout: Layout;
  /** Generated `<id>_params` library; register it like any other Shader Library. */
  readonly params: ShaderLibrary;
}

/** A self-registering Shading Model carrying its Kind tag. */
export type DefinedShadingModel<S extends Fields = Fields> = ShadingModel<S> &
  DefinedEntry<ShadingModel, "add" | "replace">;

const maxSwitchCombinations = 8;

/** Why `next` cannot shade the Materials written for `old`, or nothing when it can. */
function replacementProblem(old: ShadingModel, next: ShadingModel): Optional<string> {
  const problems: string[] = [];
  if (next.version !== old.version) {
    problems.push(`it is version ${next.version}, not ${old.version}`);
  }
  for (const [name, field] of Object.entries(old.schema)) {
    const replacement = next.schema[name];
    if (!replacement) problems.push(`it lacks param "${name}"`);
    else if (wgslTypeOf(replacement) !== wgslTypeOf(field)) {
      problems.push(
        `param "${name}" is ${wgslTypeOf(replacement)} instead of ${wgslTypeOf(field)}`,
      );
    } else if (JSON.stringify(baseOf(replacement).json) !== JSON.stringify(baseOf(field).json)) {
      problems.push(`param "${name}" changes its enum values`);
    }
  }
  for (const name of old.switches) {
    if (!next.switches.includes(name)) problems.push(`it lacks switch "${name}"`);
  }
  for (const name of old.functions) {
    if (!next.functions.includes(name)) problems.push(`it lacks shading function "${name}"`);
  }
  for (const from of Object.keys(old.migrate)) {
    if (!next.migrate[Number(from)])
      problems.push(`it lacks the params migration from version ${from}`);
  }
  return problems.length > 0 ? problems.join("; ") : undefined;
}

/** Materials reference Shading Models by id, so one can be replaced but never disabled. */
export const ShadingModelKind: Kind<ShadingModel, "add" | "replace"> = defineKind<
  ShadingModel,
  "add" | "replace"
>("icicle.shadingModel", {
  verbs: ["add", "replace"],
  check: ({ version }) =>
    Number.isInteger(version) && version >= 1
      ? undefined
      : `its version must be a positive integer, not ${version}`,
  checkReplace: replacementProblem,
});

/** Throws when the Shading Model's module declares a binding: it reaches data only through its params and `icicle_texture`. */
export function checkBindings({
  id,
  shader: { library, module },
}: Pick<ShadingModel, "id" | "shader">): void {
  const path = module.split("::").slice(1).join("/") || "lib";
  if (/@(group|binding)\s*\(/.test(library.modules[`./${path}.wesl`] ?? "")) {
    throw new Error(
      `Shading Model ${id} declares a binding in ${module}; it may only read its params and textures through icicle_texture.`,
    );
  }
}

/** Throws when the Material Schema holds a type a Material cannot store, its module declares a binding, or switches exceed the limit. */
export function defineShadingModel<const S extends Fields>(
  options: ShadingModelOptions<S>,
): DefinedShadingModel<S> {
  checkBindings(options);
  const { id, version = 1, schema, switches = [], functions = [], migrate = {} } = options;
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
  const params = paramsLibrary(id, schema, layout);
  const model: ShadingModel<S> = {
    ...options,
    version,
    switches,
    functions,
    migrate,
    layout,
    params,
  };
  return ShadingModelKind.define(model as ShadingModel) as DefinedShadingModel<S>;
}
