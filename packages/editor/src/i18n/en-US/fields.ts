/** Inspector fields: their buttons, Tooltips and what a typed number that cannot be read says. */
export const fields = {
  resetToDefault: "Reset to Default",
  defaultIs: ({ value }: { value: string }): string => `Default: ${value}`,
  lockProportions: "Lock Proportions",
  reference: ({ label, asset }: { label: string; asset: string }): string => `${label}: ${asset}`,
  lightness: "L",
  chroma: "C",
  hue: "H",
  hex: "Hex",
  unexpected: ({ token, at }: { token: string; at: number }): string =>
    `Unexpected “${token}” at ${at}`,
  unexpectedEnd: ({ at }: { at: number }): string => `Incomplete expression at ${at}`,
  unknownName: ({ token, at }: { token: string; at: number }): string =>
    `Unknown name “${token}” at ${at}`,
  unknownUnit: ({ token, at }: { token: string; at: number }): string =>
    `Unit “${token}” doesn't fit this field at ${at}`,
  notFinite: "The result isn't a finite number",
};

/** The field gallery: every field in every state, for visual review. */
export const fieldGallery = {
  normal: "Default",
  hover: "Hover",
  focus: "Focus",
  modified: "Modified",
  disabled: "Disabled",
  mixed: "Mixed",
  name: "Name",
  speed: "Speed",
  opacity: "Opacity",
  position: "Position",
  rotation: "Rotation",
  scale: "Scale",
  castShadows: "Cast Shadows",
  enabled: "Enabled",
  tint: "Tint",
  blendMode: "Blend Mode",
  opaque: "Opaque",
  masked: "Masked",
  additive: "Additive",
  exposure: "Exposure",
  locked: "Requires edit mode",
};
