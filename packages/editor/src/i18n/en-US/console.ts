import { formatters } from "../format.ts";

const f = formatters("en-US");

/** The Console Panel: its toolbar, its rows and its receipts. */
export const consolePanel = {
  filter: "Filter messages",
  errors: "Errors",
  warnings: "Warnings",
  info: "Info",
  debug: "Debug",
  empty: "No messages.",
  noMatches: "No messages match the filter.",
  source: "Log Source",
  sourceGame: "Game",
  sourcePlay: "Play",
  sourceEditor: "Editor",
  searchSources: "Search log sources",
  repeated: ({ count }: { count: number }): string => `×${f.integer(count)}`,
  copied: ({ count }: { count: number }): string =>
    f.plural(count, { one: "Copied # message", other: "Copied # messages" }),
};
