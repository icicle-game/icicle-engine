import { formatters } from "./format.ts";

const { plural, list } = formatters("en-US");

/** The source catalog: every other catalog must have exactly its shape. */
export const enUS = {
  commands: {
    save: "Save Scene",
    play: "Play",
  },
  entityTree: {
    title: "Entities",
    empty: "This Scene has no entities yet",
    selected: (p: { count: number }): string =>
      plural(p.count, { one: "# entity selected", other: "# entities selected" }),
  },
  inspector: {
    missingComponents: (p: { names: readonly string[] }): string =>
      `Missing components: ${list(p.names)}`,
    removeComponent: <T>(p: { name: string; strong: (text: string) => T }): (string | T)[] => [
      "Remove ",
      p.strong(p.name),
      " from this entity?",
    ],
  },
};

export type Messages = typeof enUS;
