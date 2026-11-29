import { BUILTIN_THEMES, type ThemeDefinition } from "./theme.ts";
import { type DesignTokens, resolveDesignTokens } from "./tokens.ts";

/** Default-density tokens of a built-in theme (Glacier unless named), for tests. */
export function testTokens(id = "glacier"): DesignTokens {
  const theme = BUILTIN_THEMES.find((x) => x.id === id) as ThemeDefinition;
  return resolveDesignTokens({ theme, density: "default", reduceMotion: false });
}
