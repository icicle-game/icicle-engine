/** Project Templates offered on the start screen, matching the directories under `templates/`. */
export const projectTemplates = ["3d", "2d"] as const;

export type ProjectTemplate = (typeof projectTemplates)[number];
