import { formatters } from "../format.ts";

const { list, number, plural } = formatters("en-US");

/** The Console panel: the Apps' log and the Editor's own errors. */
export const console = {
  title: "Console",
  levelDebug: "Debug",
  levelInfo: "Info",
  levelWarn: "Warnings",
  levelError: "Errors",
  /** A level toggle's name: the level and how many messages of it the Console holds. */
  levelToggle: (p: { level: string; count: number }): string => `${p.level}: ${number(p.count)}`,
  /** A level toggle's count from 1000 up. */
  countCapped: "999+",
  searchLabel: "Filter messages",
  searchPlaceholder: "Filter",
  clearSearch: "Clear filter",
  fromLabel: "From",
  fromAll: "All",
  fromApps: "Apps",
  fromSources: "Sources",
  collapse: "Collapse repeats",
  /** Beside a row standing for repeats in a row. */
  repeated: (p: { count: number }): string => `×${number(p.count)}`,
  frames: (p: { first: number; last: number }): string =>
    `Frames ${number(p.first)}–${number(p.last)}`,
  showData: "Show data",
  hideData: "Hide data",
  clear: "Clear Console",
  empty: "No messages.",
  noMatch: "No messages match.",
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
