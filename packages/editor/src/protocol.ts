import type { HostInputEventInput } from "@icicle-engine/core";
import type {
  JsonObject,
  JsonValue,
  Nullable,
  Optional,
} from "@icicle-engine/core/protocol-client";

/** What the Editor App's client state is, as `editor.state` gives it. */
export interface EditorState {
  /** The Selection by Scene Id, in the order selected, and its Active Entity. */
  readonly selection: { readonly entities: readonly string[]; readonly active: Nullable<string> };
  /** The Project directory the Editor has open, and its name. */
  readonly project: Nullable<{ readonly path: string; readonly name: string }>;
  /**
   * The Recent Projects, newest first: each one's path, name, when it was last opened as an ISO
   * time, and whether its folder is still there.
   */
  readonly recentProjects: readonly {
    readonly path: string;
    readonly name: string;
    readonly opened: string;
    readonly exists: boolean;
  }[];
  /**
   * The Scene `main` holds: the Asset Path it was opened from or saved to, null while Untitled, and
   * whether it has changes made since through the Editor.
   */
  readonly scene: Nullable<{ readonly path: Nullable<string>; readonly dirty: boolean }>;
  /** The Layout the Dock shows: what it was applied from, whether it changed since, and the user's Named Layouts. */
  readonly layout: {
    /** A preset id (`default`, `animate`, `vfx`), or a Named Layout's name when `preset` is false. */
    readonly base: string;
    readonly preset: boolean;
    readonly modified: boolean;
    readonly named: readonly string[];
  };
  readonly play: "stopped" | "running" | "paused";
  readonly tool: "select" | "move" | "rotate" | "scale";
  readonly space: "world" | "local";
  /** Where the Gizmo of a Selection of several entities stands: their mean position or the Active Entity's. */
  readonly pivot: "center" | "active";
  /** The snap steps: meters for Move, degrees for Rotate. */
  readonly snap: {
    readonly move: { readonly enabled: boolean; readonly step: number };
    readonly rotate: { readonly enabled: boolean; readonly step: number };
  };
  /** What the Viewport's Show menu shows. */
  readonly show: {
    readonly grid: boolean;
    readonly gizmos: boolean;
    readonly outline: boolean;
    readonly stats: boolean;
  };
  /** The index of the Viewport cell with the full tool groups. */
  readonly focusedCell: number;
  /** The Windows of Game Apps the Viewport shows, in cell order, and the Editor's camera of each. */
  readonly viewports: readonly {
    readonly app: string;
    readonly window: string;
    /** The View Mode, as `render.set_view_mode` takes it. */
    readonly mode: string;
    /** The View Override the Editor sends; null until it read the App's camera. */
    readonly camera: Nullable<{
      readonly transform: { readonly translation: number[]; readonly rotation: number[] };
      readonly projection: {
        readonly kind: "perspective" | "orthographic";
        readonly fovY?: Optional<number>;
        readonly height?: Optional<number>;
        readonly near: number;
        readonly far: number;
      };
      /** The preset an orthographic camera looks along, such as `top`. */
      readonly view: Nullable<string>;
      /** Meters to the pivot it orbits. */
      readonly distance: number;
      /** Meters a second it flies. */
      readonly speed: number;
    }>;
  }[];
  /** The Editor's text language; the texts of `editor.*` stay en-US whatever it is. */
  readonly locale: {
    readonly active: "en-US" | "zh-CN" | "en-XA";
    /** The stored language; `system` follows the system's languages. */
    readonly preference: "system" | "en-US" | "zh-CN" | "en-XA";
    /** The locales a user can pick. */
    readonly available: readonly ("en-US" | "zh-CN")[];
  };
  readonly theme: {
    /** The id of the Theme in use. */
    readonly active: string;
    readonly density: "default" | "compact";
    readonly uiScale: number;
    readonly reduceMotion: boolean;
    /** Built-in Themes first, then the user's. */
    readonly available: readonly {
      readonly id: string;
      readonly name: string;
      /** Left out for a broken user Theme. */
      readonly mode?: Optional<"dark" | "light">;
      readonly source: "builtin" | "user";
      /** The Theme file, for a user Theme. */
      readonly path?: Optional<string>;
      /** `broken` cannot be picked; `warnings` is in use with its diagnostics. */
      readonly status: "ok" | "warnings" | "broken";
      readonly diagnostics: readonly ThemeDiagnostic[];
    }[];
  };
  /** The Panel with the keyboard focus, and the overlay open over it. */
  readonly focus: {
    readonly panel: Nullable<string>;
    readonly popup: Nullable<"menu" | "popover" | "palette" | "quick-pick" | "modal">;
  };
  /** Asset Paths selected in the Assets Panel. */
  readonly assetSelection: readonly string[];
  /** The Undo Groups; the labels are en-US, such as `Change Position`. */
  readonly undo: {
    readonly canUndo: boolean;
    readonly canRedo: boolean;
    readonly undoLabel?: Optional<string>;
    readonly redoLabel?: Optional<string>;
    readonly depth: number;
  };
  /** The status bar's receipt, en-US, such as `Theme: Basalt`. */
  readonly status: Nullable<string>;
  /** The Context Keys When Clauses read now, such as `canUndo` of the shown World's Undo. */
  readonly context: Readonly<Record<string, string | number | boolean>>;
  /** The Toasts shown, oldest first; texts are en-US, `actions` are Editor Command ids. */
  readonly toasts: readonly {
    readonly id: string;
    readonly kind: "info" | "warning" | "error";
    readonly text: string;
    readonly detail?: Optional<string>;
    readonly actions: readonly string[];
    /** How many times it came, each within 10 s of the last; left out for once. */
    readonly count?: Optional<number>;
  }[];
  /** Open Dock groups with their ids (used by `panel.move-to`), tabs, and active tab. */
  readonly dockGroups: readonly {
    readonly id: string;
    readonly panels: readonly string[];
    readonly active: string;
  }[];
  /** Whether the Inspector is locked to a fixed target. */
  readonly inspectorLocked: boolean;
  /** Whether unsaved changes from a previous session await restore or discard. */
  readonly recoveryPending: boolean;
  /** Live state of the Profiler Panel. */
  readonly profiler: {
    readonly recording: boolean;
    readonly passTiming: boolean;
    readonly frames: number;
    readonly selectedStep: Nullable<number>;
  };
  /** Live state of the Timeline Panel. */
  readonly timeline: {
    readonly clip: Nullable<string>;
    readonly time: number;
    readonly playing: boolean;
    readonly loop: boolean;
  };
  /** Live state of the VFX Graph Panel. */
  readonly vfx: {
    readonly path: Nullable<string>;
    readonly nodes: readonly string[];
  };
  /** Live state of the Assets Panel. */
  readonly assets: {
    readonly folder: string;
    readonly view: "grid" | "list";
    readonly sort: "name" | "type";
  };
  /** Live state of the Game Panel. */
  readonly gameView: {
    readonly size: string;
    readonly scale: number;
    readonly showStats: boolean;
  };
}

/** What is wrong in a user Theme file, at a TOML key path such as `colors."surface.panel"` (empty for the whole file). */
export interface ThemeDiagnostic {
  readonly severity: "error" | "warning";
  /** Such as `invalid-color`; the Editor shows its own text for each. */
  readonly code: string;
  readonly path: string;
  readonly params: Readonly<Record<string, string | number>>;
  /** English. */
  readonly message: string;
}

/** A Theme in full, as `editor.theme` gives it; colors are `#rrggbbaa`. */
export interface EditorThemeInfo {
  readonly id: string;
  readonly name: string;
  readonly source: "builtin" | "user";
  readonly path?: Optional<string>;
  readonly status: "ok" | "warnings" | "broken";
  readonly diagnostics: readonly ThemeDiagnostic[];
  /** The Theme Editor's draft, shown on the Editor and not yet saved; the rest is the draft's. */
  readonly unsaved?: Optional<true>;
  /** The rest is left out for a broken Theme. */
  readonly seeds?: Optional<{
    readonly mode: "dark" | "light";
    readonly base: { readonly hue: number; readonly chroma: number };
    readonly accent: string;
    readonly highlight: string;
    readonly contrast: number;
  }>;
  /** The color tokens the Theme and the Themes it extends set, by token name. */
  readonly overrides?: Optional<Readonly<Record<string, string>>>;
  /** Every color token, by name such as `surface.panel`. */
  readonly tokens?: Optional<Readonly<Record<string, string>>>;
  readonly contrast?: Optional<
    readonly {
      readonly fg: string;
      readonly bg: string;
      readonly ratio: number;
      readonly floor: number;
      readonly pass: boolean;
    }[]
  >;
}

/** An Editor Command as `editor.commands` lists it; texts are en-US. */
export interface EditorCommandInfo {
  readonly id: string;
  readonly title: string;
  /** What it does, the description line of its Tooltip. */
  readonly description?: Optional<string>;
  readonly category: string;
  /** The Shortcuts in effect. */
  readonly keys: readonly string[];
  readonly when?: Optional<string>;
  readonly enabled: boolean;
  readonly disabledReason?: Optional<string>;
  readonly checked?: Optional<boolean>;
  /** The JSON Schema of `editor.run_command`'s `args`. */
  readonly params?: Optional<JsonObject>;
}

/** A UI node as `editor.ui_tree` gives it; the rect is in logical pixels of the Editor's main Window. */
export interface EditorUiNode {
  readonly id: string;
  readonly role: string;
  readonly name?: Optional<string>;
  readonly rect: {
    readonly x: number;
    readonly y: number;
    readonly width: number;
    readonly height: number;
  };
  readonly states: readonly (
    | "hovered"
    | "pressed"
    | "focused"
    | "focusVisible"
    | "selected"
    | "checked"
    | "expanded"
    | "disabled"
  )[];
  /** What the node's Tooltip says, whether or not it shows. */
  readonly tooltip?: Optional<{
    readonly title: string;
    readonly shortcut?: Optional<string>;
    readonly description?: Optional<string>;
    readonly data?: Optional<readonly string[]>;
    readonly reason?: Optional<string>;
  }>;
  readonly layer: "base" | "overlay" | "toast" | "tooltip" | "drag";
  readonly children?: Optional<readonly EditorUiNode[]>;
}

export interface EditorUiTree {
  /** Window pixels per logical pixel: an `editor.input` pointer at `rect.x * scale`. */
  readonly scale: number;
  readonly nodes: readonly EditorUiNode[];
}

/** One event of `editor.input`: a Host Input Event with defaults for what is left out; `window` is `main`. */
export type EditorInputEvent = HostInputEventInput;

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "editor.state": { params: Record<never, never>; result: EditorState };
    "editor.theme": { params: { id?: Optional<string> }; result: EditorThemeInfo };
    "editor.ui_tree": {
      params: { root?: Optional<string>; depth?: Optional<number> };
      result: EditorUiTree;
    };
    "editor.input": {
      params: {
        events: readonly EditorInputEvent[];
      };
      result: { queued: number };
    };
    "editor.commands": { params: Record<never, never>; result: readonly EditorCommandInfo[] };
    "editor.run_command": {
      /** `interactive` lets the command ask the user for what `args` leaves out. */
      params: { id: string; args?: Optional<JsonValue>; interactive?: Optional<boolean> };
      result: { result?: Optional<JsonValue> };
    };
  }
}
