import {
  type LinkedShader,
  linkShaderVariant,
  type ShaderLibrary,
  type ShaderVariant,
} from "./link-shader.ts";

/** The Shader Libraries a Shader Variant can import from. */
export class ShaderLibraries {
  readonly #byName = new Map<string, ShaderLibrary>();

  /** Adds a library; adding the same object again does nothing, so Shading Models can share one. */
  register(library: ShaderLibrary): void {
    if (this.#byName.get(library.name) === library) return;
    if (!/^[a-z][a-z0-9_]*$/.test(library.name)) {
      throw new Error(
        `Shader Library name ${library.name} must be lowercase letters, digits and underscores.`,
      );
    }
    if (this.#byName.has(library.name)) {
      throw new Error(`Shader Library ${library.name} is already registered.`);
    }
    this.#byName.set(library.name, library);
  }

  link(variant: ShaderVariant): LinkedShader {
    return linkShaderVariant(this.#byName.values(), variant);
  }
}
