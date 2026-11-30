import { type DefinedAssetKind, defineAssetKind } from "./asset.ts";

/** What a Script's name ends with; a type declaration's is none. */
export const scriptExtensions: readonly string[] = [".ts", ".tsx", ".mts", ".js", ".mjs"];
/** What a Shader's name ends with. */
export const shaderExtensions: readonly string[] = [".wesl", ".wgsl"];

const decode = (bytes: Uint8Array): string => new TextDecoder().decode(bytes);

/** The Asset Kind `icicle.script`: a file of the Game's code, as its text. */
export const ScriptAssetKind: DefinedAssetKind<string> = defineAssetKind<string>({
  id: "icicle.script",
  extensions: scriptExtensions,
  code: true,
  look: { label: "Script", icon: "script", hue: "script" },
  decode,
});

/** The Asset Kind `icicle.shader`: a WESL or WGSL file, as its text. */
export const ShaderAssetKind: DefinedAssetKind<string> = defineAssetKind<string>({
  id: "icicle.shader",
  extensions: shaderExtensions,
  code: true,
  look: { label: "Shader", icon: "shader", hue: "script" },
  decode,
});
