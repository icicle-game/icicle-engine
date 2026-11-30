import { type Optional, schema } from "@icicle-engine/core";
import { icon, type UiInteractionController, type UiNode, type UiTree } from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import type { CommandRegistry } from "./commands/registry.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { EDITED_APP } from "./panels.ts";
import { PLAY_APP, type PlayState } from "./play.ts";
import {
  chromeButton,
  chromeGroup,
  type FrameStats,
  frameStatsReader,
  playEdge,
  STATS_MS,
  statsPanel,
} from "./viewport/viewport.ts";

/** The sizes the Game's Window takes: the box it shows in, an aspect fitted in it, or fixed pixels. */
export const GAME_SIZES = ["free", "16:9", "16:10", "4:3", "1920x1080", "1280x720"] as const;
export type GameSize = (typeof GAME_SIZES)[number];
/** Device pixels a Window pixel covers on each side. */
export const GAME_SCALES = [0.5, 1, 2] as const;

/** How often the Host is asked whether it gave the input back, in milliseconds. */
const FOCUS_MS = 250;

/**
 * The Game's Window size in its pixels and its picture's in logical pixels, for a `box` of logical
 * pixels on a window of `dpr` device pixels per logical one: each Window pixel covers `scale`
 * device pixels on a side.
 */
export function gameFit(
  size: GameSize,
  scale: number,
  box: { readonly width: number; readonly height: number },
  dpr: number,
): { window: [number, number]; picture: [number, number] } {
  let [width, height] = [box.width, box.height];
  if (size.includes("x")) {
    const [w, h] = size.split("x").map(Number) as [number, number];
    return { window: [w, h], picture: [(w * scale) / dpr, (h * scale) / dpr] };
  }
  if (size !== "free") {
    const [a, b] = size.split(":").map(Number) as [number, number];
    width = Math.min(box.width, (box.height * a) / b);
    height = (width * b) / a;
  }
  const window: [number, number] = [
    Math.floor((width * dpr) / scale),
    Math.floor((height * dpr) / scale),
  ];
  return { window, picture: [(window[0] * scale) / dpr, (window[1] * scale) / dpr] };
}

const sizeLabel = (m: Messages, size: GameSize): string => {
  if (size === "free") return m.viewport.gameFree;
  const [width, height] = size.split(/[:x]/).map(Number) as [number, number];
  return size.includes(":")
    ? m.viewport.gameAspect({ width, height })
    : m.viewport.gameResolution({ width, height });
};

export interface GameViewOptions {
  readonly play: () => PlayState;
  /** Calls a method of the App `appId` or of its Host. */
  readonly call: (appId: string, method: string, params?: unknown) => Promise<unknown>;
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
  readonly rebuild: () => void;
}

/**
 * The Game Panel: the Play App's main Window as its picture at the size and scale picked, and a
 * press on it handing the native window's input to the game until the Host gives it back.
 */
export function createGameView({ play, call, surface, rebuild }: GameViewOptions) {
  let size: GameSize = "free";
  let scale = 1;
  let inputToGame = false;
  let box = { width: 0, height: 0 };
  /** The Window size last sent, so it is sent again only when it changes. */
  let sent = "";
  let polled = Number.NEGATIVE_INFINITY;
  let showStats = false;
  let stats: Optional<FrameStats>;
  let statsAt = Number.NEGATIVE_INFINITY;
  const readStats = frameStatsReader((method, params) => call(PLAY_APP, method, params));
  let registry: Optional<CommandRegistry>;
  const run = (id: string) => void registry?.run(id, undefined, "button", true);

  function fit() {
    const scaleOf = surface()?.tree.scale ?? 1;
    return gameFit(size, scale, box, scaleOf);
  }

  function handInput() {
    const s = surface();
    const picture = s?.tree.findKey("game-picture");
    if (!s || !picture || inputToGame || play() === "stopped") return;
    const k = s.tree.scale;
    const rect = {
      x: picture.x * k,
      y: picture.y * k,
      width: picture.width * k,
      height: picture.height * k,
    };
    call(EDITED_APP, "host.set_input_focus", { appId: PLAY_APP, window: "main", rect })
      .then(() => {
        inputToGame = true;
        polled = Number.NEGATIVE_INFINITY;
        rebuild();
      })
      // A Host without a native window has no input to hand over.
      .catch(() => {});
  }

  function empty({ t, msg, commandTooltip }: BuildContext): UiNode {
    const tooltip = commandTooltip("play.toggle");
    const font = { family: "ui", size: t.type.body.fontSize, lineHeight: t.type.body.lineHeight };
    return {
      key: "game",
      style: {
        flexGrow: 1,
        flexDirection: "column",
        alignItems: "center",
        justifyContent: "center",
        gap: 12,
      },
      children: [
        {
          key: "not-playing",
          text: { content: msg.viewport.gameNotPlaying, style: font },
          style: { color: t.color.text.tertiary },
        },
        {
          key: "play",
          role: "button",
          name: tooltip.title,
          tooltip,
          style: {
            flexDirection: "row",
            alignItems: "center",
            gap: 6,
            height: 24,
            padding: [0, 12],
            radius: t.radius.sm,
            background: t.color.accent.solid,
            color: t.color.text.onAccent,
          },
          children: [
            { ...icon("play", t.size.icon), key: "icon" },
            { key: "label", text: { content: tooltip.title, style: { ...font, weight: 500 } } },
            ...(tooltip.shortcut === undefined
              ? []
              : [
                  {
                    key: "keys",
                    text: {
                      content: tooltip.shortcut,
                      style: {
                        family: "ui",
                        size: t.type.caption.fontSize,
                        lineHeight: t.type.caption.lineHeight,
                      },
                    },
                  },
                ]),
          ],
          onClick: () => run("play.toggle"),
        },
      ],
    };
  }

  return {
    /** Whether the game holds the native window's input. */
    get inputToGame(): boolean {
      return inputToGame;
    },

    build(ctx: BuildContext): UiNode {
      const state = play();
      if (state === "stopped") return empty(ctx);
      const { t, msg } = ctx;
      const [width, height] = fit().picture;
      return {
        key: "game",
        style: {
          flexGrow: 1,
          flexBasis: 0,
          minWidth: 0,
          minHeight: 0,
          alignItems: "center",
          justifyContent: "center",
          overflow: "clip",
        },
        children: [
          {
            key: "game-picture",
            role: "image",
            name: msg.panels.game,
            focusable: true,
            defaultFocus: true,
            image: { source: { windowTexture: { app: PLAY_APP, window: "main" } }, fit: "cover" },
            style: {
              position: "relative",
              width,
              height,
              flexShrink: 0,
              radius: t.size.island.radius,
              overflow: "clip",
              ...playEdge(t, state),
            },
            onPointerDown: () => handInput(),
            children:
              showStats && stats ? [statsPanel(ctx, "game-stats", stats, height < 400)] : [],
          },
          {
            key: "top-left",
            style: { position: "absolute", left: 8, top: 8 },
            children: [
              chromeGroup(t, "game-size", msg.viewport.gameGroup, [
                chromeButton(t, {
                  key: "size",
                  name: msg.viewport.gameSize,
                  label: sizeLabel(msg, size),
                  chevron: true,
                  tooltip: { title: msg.viewport.gameSize },
                  onClick: () => run("game.size"),
                }),
                chromeButton(t, {
                  key: "scale",
                  name: msg.viewport.gameScale,
                  label: msg.viewport.gameRatio({ ratio: scale }),
                  chevron: true,
                  tooltip: { title: msg.viewport.gameScale },
                  onClick: () => run("game.scale"),
                }),
              ]),
            ],
          },
          {
            key: "top-right",
            style: { position: "absolute", right: 8, top: 8 },
            children: [
              chromeGroup(t, "game-display", msg.viewport.groupDisplay, [
                chromeButton(t, {
                  key: "stats",
                  name: msg.viewport.showStats,
                  label: msg.viewport.gameStats,
                  on: showStats,
                  tooltip: { title: msg.viewport.showStats },
                  onClick: () => run("game.toggle-stats"),
                }),
              ]),
            ],
          },
        ],
      };
    },

    /** The Game tab strip's hint while the game holds the input. */
    actions({ t, msg }: BuildContext): readonly UiNode[] {
      if (!inputToGame) return [];
      return [
        {
          key: "release",
          text: {
            content: msg.viewport.gameRelease,
            style: {
              family: "ui",
              size: t.type.caption.fontSize,
              lineHeight: t.type.caption.lineHeight,
            },
          },
          style: { color: t.color.text.tertiary, padding: [0, 8, 0, 0] },
        },
      ];
    },

    /**
     * Once a frame: follows the Panel's size, sends the Play App's main Window the size it shows
     * at, and asks the Host whether it gave the input back.
     */
    frame(now: number): void {
      if (play() === "stopped") {
        sent = "";
        if (inputToGame) {
          inputToGame = false;
          rebuild();
        }
        return;
      }
      const area = surface()?.tree.findKey("game");
      if (area && (area.width !== box.width || area.height !== box.height)) {
        box = { width: area.width, height: area.height };
        rebuild();
      }
      const [width, height] = fit().window;
      const key = `${width}x${height}`;
      if (area && width > 0 && height > 0 && key !== sent) {
        sent = key;
        void call(PLAY_APP, "render.set_window_size", { window: "main", width, height }).catch(
          () => {},
        );
      }
      if (showStats && now - statsAt >= STATS_MS) {
        statsAt = now;
        void readStats().then((next) => {
          if (!next || JSON.stringify(next) === JSON.stringify(stats)) return;
          stats = next;
          rebuild();
        });
      }
      if (!inputToGame || now - polled < FOCUS_MS) return;
      polled = now;
      call(EDITED_APP, "host.window", {})
        .then((window) => {
          const focus = (window as { inputFocus?: Optional<{ appId: string }> }).inputFocus;
          if (focus?.appId === PLAY_APP) return;
          inputToGame = false;
          rebuild();
        })
        .catch(() => {});
    },

    register(commands: CommandRegistry): void {
      registry = commands;
      commands.register({
        id: "game.size",
        title: (m) => m.viewport.gameSetSize,
        params: schema.object({ size: schema.enum(...GAME_SIZES) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.viewport.gameSearchSizes,
            activeId: size,
            items: GAME_SIZES.map((id) => ({
              id,
              label: (m: Messages) => sizeLabel(m, id),
              value: { size: id },
            })),
          }),
        run(_ctx, args: { size: GameSize }) {
          size = args.size;
          rebuild();
          return undefined;
        },
      });
      commands.register({
        id: "game.toggle-stats",
        title: (m) => m.viewport.showStats,
        params: schema.object({ visible: schema.optional(schema.boolean()) }),
        checked: () => showStats,
        run(_ctx, { visible }: { visible?: Optional<boolean> }) {
          showStats = visible ?? !showStats;
          statsAt = Number.NEGATIVE_INFINITY;
          rebuild();
          return undefined;
        },
      });
      commands.register({
        id: "game.scale",
        title: (m) => m.viewport.gameSetScale,
        params: schema.object({ scale: schema.enum(...GAME_SCALES) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.viewport.gameSearchScales,
            activeId: String(scale),
            items: GAME_SCALES.map((ratio) => ({
              id: String(ratio),
              label: (m: Messages) => m.viewport.gameRatio({ ratio }),
              value: { scale: ratio },
            })),
          }),
        run(_ctx, args: { scale: number }) {
          scale = args.scale;
          rebuild();
          return undefined;
        },
      });
    },
  };
}

export type GameView = ReturnType<typeof createGameView>;
