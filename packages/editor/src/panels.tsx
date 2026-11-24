import type { EntityRef, JsonObject, JsonValue } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { type Accessor, createEffect, createMemo, createSignal, For, Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { assetPathType } from "./asset-browser.ts";
import { treeBackgroundMenu, treeRowMenu } from "./editor-commands.ts";
import { entityName, type TreeEntity } from "./entity-tree.ts";
import { blank, type FieldEditor, fieldEditor, fieldPatch } from "./field-editor.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { m } from "./i18n/i18n.ts";
import { CommandButton, type CommandUi, ContextMenu, type MenuAt } from "./menu.tsx";
import type { PosePreview, PoseStatus } from "./pose-preview.ts";
import { Minus, Plus, X } from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";
import { Checkbox } from "./ui/checkbox.tsx";
import { NumberField } from "./ui/number-field.tsx";
import { PropertyRow } from "./ui/property-row.tsx";
import { Select } from "./ui/select.tsx";
import { VectorField } from "./ui/vector-field.tsx";

/** Entities are named by Scene Id where they have one. */
const ref = ({ entity, sceneId }: { entity: number; sceneId?: string }): EntityRef =>
  sceneId ?? entity;

/** A row of a list, kept for as long as its Entity is. */
const byEntity = (e: TreeEntity) => e.entity;

export function TreePanel(props: { session: Session; ui: CommandUi }): JSX.Element {
  const { undo, tree, inspect, report } = props.session;
  const children = createMemo(() => {
    const entities = tree.entities();
    const children = new Map<number | undefined, TreeEntity[]>();
    for (const e of entities.values()) {
      const parent = e.parent !== undefined && entities.has(e.parent) ? e.parent : undefined;
      const siblings = children.get(parent) ?? [];
      siblings.push(e);
      children.set(parent, siblings);
    }
    return children;
  });

  const [menu, setMenu] = createSignal<MenuAt>();
  /** Opens the row's context menu on its Entity, made the Selection first. */
  const rowMenu = async (e: TreeEntity, x: number, y: number, back: HTMLElement) => {
    await inspect.select(e.entity);
    setMenu({ items: treeRowMenu, x, y, back });
  };
  /** Makes `child` a child of `parent`, or a root without one. */
  const reparent = (child: TreeEntity, parent?: TreeEntity) =>
    undo.apply([
      parent
        ? {
            op: "insert",
            entity: ref(child),
            components: { "icicle.ChildOf": { parent: ref(parent) } },
          }
        : { op: "remove", entity: ref(child), components: ["icicle.ChildOf"] },
    ]);
  const dropOn = (parent?: TreeEntity) => (event: DragEvent) => {
    event.preventDefault();
    event.stopPropagation();
    const child = tree.entities().get(Number(event.dataTransfer?.getData("text/plain")));
    if (child && child.entity !== parent?.entity) reparent(child, parent).catch(report);
  };

  const node = (e: Accessor<TreeEntity>) => (
    <li data-entity={e().entity}>
      <button
        type="button"
        draggable="true"
        translate="no"
        aria-current={e().entity === inspect.selected()?.entity ? "true" : "false"}
        onClick={() => inspect.select(e().entity).catch(report)}
        onContextMenu={(event) => {
          event.preventDefault();
          event.stopPropagation();
          rowMenu(e(), event.clientX, event.clientY, event.currentTarget).catch(report);
        }}
        onKeyDown={(event) => {
          if (event.key !== "ContextMenu" && !(event.key === "F10" && event.shiftKey)) return;
          event.preventDefault();
          const row = event.currentTarget;
          const box = row.getBoundingClientRect();
          rowMenu(e(), box.left, box.bottom, row).catch(report);
        }}
        onDragStart={(event) => event.dataTransfer?.setData("text/plain", String(e().entity))}
        onDragOver={(event) => event.preventDefault()}
        onDrop={(event) => dropOn(e())(event)}
      >
        {entityName(e())}
      </button>
      <Show when={children().get(e().entity)}>
        {(kids) => (
          <ul>
            <For each={kids()} keyed={byEntity}>
              {node}
            </For>
          </ul>
        )}
      </Show>
    </li>
  );

  return (
    <>
      <header>
        <h2>{m().tree.title}</h2>
        <CommandButton ui={props.ui} id="entity.spawn">
          <Plus />
        </CommandButton>
        <CommandButton ui={props.ui} id="entity.despawn">
          <Minus />
        </CommandButton>
      </header>
      {/* Dropping outside every row detaches the Entity from its parent. */}
      <ul
        class="roots"
        onDragOver={(event) => event.preventDefault()}
        onDrop={dropOn()}
        onContextMenu={(event) => {
          event.preventDefault();
          setMenu({ items: treeBackgroundMenu, x: event.clientX, y: event.clientY });
        }}
      >
        <For each={children().get(undefined)} keyed={byEntity}>
          {node}
        </For>
      </ul>
      <ContextMenu
        ui={props.ui}
        label={m().tree.actionsLabel}
        at={menu()}
        onClose={() => setMenu(undefined)}
      />
    </>
  );
}

export function InspectorPanel(props: { session: Session }): JSX.Element {
  const { undo, tree, inspect, schemas, preview, report } = props.session;
  const values = inspect.components;
  const instance = () => values()["icicle.SceneInstance"] as { scene?: string | null } | undefined;
  // Each its own memo, so the Pose Preview is retargeted only when one of them changes.
  const selectedInstance = createMemo(() => (instance() ? inspect.selected()?.entity : undefined));
  const scene = createMemo(() => instance()?.scene ?? undefined);
  createEffect(() => [selectedInstance(), scene()] as const, {
    effect: ([entity, scene]) => {
      preview?.target(entity, scene).catch(report);
    },
    error: (e) => report(e as Error),
  });
  const entity = () => {
    const selected = inspect.selected();
    return selected && ref(selected);
  };
  return (
    <Show when={inspect.selected()} fallback={<h2>{m().inspector.title}</h2>}>
      {(selected) => (
        <>
          <h2>
            <span>{m().inspector.title}</span> ·{" "}
            <span data-selection translate="no">
              {entityName(selected())}
            </span>
          </h2>
          <For each={Object.keys(values())}>
            {(name) => {
              const schema = schemas[name] ?? {};
              const fields = Object.entries((schema.properties ?? {}) as Record<string, JsonValue>);
              const value = () => (values()[name] ?? {}) as JsonObject;
              const mutate = (field: string, v: JsonValue, gesture?: object) =>
                undo
                  .apply(
                    [
                      {
                        op: "mutate",
                        entity: entity() as EntityRef,
                        components: { [name]: { [field]: v } },
                      },
                    ],
                    gesture,
                  )
                  .catch(report);
              return (
                <fieldset data-component={name} disabled={meta(schema).derived}>
                  <legend>
                    <span class="grow" translate="no">
                      {name}
                    </span>
                    <IconButton
                      label={m().inspector.removeComponent({ component: name })}
                      onClick={() =>
                        undo
                          .apply([
                            { op: "remove", entity: entity() as EntityRef, components: [name] },
                          ])
                          .catch(report)
                      }
                    >
                      <X />
                    </IconButton>
                  </legend>
                  {meta(schema).object ? (
                    <code translate="no">{JSON.stringify(value())}</code>
                  ) : (
                    fields.map(([field, s]) => (
                      <PropertyRow label={field} translate="no">
                        <Field
                          path={field}
                          entities={tree.entities()}
                          editor={fieldEditor(s)}
                          value={value()[field] ?? null}
                          // Only what changed, so an edit not yet read back is not written over.
                          commit={(v, gesture) =>
                            mutate(field, fieldPatch(value()[field] ?? null, v), gesture)
                          }
                        />
                      </PropertyRow>
                    ))
                  )}
                </fieldset>
              );
            }}
          </For>
          <Show when={preview && instance()}>
            <PosePreviewPanel preview={preview as PosePreview} report={report} />
          </Show>
          <select
            class="icicle-select"
            aria-label={m().inspector.addComponentLabel}
            value=""
            onChange={(event) => {
              const name = event.currentTarget.value;
              event.currentTarget.value = "";
              // Omitted fields take their schema default.
              undo
                .apply([
                  { op: "insert", entity: entity() as EntityRef, components: { [name]: {} } },
                ])
                .catch(report);
            }}
          >
            <option value="">{m().inspector.addComponent}</option>
            <For
              each={Object.entries(schemas).filter(
                ([name, s]) => !(name in values()) && !meta(s).derived && !meta(s).object,
              )}
            >
              {([name]) => <option translate="no">{name}</option>}
            </For>
          </select>
          <datalist id={SCENE_IDS}>
            <For
              each={[...tree.entities().values()].flatMap(({ sceneId }) =>
                sceneId === undefined ? [] : [sceneId],
              )}
            >
              {(sceneId) => <option value={sceneId} />}
            </For>
          </datalist>
        </>
      )}
    </Show>
  );
}

/** The selected Scene Instance's Animation Clips and timeline in seconds. */
function PosePreviewPanel(props: {
  preview: PosePreview;
  report: (error: Error) => void;
}): JSX.Element {
  const { preview, report } = props;
  const sliderTime = createMemo(() => preview.sliderTime() ?? 0);
  const duration = createMemo(preview.duration);
  // Read with the options, so a Clip picked before they arrive shows once they do. A memo, so the
  // select is set only when this changes, not over the user's pick on every update of the preview.
  const picked = createMemo(() => {
    const clip = preview.clip() ?? "";
    return preview.clips().includes(clip) ? clip : "";
  });
  let slider!: HTMLInputElement;
  createEffect(() => [sliderTime(), duration()] as const, {
    effect: ([time]) => {
      // Keep the native input's precision when the App confirms the same f32 sample.
      if (Math.fround(slider.valueAsNumber) !== Math.fround(time)) slider.valueAsNumber = time;
    },
    error: (e) => report(e as Error),
  });
  return (
    <fieldset data-pose-preview>
      <legend>
        <span class="grow">{m().inspector.posePreview}</span>
        <IconButton
          label={m().inspector.clearPosePreview}
          disabled={!preview.supported()}
          onClick={() => preview.clear().catch(report)}
        >
          <X />
        </IconButton>
      </legend>
      <PropertyRow label={m().inspector.clip}>
        <Select
          label={m().inspector.animationClipLabel}
          disabled={!preview.supported() || preview.clips().length === 0}
          value={picked()}
          onChange={(value) => (value === "" ? preview.clear() : preview.pick(value)).catch(report)}
        >
          <option value="">
            {preview.clips().length > 0 ? m().inspector.pickClip : m().inspector.noClips}
          </option>
          <For each={preview.clips()}>
            {(c) => (
              <option value={c} translate="no">
                {c.slice(c.indexOf("#") + 1)}
              </option>
            )}
          </For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().inspector.time}>
        <input
          class="icicle-range"
          style={{ "--fill": `${(sliderTime() / (duration() || 1)) * 100}%` }}
          type="range"
          aria-label={m().inspector.animationTimeLabel}
          min={0}
          max={duration() ?? 0}
          step="any"
          ref={slider}
          defaultValue="0"
          disabled={!preview.ready() || duration() === undefined}
          aria-valuetext={
            preview.time() === undefined
              ? undefined
              : m().inspector.timeValue({ seconds: preview.time() ?? 0 })
          }
          onInput={(event) => preview.scrub(Number(event.currentTarget.value)).catch(report)}
        />
      </PropertyRow>
      <Show when={preview.time() !== undefined && duration() !== undefined}>
        <output aria-live="off">
          {m().inspector.timeOfDuration({ time: preview.time() ?? 0, duration: duration() ?? 0 })}
        </output>
      </Show>
      <Show when={preview.status()}>
        {(status) => (
          // The engine's own error is data.
          <p role="status" translate={"error" in status() ? "no" : undefined}>
            {poseStatusText(m(), status())}
          </p>
        )}
      </Show>
    </fieldset>
  );
}

function poseStatusText(msg: Messages, status: PoseStatus): string {
  switch (status.kind) {
    case "loading":
      return msg.inspector.poseLoading;
    case "waitingForScene":
      return msg.inspector.poseWaitingForScene;
    case "unsupported":
      return msg.inspector.poseUnsupported;
    case "sceneUnavailable":
      return msg.inspector.poseSceneUnavailable;
    case "clipReleased":
      return msg.inspector.poseClipReleased;
    case "clipFailed":
      return msg.inspector.poseClipFailed({ error: status.error });
    case "failed":
      return status.error;
  }
}

/** The datalist of every Scene Id in the tree, which Entity fields pick from. */
const SCENE_IDS = "scene-ids";

const meta = (schema: JsonObject) =>
  (schema["x-icicle"] ?? {}) as { derived?: boolean; object?: boolean };

/** `children` made afresh for each new `by`, as an element whose key changes is in a VDOM. */
function Keyed(props: { by: unknown; children: JSX.Element }): JSX.Element {
  return <For each={[props.by]}>{() => props.children}</For>;
}

/**
 * One field's input, as its JSON Schema asks, labelled by its path, which is Project data;
 * `commit` writes the new value. Text inputs are
 * uncontrolled, so an update for another field keeps what is typed but not yet committed; a new
 * value of their own makes them afresh.
 */
export function Field(props: {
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
      return (
        <NumberField
          label={props.path}
          integer={editor.integer}
          value={props.value as number}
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
            const input = () => (
              <Field
                path={name()}
                entities={props.entities}
                editor={field}
                value={object()[key] as JsonValue}
                commit={set}
              />
            );
            return (
              <PropertyRow label={key} translate="no">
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
