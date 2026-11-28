/**
 * What the viewport shows over and around the App's canvas: the Play badge, the opening, failed
 * and gone messages, the shown App's last error and statistics, and the actions in the viewport's
 * header.
 */
import type { Optional } from "@icicle-engine/core/protocol-client";
import "./viewport-chrome.css";
import type { JSX } from "@solidjs/web";
import { createSignal, Match, Show, Switch } from "solid-js";
import { presets } from "./editor-camera.ts";
import {
  type CommandId,
  cameraMenu,
  layoutMenu,
  type MenuItemId,
  presetTitles,
  snapMenu,
  upscalingMenu,
  viewModeMenu,
} from "./editor-commands.ts";
import { fmt, m } from "./i18n/i18n.ts";
import { splits } from "./layout.ts";
import { CommandButton, type CommandUi, ContextMenu, type MenuAt } from "./menu.tsx";
import {
  Axis3d,
  ChevronDown,
  Columns2,
  Crosshair,
  Gauge,
  Grid3x3,
  LayoutGrid,
  Magnet,
  MousePointer2,
  Move,
  Pause,
  Play,
  Rotate3d,
  Scaling,
  Square,
  X,
} from "./theme/icons.ts";
import { Banner } from "./ui/banner.tsx";
import { Button, IconButton } from "./ui/button.tsx";
import {
  upscalingBackends,
  upscalingBackendTitles,
  viewModes,
  viewModeTitles,
} from "./viewport.ts";
import type { ViewportState } from "./viewport-host.ts";
import type { ViewportStats } from "./viewport-stats.ts";

/** Lines of an error shown before it must be expanded. */
const clampLines = 2;

function ErrorBanner(props: {
  play: boolean;
  message: string;
  onShowConsole: () => void;
  onDismiss: () => void;
}): JSX.Element {
  const [expanded, setExpanded] = createSignal(false);
  const long = () => props.message.split("\n").length > clampLines;
  return (
    <Banner
      tone="error"
      actions={
        <>
          <Show when={long()}>
            <button
              type="button"
              class="icicle-button"
              data-variant="ghost"
              aria-expanded={expanded() ? "true" : "false"}
              onClick={() => setExpanded(!expanded())}
            >
              {expanded() ? m().viewport.collapse : m().viewport.expand}
            </button>
          </Show>
          <Button variant="ghost" onClick={props.onShowConsole}>
            {m().viewport.showInConsole}
          </Button>
          <IconButton label={m().viewport.dismiss} onClick={props.onDismiss}>
            <X />
          </IconButton>
        </>
      }
    >
      <strong>{m().viewport.lastError({ play: props.play })}</strong>
      {/* Mostly the Game's own error, which is data; the full text stays, clamped by CSS. */}
      <pre translate="no" data-expanded={expanded() ? "" : undefined}>
        {props.message}
      </pre>
    </Banner>
  );
}

/** Below this share of the Driver's requested rate, the GPU is what holds frames back. */
const behind = 0.9;

const ms = (value: number) =>
  fmt().unit(value, "millisecond", { minimumFractionDigits: 1, maximumFractionDigits: 1 });

/** A statistic's value, formatted by Intl for the locale: data, not a message. */
function Stat(props: { value: Optional<number>; format: (value: number) => string }) {
  return (
    <dd>
      <Show when={props.value !== undefined} fallback={m().viewport.stats.unavailable}>
        <span translate="no">{props.format(props.value as number)}</span>
      </Show>
    </dd>
  );
}

/** The shown App's frame rate, GPU and CPU time, draws, Entities and Capability Tier, in the viewport's corner. */
function StatsView(props: { stats: ViewportStats }): JSX.Element {
  const number = (value: number) => fmt().number(value);
  const requested = () => {
    const { fps, requestedFps } = props.stats;
    return fps !== undefined && requestedFps !== undefined && fps < behind * requestedFps
      ? requestedFps
      : undefined;
  };
  // Not a live region: it changes twice a second.
  return (
    <dl class="icicle-viewport-stats" data-on-scene aria-label={m().viewport.stats.title}>
      <dt>{m().viewport.stats.fps}</dt>
      <dd>
        <Show when={props.stats.fps !== undefined} fallback={m().viewport.stats.unavailable}>
          <span translate="no">{number(Math.round(props.stats.fps as number))}</span>
        </Show>
        <Show when={requested()}>
          {(fps) => (
            <>
              {" "}
              <span class="icicle-viewport-stats-muted">
                {m().viewport.stats.requested({ fps: number(Math.round(fps())) })}
              </span>
            </>
          )}
        </Show>
      </dd>
      <dt>{m().viewport.stats.gpu}</dt>
      <Stat value={props.stats.gpuMs} format={ms} />
      <dt>{m().viewport.stats.cpu}</dt>
      <Stat value={props.stats.cpuMs} format={ms} />
      <dt>{m().viewport.stats.draws}</dt>
      <Stat value={props.stats.draws} format={number} />
      <dt>{m().viewport.stats.entities}</dt>
      <Stat value={props.stats.entities} format={number} />
      <dt>{m().viewport.stats.tier}</dt>
      <dd>
        <Show when={props.stats.tier} fallback={m().viewport.stats.unavailable}>
          {(tier) => <span translate="no">{tier()}</span>}
        </Show>
      </dd>
    </dl>
  );
}

/** Lies over the canvas and takes no pointer events but its buttons', so the canvas gets them. */
export function ViewportOverlay(props: {
  state: ViewportState;
  error: Optional<{
    readonly appId: string;
    readonly message: string;
    readonly id?: Optional<number>;
  }>;
  /** The shown App's statistics while they are on; none hides them. */
  stats?: Optional<ViewportStats>;
  onShowConsole: () => void;
}): JSX.Element {
  const [dismissed, setDismissed] = createSignal<string>();
  const key = () =>
    props.error && `${props.error.appId}\n${props.error.id ?? ""}\n${props.error.message}`;
  return (
    <div class="icicle-viewport-overlay">
      <Switch>
        <Match when={props.state.kind === "play" && props.state}>
          {(play) => (
            <span role="status" class="icicle-mode-badge" data-on-scene>
              {play().status === "paused" ? <Pause /> : <Play />}
              {play().status === "paused" ? m().viewport.paused : m().viewport.playing}
            </span>
          )}
        </Match>
        <Match when={props.state.kind === "opening"}>
          <p role="status" class="icicle-viewport-message">
            {m().viewport.opening}
          </p>
        </Match>
        <Match when={props.state.kind === "failed" && props.state}>
          {(failed) => (
            <div class="icicle-viewport-message">
              <p>{m().viewport.openFailed}</p>
              <pre translate="no">{failed().message}</pre>
              <Button onClick={props.onShowConsole}>{m().viewport.showInConsole}</Button>
            </div>
          )}
        </Match>
        <Match when={props.state.kind === "gone"}>
          <p class="icicle-viewport-message">{m().viewport.gone}</p>
        </Match>
      </Switch>
      <Show when={props.stats}>{(stats) => <StatsView stats={stats()} />}</Show>
      <Show when={props.error && key() !== dismissed() && props.error}>
        {(error) => (
          <ErrorBanner
            play={props.state.kind === "play"}
            message={error().message}
            onShowConsole={props.onShowConsole}
            onDismiss={() => setDismissed(key())}
          />
        )}
      </Show>
    </div>
  );
}

/** A header button labelled `label`, which opens the menu `items` below it; disabled with `first`. */
function HeaderMenu(props: {
  ui: CommandUi;
  items: readonly MenuItemId[];
  first: CommandId;
  menuLabel: string;
  label: string;
  children: JSX.Element;
}): JSX.Element {
  const [at, setAt] = createSignal<MenuAt>();
  const first = () => props.ui.commands.get(props.first);
  const enabled = () => first().enabled?.() ?? true;
  const hint = () => {
    const reason = enabled() ? undefined : first().disabledReason?.(m());
    return reason ? m().shell.disabledHint({ hint: props.label, reason }) : props.label;
  };
  return (
    <>
      <button
        type="button"
        class="icicle-button"
        data-variant="ghost"
        aria-haspopup="menu"
        aria-expanded={at() ? "true" : "false"}
        aria-label={props.label}
        title={hint()}
        aria-disabled={enabled() ? undefined : "true"}
        // The focus stays in an open menu, which the click then closes.
        onMouseDown={(e) => e.preventDefault()}
        onClick={(e) => {
          const button = e.currentTarget;
          const box = button.getBoundingClientRect();
          setAt(
            at() || !enabled()
              ? undefined
              : { items: props.items, x: box.left, y: box.bottom, back: button },
          );
        }}
      >
        {props.children}
        <ChevronDown />
      </button>
      <ContextMenu
        ui={props.ui}
        label={props.menuLabel}
        at={at()}
        onClose={() => setAt(undefined)}
      />
    </>
  );
}

/** A button showing the viewport's split by its icon, which opens a menu to pick another. */
function LayoutMenu(props: { ui: CommandUi }): JSX.Element {
  const split = () =>
    splits.find((split) => props.ui.commands.get(`view.split.${split}`).checked?.()) ?? 1;
  const title = () => props.ui.commands.get(`view.split.${split()}`).title(m());
  return (
    <HeaderMenu
      ui={props.ui}
      items={layoutMenu}
      first="view.split.1"
      menuLabel={m().viewport.layout}
      label={m().viewport.layoutButton({ layout: title() })}
    >
      {split() === 1 ? <Square /> : split() === 2 ? <Columns2 /> : <LayoutGrid />}
    </HeaderMenu>
  );
}

/** A button showing the focused cell's camera preset, which opens a menu below it to pick another. */
function CameraMenu(props: { ui: CommandUi }): JSX.Element {
  const preset = () =>
    presets.find((p) => props.ui.commands.get(`view.camera.${p}`).checked?.()) ?? "perspective";
  return (
    <HeaderMenu
      ui={props.ui}
      items={cameraMenu}
      first="view.camera.perspective"
      menuLabel={m().viewport.camera}
      label={m().viewport.cameraButton({ camera: presetTitles[preset()](m()) })}
    >
      {presetTitles[preset()](m())}
    </HeaderMenu>
  );
}

/** A button showing whether Gizmo drags snap, which opens a menu to toggle that and pick the steps. */
function SnapMenu(props: { ui: CommandUi }): JSX.Element {
  return (
    <HeaderMenu
      ui={props.ui}
      items={snapMenu}
      first="view.snap"
      menuLabel={m().viewport.snap}
      label={m().viewport.snapButton({
        on: props.ui.commands.get("view.snap").checked?.() ?? false,
      })}
    >
      <Magnet />
    </HeaderMenu>
  );
}

/** A button showing the View Mode, which opens a menu below it to pick another. */
function ViewModeMenu(props: { ui: CommandUi }): JSX.Element {
  const mode = () =>
    viewModes.find((mode) => props.ui.commands.get(`view.mode.${mode}`).checked?.()) ?? "lit";
  return (
    <HeaderMenu
      ui={props.ui}
      items={viewModeMenu}
      first="view.mode.lit"
      menuLabel={m().viewport.viewMode}
      label={m().viewport.viewModeButton({ mode: viewModeTitles[mode()](m()) })}
    >
      {viewModeTitles[mode()](m())}
    </HeaderMenu>
  );
}

/** A button showing the Upscaling backend, opening a menu to switch backend and quality preset. */
function UpscalingMenu(props: { ui: CommandUi }): JSX.Element {
  const backend = () =>
    upscalingBackends.find((b) => props.ui.commands.get(`view.upscaling.${b}`).checked?.()) ??
    "off";
  const text = () =>
    backend() === "off" ? m().viewport.upscaling : upscalingBackendTitles[backend()](m());
  return (
    <HeaderMenu
      ui={props.ui}
      items={upscalingMenu}
      first="view.upscaling.off"
      menuLabel={m().viewport.upscaling}
      label={m().viewport.upscalingButton({ mode: upscalingBackendTitles[backend()](m()) })}
    >
      {text()}
    </HeaderMenu>
  );
}

/**
 * The viewport's actions, in its Dock group's header while it is the group's active panel: tools
 * on the left, display options on the right, the statistics rightmost.
 */
export function ViewportHeaderActions(props: { ui: CommandUi }): JSX.Element {
  return (
    <>
      <CommandButton ui={props.ui} id="gizmo.none">
        <MousePointer2 />
      </CommandButton>
      <CommandButton ui={props.ui} id="gizmo.translate">
        <Move />
      </CommandButton>
      <CommandButton ui={props.ui} id="gizmo.rotate">
        <Rotate3d />
      </CommandButton>
      <CommandButton ui={props.ui} id="gizmo.scale">
        <Scaling />
      </CommandButton>
      <CommandButton ui={props.ui} id="view.localAxes">
        <Axis3d />
      </CommandButton>
      <SnapMenu ui={props.ui} />
      <CommandButton ui={props.ui} id="view.grid">
        <Grid3x3 />
      </CommandButton>
      <CommandButton ui={props.ui} id="view.focusSelection">
        <Crosshair />
      </CommandButton>
      <span class="icicle-header-spacer" />
      <LayoutMenu ui={props.ui} />
      <CameraMenu ui={props.ui} />
      <ViewModeMenu ui={props.ui} />
      <UpscalingMenu ui={props.ui} />
      <CommandButton ui={props.ui} id="view.stats">
        <Gauge />
      </CommandButton>
    </>
  );
}
