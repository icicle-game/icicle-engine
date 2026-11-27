import type {
  JsonObject,
  JsonValue,
  Nullable,
  Optional,
} from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createSignal, For, onCleanup, onSettled, Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { baseName } from "./asset-path.ts";
import { fieldEditor, type Shown, schemaMeta } from "./field-editor.ts";
import { m } from "./i18n/i18n.ts";
import { type MaterialEditor, materialEditor, switchShadingModel } from "./material-editor.ts";
import { Field } from "./panels.tsx";
import { Banner } from "./ui/banner.tsx";
import { PropertyRow } from "./ui/property-row.tsx";
import { Select } from "./ui/select.tsx";

const css = `
.icicle-material [data-preview] {
  display: block; width: min(100%, 160px); aspect-ratio: 1; margin-bottom: var(--space-8);
  background: repeating-conic-gradient(var(--bg-input) 0 25%, var(--border-subtle) 0 50%) 0 0 / 16px 16px;
}
.icicle-material [data-preview] > img { display: block; width: 100%; height: 100%; }
.icicle-material fieldset { margin: var(--space-8) 0 0; }
.icicle-material [data-unevaluated] { opacity: 0.5; }
.icicle-material [role=alert] { color: var(--error-fg); font-size: var(--font-xs); line-height: var(--line-xs); }
`;

/** The Material editor of each element that holds one, for the commands that act where the focus is. */
const editors = new WeakMap<Element, MaterialEditor>();

/** The Material editor the focus is in, if it is in one. */
export const focusedMaterialEditor = (doc: Document): Optional<MaterialEditor> => {
  const holder = doc.activeElement?.closest("[data-material-editor]");
  return holder ? editors.get(holder) : undefined;
};

type ShadingModels = { models: { id: string; schema: JsonObject }[]; default: string };

/** A shading model no Material is written with: it draws positions alone, for depth passes. */
const internalModel = (id: string) => id.startsWith("icicle.positionOnly@");

const propertiesOf = (schema: Optional<JsonObject>, key: string): Record<string, JsonObject> =>
  (((schema?.properties as Optional<JsonObject>)?.[key] as Optional<JsonObject>)?.properties ??
    {}) as Record<string, JsonObject>;

/**
 * The Material file `path` as a form: its preview, Shading Model, params, Render State and
 * switches. An edit shows at once without writing; it is written when the gesture ends, on Enter
 * or on leaving the field.
 */
export function MaterialPanel(props: {
  path: string;
  sessions: { readonly edit: Session; readonly others: () => readonly Session[] };
}): JSX.Element {
  const { edit } = props.sessions;
  const name = baseName(props.path);
  let root!: HTMLDivElement;
  const editor = materialEditor(props.path, props.sessions, () =>
    Math.min(
      256,
      Math.round(Math.min(root?.clientWidth || 160, 160) * (globalThis.devicePixelRatio || 1)),
    ),
  );
  onCleanup(() => void editor.close().catch(edit.report));
  const [models, setModels] = createSignal<ShadingModels["models"]>([]);
  edit.client
    .call("render.shading_models", {})
    .then((r) => setModels((r as ShadingModels).models.filter((s) => !internalModel(s.id))))
    .catch(edit.report);
  const commitNow = () => void editor.commit().catch(edit.report);
  onSettled(() => {
    editors.set(root, editor);
    // A drag's edits are written once it ends: a pointer let go, or a slider's change.
    const win = root.ownerDocument.defaultView;
    win?.addEventListener("pointerup", commitNow);
    win?.addEventListener("change", commitNow, true);
    return () => {
      win?.removeEventListener("pointerup", commitNow);
      win?.removeEventListener("change", commitNow, true);
    };
  });

  const schema = () => {
    const id = editor.doc()?.shadingModel;
    return models().find((s) => s.id === id)?.schema;
  };
  /** Sets `key` of the doc's `group` to `value`, leaving the rest as it is. */
  const set = (group: string, key: string, value: Shown, gesture?: object) => {
    const doc = editor.doc() ?? {};
    const own = (doc[group] ?? {}) as JsonObject;
    editor.edit({ ...doc, [group]: { ...own, [key]: value as JsonValue } });
    if (!gesture) commitNow();
  };
  const switchModel = (id: string) => {
    const doc = editor.doc();
    const from = schema();
    const to = models().find((s) => s.id === id)?.schema;
    if (!doc || !to) return;
    editor.edit(from ? switchShadingModel(doc, from, to) : { shadingModel: id });
    commitNow();
  };

  const group = (model: JsonObject, key: string, legend: string) => (
    <Show when={Object.keys(propertiesOf(model, key)).length > 0}>
      <fieldset data-group={key}>
        <legend>{legend}</legend>
        <For each={Object.keys(propertiesOf(model, key))}>
          {(param) => {
            const field = propertiesOf(model, key)[param] ?? {};
            const meta = schemaMeta(field);
            const path = `${key}.${param}`;
            const issues = () =>
              editor
                .issues()
                .filter((i) => i.path === path || i.path.startsWith(`${path}[`))
                .map((i) => i.message);
            const value = () => {
              const own = (editor.doc()?.[key] as Optional<JsonObject>)?.[param];
              return own === undefined ? (field.default ?? null) : own;
            };
            return (
              <div
                data-param={param}
                data-unevaluated={meta.evaluated === false ? "" : undefined}
                title={meta.evaluated === false ? (field.description as string) : undefined}
              >
                <PropertyRow label={param} translate="no">
                  <Field
                    path={param}
                    entities={new Map()}
                    editor={fieldEditor(field)}
                    value={value()}
                    commit={(v, gesture) => set(key, param, v, gesture)}
                  />
                </PropertyRow>
                <Show when={issues().length > 0}>
                  <p role="alert" translate="no">
                    {issues().join(" ")}
                  </p>
                </Show>
              </div>
            );
          }}
        </For>
      </fieldset>
    </Show>
  );

  return (
    <div
      class="icicle-material"
      data-material-editor
      ref={root}
      onFocusOut={(event) => {
        if (!root.contains(event.relatedTarget as Nullable<Node>)) commitNow();
      }}
    >
      <style>{css}</style>
      <Show when={editor.error()}>
        {(error) => (
          <Banner tone="error">
            <span translate="no">{error()}</span>
          </Banner>
        )}
      </Show>
      <Show when={editor.doc()}>
        {(doc) => (
          <>
            <div data-preview>
              <Show when={editor.preview()}>
                {(src) => <img src={src()} alt={m().assets.materialPreview({ name })} />}
              </Show>
            </div>
            <PropertyRow label={m().assets.shadingModel}>
              <Select
                label={m().assets.shadingModel}
                translate="no"
                value={doc().shadingModel as string}
                onChange={switchModel}
              >
                <For each={models()}>{(model) => <option>{model.id}</option>}</For>
              </Select>
            </PropertyRow>
            {/* Made afresh for another Shading Model, whose fields take other forms. */}
            <Show when={schema()} keyed>
              {(model) => (
                <>
                  {group(model, "params", m().assets.params)}
                  {group(model, "renderState", m().assets.renderState)}
                  {group(model, "switches", m().assets.switches)}
                </>
              )}
            </Show>
          </>
        )}
      </Show>
    </div>
  );
}
