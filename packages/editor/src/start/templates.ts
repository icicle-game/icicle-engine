/** Project Templates offered on the start screen, matching `templates/` and bundled Project examples. */
export const projectTemplates = [
  "3d",
  "2d",
  "virtual-geometry",
  "realtime-gi",
  "particles",
  "showcase",
  "ui-upscale",
] as const;

export type ProjectTemplate = (typeof projectTemplates)[number];
