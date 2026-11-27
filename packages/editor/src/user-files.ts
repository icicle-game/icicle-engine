/**
 * The user's own Editor files, which follow the user rather than a Project: `settings.toml`,
 * `keymap.toml` and `layouts.toml`, each a TOML table.
 */
import type { Optional } from "@icicle-engine/core/protocol-client";
import { parse, stringify, TomlError } from "smol-toml";
import { m } from "./i18n/i18n.ts";

export type UserFileName = "settings.toml" | "keymap.toml" | "layouts.toml";

/**
 * Where the user's own Editor files are read and written: the user's config directory, through the
 * page that starts the Editor.
 */
export interface UserFileStore {
  /** The file's text, none where there is no file. */
  load(name: UserFileName): Promise<Optional<string>>;
  save(name: UserFileName, text: string): Promise<void>;
}

export interface UserFiles {
  /** The file as a table: empty where there is no file, or none that reads as TOML. */
  read(name: UserFileName): Promise<Record<string, unknown>>;
  /**
   * Reads the file again, lets `change` edit its table and writes it back, after any update of the
   * same file still under way. A file that is not TOML is left as it is.
   */
  update(name: UserFileName, change: (doc: Record<string, unknown>) => void): Promise<void>;
}

/**
 * The user's files over `store`. Neither call rejects for a file that can't be read or saved: each
 * says why through `report`. Comments in a file are not written back.
 */
export function userFiles(store: UserFileStore, report: (e: Error) => void): UserFiles {
  const queues = new Map<UserFileName, Promise<void>>();
  /** None when the file can't be read, so that it is never written over. */
  async function load(name: UserFileName): Promise<Optional<Record<string, unknown>>> {
    try {
      const text = await store.load(name);
      return text === undefined ? {} : parse(text);
    } catch (e) {
      const error =
        e instanceof TomlError
          ? `${e.line}:${e.column} ${e.message.split("\n")[0]}`
          : (e as Error).message;
      report(new Error(m().shell.userFileError({ file: name, error })));
      return undefined;
    }
  }
  return {
    read: async (name) => (await load(name)) ?? {},
    update(name, change) {
      // Another Editor may have written the file since: each update reads it again, one at a time.
      const next = (queues.get(name) ?? Promise.resolve())
        .catch(() => {})
        .then(async () => {
          const doc = await load(name);
          if (!doc) return;
          change(doc);
          await store.save(name, stringify(doc)).catch((e: Error) => {
            report(new Error(m().shell.userFileSaveError({ file: name, error: e.message })));
          });
        });
      queues.set(name, next);
      return next;
    },
  };
}
