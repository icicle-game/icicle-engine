import { formatters } from "../format.ts";

const { plural } = formatters("en-US");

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
  errorCount: (p: { count: number }): string =>
    plural(p.count, { one: "# error", other: "# errors" }),
  warningCount: (p: { count: number }): string =>
    plural(p.count, { one: "# warning", other: "# warnings" }),
};
