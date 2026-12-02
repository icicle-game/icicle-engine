// The only file that imports wesl: swapping the linker touches nothing else.
import type { CapabilityTier } from "@icicle-engine/gpu";
import { BundleResolver, composeResolvers, linkRegistry } from "wesl";

/** Importable shader modules shipped as a TS module: WESL source strings keyed by file path. */
export interface ShaderLibrary {
  /** Import prefix of the library's modules (`icicle` in `import icicle::lighting`). */
  readonly name: string;
  readonly edition: string;
  readonly modules: Readonly<Record<string, string>>;
}

/** Which Shader Variant to link: the root module plus the values of every link condition. */
export interface ShaderVariant {
  /** Module holding the entry points, e.g. `acme_toon::main`. */
  readonly root: string;
  readonly tier: CapabilityTier;
  /** Optional Features of the GPU Session (`device.features`); `shader-f16` sets `icicle_feature_shader_f16`. */
  readonly features?: Iterable<string>;
  /** Material Pass, Render State and Shading Model switch conditions, each `<namespace>_<name>`. */
  readonly conditions?: Readonly<Record<string, boolean>>;
  /** Values a module reads as `constants::<name>`, such as the group and binding of a global it declares. */
  readonly constants?: Readonly<Record<string, number>>;
}

export interface LinkedShader {
  /** WGSL ready for `createShaderModule`. */
  readonly code: string;
  /** Maps an offset into `code`, such as a `GPUCompilationMessage` offset, back to WESL source. */
  locate(offset: number): ShaderSourceLocation;
}

export interface ShaderSourceLocation {
  /** Module path, e.g. `icicle::lighting`. */
  readonly module: string;
  /** 1-based. */
  readonly line: number;
  /** 1-based, in UTF-16 code units. */
  readonly column: number;
}

// A resolver caches its parsed modules, so every variant linked from a library with the same
// constants reuses one parse.
const resolvers = new WeakMap<ShaderLibrary, Map<string, BundleResolver>>();

// wesl leaves names in an imported module's `@group`/`@binding` unbound, so constants are written
// into the source before parsing instead of resolved from a `constants` module.
function resolverOf(library: ShaderLibrary, constants: Readonly<Record<string, number>>) {
  let byConstants = resolvers.get(library);
  if (!byConstants) {
    byConstants = new Map();
    resolvers.set(library, byConstants);
  }
  const modules = Object.entries(library.modules);
  const uses = modules.some(([, src]) => src.includes("constants::"));
  const key = uses ? JSON.stringify(Object.entries(constants).sort()) : "";
  let resolver = byConstants.get(key);
  if (!resolver) {
    const substitute = (src: string) =>
      src.replace(/\bconstants::(\w+)/g, (ref, name: string) => String(constants[name] ?? ref));
    resolver = new BundleResolver(
      uses
        ? { ...library, modules: Object.fromEntries(modules.map(([p, s]) => [p, substitute(s)])) }
        : library,
    );
    byConstants.set(key, resolver);
  }
  return resolver;
}

export function linkShaderVariant(
  libraries: Iterable<ShaderLibrary>,
  variant: ShaderVariant,
): LinkedShader {
  const resolver = composeResolvers(
    ...Array.from(libraries, (library) => resolverOf(library, variant.constants ?? {})),
  );
  for (const name of Object.keys(variant.conditions ?? {})) {
    if (name.startsWith("icicle_tier_")) {
      throw new Error(`Condition ${name} is set from the variant's tier, not passed directly.`);
    }
    if (name.startsWith("icicle_feature_")) {
      throw new Error(`Condition ${name} is set from the variant's features, not passed directly.`);
    }
    if (!/^[a-z][a-z0-9]*_\w/.test(name)) {
      throw new Error(`Condition ${name} needs a namespace prefix, e.g. acme_${name}.`);
    }
  }
  const conditions: Record<string, boolean> = {
    ...variant.conditions,
    [`icicle_tier_${variant.tier.toLowerCase()}`]: true,
  };
  for (const feature of variant.features ?? []) {
    conditions[`icicle_feature_${feature.replaceAll("-", "_")}`] = true;
  }
  const map = linkRegistry({ resolver, rootModuleName: variant.root, conditions });
  return {
    code: map.dest.text,
    locate(offset) {
      const { src, position } = map.destToSrc(offset);
      const before = src.text.slice(0, position);
      return {
        // The library resolver names sources `./<library>/<sub>/<file>.wesl`.
        module: (src.path ?? "")
          .replace(/^\.\//, "")
          .replace(/\.wesl$/, "")
          .replaceAll("/", "::"),
        line: before.split("\n").length,
        column: position - before.lastIndexOf("\n"),
      };
    },
  };
}
