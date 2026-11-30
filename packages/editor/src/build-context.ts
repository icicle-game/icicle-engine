import type { DesignTokens, UiTooltip } from "@icicle-engine/ui";
import type { Messages } from "./i18n/en-US/index.ts";
import type { Formatters } from "./i18n/format.ts";
import type { Locale } from "./i18n/locale.ts";

/**
 * What every Editor UI build reads its look and text from; there is no module-level Theme or
 * language, so a tree builds the same in any Theme and locale.
 */
export interface BuildContext {
  readonly t: DesignTokens;
  /** Read as `ctx.msg.<section>.<key>`. */
  readonly msg: Messages;
  readonly fmt: Formatters;
  readonly locale: Locale;
  /** The Tooltip of a control that runs the Editor Command `id`, its Shortcut from the Keymap. */
  readonly commandTooltip: (id: string) => UiTooltip;
}
