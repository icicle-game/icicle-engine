import type {
  JsonObject,
  JsonValue,
  Nullable,
  Optional,
} from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { type Accessor, createMemo, createUniqueId, For, Show } from "solid-js";
import { assetPathType } from "./asset-browser.ts";
import { assetRef } from "./asset-path.ts";
import { dragNumber } from "./drag-number.ts";
import { entityName, type TreeEntity } from "./entity-tree.ts";
import { blank, type FieldEditor, MIXED, type Shown } from "./field-editor.ts";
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

/** Whether `value` is mixed anywhere in it. */
const mixedIn = (value: Shown): boolean =>
  value === MIXED ||
  (typeof value === "object" && value !== null && Object.values(value).some(mixedIn));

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
): Optional<(down: PointerEvent) => void> {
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
 * `commit` writes the new value, `MIXED` where it is left as each Entity has it. Text inputs are
 * uncontrolled, so an update for another field keeps what is typed but not yet committed; a new
 * value of their own makes them afresh.
 */
export function Field(props: {
  /** The input's id, for a number field whose row's name drags it. */
  id?: Optional<string>;
  path: string;
  entities: ReadonlyMap<number, TreeEntity>;
  /** Fixed for the life of the field. */
  editor: FieldEditor;
  /** The selected Entities' value, `MIXED` where they differ. */
  value: Shown;
  /** The Active Entity's value, which a mixed field drags and picks from; none where nothing is mixed. */
  active?: Optional<JsonValue>;
  /** Writes of one drag pass the same gesture. */
  commit: (value: Shown, gesture?: object) => void;
  /** The names an `assetMap` lists besides those set: those of the Assets of its kind a file imports. */
  names?: Optional<(assetKind: string) => readonly string[]>;
  /** What an empty Asset field shows. */
  placeholder?: Optional<string>;
}): JSX.Element {
  const editor = props.editor;
  // Bound controls are set only when their value changes, not over the user's input whenever the
  // Component is read again.
  const value = createMemo(() => props.value);
  const mixed = () => props.value === MIXED;
  const label = () => (mixed() ? m().inspector.mixedLabel({ label: props.path }) : props.path);
  /** What a control that needs a value shows: the Active Entity's where they differ. */
  const own = () => (mixedIn(props.value) ? (props.active ?? null) : (props.value as JsonValue));
  const shownMixed = () => (
    <span class="icicle-mixed" title={label()}>
      —
    </span>
  );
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
          value={(own() ?? 0) as number}
          mixed={mixed()}
          commit={props.commit}
        />
      ) : (
        <NumberField
          id={props.id}
          label={props.path}
          integer={editor.integer}
          min={editor.min}
          max={editor.max}
          value={(own() ?? 0) as number}
          mixed={mixed()}
          commit={props.commit}
        />
      );
    case "color":
      return (
        <ColorField
          label={props.path}
          storage={editor}
          value={(own() ?? blank(editor)) as number[]}
          mixed={mixedIn(props.value)}
          commit={props.commit}
        />
      );
    case "boolean":
      return (
        <Checkbox
          label={label()}
          translate="no"
          checked={value() === true}
          mixed={mixed()}
          onChange={props.commit}
        />
      );
    case "enum":
      return (
        <Select
          label={label()}
          translate="no"
          value={mixed() ? "" : ((value() as Nullable<string>) ?? "")}
          onChange={(v) => props.commit(v)}
        >
          {/* An optional setting left unset, or settings that differ. */}
          <Show when={props.value === null || mixed()}>
            <option value="">{mixed() ? "—" : ""}</option>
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
            aria-label={label()}
            translate="no"
            // Counts UTF-16 units, not bytes: the engine rejects a value too long in UTF-8.
            maxlength={editor.maxBytes}
            placeholder={mixed() ? "—" : undefined}
            defaultValue={mixed() ? "" : ((props.value as Nullable<string>) ?? "")}
            onChange={({ currentTarget: { value: text } }) =>
              props.commit(text === "" && editor.nullable ? null : text)
            }
          />
        </Keyed>
      );
    case "asset": {
      // Typed as a reference string, or dropped from the asset browser as an Asset Path.
      const assetHint = props.placeholder ?? `${editor.assetKind}:…`;
      return (
        <Keyed by={props.value}>
          <input
            class="icicle-input"
            type="text"
            aria-label={label()}
            translate="no"
            placeholder={mixed() ? "—" : assetHint}
            defaultValue={mixed() ? "" : ((props.value as Nullable<string>) ?? "")}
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
              props.commit(assetRef(editor.assetKind, path));
            }}
          />
        </Keyed>
      );
    }
    case "array": {
      const items = () => (Array.isArray(props.value) ? props.value : []) as readonly Shown[];
      const actives = () =>
        (Array.isArray(props.active) ? props.active : []) as readonly JsonValue[];
      const item = (item: Accessor<Shown>, i: number) => (
        <Field
          path={`${props.path}[${i}]`}
          entities={props.entities}
          names={props.names}
          editor={editor.items}
          value={item()}
          active={actives()[i]}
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
            value={items().map((v, i) => (v === MIXED ? (actives()[i] ?? 0) : v)) as number[]}
            mixed={items().map((v) => v === MIXED)}
            commit={(i, v, gesture) =>
              props.commit(
                items().map((old, j) => (j === i ? v : old)),
                gesture,
              )
            }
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
      // Any length: each item can be removed, and one appended, but not where the Entities differ,
      // since that writes the whole array.
      return (
        <Show when={!mixedIn(props.value)} fallback={shownMixed()}>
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
        </Show>
      );
    }
    case "object": {
      const object = () =>
        (mixed() ? {} : (props.value ?? {})) as { readonly [key: string]: Shown };
      const actives = () => (props.active ?? {}) as JsonObject;
      return (
        <Show when={!mixed()} fallback={shownMixed()}>
          <div>
            {Object.entries(editor.fields).map(([key, field]) => {
              const name = () => (props.path === "" ? key : `${props.path}.${key}`);
              /** Commits the object with `key` set to `v`, or left out when `v` is undefined. */
              const set = (v: Optional<Shown>, gesture?: object) => {
                const { [key]: _, ...rest } = object();
                props.commit(v === undefined ? rest : { ...object(), [key]: v }, gesture);
              };
              const id = createUniqueId();
              const input = () => (
                <Field
                  id={id}
                  path={name()}
                  entities={props.entities}
                  names={props.names}
                  editor={field}
                  value={object()[key] as Shown}
                  active={actives()[key]}
                  commit={set}
                />
              );
              return (
                <PropertyRow
                  label={key}
                  for={field.kind === "number" ? id : undefined}
                  translate="no"
                  drag={nameDrag(field, id, () => actives()[key] ?? null, set)}
                >
                  <Show
                    // A table of references shows its rows, set or not.
                    when={key in object() || field.kind === "assetMap"}
                    fallback={
                      <IconButton
                        label={m().inspector.addField({ field: name() })}
                        onClick={() => set(blank(field))}
                      >
                        <Plus />
                      </IconButton>
                    }
                  >
                    {editor.optional.includes(key) && field.kind !== "assetMap" ? (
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
        </Show>
      );
    }
    case "assetMap": {
      const map = () => (props.value ?? {}) as JsonObject;
      const imported = () => props.names?.(editor.assetKind) ?? [];
      // Set names the file no longer imports stay listed, so they can be seen and cleared.
      const rows = () => [...new Set([...imported(), ...Object.keys(map())])];
      const set = (name: string, v: JsonValue) => {
        const { [name]: _, ...rest } = map();
        props.commit(v === null ? rest : { ...map(), [name]: v });
      };
      return (
        <div>
          <For each={rows()}>
            {(name) => (
              <PropertyRow label={name} translate="no">
                <Field
                  path={`${props.path}.${name}`}
                  entities={props.entities}
                  editor={{ kind: "asset", assetKind: editor.assetKind }}
                  value={(map()[name] as Optional<JsonValue>) ?? null}
                  commit={(v) => set(name, v as JsonValue)}
                  placeholder={m().assets.remapImported}
                />
                <Show when={!imported().includes(name)}>
                  <span data-gone>{m().assets.remapGone}</span>
                </Show>
              </PropertyRow>
            )}
          </For>
        </div>
      );
    }
    case "entity": {
      // An Entity without a Scene Id shows as its name, a placeholder; empty means no Entity.
      const target = () => (mixed() ? undefined : props.entities.get(props.value as number));
      return (
        <Keyed by={mixed() ? MIXED : `${props.value as Nullable<number>}:${target()?.sceneId}`}>
          <input
            class="icicle-input"
            type="text"
            aria-label={label()}
            translate="no"
            list={SCENE_IDS}
            defaultValue={target()?.sceneId ?? ""}
            placeholder={mixed() ? "—" : target() ? entityName(target() as TreeEntity) : ""}
            onChange={({ currentTarget: { value: text } }) =>
              props.commit(text === "" ? null : text)
            }
          />
        </Keyed>
      );
    }
    case "json":
      return mixed() ? shownMixed() : <code translate="no">{JSON.stringify(props.value)}</code>;
  }
}
