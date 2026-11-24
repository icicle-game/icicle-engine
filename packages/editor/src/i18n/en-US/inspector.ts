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
};
