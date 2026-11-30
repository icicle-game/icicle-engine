import { type Optional, schema } from "@icicle-engine/core";
import type { Messages } from "../i18n/en-US/index.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import { checkedId } from "./args.ts";
import { keymapConflicts, parseChord, readKeymap, resolveShortcut } from "./keymap.ts";
import type { CommandRegistry, EditorCommand, Toast } from "./registry.ts";
import type { ContextKeys } from "./when.ts";

export interface ShortcutsOptions {
  readonly registry: CommandRegistry;
  readonly preferences?: Optional<UserPreferenceStore>;
  /** Writes a setting, and tells the user when it cannot. */
  readonly save: UserPreferenceStore["writeSetting"];
  readonly contextKeys: () => ContextKeys;
  readonly toast: (toast: Toast) => void;
  /** Logs a warning without a Toast. */
  readonly warn: (text: (m: Messages) => string) => void;
  readonly rebuild: () => void;
}

/** The Shortcuts in effect: each command's own, or the user's from `keymap.toml` in their place. */
export interface Shortcuts {
  keysOf(command: EditorCommand<never>): readonly string[];
  /** Whether the user's Shortcuts replace the command's own. */
  rebound(id: string): boolean;
  /** Reads `keymap.toml`, telling once of each problem in it and of each conflict. */
  load(): Promise<void>;
  /**
   * Runs the command `chord` is bound to in one stage of key dispatch, if any; a held key's
   * repeats run only a repeatable one, and the others take them without running.
   */
  run(chord: string, panelStage: boolean, repeat: boolean): boolean;
  /** Registers `keymap.set` and `keymap.reset`. */
  register(): void;
}

export function createShortcuts(options: ShortcutsOptions): Shortcuts {
  const { registry, preferences } = options;
  /** The user's Shortcuts by command id; each replaces the command's own. */
  let user: Readonly<Record<string, readonly string[]>> = {};
  /** What was told of, so a reload tells only of new ones. */
  let toldProblems = new Set<string>();
  let toldConflicts = new Set<string>();

  const keysOf = (command: EditorCommand<never>): readonly string[] =>
    user[command.id] ?? command.keys ?? [];
  const bindings = () =>
    registry.list().map((command) => ({
      id: command.id,
      keys: keysOf(command),
      when: command.when,
      user: command.id in user,
    }));

  /** Logs each new pair of commands on one Shortcut whose When Clauses can both hold. */
  function warnConflicts() {
    const told = new Set<string>();
    for (const { chord, ids } of keymapConflicts(bindings())) {
      const at = `${chord} ${ids.join(" ")}`;
      told.add(at);
      if (toldConflicts.has(at)) continue;
      const [first, second] = ids.map((id) => {
        const title = registry.get(id)?.title;
        return (m: Messages) => `${title?.(m) ?? id} (${id})`;
      }) as [(m: Messages) => string, (m: Messages) => string];
      options.warn((m) =>
        m.settings.keymapConflictWarning({ chord, first: first(m), second: second(m) }),
      );
    }
    toldConflicts = told;
  }

  /** Writes `[bindings]` of keymap.toml for `id`, or removes it for nothing. */
  async function write(id: string, keys: Optional<readonly string[]>): Promise<undefined> {
    const { [id]: _, ...others } = user;
    user = keys === undefined ? others : { ...others, [id]: keys };
    // Tooltips show the Shortcuts in effect.
    options.rebuild();
    await options.save("bindings", id, keys && [...keys], "keymap");
  }

  return {
    keysOf,
    rebound: (id) => id in user,

    async load() {
      const doc = (await preferences?.readSettings("keymap").catch(() => ({}))) ?? {};
      const read = readKeymap(doc, (id) => registry.get(id) !== undefined);
      user = read.bindings;
      const told = new Set<string>();
      for (const problem of read.problems) {
        const at = JSON.stringify(problem);
        told.add(at);
        if (toldProblems.has(at)) continue;
        options.toast({
          kind: "warning",
          text: (m) =>
            problem.kind === "unknown-command"
              ? m.settings.keymapUnknownCommand({ id: problem.id })
              : m.settings.keymapBadShortcut({ id: problem.id, chord: problem.chord }),
        });
      }
      toldProblems = told;
      warnConflicts();
    },

    run(chord, panelStage, repeat) {
      const id = resolveShortcut(bindings(), chord, options.contextKeys(), panelStage);
      if (id === undefined) return false;
      if (repeat && registry.get(id)?.repeat !== true) return true;
      void registry.run(id, undefined, "key", true);
      return true;
    },

    register() {
      const commandId = checkedId((id) =>
        registry.get(id)
          ? undefined
          : `must be an Editor Command id that editor.commands lists, not "${id}"`,
      );
      const chord = checkedId((written) =>
        parseChord(written)
          ? undefined
          : `must be a Shortcut written as [Ctrl+][Alt+][Shift+][Meta+]<Key>, not "${written}"`,
      );
      registry.register({
        id: "keymap.set",
        title: (m) => m.commands.keymapSet,
        palette: false,
        params: schema.object({ command: commandId, keys: schema.array(chord) }),
        run: (_ctx, { command, keys }: { command: string; keys: string[] }) =>
          write(
            command,
            keys.map((k) => parseChord(k) as string),
          ),
      });
      registry.register({
        id: "keymap.reset",
        title: (m) => m.commands.keymapReset,
        params: schema.object({ command: schema.optional(commandId) }),
        async run(_ctx, { command }: { command?: Optional<string> }) {
          for (const id of command === undefined ? Object.keys(user) : [command]) {
            await write(id, undefined);
          }
        },
      });
    },
  };
}
