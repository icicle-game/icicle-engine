import type { JSX } from "@solidjs/web";
import { type CommandId, filterCommands } from "./editor-commands.ts";
import { locale, m } from "./i18n/i18n.ts";
import { formatChord } from "./keymap.ts";
import type { CommandUi } from "./menu.tsx";
import { QuickPick } from "./ui/quick-pick.tsx";

/**
 * The Command Palette: every visible command whose menu, title or id holds each word typed, with
 * its shortcut, the disabled ones greyed out. ↑ and ↓ pick one, Enter runs it; Esc closes it and so
 * does the focus leaving it. Running a command first gives the focus back to where it was.
 */
export function CommandPalette(props: { ui: CommandUi; onClose: () => void }): JSX.Element {
  return (
    <QuickPick
      label={m().shell.paletteLabel}
      placeholder={m().shell.palettePlaceholder}
      empty={m().shell.paletteEmpty}
      items={(query) =>
        filterCommands(props.ui.commands.list, query, m(), locale()).map(({ command, label }) => {
          const chord = props.ui.commands.chords(command.id)[0];
          return {
            id: command.id,
            label,
            keys: chord && formatChord(chord, props.ui.mac, m()),
            disabled: !(command.enabled?.() ?? true),
          };
        })
      }
      onPick={(item) => props.ui.commands.execute(item.id as CommandId)}
      onClose={props.onClose}
    />
  );
}
