/** The start screen, shown in place of a Project when none is open. */
export const start = {
  newProject: "New Project…",
  openProject: "Open Project…",
  /** The title of the dialog that picks a Project. */
  pickProjectTitle: "Open Project",
  /** The dialog's name for the Project Manifests it shows. */
  projectFilter: "icicle Project",
  recent: "Recent Projects",
  recentEmpty: "No recent Projects yet.",
  recentMissing: "Not found",
  recentOld: "Old format",
  recentOldHint: "Convert it with icicle migrate first.",
  forget: (p: { name: string }): string => `Remove ${p.name} from the list`,
  notAProject: (p: { path: string }): string =>
    `${p.path} is not a Project: it has no Project Manifest.`,
  oldProject: (p: { path: string }): string =>
    `${p.path} is a Project in an older format. Run icicle migrate "${p.path}", then open it again.`,
  serverExited: (p: { code: number }): string =>
    `The Project's dev server stopped (exit code ${p.code}).`,
  newTitle: "New Project",
  template: "Template",
  template3d: "3D",
  template3dHint: "A camera and a spinning cube, drawn by the Forward+ path.",
  template2d: "2D",
  template2dHint: "An orthographic camera and a spinning sprite, drawn by the 2D path.",
  templateVirtualGeometry: "Virtual Geometry",
  templateVirtualGeometryHint:
    "Cluster DAG sculptures, two-pass HZB occlusion culling, and the Visibility Buffer path.",
  templateRealtimeGi: "Real-Time GI",
  templateRealtimeGiHint:
    "Dynamic sunlight atrium with Global SDF, Surface Voxel Cache, and multi-bounce DDGI.",
  templateParticles: "Particles & VFX",
  templateParticlesHint:
    "GPU particle emitters with depth/SDF collisions, sub-emitters, bitonic sort, and soft lit smoke.",
  templateShowcase: "Showcase",
  templateShowcaseHint:
    "Full engine demo combining PBR, Toon, skeletal animation, physics, and 2D overlays.",
  templateUiUpscale: "GPU UI & Upscaling",
  templateUiUpscaleHint:
    "Engine-rendered native 2D HUD, interactive 3D world-space UI panel, and live upscaler controls.",
  name: "Name",
  location: "Location",
  browse: "Browse…",
  pickLocationTitle: "Choose Where to Create the Project",
  willCreate: (p: { dir: string }): string => `Creates ${p.dir}`,
  create: "Create",
  creating: "Creating…",
  cancel: "Cancel",
  badName: 'The name becomes a folder name: no / \\ : * ? " < > |, and no dot or space at the end.',
  badParent: "This folder does not exist.",
  exists: "A folder with this name is already there and not empty.",
  createFailed: (p: { message: string }): string => `Could not create the Project: ${p.message}`,
};
