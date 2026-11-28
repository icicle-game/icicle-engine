import type { Optional } from "@icicle-engine/core/protocol-client";
import { vi } from "vitest";
import type { AppSessions } from "../app-sessions.ts";
import type { ComponentClipboard } from "../component-clipboard.ts";
import type { CommandContext, DockControl, ViewportCommands } from "../editor-commands.ts";
import type { GizmoAxes, GizmoMode } from "../gizmo.ts";
import type { KeyOverrides } from "../keymap.ts";
import { defaultViewportLayout, type ViewportLayout } from "../layout.ts";
import { type NamedLayouts, namedLayouts } from "../named-layouts.ts";
import type { Profiler } from "../profiler.ts";
import { state } from "../state.ts";
import { userFiles } from "../user-files.ts";
import { createUserSettings, type UserSettings } from "../user-settings.ts";
import { defaultViewportUpscaling, type ViewMode, type ViewportUpscaling } from "../viewport.ts";

export interface TestCommandContextOptions {
  readonly apps?: Optional<Partial<AppSessions>>;
  /**
   * Default DockControl spies when omitted; a partial overrides fields on that default DockControl;
   * a getter replaces `CommandContext.dock` directly (for example `() => undefined` before layout).
   */
  readonly dock?: Optional<Partial<DockControl> | (() => Optional<DockControl>)>;
  readonly viewport?: Optional<Partial<ViewportCommands>>;
  readonly settings?: Optional<UserSettings>;
  readonly console?: Optional<Partial<CommandContext["console"]>>;
  readonly profiler?: Optional<Profiler>;
  readonly layouts?: Optional<NamedLayouts>;
  readonly clipboard?: Optional<ComponentClipboard>;
  readonly keymap?: Optional<Partial<CommandContext["keymap"]>>;
  readonly ui?: Optional<Partial<CommandContext["ui"]>>;
  readonly shell?: Optional<Partial<CommandContext["shell"]>>;
}

/** A complete, strongly-typed `CommandContext` with default spies and reactive state for tests. */
export function createTestCommandContext(options: TestCommandContextOptions = {}): CommandContext {
  const report = options.ui?.report ?? vi.fn();
  const emptyFiles = () => userFiles({ load: async () => undefined, save: vi.fn() }, report);
  const defaultDock: DockControl = {
    showPanel: vi.fn(),
    applyPreset: vi.fn(),
    layout: () => undefined,
    restore: vi.fn(() => true),
    toggleMaximize: vi.fn(),
    maximized: () => false,
    hasActiveGroup: () => true,
    togglePopout: vi.fn(),
    popped: () => false,
    canPopOut: () => true,
  };
  const dockControl: DockControl =
    typeof options.dock === "function" || options.dock === undefined
      ? defaultDock
      : { ...defaultDock, ...options.dock };
  const dock: () => Optional<DockControl> =
    typeof options.dock === "function" ? options.dock : () => dockControl;
  return {
    apps: {
      apps: () => [],
      shown: () => "edit",
      session: () => undefined,
      edit: () => undefined,
      playOutdated: () => false,
      open: vi.fn(async () => false),
      play: vi.fn(async () => {}),
      stop: vi.fn(async () => {}),
      control: vi.fn(async () => {}),
      addWindow: vi.fn(async () => {}),
      ...options.apps,
    },
    dock,
    viewport: {
      axes: state<GizmoAxes>("world"),
      gizmo: state<GizmoMode>("translate"),
      viewMode: state<ViewMode>("lit"),
      upscaling: state<ViewportUpscaling>(defaultViewportUpscaling),
      layout: state<ViewportLayout>(defaultViewportLayout),
      stats: state(false),
      ready: () => false,
      focusSelection: vi.fn(async () => {}),
      place: vi.fn(async () => {}),
      ...options.viewport,
    },
    settings: options.settings ?? createUserSettings(emptyFiles()),
    console: {
      entries: () => [],
      clear: vi.fn(),
      clearOnPlay: state(true),
      ...options.console,
    },
    profiler: options.profiler ?? {
      recording: state(false),
      live: state(true),
      passTiming: state(false),
      frames: () => [],
      selected: () => undefined,
      select: vi.fn(),
      gpu: () => undefined,
      clear: vi.fn(),
    },
    layouts: options.layouts ?? namedLayouts(emptyFiles()),
    clipboard: options.clipboard ?? {
      copied: () => undefined,
      copy: vi.fn(async () => {}),
      paste: vi.fn(async () => {}),
    },
    keymap: {
      mac: false,
      overrides: state<KeyOverrides>({}),
      ...options.keymap,
    },
    ui: {
      openQuickPick: vi.fn(),
      notify: vi.fn(),
      focusMenuBar: vi.fn(),
      focusedComponent: () => undefined,
      focusedMaterial: () => undefined,
      focusedVfx: () => undefined,
      report,
      ...options.ui,
    },
    shell: {
      saveFile: vi.fn(),
      ...options.shell,
    },
  };
}
