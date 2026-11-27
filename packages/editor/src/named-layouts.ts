/**
 * The user's named Layouts, kept in `layouts.toml` for every Project: `[[layouts]]`, each a Layout
 * file's table with its `name`, in the order the user saved them.
 */
import type { Optional } from "@icicle-engine/core/protocol-client";
import { parse, stringify } from "smol-toml";
import { state } from "./state.ts";
import type { UserFiles } from "./user-files.ts";

export interface NamedLayouts {
  /** Reactive; the names as last read or written. */
  readonly names: () => readonly string[];
  /** The Layout file's text kept under `name`, as last read or written. */
  get(name: string): Optional<string>;
  /** Reads `layouts.toml` again. */
  load(): Promise<void>;
  /** Keeps a Layout file's text under `name`, in place of one already under it. */
  save(name: string, layout: string): Promise<void>;
  remove(name: string): Promise<void>;
}

type Named = Record<string, unknown> & { name: string };

const isNamed = (entry: unknown): entry is Named =>
  typeof entry === "object" && entry !== null && typeof (entry as Named).name === "string";

/** `doc`'s entries, an array whatever the file held under `layouts`. */
const entriesOf = (doc: Record<string, unknown>): unknown[] =>
  Array.isArray(doc.layouts) ? doc.layouts : [];

/** The name the user typed, trimmed; none where it is empty or longer than 64 characters. */
export function layoutName(typed: string): Optional<string> {
  const name = typed.trim();
  const length = [...name].length;
  return length > 0 && length <= 64 ? name : undefined;
}

export function namedLayouts(prefs: UserFiles): NamedLayouts {
  const entries = state<readonly Named[]>([]);
  const show = (doc: Record<string, unknown>) => entries.set(entriesOf(doc).filter(isNamed));
  const find = (name: string) => (entry: unknown) => isNamed(entry) && entry.name === name;
  return {
    names: () => entries.get().map((e) => e.name),
    get(name) {
      const entry = entries.get().find(find(name));
      return entry && stringify(entry);
    },
    load: async () => show(await prefs.read("layouts.toml")),
    save: (name, layout) =>
      prefs.update("layouts.toml", (doc) => {
        const list = entriesOf(doc);
        const entry = { name, ...parse(layout) };
        const at = list.findIndex(find(name));
        if (at < 0) list.push(entry);
        else list[at] = entry;
        doc.layouts = list;
        show(doc);
      }),
    remove: (name) =>
      prefs.update("layouts.toml", (doc) => {
        doc.layouts = entriesOf(doc).filter((entry) => !find(name)(entry));
        show(doc);
      }),
  };
}
