import type { EntityRef, JsonObject, JsonValue } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import {
  createEffect,
  createMemo,
  createSignal,
  createUniqueId,
  For,
  Show,
  untrack,
} from "solid-js";
import type { Session } from "./app-sessions.ts";
import type { ComponentClipboard } from "./component-clipboard.ts";
import { entityName, entityRef } from "./entity-tree.ts";
import { fieldEditor, fieldPatch } from "./field-editor.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { m } from "./i18n/i18n.ts";
import { type CommandUi, ContextMenu, type MenuAction, type MenuAt } from "./menu.tsx";
import { Field, nameDrag, SCENE_IDS } from "./panels.tsx";
import type { PosePreview, PoseStatus } from "./pose-preview.ts";
import {
  Activity,
  Box,
  ChevronDown,
  ChevronRight,
  Ellipsis,
  SquareMousePointer,
  X,
} from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";
import { EmptyState } from "./ui/empty-state.tsx";
import { PropertyRow } from "./ui/property-row.tsx";
import { Select } from "./ui/select.tsx";
import "./inspector-panel.css";
import "./ui/range.css";

const meta = (schema: JsonObject) =>
  (schema["x-icicle"] ?? {}) as { derived?: boolean; object?: boolean };

/** The selected Entity's Components, each a section of its fields, then its Pose Preview. */
export function InspectorPanel(props: {
  session: Session;
  ui: CommandUi;
  clipboard: ComponentClipboard;
}): JSX.Element {
  const { undo, tree, inspect, schemas, preview, report } = props.session;
  const { clipboard } = props;
  const values = inspect.components;
  // The Pose Preview is the Active Entity's while it is selected alone.
  const instance = () =>
    inspect.selection().length === 1
      ? (values()["icicle.SceneInstance"] as { scene?: string | null } | undefined)
      : undefined;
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
    return selected && entityRef(selected);
  };
  return (
    <div class="icicle-inspector">
      <Show
        when={inspect.selected()}
        fallback={<EmptyState icon={<SquareMousePointer />} title={m().inspector.empty} />}
      >
        {(selected) => (
          <>
            <div class="icicle-inspector-header">
              <h2 data-selection translate="no" title={entityName(selected())}>
                {entityName(selected())}
              </h2>
              <Menu
                ui={props.ui}
                label={m().inspector.selectionMenu}
                actions={[
                  {
                    label: m().inspector.copyAllComponents,
                    run: () => clipboard.copy(props.session).catch(report),
                  },
                  {
                    label: m().inspector.pasteComponents,
                    run: () => clipboard.paste(props.session).catch(report),
                  },
                ]}
              />
            </div>
            <For each={Object.keys(values())}>
              {(name) => {
                const schema = schemas[name] ?? {};
                const fields = Object.entries(
                  (schema.properties ?? {}) as Record<string, JsonValue>,
                );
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
                  <Section
                    name={name}
                    data
                    attrs={{ "data-component": name }}
                    disabled={meta(schema).derived}
                    menu={
                      <Menu
                        ui={props.ui}
                        label={m().inspector.componentMenu({ component: name })}
                        actions={[
                          {
                            label: m().inspector.copyComponent({ component: name }),
                            run: () => clipboard.copy(props.session, [name]).catch(report),
                          },
                          {
                            label: m().inspector.pasteComponentValues({ component: name }),
                            enabled: clipboard.copied()?.includes(name) ?? false,
                            run: () => clipboard.paste(props.session, [name]).catch(report),
                          },
                          {
                            label: m().inspector.removeComponent({ component: name }),
                            run: () =>
                              undo
                                .apply([
                                  {
                                    op: "remove",
                                    entity: entity() as EntityRef,
                                    components: [name],
                                  },
                                ])
                                .catch(report),
                          },
                        ]}
                      />
                    }
                  >
                    {meta(schema).object ? (
                      <code translate="no">{JSON.stringify(value())}</code>
                    ) : (
                      fields.map(([field, s]) => {
                        const id = createUniqueId();
                        const editor = fieldEditor(s);
                        // Only what changed, so an edit not yet read back is not written over.
                        const commit = (v: JsonValue, gesture?: object) =>
                          mutate(field, fieldPatch(value()[field] ?? null, v), gesture);
                        return (
                          <PropertyRow
                            label={field}
                            for={editor.kind === "number" ? id : undefined}
                            translate="no"
                            drag={
                              meta(schema).derived
                                ? undefined
                                : nameDrag(editor, id, () => value()[field] ?? null, commit)
                            }
                          >
                            <Field
                              id={id}
                              path={field}
                              entities={tree.entities()}
                              editor={editor}
                              value={value()[field] ?? null}
                              commit={commit}
                            />
                          </PropertyRow>
                        );
                      })
                    )}
                  </Section>
                );
              }}
            </For>
            <Show when={preview && instance()}>
              <PosePreviewSection preview={preview as PosePreview} report={report} />
            </Show>
            <select
              class="icicle-select icicle-add-component"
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
    </div>
  );
}

/**
 * A section that folds away under its header, which names it; `data` where the name is Project
 * data. Its header stays usable when `disabled` turns off the fields under it.
 */
function Section(props: {
  name: string;
  data?: boolean;
  icon?: JSX.Element;
  attrs?: Record<string, string>;
  disabled?: boolean | undefined;
  /** What sits at the header's end: its menu or actions. */
  menu?: JSX.Element;
  children: JSX.Element;
}): JSX.Element {
  const [open, setOpen] = createSignal(true);
  const nameId = createUniqueId();
  return (
    <fieldset
      class="icicle-section"
      aria-labelledby={nameId}
      disabled={props.disabled}
      {...props.attrs}
    >
      {/* A fieldset's first legend is not disabled with it. */}
      <legend>
        <button
          type="button"
          class="icicle-section-toggle"
          aria-expanded={open() ? "true" : "false"}
          onClick={() => setOpen(!open())}
        >
          {open() ? <ChevronDown /> : <ChevronRight />}
          {props.icon ?? <Box />}
          <span id={nameId} translate={props.data ? "no" : undefined}>
            {props.name}
          </span>
        </button>
        {props.menu}
      </legend>
      <Show when={open()}>{props.children}</Show>
    </fieldset>
  );
}

/** An Ellipsis button whose menu of `actions` opens below it. */
function Menu(props: {
  ui: CommandUi;
  label: string;
  actions: readonly MenuAction[];
}): JSX.Element {
  const [at, setAt] = createSignal<MenuAt>();
  return (
    <>
      <button
        type="button"
        class="icicle-button"
        data-variant="ghost"
        data-icon
        aria-label={props.label}
        title={props.label}
        aria-haspopup="menu"
        aria-expanded={at() ? "true" : "false"}
        onClick={(event) => {
          const button = event.currentTarget;
          const box = button.getBoundingClientRect();
          setAt({ items: props.actions, x: box.left, y: box.bottom, back: button });
        }}
      >
        <Ellipsis />
      </button>
      <ContextMenu ui={props.ui} label={props.label} at={at()} onClose={() => setAt(undefined)} />
    </>
  );
}

/** The selected Scene Instance's Animation Clips and timeline in seconds. */
function PosePreviewSection(props: {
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
  let slider: HTMLInputElement | undefined;
  createEffect(() => [sliderTime(), duration()] as const, {
    effect: ([time]) => {
      // Keep the native input's precision when the App confirms the same f32 sample.
      if (slider && Math.fround(slider.valueAsNumber) !== Math.fround(time)) {
        slider.valueAsNumber = time;
      }
    },
    error: (e) => report(e as Error),
  });
  return (
    <Section
      name={m().inspector.posePreview}
      icon={<Activity />}
      attrs={{ "data-pose-preview": "" }}
      menu={
        <IconButton
          label={m().inspector.clearPosePreview}
          disabled={!preview.supported()}
          onClick={() => preview.clear().catch(report)}
        >
          <X />
        </IconButton>
      }
    >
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
          ref={(el) => {
            slider = el;
            el.valueAsNumber = untrack(sliderTime);
          }}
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
    </Section>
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
