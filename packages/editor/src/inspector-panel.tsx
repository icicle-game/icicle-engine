import type {
  EntityInfo,
  JsonObject,
  JsonValue,
  Optional,
  WorldOp,
} from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createMemo, createSignal, createUniqueId, For, onCleanup, Show } from "solid-js";
import { requiredBy } from "./add-component.ts";
import { AddComponent } from "./add-component-button.tsx";
import type { Session } from "./app-sessions.ts";
import { refPath } from "./asset-path.ts";
import type { ComponentClipboard } from "./component-clipboard.ts";
import { entityName, entityRef } from "./entity-tree.ts";
import { expressions } from "./expressions.ts";
import { ExpressionRows, ExpressionsPreviewBadge } from "./expressions-section.tsx";
import { fieldEditor, fieldPatch, mergeShown, type Shown, schemaMeta } from "./field-editor.ts";
import { m } from "./i18n/i18n.ts";
import { type CommandUi, ContextMenu, type MenuAction, type MenuAt } from "./menu.tsx";
import { Field, nameDrag, SCENE_IDS } from "./panels.tsx";
import {
  Box,
  ChevronDown,
  ChevronRight,
  Ellipsis,
  FaceSlightlySmiling,
  Sparkles,
  SquareMousePointer,
} from "./theme/icons.ts";
import { Button } from "./ui/button.tsx";
import { EmptyState } from "./ui/empty-state.tsx";
import { PropertyRow } from "./ui/property-row.tsx";
import "./inspector-panel.css";

const VRM_MODEL = "icicle.vrm.Model";
const PARTICLE_SYSTEM = "icicle.ParticleSystem";

/**
 * The Components every selected Entity has, each a section of its fields. A field the Entities
 * differ in shows as mixed; an edit writes what it sets to each of them, one Undo Group.
 */
export function InspectorPanel(props: {
  session: Session;
  ui: CommandUi;
  clipboard: ComponentClipboard;
  onOpenVfx?: Optional<(path: string, entity: number) => void>;
}): JSX.Element {
  const { undo, tree, inspect, schemas, report } = props.session;
  const { clipboard } = props;
  const values = inspect.components;
  const all = () => [...inspect.values().values()];
  // In the Active Entity's order; Object Components, shown as JSON, only for an Entity alone.
  const names = createMemo(() =>
    Object.keys(values()).filter((name) =>
      all().length > 1
        ? !schemaMeta(schemas[name] ?? {}).object && all().every((v) => name in v)
        : true,
    ),
  );
  /** One write to each selected Entity, as one Undo Group. */
  const each = (op: (entity: EntityInfo) => WorldOp, gesture?: object) =>
    undo.apply(inspect.selection().map(op), gesture).catch(report);
  return (
    <div class="icicle-inspector">
      <Show
        when={inspect.selected()}
        fallback={<EmptyState icon={<SquareMousePointer />} title={m().inspector.empty} />}
      >
        {(selected) => (
          <>
            <div class="icicle-inspector-header">
              <Show
                when={inspect.selection().length > 1}
                fallback={
                  <h2 data-selection translate="no" title={entityName(selected())}>
                    {entityName(selected())}
                  </h2>
                }
              >
                <h2>{m().inspector.selectionCount({ count: inspect.selection().length })}</h2>
              </Show>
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
            <Show when={inspect.selection().length > 1}>
              <p class="icicle-inspector-active" data-selection translate="no">
                {entityName(selected())}
              </p>
            </Show>
            <For each={names()}>
              {(name) => {
                const schema = schemas[name] ?? {};
                const fields = Object.entries(
                  (schema.properties ?? {}) as Record<string, JsonValue>,
                );
                const value = () => (values()[name] ?? {}) as JsonObject;
                // The engine would remove it; only the Editor keeps what another one requires.
                const by = () => [
                  ...new Set(all().flatMap((v) => requiredBy(schemas, Object.keys(v), name))),
                ];
                const mutate = (field: string, v: JsonValue, gesture?: object) =>
                  each(
                    (e) => ({
                      op: "mutate",
                      entity: entityRef(e),
                      components: { [name]: { [field]: v } },
                    }),
                    gesture,
                  );
                const section = (
                  <Section
                    name={name}
                    data
                    attrs={{ "data-component": name }}
                    disabled={schemaMeta(schema).derived}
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
                            label: by().length
                              ? m().inspector.removeComponentRequired({ component: name, by: by() })
                              : m().inspector.removeComponent({ component: name }),
                            enabled: by().length === 0,
                            run: () =>
                              each((e) => ({
                                op: "remove",
                                entity: entityRef(e),
                                components: [name],
                              })),
                          },
                        ]}
                      />
                    }
                  >
                    {schemaMeta(schema).object ? (
                      <code translate="no">{JSON.stringify(value())}</code>
                    ) : (
                      fields.map(([field, s]) => {
                        const id = createUniqueId();
                        const editor = fieldEditor(s);
                        const shown = createMemo<Shown>(() =>
                          mergeShown(
                            all().map((v) => ((v[name] ?? {}) as JsonObject)[field] ?? null),
                          ),
                        );
                        // Only what changed, so an edit not yet read back is not written over.
                        const commit = (v: Shown, gesture?: object) =>
                          mutate(field, fieldPatch(shown(), v), gesture);
                        return (
                          <PropertyRow
                            label={field}
                            for={editor.kind === "number" ? id : undefined}
                            translate="no"
                            drag={
                              schemaMeta(schema).derived
                                ? undefined
                                : nameDrag(editor, id, () => value()[field] ?? null, commit)
                            }
                          >
                            <Field
                              id={id}
                              path={field}
                              entities={tree.entities()}
                              editor={editor}
                              value={shown()}
                              active={value()[field] ?? null}
                              commit={commit}
                            />
                          </PropertyRow>
                        );
                      })
                    )}
                    <Show
                      when={
                        name === PARTICLE_SYSTEM &&
                        inspect.selection().length === 1 &&
                        props.onOpenVfx
                      }
                    >
                      {(openVfx) => {
                        const effectPath = () => {
                          const raw = value().effect;
                          return typeof raw === "string" && raw.startsWith("icicle.vfx:")
                            ? refPath(raw)
                            : undefined;
                        };
                        return (
                          <Button
                            disabled={effectPath() === undefined}
                            onClick={() => {
                              const path = effectPath();
                              if (path !== undefined) openVfx()(path, selected().entity);
                            }}
                          >
                            <Sparkles />
                            {m().inspector.openVfxGraph}
                          </Button>
                        );
                      }}
                    </Show>
                  </Section>
                );
                return (
                  <>
                    {section}
                    {/* Made afresh for each root; Entity 0 is a root too. */}
                    <For
                      each={
                        name === VRM_MODEL && inspect.selection().length === 1
                          ? [selected().entity]
                          : []
                      }
                    >
                      {(root) => (
                        <ExpressionsSection session={props.session} entity={root} ui={props.ui} />
                      )}
                    </For>
                  </>
                );
              }}
            </For>
            <AddComponent
              schemas={schemas}
              targets={all().map((v) => Object.keys(v))}
              onAdd={(name) =>
                // Only to those that lack it; omitted fields take their schema default.
                undo
                  .apply(
                    inspect
                      .selection()
                      .filter((e) => !(name in (inspect.values().get(e.entity) ?? {})))
                      .map((e) => ({
                        op: "insert",
                        entity: entityRef(e),
                        components: { [name]: {} },
                      })),
                  )
                  .catch(report)
              }
            />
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
 * The Expressions of the VRM root `entity`, selected alone: in Edit Mode, the pose preview's, and
 * in Play Mode, `icicle.vrm.Expressions`. Not there while they cannot be read.
 */
function ExpressionsSection(props: {
  session: Session;
  entity: number;
  ui: CommandUi;
}): JSX.Element {
  const { session } = props;
  // Only the Edit App's Session has a timeline.
  const play = session.timeline === undefined;
  const e = expressions(session, props.entity, { play });
  onCleanup(() => e.dispose());
  const looking = () =>
    ((session.inspect.components()["icicle.vrm.LookAt"] as Optional<{ mode?: string }>)?.mode ??
      "off") !== "off";
  return (
    <Show when={e.state()}>
      {(state) => (
        <Section
          name={m().inspector.expressions}
          icon={<FaceSlightlySmiling />}
          menu={
            <>
              <Show when={!play}>
                <ExpressionsPreviewBadge />
              </Show>
              <Menu
                ui={props.ui}
                label={m().inspector.expressionsMenu}
                actions={[
                  {
                    label: m().inspector.zeroExpressions,
                    run: () => e.zero().catch(session.report),
                  },
                ]}
              />
            </>
          }
        >
          <ExpressionRows
            expressions={e}
            state={state()}
            lookAtDriven={play && looking() && e.lookAtType() === "expression"}
            report={session.report}
          />
        </Section>
      )}
    </Show>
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
  disabled?: Optional<boolean>;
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
