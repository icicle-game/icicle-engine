/** The Hierarchy Panel: its filter, its rows and what stands for none. */
export const hierarchy = {
  filter: "筛选实体",
  filterType: "按类型筛选",
  rename: "场景标识",
  camera: "相机",
  mesh: "网格",
  directionalLight: "平行光",
  pointLight: "点光源",
  spotLight: "聚光灯",
  sky: "天空环境",
  postProcess: "后处理",
  particles: "粒子系统",
  unnamed: ({ entity }: { entity: number }): string => `实体 ${entity}`,
  empty: "此场景中没有实体。",
  noMatches: "没有与筛选条件匹配的实体。",
  noSceneId: "它没有场景标识，所以不会随场景保存。",
};
