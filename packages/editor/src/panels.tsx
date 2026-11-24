import type { JsonObject, JsonValue } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { type Accessor, createMemo, createUniqueId, For, Show } from "solid-js";
import { assetPathType } from "./asset-browser.ts";
import { dragNumber } from "./drag-number.ts";
import { entityName, type TreeEntity } from "./entity-tree.ts";
import { blank, type FieldEditor } from "./field-editor.ts";
import { m } from "./i18n/i18n.ts";
import { Plus, X } from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";
import { Checkbox } from "./ui/checkbox.tsx";
import { ColorField } from "./ui/color-field.tsx";
import { clamp, NumberField } from "./ui/number-field.tsx";
import { PropertyRow } from "./ui/property-row.tsx";
import { Select } from "./ui/select.tsx";
import { SliderField } from "./ui/slider-field.tsx";
import { VectorField } from "./ui/vector-field.tsx";

/** The datalist of every Scene Id in the tree, which Entity fields pick from. */
export const SCENE_IDS = "scene-ids";

/** `children` made afresh for each new `by`, as an element whose key changes is in a VDOM. */
function Keyed(props: { by: unknown; children: JSX.Element }): JSX.Element {
  return <For each={[props.by]}>{() => props.children}</For>;
}

/**
 * What drags a number field, there by `id`, from its row's name, where a click starts editing it
 * instead; nothing for any other field. A slider's field drags a hundredth of the slider a pixel.
 */
export function nameDrag(
  editor: FieldEditor,
  id: string,
  value: () => JsonValue,
  commit: (value: number, gesture?: object) => void,
): ((down: PointerEvent) => void) | undefined {
  if (editor.kind !== "number") return undefined;
  const { slider, min, max } = editor;
  const step = slider ? (slider.max - slider.min) / 100 : editor.integer ? 1 : 0.1;
  return (down) => {
    const from = value();
    // An optional number left out, or unset.
    if (typeof from !== "number") return;
    dragNumber(from, step, (v, gesture) => commit(clamp(v, min, max), gesture), {
      integer: editor.integer,
      click: () => (down.target as Element).ownerDocument.getElementById(id)?.focus(),
    })(down);
  };
}

/**
 * One field's input, as its JSON Schema asks, labelled by its path, which is Project data;
 * `commit` writes the new value. Text inputs are uncontrolled, so an update for another field
 * keeps what is typed but not yet committed; a new value of their own makes them afresh.
 */
export function Field(props: {
  /** The input's id, for a number field whose row's name drags it. */
  id?: string | undefined;
  path: string;
  entities: ReadonlyMap<number, TreeEntity>;
  /** Fixed for the life of the field. */
  editor: FieldEditor;
  value: JsonValue;
  /** Writes of one drag pass the same gesture. */
  commit: (value: JsonValue, gesture?: object) => void;
}): JSX.Element {
  const editor = props.editor;
  // Bound controls are set only when their value changes, not over the user's input whenever the
  // Component is read again.
  const value = createMemo(() => props.value);
  switch (editor.kind) {
    case "number":
      return editor.slider ? (
        <SliderField
          id={props.id}
          label={props.path}
          sliderLabel={m().inspector.sliderLabel({ field: props.path })}
          slider={editor.slider}
          integer={editor.integer}
          min={editor.min}
          max={editor.max}
          value={props.value as number}
          commit={props.commit}
        />
      ) : (
        <NumberField
          id={props.id}
          label={props.path}
          integer={editor.integer}
          min={editor.min}
          max={editor.max}
          value={props.value as number}
          commit={props.commit}
        />
      );
    case "color":
      return (
        <ColorField
          label={props.path}
          storage={editor}
          value={props.value as number[]}
          commit={props.commit}
        />
      );
    case "boolean":
      return <Checkbox label={props.path} checked={value() as boolean} onChange={props.commit} />;
    case "enum":
      return (
        <Select
          label={props.path}
          translate="no"
          value={(value() as string | null) ?? ""}
          onChange={(v) => props.commit(v)}
        >
          {/* An optional setting left unset. */}
          <Show when={props.value === null}>
            <option value="" />
          </Show>
          {editor.options.map((option) => (
            <option>{option}</option>
          ))}
        </Select>
      );
    case "string":
      return (
        <Keyed by={props.value}>
          <input
            class="icicle-input"
            type="text"
            aria-label={props.path}
            translate="no"
            // Counts UTF-16 units, not bytes: the engine rejects a value too long in UTF-8.
            maxlength={editor.maxBytes}
            defaultValue={(props.value as string | null) ?? ""}
            onChange={({ currentTarget: { value: text } }) =>
              props.commit(text === "" && editor.nullable ? null : text)
            }
          />
        </Keyed>
      );
    case "asset": {
      // Typed as a reference string, or dropped from the asset browser as an Asset Path.
      const assetHint = `${editor.assetKind}:…`;
      return (
        <Keyed by={props.value}>
          <input
            class="icicle-input"
            type="text"
            aria-label={props.path}
            translate="no"
            placeholder={assetHint}
            defaultValue={(props.value as string | null) ?? ""}
            onChange={({ currentTarget: { value: text } }) =>
              props.commit(text === "" ? null : text)
            }
            onDragOver={(event) => {
              if (event.dataTransfer?.types.includes(assetPathType)) event.preventDefault();
            }}
            onDrop={(event) => {
              const path = event.dataTransfer?.getData(assetPathType);
              if (!path) return;
              event.preventDefault();
              props.commit(`${editor.assetKind}:${path}`);
            }}
          />
        </Keyed>
      );
    }
    case "array": {
      const items = () => props.value as readonly JsonValue[];
      const item = (item: Accessor<JsonValue>, i: number) => (
        <Field
          path={`${props.path}[${i}]`}
          entities={props.entities}
          editor={editor.items}
          value={item()}
          commit={(v, gesture) =>
            props.commit(
              items().map((old, j) => (j === i ? v : old)),
              gesture,
            )
          }
        />
      );
      const { items: of, length } = editor;
      if (of.kind === "number" && length !== undefined && length >= 2 && length <= 4) {
        return (
          <VectorField
            label={props.path}
            integer={of.integer}
            value={items() as number[]}
            commit={props.commit}
          />
        );
      }
      if (length !== undefined) {
        return (
          <span class="items">
            <For each={items()} keyed={false}>
              {item}
            </For>
          </span>
        );
      }
      // Any length: each item can be removed, and one appended.
      return (
        <div>
          <For each={items()} keyed={false}>
            {(value, i) => (
              <div class="items">
                {item(value, i)}
                <IconButton
                  label={m().inspector.removeField({ field: `${props.path}[${i}]` })}
                  onClick={() => props.commit(items().filter((_, j) => j !== i))}
                >
                  <X />
                </IconButton>
              </div>
            )}
          </For>
          <IconButton
            label={m().inspector.appendToField({ field: props.path })}
            onClick={() => props.commit([...items(), blank(editor.items)])}
          >
            <Plus />
          </IconButton>
        </div>
      );
    }
    case "object": {
      const object = () => (props.value ?? {}) as JsonObject;
      return (
        <div>
          {Object.entries(editor.fields).map(([key, field]) => {
            const name = () => (props.path === "" ? key : `${props.path}.${key}`);
            /** Commits the object with `key` set to `v`, or left out when `v` is undefined. */
            const set = (v: JsonValue | undefined, gesture?: object) => {
              const { [key]: _, ...rest } = object();
              props.commit(v === undefined ? rest : { ...object(), [key]: v }, gesture);
            };
            const id = createUniqueId();
            const input = () => (
              <Field
                id={id}
                path={name()}
                entities={props.entities}
                editor={field}
                value={object()[key] as JsonValue}
                commit={set}
              />
            );
            return (
              <PropertyRow
                label={key}
                for={field.kind === "number" ? id : undefined}
                translate="no"
                drag={nameDrag(field, id, () => object()[key] as JsonValue, set)}
              >
                <Show
                  when={key in object()}
                  fallback={
                    <IconButton
                      label={m().inspector.addField({ field: name() })}
                      onClick={() => set(blank(field))}
                    >
                      <Plus />
                    </IconButton>
                  }
                >
                  {editor.optional.includes(key) ? (
                    <div class="items">
                      {input()}
                      <IconButton
                        label={m().inspector.removeField({ field: name() })}
                        onClick={() => set(undefined)}
                      >
                        <X />
                      </IconButton>
                    </div>
                  ) : (
                    input()
                  )}
                </Show>
              </PropertyRow>
            );
          })}
        </div>
      );
    }
    case "entity": {
      // An Entity without a Scene Id shows as its name, a placeholder; empty means no Entity.
      const target = () => props.entities.get(props.value as number);
      return (
        <Keyed by={`${props.value}:${target()?.sceneId}`}>
          <input
            class="icicle-input"
            type="text"
            aria-label={props.path}
            translate="no"
            list={SCENE_IDS}
            defaultValue={target()?.sceneId ?? ""}
            placeholder={target() ? entityName(target() as TreeEntity) : ""}
            onChange={({ currentTarget: { value: text } }) =>
              props.commit(text === "" ? null : text)
            }
          />
        </Keyed>
      );
    }
    case "json":
      return <code translate="no">{JSON.stringify(props.value)}</code>;
  }
}
