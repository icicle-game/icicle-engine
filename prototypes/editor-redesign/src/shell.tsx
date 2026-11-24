// PROTOTYPE: the fixed frame around the Dock: top bar (menus, Scene, run controls), prompt bar, status bar.
import { Check, CircleX, Pause, Play, Snowflake, Square, StepForward, TriangleAlert } from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { createSignal, For, onCleanup, Show } from "solid-js";
import type { Dock, PanelId } from "./dock.tsx";
import { locale, m, setLocale } from "./i18n.ts";
import {
  axes,
  logs,
  mode,
  paused,
  run,
  selection,
  setAxes,
  setLogFilter,
  setPaused,
  setShowRecovery,
  showRecovery,
  unsaved,
} from "./state.ts";
import { IconButton } from "./ui.tsx";

interface Item {
  readonly label?: () => string;
  readonly keys?: () => string;
  readonly checked?: () => boolean;
  readonly disabled?: () => boolean;
  readonly hint?: () => string;
  readonly run?: () => void;
  readonly sep?: true;
  readonly heading?: () => string;
  readonly radio?: true;
}

function Menubar(props: { menus: readonly { label: () => string; items: readonly Item[] }[] }): JSX.Element {
  const [open, setOpen] = createSignal<number | undefined>();
  const close = (e: PointerEvent) => {
    if (!(e.target as Element).closest(".menubar")) setOpen(undefined);
  };
  const esc = (e: KeyboardEvent) => e.key === "Escape" && setOpen(undefined);
  window.addEventListener("pointerdown", close);
  window.addEventListener("keydown", esc);
  onCleanup(() => {
    window.removeEventListener("pointerdown", close);
    window.removeEventListener("keydown", esc);
  });
  return (
    <div class="menubar" role="menubar" aria-label={m().shell.menubarLabel}>
      <For each={props.menus}>
        {(menu, i) => (
          <div class="menu-root">
            <button
              type="button"
              role="menuitem"
              class="menu-top"
              aria-haspopup="menu"
              aria-expanded={String(open() === i()) as "true"}
              onClick={() => setOpen(open() === i() ? undefined : i())}
              onPointerEnter={() => open() !== undefined && setOpen(i())}
            >
              {menu.label()}
            </button>
            <Show when={open() === i()}>
              <div class="menu" role="menu">
                <For each={menu.items}>
                  {(it) => (
                    <>
                    {it.sep ? (
                      <div class="menu-sep" role="separator" />
                    ) : it.heading ? (
                      <div class="menu-heading">{it.heading()}</div>
                    ) : (
                      <button
                        type="button"
                        role={it.radio ? "menuitemradio" : it.checked ? "menuitemcheckbox" : "menuitem"}
                        class="menu-item"
                        aria-checked={it.checked ? (String(it.checked()) as "true") : undefined}
                        aria-disabled={it.disabled?.() ? "true" : undefined}
                        title={it.disabled?.() ? it.hint?.() : undefined}
                        onClick={() => {
                          if (it.disabled?.()) return;
                          setOpen(undefined);
                          it.run?.();
                        }}
                      >
                        <span class="menu-check">{it.checked?.() ? <Check size={14} /> : null}</span>
                        <span class="menu-label">{it.label?.()}</span>
                        <span class="menu-keys">{it.keys?.()}</span>
                      </button>
                    )}
                    </>
                  )}
                </For>
              </div>
            </Show>
          </div>
        )}
      </For>
    </div>
  );
}

export function Toolbar(props: { dock: Dock }): JSX.Element {
  const panel = (id: PanelId, title: () => string): Item => ({
    label: title,
    checked: () => props.dock.open().has(id),
    run: () => props.dock.showPanel(id),
  });
  const k = () => m().keys;
  const menus = [
    {
      label: () => m().shell.menuFile,
      items: [
        { label: () => m().commands.fileNew, keys: () => `${k().ctrl}+N` },
        { label: () => m().commands.fileOpen, keys: () => `${k().ctrl}+O`, disabled: () => true, hint: () => m().shell.openRequiresShell },
        { sep: true },
        { label: () => m().commands.fileSave, keys: () => `${k().ctrl}+S` },
        { label: () => m().commands.fileSaveAs, keys: () => `${k().ctrl}+${k().shift}+S`, disabled: () => true, hint: () => m().shell.openRequiresShell },
      ] as Item[],
    },
    {
      label: () => m().shell.menuEdit,
      items: [
        { label: () => m().commands.editUndo, keys: () => `${k().ctrl}+Z` },
        { label: () => m().commands.editRedo, keys: () => `${k().ctrl}+${k().shift}+Z` },
        { sep: true },
        { label: () => m().commands.entitySpawn, keys: () => `${k().ctrl}+${k().shift}+N` },
        { label: () => m().commands.entityDespawn, keys: () => k().del, disabled: () => !selection() },
      ] as Item[],
    },
    {
      label: () => m().shell.menuView,
      items: [
        panel("tree", () => m().tree.title),
        panel("inspector", () => m().inspector.title),
        panel("assets", () => m().assets.title),
        panel("console", () => m().console.title),
        { sep: true },
        { label: () => m().commands.viewFocusSelection, keys: () => "F" },
        { heading: () => m().commands.viewGizmoAxes },
        { label: () => m().commands.viewGizmoWorld, radio: true, checked: () => axes() === "world", run: () => setAxes("world") },
        { label: () => m().commands.viewGizmoLocal, radio: true, checked: () => axes() === "local", run: () => setAxes("local") },
        { sep: true },
        {
          label: () => (props.dock.maximized() ? m().commands.viewRestorePanel : m().commands.viewMaximizePanel),
          keys: () => `${k().shift}+${k().space}`,
          run: () => props.dock.toggleMaximize(),
        },
        { label: () => m().commands.viewResetLayout, run: () => props.dock.resetLayout() },
      ] as Item[],
    },
    {
      label: () => m().shell.menuRun,
      items: [
        { label: () => (mode() === "play" ? m().commands.runStop : m().commands.runRun), keys: () => "F5", run },
        {
          label: () => (paused() ? m().commands.runResume : m().commands.runPause),
          keys: () => "F6",
          disabled: () => mode() !== "play",
          run: () => setPaused(!paused()),
        },
        { label: () => m().commands.runStep, keys: () => "F7", disabled: () => mode() !== "play" || !paused() },
      ] as Item[],
    },
    {
      label: () => m().shell.menuHelp,
      items: [
        { label: () => m().commands.helpShortcuts },
        { label: () => m().commands.helpDevTools, keys: () => `${k().ctrl}+${k().shift}+I` },
        { sep: true },
        {
          label: () => m().commands.helpPseudo,
          checked: () => locale() === "en-XA",
          run: () => setLocale(locale() === "en-XA" ? "en-US" : "en-XA"),
        },
      ] as Item[],
    },
  ];
  return (
    <header class="toolbar" data-region="toolbar">
      <div class="tb-left">
        <span class="logo" aria-hidden="true">
          <Snowflake size={16} />
        </span>
        <Menubar menus={menus} />
        <span class="tb-sep" />
        <span class="scene-name" data-unsaved={unsaved() ? "" : undefined} title={m().shell.sceneFile}>
          <span translate="no">arena.scene.json</span>
          <Show when={unsaved()}>
            <span class="dot" role="img" aria-label={m().shell.unsavedLabel} title={m().shell.unsavedLabel} />
          </Show>
        </span>
      </div>
      <div class="tb-center" role="toolbar" aria-label={m().shell.runControlsLabel}>
        <IconButton
          size="lg"
          class={mode() === "play" ? "run-on" : ""}
          label={mode() === "play" ? m().commands.runStop : m().commands.runRun}
          onClick={run}
        >
          {mode() === "play" ? <Square size={16} /> : <Play size={16} />}
        </IconButton>
        <IconButton
          size="lg"
          label={paused() ? m().commands.runResume : m().commands.runPause}
          pressed={paused()}
          disabled={mode() !== "play"}
          onClick={() => setPaused(!paused())}
        >
          <Pause size={16} />
        </IconButton>
        <IconButton size="lg" label={m().commands.runStep} disabled={mode() !== "play" || !paused()}>
          <StepForward size={16} />
        </IconButton>
        <Show when={mode() === "play"}>
          <span class="mode-badge">{paused() ? m().shell.paused : m().shell.playing}</span>
        </Show>
      </div>
      <div class="tb-right" />
    </header>
  );
}

export function Prompts(): JSX.Element {
  return (
    <Show when={showRecovery()}>
      <div class="prompts" data-region="prompts">
        <div class="banner warning" role="alertdialog" aria-label={m().shell.recoverHint}>
          <TriangleAlert size={16} />
          <div class="banner-text">
            <span>{m().shell.recoverTitle({ scene: "arena.scene.json", time: "14:02" })}</span>{" "}
            <span class="muted">{m().shell.recoverHint}</span>
          </div>
          <div class="banner-actions">
            <button type="button" class="btn" onClick={() => setShowRecovery(false)}>
              {m().shell.recoverRevert}
            </button>
            <button type="button" class="btn primary" onClick={() => setShowRecovery(false)}>
              {m().shell.recoverKeep}
            </button>
          </div>
        </div>
      </div>
    </Show>
  );
}

const playOutdated = new URLSearchParams(location.search).has("outdated");

export function StatusBar(props: { dock: Dock }): JSX.Element {
  const errors = () => logs().filter((l) => l.level === "error").length;
  const warnings = () => logs().filter((l) => l.level === "warn").length;
  const lastError = () => logs().findLast((l) => l.level === "error" && l.source === "editor");
  const openConsole = (filter: "all" | "error") => {
    setLogFilter(filter);
    props.dock.showPanel("console");
  };
  return (
    <footer class="status" data-region="status">
      <div class="st-left">
        <span class="st-mode" data-mode={mode()}>
          {m().shell.statusMode({
            mode: mode() === "play" ? m().shell.modePlay : m().shell.modeEdit,
            status: paused() ? m().shell.appPaused : m().shell.appRunning,
          })}
        </span>
        <Show when={mode() === "play" && playOutdated}>
          <span class="st-warn">
            <TriangleAlert size={14} />
            <span>{m().shell.playOutdated}</span>
          </span>
        </Show>
      </div>
      <div class="st-right">
        <Show when={lastError()}>
          {(e) => (
            <button type="button" class="st-error" role="alert" translate="no" title={e().message} onClick={() => openConsole("error")}>
              <CircleX size={14} />
              <span translate="no">{e().message}</span>
            </button>
          )}
        </Show>
        <button
          type="button"
          class="st-counts"
          aria-label={m().shell.counts({ errors: errors(), warnings: warnings() })}
          title={m().shell.counts({ errors: errors(), warnings: warnings() })}
          onClick={() => openConsole("all")}
        >
          <span class={errors() ? "c-err" : ""}>
            <CircleX size={14} />
            {errors()}
          </span>
          <span class={warnings() ? "c-warn" : ""}>
            <TriangleAlert size={14} />
            {warnings()}
          </span>
        </button>
      </div>
    </footer>
  );
}
