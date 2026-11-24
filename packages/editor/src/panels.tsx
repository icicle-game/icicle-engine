import type {
  EntityRef,
  InspectionClient,
  InspectionMethods,
  JsonObject,
  JsonValue,
} from "@icicle-engine/core/protocol-client";
import type { JSX } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { type AssetBrowser, assetPathType } from "./asset-browser.ts";
import { dragNumber } from "./drag-number.ts";
import { type EntityTree, entityName, type TreeEntity } from "./entity-tree.ts";
import { blank, type FieldEditor, fieldEditor, fieldPatch } from "./field-editor.ts";
import type { Inspector } from "./inspector.ts";
import type { PosePreview } from "./pose-preview.ts";
import type { SceneFile } from "./scene-file.ts";
import type { UndoStack } from "./undo-stack.ts";

/** What the panels work with once the Edit App is open. */
export interface Session {
  readonly client: InspectionClient;
  /** With params, delivers the initial cursor read too. Returns a function to unsubscribe. */
  readonly subscribe: <M extends keyof InspectionMethods>(
    method: M,
    listener: (result: InspectionMethods[M]["result"]) => void,
    params?: JsonObject,
  ) => Promise<() => void>;
  readonly tree: EntityTree;
  readonly inspect: Inspector;
  readonly assets: AssetBrowser;
  /** `registry.schema` of each Component. */
  readonly schemas: Readonly<Record<string, JsonObject>>;
  /** Scene edits go through it so they can be undone. */
  readonly undo: UndoStack;
  readonly scene: SceneFile;
  /** Only the Edit App's Session has one. */
  readonly preview?: PosePreview | undefined;
  /** Shows what went wrong with a call. */
  readonly report: (error: Error) => void;
}

/** Entities are named by Scene Id where they have one. */
const ref = ({ entity, sceneId }: { entity: number; sceneId?: string }): EntityRef =>
  sceneId ?? entity;

export function TreePanel({ session }: { session: Session }): JSX.Element {
  const { undo, tree, inspect, report } = session;
  const entities = tree.entities.value;
  const children = new Map<number | undefined, TreeEntity[]>();
  for (const e of entities.values()) {
    const parent = e.parent !== undefined && entities.has(e.parent) ? e.parent : undefined;
    const siblings = children.get(parent) ?? [];
    siblings.push(e);
    children.set(parent, siblings);
  }
  const selected = inspect.selected.value;

  const spawn = async () => {
    const sceneId = tree.freshSceneId("icicle.Transform");
    const { results } = await undo.apply([
      { op: "spawn", components: { "icicle.Transform": {} }, sceneId },
    ]);
    await inspect.select(results[0]?.entity);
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
    const child = entities.get(Number(event.dataTransfer?.getData("text/plain")));
    if (child && child !== parent) reparent(child, parent).catch(report);
  };

  const node = (e: TreeEntity) => (
    <li key={e.entity} data-entity={e.entity}>
      <button
        type="button"
        draggable
        aria-current={e.entity === selected?.entity}
        onClick={() => inspect.select(e.entity).catch(report)}
        onDragStart={(event) => event.dataTransfer?.setData("text/plain", String(e.entity))}
        onDragOver={(event) => event.preventDefault()}
        onDrop={dropOn(e)}
      >
        {entityName(e)}
      </button>
      {children.has(e.entity) && <ul>{children.get(e.entity)?.map(node)}</ul>}
    </li>
  );

  return (
    <>
      <header>
        <h2>Entities</h2>
        <button type="button" aria-label="Spawn Entity" onClick={() => spawn().catch(report)}>
          +
        </button>
        <button
          type="button"
          aria-label="Despawn Entity"
          disabled={selected === undefined}
          onClick={() =>
            selected && undo.apply([{ op: "despawn", entity: ref(selected) }]).catch(report)
          }
        >
          −
        </button>
      </header>
      {/* Dropping outside every row detaches the Entity from its parent. */}
      <ul class="roots" onDragOver={(event) => event.preventDefault()} onDrop={dropOn()}>
        {children.get(undefined)?.map(node)}
      </ul>
    </>
  );
}

export function InspectorPanel({ session }: { session: Session }): JSX.Element {
  const { undo, tree, inspect, schemas, preview, report } = session;
  const entities = tree.entities.value;
  const selected = inspect.selected.value;
  const values = inspect.components.value;
  const addable = Object.entries(schemas).filter(
    ([name, s]) => !(name in values) && !meta(s).derived && !meta(s).object,
  );
  const instance = values["icicle.SceneInstance"] as { scene?: string | null } | undefined;
  const selectedInstance = instance ? selected?.entity : undefined;
  const scene = instance?.scene ?? undefined;
  useLayoutEffect(() => {
    preview?.target(selectedInstance, scene).catch(report);
  }, [preview, selectedInstance, scene, report]);
  if (!selected) return <h2>Inspector</h2>;
  const entity = ref(selected);
  return (
    <>
      <h2>
        Inspector · <span data-selection>{entityName(selected)}</span>
      </h2>
      {Object.entries(values).map(([name, value]) => {
        const schema = schemas[name] ?? {};
        const fields = (schema.properties ?? {}) as Record<string, JsonValue>;
        const mutate = (field: string, v: JsonValue, gesture?: object) =>
          undo
            .apply([{ op: "mutate", entity, components: { [name]: { [field]: v } } }], gesture)
            .catch(report);
        return (
          <fieldset key={name} data-component={name} disabled={meta(schema).derived}>
            <legend>
              {name}
              <button
                type="button"
                aria-label={`Remove ${name}`}
                onClick={() =>
                  undo.apply([{ op: "remove", entity, components: [name] }]).catch(report)
                }
              >
                ×
              </button>
            </legend>
            {meta(schema).object ? (
              <code>{JSON.stringify(value)}</code>
            ) : (
              Object.entries(fields).map(([field, s]) => (
                <div key={field} class="field">
                  <span>{field}</span>
                  <Field
                    label={field}
                    entities={entities}
                    editor={fieldEditor(s)}
                    value={(value as JsonObject)[field] ?? null}
                    // Only what changed, so an edit not yet read back is not written over.
                    commit={(v, gesture) =>
                      mutate(field, fieldPatch((value as JsonObject)[field] ?? null, v), gesture)
                    }
                  />
                </div>
              ))
            )}
          </fieldset>
        );
      })}
      {preview && instance && <PosePreviewPanel preview={preview} report={report} />}
      <select
        aria-label="Add Component"
        value=""
        onChange={(event) => {
          const name = event.currentTarget.value;
          // Omitted fields take their schema default.
          undo.apply([{ op: "insert", entity, components: { [name]: {} } }]).catch(report);
        }}
      >
        <option value="">Add Component…</option>
        {addable.map(([name]) => (
          <option key={name}>{name}</option>
        ))}
      </select>
      <datalist id={SCENE_IDS}>
        {[...entities.values()].flatMap(({ sceneId }) =>
          sceneId === undefined ? [] : <option key={sceneId} value={sceneId} />,
        )}
      </datalist>
    </>
  );
}

/** The selected Scene Instance's Animation Clips and timeline in seconds. */
function PosePreviewPanel({
  preview,
  report,
}: {
  preview: PosePreview;
  report: (error: Error) => void;
}): JSX.Element {
  const clips = preview.clips.value;
  const clip = preview.clip.value;
  const duration = preview.duration.value;
  const time = preview.time.value;
  const sliderTime = preview.sliderTime.value ?? 0;
  const slider = useRef<HTMLInputElement>(null);
  useLayoutEffect(() => {
    const input = slider.current;
    // Keep the native input's precision when the App confirms the same f32 sample.
    if (input && Math.fround(input.valueAsNumber) !== Math.fround(sliderTime)) {
      input.valueAsNumber = sliderTime;
    }
  }, [sliderTime, duration]);
  return (
    <fieldset data-pose-preview>
      <legend>
        Pose Preview
        <button
          type="button"
          aria-label="Clear Pose Preview"
          disabled={!preview.supported.value}
          onClick={() => preview.clear().catch(report)}
        >
          ×
        </button>
      </legend>
      <div class="field">
        <span>clip</span>
        <select
          aria-label="Animation Clip"
          disabled={!preview.supported.value || clips.length === 0}
          value={clip ?? ""}
          onChange={({ currentTarget: { value } }) =>
            (value === "" ? preview.clear() : preview.pick(value)).catch(report)
          }
        >
          <option value="">{clips.length > 0 ? "Pick a Clip…" : "No Animation Clips"}</option>
          {clips.map((c) => (
            <option key={c} value={c}>
              {c.slice(c.indexOf("#") + 1)}
            </option>
          ))}
        </select>
      </div>
      <div class="field">
        <span>time</span>
        <input
          type="range"
          aria-label="Animation time"
          min={0}
          max={duration ?? 0}
          step="any"
          ref={slider}
          defaultValue="0"
          disabled={!preview.ready.value || duration === undefined}
          aria-valuetext={time === undefined ? undefined : `${time.toFixed(2)} seconds`}
          onInput={(event) => preview.scrub(Number(event.currentTarget.value)).catch(report)}
        />
      </div>
      {time !== undefined && duration !== undefined && (
        <output aria-live="off">
          {time.toFixed(2)} s / {duration.toFixed(2)} s
        </output>
      )}
      {preview.status.value && <p role="status">{preview.status.value}</p>}
    </fieldset>
  );
}

/** The datalist of every Scene Id in the tree, which Entity fields pick from. */
const SCENE_IDS = "scene-ids";

const meta = (schema: JsonObject) =>
  (schema["x-icicle"] ?? {}) as { derived?: boolean; object?: boolean };

/**
 * One field's input, as its JSON Schema asks; `commit` writes the new value. Text inputs are
 * uncontrolled, so a redraw for another field keeps what is typed but not yet committed; a new
 * value of their own remounts them.
 */
export function Field({
  label,
  entities,
  editor,
  value,
  commit,
}: {
  label: string;
  entities: ReadonlyMap<number, TreeEntity>;
  editor: FieldEditor;
  value: JsonValue;
  /** Writes of one drag pass the same gesture. */
  commit: (value: JsonValue, gesture?: object) => void;
}): JSX.Element {
  switch (editor.kind) {
    case "number":
      return (
        <input
          type="number"
          step={editor.integer ? 1 : "any"}
          aria-label={label}
          key={String(value)}
          defaultValue={String(value)}
          onChange={(event) => commit(Number(event.currentTarget.value))}
          onPointerDown={dragNumber(value as number, editor.integer ? 1 : 0.1, commit)}
        />
      );
    case "boolean":
      return (
        <input
          type="checkbox"
          aria-label={label}
          checked={value as boolean}
          onChange={(event) => commit(event.currentTarget.checked)}
        />
      );
    case "enum":
      return (
        <select
          aria-label={label}
          value={value as string}
          onChange={(event) => commit(event.currentTarget.value)}
        >
          {/* An optional setting left unset. */}
          {value === null && <option value="" />}
          {editor.options.map((option) => (
            <option key={option}>{option}</option>
          ))}
        </select>
      );
    case "string":
      return (
        <input
          type="text"
          aria-label={label}
          // Counts UTF-16 units, not bytes: the engine rejects a value too long in UTF-8.
          maxLength={editor.maxBytes}
          key={String(value)}
          defaultValue={(value as string | null) ?? ""}
          onChange={({ currentTarget: { value: text } }) =>
            commit(text === "" && editor.nullable ? null : text)
          }
        />
      );
    case "asset":
      // Typed as a reference string, or dropped from the asset browser as an Asset Path.
      return (
        <input
          type="text"
          aria-label={label}
          placeholder={`${editor.assetKind}:…`}
          key={String(value)}
          defaultValue={(value as string | null) ?? ""}
          onChange={({ currentTarget: { value: text } }) => commit(text === "" ? null : text)}
          onDragOver={(event) => {
            if (event.dataTransfer?.types.includes(assetPathType)) event.preventDefault();
          }}
          onDrop={(event) => {
            const path = event.dataTransfer?.getData(assetPathType);
            if (!path) return;
            event.preventDefault();
            commit(`${editor.assetKind}:${path}`);
          }}
        />
      );
    case "array": {
      const items = value as readonly JsonValue[];
      const item = (item: JsonValue, i: number) => (
        <Field
          key={i}
          label={`${label}[${i}]`}
          entities={entities}
          editor={editor.items}
          value={item}
          commit={(v, gesture) =>
            commit(
              items.map((old, j) => (j === i ? v : old)),
              gesture,
            )
          }
        />
      );
      if (editor.length !== undefined) return <span class="items">{items.map(item)}</span>;
      // Any length: each item can be removed, and one appended.
      return (
        <div>
          {items.map((value, i) => (
            <div key={i} class="items">
              {item(value, i)}
              <button
                type="button"
                aria-label={`Remove ${label}[${i}]`}
                onClick={() => commit(items.filter((_, j) => j !== i))}
              >
                ×
              </button>
            </div>
          ))}
          <button
            type="button"
            aria-label={`Append to ${label}`}
            onClick={() => commit([...items, blank(editor.items)])}
          >
            +
          </button>
        </div>
      );
    }
    case "object": {
      const object = (value ?? {}) as JsonObject;
      return (
        <div>
          {Object.entries(editor.fields).map(([key, field]) => {
            const name = label === "" ? key : `${label}.${key}`;
            /** Commits the object with `key` set to `v`, or left out when `v` is undefined. */
            const set = (v: JsonValue | undefined, gesture?: object) => {
              const { [key]: _, ...rest } = object;
              commit(v === undefined ? rest : { ...object, [key]: v }, gesture);
            };
            const input = key in object && (
              <Field
                label={name}
                entities={entities}
                editor={field}
                value={object[key] as JsonValue}
                commit={set}
              />
            );
            return (
              <div key={key} class="field">
                <span>{key}</span>
                {!input ? (
                  <button
                    type="button"
                    aria-label={`Add ${name}`}
                    onClick={() => set(blank(field))}
                  >
                    +
                  </button>
                ) : editor.optional.includes(key) ? (
                  <div class="items">
                    {input}
                    <button
                      type="button"
                      aria-label={`Remove ${name}`}
                      onClick={() => set(undefined)}
                    >
                      ×
                    </button>
                  </div>
                ) : (
                  input
                )}
              </div>
            );
          })}
        </div>
      );
    }
    case "entity": {
      // An Entity without a Scene Id shows as its name, a placeholder; empty means no Entity.
      const target = entities.get(value as number);
      return (
        <input
          type="text"
          aria-label={label}
          list={SCENE_IDS}
          key={`${value}:${target?.sceneId}`}
          defaultValue={target?.sceneId ?? ""}
          placeholder={target ? entityName(target) : ""}
          onChange={({ currentTarget: { value: text } }) => commit(text === "" ? null : text)}
        />
      );
    }
    case "json":
      return <code>{JSON.stringify(value)}</code>;
  }
}
