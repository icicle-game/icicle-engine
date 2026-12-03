/** The Hierarchy Panel: its filter, its rows and what stands for none. */
export const hierarchy = {
  filter: "Filter entities",
  filterType: "Filter by Type",
  rename: "Scene Id",
  camera: "Camera",
  mesh: "Mesh",
  directionalLight: "Directional Light",
  pointLight: "Point Light",
  spotLight: "Spot Light",
  sky: "Sky Environment",
  postProcess: "Post Process",
  particles: "Particle System",
  unnamed: ({ entity }: { entity: number }): string => `Entity ${entity}`,
  empty: "No entities in this scene.",
  noMatches: "No entities match the filter.",
  noSceneId: "It has no scene ID, so it isn't saved with the scene.",
};
