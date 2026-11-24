import { formatters } from "../format.ts";

const { number } = formatters("en-US");
const percent = { style: "percent", maximumFractionDigits: 0 } as const;

export const inspector = {
  title: "Inspector",
  empty: "Select an Entity to inspect it.",
  componentMenu: (p: { component: string }): string => `${p.component} options`,
  removeComponent: (p: { component: string }): string => `Remove ${p.component}`,
  addComponent: "Add Component…",
  addComponentLabel: "Add Component",
  addField: (p: { field: string }): string => `Add ${p.field}`,
  appendToField: (p: { field: string }): string => `Append to ${p.field}`,
  removeField: (p: { field: string }): string => `Remove ${p.field}`,
  sliderLabel: (p: { field: string }): string => `${p.field} slider`,
  colorLabel: (p: { field: string }): string => `${p.field} color`,
  saturationValue: "Saturation and value",
  saturationValueText: (p: { saturation: number; value: number }): string =>
    `Saturation ${number(p.saturation, percent)}, value ${number(p.value, percent)}`,
  hue: "Hue",
  alpha: "Alpha",
  hexSrgb: "Hex (sRGB)",
  linear: "Linear",
  srgb: "sRGB",
  premultiplied: "Premultiplied",
  pickFromScreen: "Pick from Screen",
};
