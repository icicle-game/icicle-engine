import { formatters } from "../format.ts";

const { number } = formatters("en-US");
/** Resolutions read without digit grouping. */
const plain = { useGrouping: false };

/** The Game view panel: the Play App's picture. */
export const game = {
  title: "Game",
  empty: "The Game shows here during Play.",
  sizeLabel: "Game size",
  sizeFree: "Free aspect",
  sizeAspectGroup: "Aspect ratio",
  sizeFixedGroup: "Fixed resolution",
  sizeAspect: (p: { width: number; height: number }): string => `${p.width}:${p.height}`,
  sizeFixed: (p: { width: number; height: number }): string =>
    `${number(p.width, plain)} × ${number(p.height, plain)}`,
  scaleLabel: "Scale",
  /** Fitted to the panel, at the scale that comes to. */
  scaleFit: (p: { percent: number }): string => `Fit (${number(p.percent)}%)`,
  scalePercent: (p: { percent: number }): string => `${number(p.percent)}%`,
};
