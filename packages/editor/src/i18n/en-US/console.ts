import { formatters } from "../format.ts";

const { list, number, plural } = formatters("en-US");

/** The Console panel: the Apps' log and the Editor's own errors. */
export const console = {
  title: "Console",
  levelFilterLabel: "Show",
  levelAll: "All",
  levelWarn: "Warnings & errors",
  levelError: "Errors",
  clear: "Clear Console",
  empty: "No messages.",
  logLabel: "Messages",
  appEdit: "Edit",
  appPlay: "Play",
  /** The status bar's button: how many errors and warnings the Console holds, the nonzero ones. */
  counts: (p: { errors: number; warnings: number }): string =>
    `${list(
      [
        p.errors > 0 ? plural(p.errors, { one: "# error", other: "# errors" }) : "",
        p.warnings > 0 ? plural(p.warnings, { one: "# warning", other: "# warnings" }) : "",
      ].filter(Boolean),
      { type: "unit" },
    )}. Show Console`,
  /** One count beside its icon in the status bar. */
  count: (p: { count: number }): string => number(p.count),
};
