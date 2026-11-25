import type { ExpressionState } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createUniqueId, For, Show } from "solid-js";
import type { Expressions } from "./expressions.ts";
import { m } from "./i18n/i18n.ts";
import { PropertyRow } from "./ui/property-row.tsx";
import { SliderField } from "./ui/slider-field.tsx";
import "./expressions-section.css";

type Expression = ExpressionState["expressions"][number];
type Kind = "overrideMouth" | "overrideBlink" | "overrideLookAt";

/** The preset Expressions of each kind an override acts on, as Expressions are evaluated. */
const kinds: Record<Kind, readonly string[]> = {
  overrideMouth: ["aa", "ih", "ou", "ee", "oh"],
  overrideBlink: ["blink", "blinkLeft", "blinkRight"],
  overrideLookAt: ["lookUp", "lookDown", "lookLeft", "lookRight"],
};
const kindNames = Object.keys(kinds) as Kind[];
const kindText: Record<Kind, () => string> = {
  overrideMouth: () => m().inspector.overrideMouth,
  overrideBlink: () => m().inspector.overrideBlink,
  overrideLookAt: () => m().inspector.overrideLookAt,
};

/** Why an Expression weighs less than its input: others' overrides of its kind, else being binary. */
function whyOverridden(e: Expression, all: readonly Expression[]): string {
  const kind = kindNames.find((k) => kinds[k].includes(e.name));
  const by = kind ? all.filter((o) => o !== e && o.input > 0 && o[kind] !== "none") : [];
  return by.length > 0
    ? m().inspector.overriddenBy({ names: by.map((o) => o.name).join(", ") })
    : m().inspector.binaryRounded;
}

/** What an Expression's overrides do to other kinds, one line each. */
const overridesOf = (e: Expression) =>
  kindNames.flatMap((k) =>
    e[k] === "none"
      ? []
      : [
          (e[k] === "block" ? m().inspector.overrideBlock : m().inspector.overrideBlend)({
            kind: kindText[k](),
          }),
        ],
  );

/** Marks the Edit Mode section: its sliders preview, kept out of the Scene and Undo. */
export function ExpressionsPreviewBadge(): JSX.Element {
  return (
    <span class="icicle-expressions-badge" title={m().inspector.expressionsPreviewTooltip}>
      {m().inspector.expressionsPreview}
    </span>
  );
}

/**
 * A row for each Expression of a VRM root: its 0–1 input slider and its effective weight, with
 * what sets them apart. Where `lookAtDriven`, Look At sets the look Expressions every Step.
 */
export function ExpressionRows(props: {
  expressions: Expressions;
  state: ExpressionState;
  lookAtDriven: boolean;
  report: (error: Error) => void;
}): JSX.Element {
  const percent = (weight: number) => m().inspector.expressionPercent({ weight });
  return (
    <For each={props.state.expressions} keyed={(e) => e.name}>
      {(e) => {
        const id = createUniqueId();
        const name = e().name;
        const driven = () => props.lookAtDriven && kinds.overrideLookAt.includes(name);
        const overridden = () => Math.abs(e().effective - e().input) > 1e-6;
        const overrides = () => overridesOf(e());
        return (
          <div class="icicle-expression" data-expression={name}>
            <PropertyRow label={name} for={id} translate="no">
              <SliderField
                id={id}
                label={m().inspector.expressionWeight({ name })}
                sliderLabel={name}
                slider={{ min: 0, max: 1 }}
                min={0}
                max={1}
                value={props.expressions.input(name)}
                valueText={percent}
                disabled={driven()}
                commit={(weight, gesture) =>
                  props.expressions.set(name, weight, gesture).catch(props.report)
                }
              />
            </PropertyRow>
            <div class="icicle-expression-notes">
              <meter
                min={0}
                max={1}
                value={e().effective}
                aria-label={m().inspector.expressionEffective({ name })}
              />
              <span class="icicle-expression-effective">{percent(e().effective)}</span>
              <Show when={overridden()}>
                <span title={whyOverridden(e(), props.state.expressions)}>
                  {m().inspector.overridden}
                </span>
              </Show>
              <Show when={e().isBinary}>
                <span class="icicle-expression-tag">{m().inspector.binary}</span>
              </Show>
              <Show when={overrides().length > 0}>
                <span class="icicle-expression-tag" title={overrides().join("\n")}>
                  {m().inspector.overrides}
                </span>
              </Show>
              <Show when={driven()}>
                <span>{m().inspector.drivenByLookAt}</span>
              </Show>
            </div>
          </div>
        );
      }}
    </For>
  );
}
