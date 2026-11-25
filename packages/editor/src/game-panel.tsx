import type { JSX } from "@solidjs/web";
import { For } from "solid-js";
import {
  type GameScale,
  type GameSettings,
  type GameSize,
  gameScales,
  gameSizes,
  sizeParts,
} from "./game-view.ts";
import { m } from "./i18n/i18n.ts";
import type { State } from "./state.ts";
import { Select } from "./ui/select.tsx";

const sizesOf = (kind: "aspect" | "fixed") => gameSizes.filter((s) => sizeParts(s).kind === kind);

/** The Game view's header: its size, and the scale of a fixed resolution. */
export function GameActions(props: {
  settings: State<GameSettings>;
  /** The scale Fit comes to, in percent. */
  percent: () => number;
}): JSX.Element {
  const settings = () => props.settings.get();
  const change = (changes: Partial<GameSettings>) =>
    props.settings.set({ ...settings(), ...changes });
  const sizeTitle = (size: GameSize) => {
    const { kind, w, h } = sizeParts(size);
    const p = { width: w, height: h };
    return kind === "free"
      ? m().game.sizeFree
      : kind === "aspect"
        ? m().game.sizeAspect(p)
        : m().game.sizeFixed(p);
  };
  const group = (kind: "aspect" | "fixed", label: string) => (
    <optgroup label={label}>
      <For each={sizesOf(kind)}>{(size) => <option value={size}>{sizeTitle(size)}</option>}</For>
    </optgroup>
  );
  return (
    <>
      <Select
        label={m().game.sizeLabel}
        value={settings().size}
        onChange={(size) => change({ size: size as GameSize })}
      >
        <option value="free">{sizeTitle("free")}</option>
        {group("aspect", m().game.sizeAspectGroup)}
        {group("fixed", m().game.sizeFixedGroup)}
      </Select>
      <Select
        label={m().game.scaleLabel}
        value={settings().scale}
        disabled={sizeParts(settings().size).kind !== "fixed"}
        onChange={(scale) => change({ scale: scale as GameScale })}
      >
        <For each={gameScales}>
          {(scale) => (
            <option value={scale}>
              {scale === "fit"
                ? m().game.scaleFit({ percent: props.percent() })
                : m().game.scalePercent({ percent: Number(scale) * 100 })}
            </option>
          )}
        </For>
      </Select>
    </>
  );
}
