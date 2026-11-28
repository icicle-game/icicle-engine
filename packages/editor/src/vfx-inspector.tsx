import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { For, Show } from "solid-js";
import { type ColorStorage, formatHex, shownColor } from "./color.ts";
import { m } from "./i18n/i18n.ts";
import { Plus, Trash2, Unlink } from "./theme/icons.ts";
import { Button, IconButton } from "./ui/button.tsx";
import { Checkbox } from "./ui/checkbox.tsx";
import { ColorField } from "./ui/color-field.tsx";
import { NumberField } from "./ui/number-field.tsx";
import { PropertyRow } from "./ui/property-row.tsx";
import { Select } from "./ui/select.tsx";
import { SliderField } from "./ui/slider-field.tsx";
import { VectorField } from "./ui/vector-field.tsx";
import {
  addColorStop,
  addSizeStop,
  canConnectSubEmitter,
  defaultRibbonDoc,
  MAX_VFX_CAPACITY,
  MAX_VFX_CURVE_STOPS,
  removeColorStop,
  removeSizeStop,
  updateColorStop,
  updateSizeStop,
  type Vec2,
  type Vec3,
  type Vec4,
  VFX_BLEND_MODES,
  VFX_COLLISION_MODES,
  VFX_LOCAL_FORCE_KINDS,
  VFX_RENDER_MODES,
  VFX_RIBBON_UV_MODES,
  VFX_SHAPE_KINDS,
  VFX_SIMULATION_SPACES,
  VFX_SORT_MODES,
  VFX_SUB_TRIGGERS,
  type VfxBlendMode,
  type VfxCollisionMode,
  type VfxColorKey,
  type VfxDoc,
  type VfxEmitterDoc,
  type VfxLocalForceKind,
  type VfxRenderMode,
  type VfxRibbonUvMode,
  type VfxShapeKind,
  type VfxSimulationSpace,
  type VfxSizeKey,
  type VfxSortMode,
  type VfxStageKind,
  type VfxSubEmitterTrigger,
} from "./vfx-graph.ts";

const LINEAR_RGBA: ColorStorage = { space: "linear", alpha: true, premultiplied: false };

const withVec3 = (vec: Vec3, i: number, value: number): Vec3 => {
  const next: [number, number, number] = [...vec];
  next[i] = value;
  return next;
};

const toVec4 = (c: readonly number[]): Vec4 => [c[0] ?? 1, c[1] ?? 1, c[2] ?? 1, c[3] ?? 1];

const stopColorCss = (rgba: Vec4): string => formatHex(shownColor(rgba, LINEAR_RGBA), true);

function gradientCss(stops: readonly VfxColorKey[]): string {
  const first = stops[0];
  if (!first) return "var(--text-primary)";
  if (stops.length === 1) {
    const c = stopColorCss([first[1], first[2], first[3], first[4]]);
    return `linear-gradient(90deg, ${c}, ${c})`;
  }
  const parts = stops.map(
    ([t, r, g, b, a]) => `${stopColorCss([r, g, b, a])} ${Math.round(t * 100)}%`,
  );
  return `linear-gradient(90deg, ${parts.join(", ")})`;
}

function sizePolylinePoints(stops: readonly VfxSizeKey[]): string {
  const list: readonly VfxSizeKey[] =
    stops.length > 0
      ? stops
      : [
          [0, 1],
          [1, 1],
        ];
  const maxVal = Math.max(1, ...list.map(([, v]) => v));
  return list
    .map(([t, v]) => `${(t * 100).toFixed(1)},${(58 - (v / maxVal) * 52).toFixed(1)}`)
    .join(" ");
}

/** Right-hand parameter drawer for the selected Emitter and pipeline Stage. */
export function VfxStageInspector(props: {
  doc: VfxDoc;
  emitterIndex: number;
  emitter: VfxEmitterDoc;
  stage: VfxStageKind;
  stageLabel: string;
  onEditDoc: (next: VfxDoc) => void;
  onUpdateEmitter: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
  onReplaceLink: (
    prevChild: Optional<number>,
    nextTarget: Optional<number>,
    trigger: VfxSubEmitterTrigger,
  ) => void;
  onDisconnectSelf: () => void;
}): JSX.Element {
  return (
    <>
      <section class="icicle-vfx-section">
        <div class="icicle-vfx-section-header">
          <span>{m().vfx.emitterGeneral}</span>
          <span translate="no">{props.emitter.name}</span>
        </div>
        <PropertyRow label={m().vfx.emitterName}>
          <input
            class="icicle-input"
            type="text"
            translate="no"
            aria-label={m().vfx.emitterName}
            value={props.emitter.name}
            onChange={(e) => {
              const name = e.currentTarget.value.trim();
              if (name.length > 0) props.onUpdateEmitter((cur) => ({ ...cur, name }));
            }}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.capacity}>
          <NumberField
            label={m().vfx.capacity}
            integer
            min={1}
            max={MAX_VFX_CAPACITY}
            value={props.emitter.capacity}
            commit={(capacity) => props.onUpdateEmitter((cur) => ({ ...cur, capacity }))}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.duration}>
          <NumberField
            label={m().vfx.duration}
            min={0.01}
            value={props.emitter.duration}
            commit={(duration) => props.onUpdateEmitter((cur) => ({ ...cur, duration }))}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.looping}>
          <Checkbox
            label={m().vfx.looping}
            checked={props.emitter.looping}
            onChange={(looping) => props.onUpdateEmitter((cur) => ({ ...cur, looping }))}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.startDelay}>
          <NumberField
            label={m().vfx.startDelay}
            min={0}
            value={props.emitter.startDelay}
            commit={(startDelay) => props.onUpdateEmitter((cur) => ({ ...cur, startDelay }))}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.prewarm}>
          <Checkbox
            label={m().vfx.prewarm}
            checked={props.emitter.prewarm}
            onChange={(prewarm) => props.onUpdateEmitter((cur) => ({ ...cur, prewarm }))}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.simulationSpace}>
          <Select
            label={m().vfx.simulationSpace}
            translate="no"
            value={props.emitter.simulationSpace}
            onChange={(v) =>
              props.onUpdateEmitter((cur) => ({
                ...cur,
                simulationSpace: v as VfxSimulationSpace,
              }))
            }
          >
            <For each={VFX_SIMULATION_SPACES}>
              {(space) => <option value={space}>{space}</option>}
            </For>
          </Select>
        </PropertyRow>
        <PropertyRow label={m().vfx.effectBounds}>
          <VectorField
            label={m().vfx.effectBounds}
            value={props.doc.boundsHalfExtent}
            min={0}
            commit={(i, v) =>
              props.onEditDoc({
                ...props.doc,
                boundsHalfExtent: withVec3(props.doc.boundsHalfExtent, i, v),
              })
            }
          />
        </PropertyRow>
      </section>

      <section class="icicle-vfx-section" data-inspector-stage={props.stage}>
        <div class="icicle-vfx-section-header">
          <span>{props.stageLabel}</span>
        </div>

        <Show when={props.stage === "spawn"}>
          <SpawnStageInspector
            doc={props.doc}
            emitter={props.emitter}
            onUpdate={props.onUpdateEmitter}
            onDisconnect={props.onDisconnectSelf}
          />
        </Show>

        <Show when={props.stage === "shape"}>
          <ShapeStageInspector emitter={props.emitter} onUpdate={props.onUpdateEmitter} />
        </Show>

        <Show when={props.stage === "init"}>
          <InitStageInspector emitter={props.emitter} onUpdate={props.onUpdateEmitter} />
        </Show>

        <Show when={props.stage === "update"}>
          <UpdateStageInspector
            doc={props.doc}
            emitterIndex={props.emitterIndex}
            emitter={props.emitter}
            onUpdate={props.onUpdateEmitter}
            onReplaceLink={(prev, next) => props.onReplaceLink(prev, next, "onDeath")}
          />
        </Show>

        <Show when={props.stage === "collision"}>
          <CollisionStageInspector
            doc={props.doc}
            emitterIndex={props.emitterIndex}
            emitter={props.emitter}
            onUpdate={props.onUpdateEmitter}
            onReplaceLink={(prev, next) => props.onReplaceLink(prev, next, "onCollision")}
          />
        </Show>

        <Show when={props.stage === "render"}>
          <RenderStageInspector emitter={props.emitter} onUpdate={props.onUpdateEmitter} />
        </Show>
      </section>
    </>
  );
}

function RangePair(props: {
  label: string;
  value: Vec2;
  min?: Optional<number>;
  integer?: Optional<boolean>;
  commit: (next: Vec2) => void;
}): JSX.Element {
  return (
    <PropertyRow label={props.label}>
      <div class="icicle-vfx-pair">
        <NumberField
          label={m().vfx.minValue}
          value={props.value[0]}
          min={props.min}
          integer={props.integer}
          commit={(a) => props.commit([a, Math.max(a, props.value[1])])}
        />
        <NumberField
          label={m().vfx.maxValue}
          value={props.value[1]}
          min={props.min}
          integer={props.integer}
          commit={(b) => props.commit([Math.min(props.value[0], b), b])}
        />
      </div>
    </PropertyRow>
  );
}

function SpawnStageInspector(props: {
  doc: VfxDoc;
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
  onDisconnect: () => void;
}): JSX.Element {
  const sub = () => props.emitter.spawn.subEmitter;
  const sourceName = () => {
    const s = sub();
    return s !== undefined ? (props.doc.emitters[s.source]?.name ?? `#${s.source}`) : "";
  };
  return (
    <>
      <PropertyRow label={m().vfx.spawnRate}>
        <NumberField
          label={m().vfx.spawnRate}
          min={0}
          value={props.emitter.spawn.rate}
          commit={(rate) => props.onUpdate((e) => ({ ...e, spawn: { ...e.spawn, rate } }))}
        />
      </PropertyRow>

      <Show when={sub()}>
        {(s) => (
          <div class="icicle-vfx-burst-card">
            <div class="icicle-vfx-section-header">
              <span>{m().vfx.subEmitterFrom({ name: sourceName(), trigger: s().trigger })}</span>
              <IconButton label={m().vfx.subEmitterUnlink} onClick={props.onDisconnect}>
                <Unlink />
              </IconButton>
            </div>
            <PropertyRow label={m().vfx.subEmitterTrigger}>
              <Select
                label={m().vfx.subEmitterTrigger}
                translate="no"
                value={s().trigger}
                onChange={(trigger) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: {
                      ...e.spawn,
                      subEmitter: { ...s(), trigger: trigger as VfxSubEmitterTrigger },
                    },
                  }))
                }
              >
                <For each={VFX_SUB_TRIGGERS}>{(t) => <option value={t}>{t}</option>}</For>
              </Select>
            </PropertyRow>
            <PropertyRow label={m().vfx.subEmitterCount}>
              <NumberField
                label={m().vfx.subEmitterCount}
                integer
                min={1}
                max={1024}
                value={s().count}
                commit={(count) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: { ...e.spawn, subEmitter: { ...s(), count } },
                  }))
                }
              />
            </PropertyRow>
            <PropertyRow label={m().vfx.subEmitterInheritVelocity}>
              <NumberField
                label={m().vfx.subEmitterInheritVelocity}
                min={0}
                max={10}
                value={s().inheritVelocity}
                commit={(inheritVelocity) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: { ...e.spawn, subEmitter: { ...s(), inheritVelocity } },
                  }))
                }
              />
            </PropertyRow>
            <PropertyRow label={m().vfx.subEmitterInheritColor}>
              <Checkbox
                label={m().vfx.subEmitterInheritColor}
                checked={s().inheritColor}
                onChange={(inheritColor) =>
                  props.onUpdate((e) => ({
                    ...e,
                    spawn: { ...e.spawn, subEmitter: { ...s(), inheritColor } },
                  }))
                }
              />
            </PropertyRow>
          </div>
        )}
      </Show>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.bursts}</span>
        <Button
          onClick={() =>
            props.onUpdate((e) => ({
              ...e,
              spawn: {
                ...e.spawn,
                bursts: [...e.spawn.bursts, { time: 0, count: 10, cycles: 1, interval: 0 }],
              },
            }))
          }
        >
          <Plus />
          {m().vfx.addBurst}
        </Button>
      </div>
      <For each={props.emitter.spawn.bursts}>
        {(burst, idx) => {
          const setBurst = (patch: Partial<typeof burst>) =>
            props.onUpdate((e) => ({
              ...e,
              spawn: {
                ...e.spawn,
                bursts: e.spawn.bursts.map((b, i) => (i === idx() ? { ...b, ...patch } : b)),
              },
            }));
          return (
            <div class="icicle-vfx-burst-card">
              <div class="icicle-vfx-section-header">
                <span translate="no">{`#${idx() + 1}`}</span>
                <IconButton
                  label={m().vfx.removeBurst}
                  onClick={() =>
                    props.onUpdate((e) => ({
                      ...e,
                      spawn: { ...e.spawn, bursts: e.spawn.bursts.filter((_, i) => i !== idx()) },
                    }))
                  }
                >
                  <Trash2 />
                </IconButton>
              </div>
              <PropertyRow label={m().vfx.burstTime}>
                <NumberField
                  label={m().vfx.burstTime}
                  min={0}
                  value={burst.time}
                  commit={(time) => setBurst({ time })}
                />
              </PropertyRow>
              <PropertyRow label={m().vfx.burstCount}>
                <NumberField
                  label={m().vfx.burstCount}
                  integer
                  min={0}
                  max={MAX_VFX_CAPACITY}
                  value={burst.count}
                  commit={(count) => setBurst({ count })}
                />
              </PropertyRow>
              <PropertyRow label={m().vfx.burstCycles}>
                <NumberField
                  label={m().vfx.burstCycles}
                  integer
                  min={0}
                  value={burst.cycles}
                  commit={(cycles) => setBurst({ cycles })}
                />
              </PropertyRow>
              <PropertyRow label={m().vfx.burstInterval}>
                <NumberField
                  label={m().vfx.burstInterval}
                  min={0}
                  value={burst.interval}
                  commit={(interval) => setBurst({ interval })}
                />
              </PropertyRow>
            </div>
          );
        }}
      </For>
    </>
  );
}

function ShapeStageInspector(props: {
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
}): JSX.Element {
  const sh = () => props.emitter.shape;
  return (
    <>
      <PropertyRow label={m().vfx.shapeKind}>
        <Select
          label={m().vfx.shapeKind}
          translate="no"
          value={sh().kind}
          onChange={(v) =>
            props.onUpdate((e) => ({ ...e, shape: { ...e.shape, kind: v as VfxShapeKind } }))
          }
        >
          <For each={VFX_SHAPE_KINDS}>{(k) => <option value={k}>{k}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.radius}>
        <NumberField
          label={m().vfx.radius}
          min={0}
          value={sh().radius}
          commit={(radius) => props.onUpdate((e) => ({ ...e, shape: { ...e.shape, radius } }))}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.angle}>
        <SliderField
          label={m().vfx.angle}
          sliderLabel={m().vfx.angle}
          value={sh().angle}
          min={0}
          max={Math.PI}
          slider={{ min: 0, max: Math.PI, step: 0.01 }}
          commit={(angle) => props.onUpdate((e) => ({ ...e, shape: { ...e.shape, angle } }))}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.thickness}>
        <SliderField
          label={m().vfx.thickness}
          sliderLabel={m().vfx.thickness}
          value={sh().thickness}
          min={0}
          max={1}
          slider={{ min: 0, max: 1, step: 0.01 }}
          commit={(thickness) =>
            props.onUpdate((e) => ({ ...e, shape: { ...e.shape, thickness } }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.halfExtents}>
        <VectorField
          label={m().vfx.halfExtents}
          value={sh().halfExtents}
          min={0}
          commit={(i, v) =>
            props.onUpdate((e) => ({
              ...e,
              shape: { ...e.shape, halfExtents: withVec3(e.shape.halfExtents, i, v) },
            }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.offset}>
        <VectorField
          label={m().vfx.offset}
          value={sh().offset}
          commit={(i, v) =>
            props.onUpdate((e) => ({
              ...e,
              shape: { ...e.shape, offset: withVec3(e.shape.offset, i, v) },
            }))
          }
        />
      </PropertyRow>
    </>
  );
}

function InitStageInspector(props: {
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
}): JSX.Element {
  const ini = () => props.emitter.init;
  return (
    <>
      <RangePair
        label={m().vfx.lifetime}
        value={ini().lifetime}
        min={0.01}
        commit={(lifetime) => props.onUpdate((e) => ({ ...e, init: { ...e.init, lifetime } }))}
      />
      <RangePair
        label={m().vfx.speed}
        value={ini().speed}
        commit={(speed) => props.onUpdate((e) => ({ ...e, init: { ...e.init, speed } }))}
      />
      <PropertyRow label={m().vfx.velocityBias}>
        <VectorField
          label={m().vfx.velocityBias}
          value={ini().velocityBias}
          commit={(i, v) =>
            props.onUpdate((e) => ({
              ...e,
              init: { ...e.init, velocityBias: withVec3(e.init.velocityBias, i, v) },
            }))
          }
        />
      </PropertyRow>
      <RangePair
        label={m().vfx.size}
        value={ini().size}
        min={0}
        commit={(size) => props.onUpdate((e) => ({ ...e, init: { ...e.init, size } }))}
      />
      <RangePair
        label={m().vfx.rotation}
        value={ini().rotation}
        commit={(rotation) => props.onUpdate((e) => ({ ...e, init: { ...e.init, rotation } }))}
      />
      <RangePair
        label={m().vfx.angularVelocity}
        value={ini().angularVelocity}
        commit={(angularVelocity) =>
          props.onUpdate((e) => ({ ...e, init: { ...e.init, angularVelocity } }))
        }
      />
      <PropertyRow label={m().vfx.color}>
        <ColorField
          label={m().vfx.color}
          value={ini().color}
          storage={LINEAR_RGBA}
          commit={(c) => props.onUpdate((e) => ({ ...e, init: { ...e.init, color: toVec4(c) } }))}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.useColorB}>
        <Checkbox
          label={m().vfx.useColorB}
          checked={ini().colorB !== undefined}
          onChange={(enabled) =>
            props.onUpdate((e) => {
              if (enabled) return { ...e, init: { ...e.init, colorB: [...e.init.color] } };
              const { colorB: _removed, ...rest } = e.init;
              return { ...e, init: rest };
            })
          }
        />
      </PropertyRow>
      <Show when={ini().colorB}>
        {(cb) => (
          <PropertyRow label={m().vfx.colorB}>
            <ColorField
              label={m().vfx.colorB}
              value={cb()}
              storage={LINEAR_RGBA}
              commit={(c) =>
                props.onUpdate((e) => ({ ...e, init: { ...e.init, colorB: toVec4(c) } }))
              }
            />
          </PropertyRow>
        )}
      </Show>
      <RangePair
        label={m().vfx.flipbookFrame}
        value={ini().flipbookFrame}
        min={0}
        integer
        commit={(flipbookFrame) =>
          props.onUpdate((e) => ({ ...e, init: { ...e.init, flipbookFrame } }))
        }
      />
    </>
  );
}

function OutgoingSubEmitterRow(props: {
  doc: VfxDoc;
  emitterIndex: number;
  trigger: VfxSubEmitterTrigger;
  onReplaceLink: (prevChild: Optional<number>, nextTarget: Optional<number>) => void;
}): JSX.Element {
  const linkedIndex = () => {
    const idx = props.doc.emitters.findIndex(
      (em) =>
        em.spawn.subEmitter?.source === props.emitterIndex &&
        em.spawn.subEmitter.trigger === props.trigger,
    );
    return idx >= 0 ? idx : undefined;
  };
  return (
    <PropertyRow label={m().vfx.subEmitterTarget}>
      <Select
        label={m().vfx.subEmitterTarget}
        value={linkedIndex() !== undefined ? String(linkedIndex()) : ""}
        onChange={(raw) => {
          const prev = linkedIndex();
          if (raw === "") {
            props.onReplaceLink(prev, undefined);
            return;
          }
          const target = Number(raw);
          if (Number.isInteger(target)) props.onReplaceLink(prev, target);
        }}
      >
        <option value="">{m().vfx.subEmitterNone}</option>
        <For each={props.doc.emitters} keyed={false}>
          {(candidate, i) => (
            <Show when={i !== props.emitterIndex}>
              <option
                value={String(i)}
                translate="no"
                disabled={!canConnectSubEmitter(props.doc, props.emitterIndex, i)}
              >
                {candidate().name}
              </option>
            </Show>
          )}
        </For>
      </Select>
    </PropertyRow>
  );
}

function UpdateStageInspector(props: {
  doc: VfxDoc;
  emitterIndex: number;
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
  onReplaceLink: (prevChild: Optional<number>, nextTarget: Optional<number>) => void;
}): JSX.Element {
  const up = () => props.emitter.update;
  return (
    <>
      <PropertyRow label={m().vfx.gravity}>
        <VectorField
          label={m().vfx.gravity}
          value={up().gravity}
          commit={(i, v) =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, gravity: withVec3(e.update.gravity, i, v) },
            }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.drag}>
        <NumberField
          label={m().vfx.drag}
          min={0}
          value={up().drag}
          commit={(drag) => props.onUpdate((e) => ({ ...e, update: { ...e.update, drag } }))}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.alignToVelocity}>
        <Checkbox
          label={m().vfx.alignToVelocity}
          checked={up().alignToVelocity}
          onChange={(alignToVelocity) =>
            props.onUpdate((e) => ({ ...e, update: { ...e.update, alignToVelocity } }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.flipbookFps}>
        <NumberField
          label={m().vfx.flipbookFps}
          min={0}
          value={up().flipbookFps}
          commit={(flipbookFps) =>
            props.onUpdate((e) => ({ ...e, update: { ...e.update, flipbookFps } }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.flipbookCycles}>
        <NumberField
          label={m().vfx.flipbookCycles}
          min={0}
          value={up().flipbookCycles}
          commit={(flipbookCycles) =>
            props.onUpdate((e) => ({ ...e, update: { ...e.update, flipbookCycles } }))
          }
        />
      </PropertyRow>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.turbulence}</span>
      </div>
      <PropertyRow label={m().vfx.turbulenceStrength}>
        <NumberField
          label={m().vfx.turbulenceStrength}
          min={0}
          value={up().turbulence.strength}
          commit={(strength) =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, turbulence: { ...e.update.turbulence, strength } },
            }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.turbulenceFrequency}>
        <NumberField
          label={m().vfx.turbulenceFrequency}
          min={0.01}
          value={up().turbulence.frequency}
          commit={(frequency) =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, turbulence: { ...e.update.turbulence, frequency } },
            }))
          }
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.turbulenceScrollSpeed}>
        <NumberField
          label={m().vfx.turbulenceScrollSpeed}
          value={up().turbulence.scrollSpeed}
          commit={(scrollSpeed) =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, turbulence: { ...e.update.turbulence, scrollSpeed } },
            }))
          }
        />
      </PropertyRow>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.localForce}</span>
      </div>
      <PropertyRow label={m().vfx.localForceKind}>
        <Select
          label={m().vfx.localForceKind}
          translate="no"
          value={up().localForce.kind}
          onChange={(v) =>
            props.onUpdate((e) => ({
              ...e,
              update: {
                ...e.update,
                localForce: { ...e.update.localForce, kind: v as VfxLocalForceKind },
              },
            }))
          }
        >
          <For each={VFX_LOCAL_FORCE_KINDS}>{(k) => <option value={k}>{k}</option>}</For>
        </Select>
      </PropertyRow>
      <Show when={up().localForce.kind !== "none"}>
        <PropertyRow label={m().vfx.localForceCenter}>
          <VectorField
            label={m().vfx.localForceCenter}
            value={up().localForce.center}
            commit={(i, v) =>
              props.onUpdate((e) => ({
                ...e,
                update: {
                  ...e.update,
                  localForce: {
                    ...e.update.localForce,
                    center: withVec3(e.update.localForce.center, i, v),
                  },
                },
              }))
            }
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.localForceAxis}>
          <VectorField
            label={m().vfx.localForceAxis}
            value={up().localForce.axis}
            commit={(i, v) =>
              props.onUpdate((e) => ({
                ...e,
                update: {
                  ...e.update,
                  localForce: {
                    ...e.update.localForce,
                    axis: withVec3(e.update.localForce.axis, i, v),
                  },
                },
              }))
            }
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.localForceStrength}>
          <NumberField
            label={m().vfx.localForceStrength}
            value={up().localForce.strength}
            commit={(strength) =>
              props.onUpdate((e) => ({
                ...e,
                update: { ...e.update, localForce: { ...e.update.localForce, strength } },
              }))
            }
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.localForceFalloff}>
          <NumberField
            label={m().vfx.localForceFalloff}
            min={0}
            max={4}
            value={up().localForce.falloff}
            commit={(falloff) =>
              props.onUpdate((e) => ({
                ...e,
                update: { ...e.update, localForce: { ...e.update.localForce, falloff } },
              }))
            }
          />
        </PropertyRow>
      </Show>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.sizeOverLife}</span>
        <Button
          disabled={up().sizeOverLife.length >= MAX_VFX_CURVE_STOPS}
          onClick={() =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, sizeOverLife: addSizeStop(e.update.sizeOverLife) },
            }))
          }
        >
          <Plus />
          {m().vfx.addStop}
        </Button>
      </div>
      <svg
        class="icicle-vfx-curve-svg"
        viewBox="0 0 100 64"
        preserveAspectRatio="none"
        aria-hidden="true"
      >
        <polyline
          fill="none"
          stroke="var(--accent-fg)"
          stroke-width="2"
          points={sizePolylinePoints(up().sizeOverLife)}
        />
      </svg>
      <For each={up().sizeOverLife}>
        {(stop, idx) => (
          <div class="icicle-vfx-stop-row">
            <NumberField
              label={m().vfx.stopTime}
              min={0}
              max={1}
              step={0.05}
              value={stop[0]}
              commit={(t) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    sizeOverLife: updateSizeStop(e.update.sizeOverLife, idx(), t, stop[1]),
                  },
                }))
              }
            />
            <NumberField
              label={m().vfx.stopValue}
              min={0}
              step={0.05}
              value={stop[1]}
              commit={(val) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    sizeOverLife: updateSizeStop(e.update.sizeOverLife, idx(), stop[0], val),
                  },
                }))
              }
            />
            <IconButton
              label={m().vfx.removeStop}
              onClick={() =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    sizeOverLife: removeSizeStop(e.update.sizeOverLife, idx()),
                  },
                }))
              }
            >
              <Trash2 />
            </IconButton>
          </div>
        )}
      </For>

      <div class="icicle-vfx-section-header">
        <span>{m().vfx.colorOverLife}</span>
        <Button
          disabled={up().colorOverLife.length >= MAX_VFX_CURVE_STOPS}
          onClick={() =>
            props.onUpdate((e) => ({
              ...e,
              update: { ...e.update, colorOverLife: addColorStop(e.update.colorOverLife) },
            }))
          }
        >
          <Plus />
          {m().vfx.addStop}
        </Button>
      </div>
      <div
        class="icicle-vfx-gradient-bar"
        style={{ background: gradientCss(up().colorOverLife) }}
      />
      <For each={up().colorOverLife}>
        {(stop, idx) => (
          <div class="icicle-vfx-stop-row">
            <NumberField
              label={m().vfx.stopTime}
              min={0}
              max={1}
              step={0.05}
              value={stop[0]}
              commit={(t) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    colorOverLife: updateColorStop(e.update.colorOverLife, idx(), t, [
                      stop[1],
                      stop[2],
                      stop[3],
                      stop[4],
                    ]),
                  },
                }))
              }
            />
            <ColorField
              label={m().vfx.color}
              value={[stop[1], stop[2], stop[3], stop[4]]}
              storage={LINEAR_RGBA}
              commit={(c) =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    colorOverLife: updateColorStop(
                      e.update.colorOverLife,
                      idx(),
                      stop[0],
                      toVec4(c),
                    ),
                  },
                }))
              }
            />
            <IconButton
              label={m().vfx.removeStop}
              onClick={() =>
                props.onUpdate((e) => ({
                  ...e,
                  update: {
                    ...e.update,
                    colorOverLife: removeColorStop(e.update.colorOverLife, idx()),
                  },
                }))
              }
            >
              <Trash2 />
            </IconButton>
          </div>
        )}
      </For>

      <OutgoingSubEmitterRow
        doc={props.doc}
        emitterIndex={props.emitterIndex}
        trigger="onDeath"
        onReplaceLink={props.onReplaceLink}
      />
    </>
  );
}

function CollisionStageInspector(props: {
  doc: VfxDoc;
  emitterIndex: number;
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
  onReplaceLink: (prevChild: Optional<number>, nextTarget: Optional<number>) => void;
}): JSX.Element {
  const col = () => props.emitter.update.collision;
  const setCol = (patch: Partial<VfxEmitterDoc["update"]["collision"]>) =>
    props.onUpdate((e) => ({
      ...e,
      update: { ...e.update, collision: { ...e.update.collision, ...patch } },
    }));

  return (
    <>
      <PropertyRow label={m().vfx.collisionMode}>
        <Select
          label={m().vfx.collisionMode}
          translate="no"
          value={col().mode}
          onChange={(v) => setCol({ mode: v as VfxCollisionMode })}
        >
          <For each={VFX_COLLISION_MODES}>{(mode) => <option value={mode}>{mode}</option>}</For>
        </Select>
      </PropertyRow>
      <Show when={col().mode === "plane"}>
        <PropertyRow label={m().vfx.planeNormal}>
          <VectorField
            label={m().vfx.planeNormal}
            value={col().planeNormal}
            commit={(i, v) => setCol({ planeNormal: withVec3(col().planeNormal, i, v) })}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.planeDistance}>
          <NumberField
            label={m().vfx.planeDistance}
            value={col().planeDistance}
            commit={(planeDistance) => setCol({ planeDistance })}
          />
        </PropertyRow>
      </Show>
      <PropertyRow label={m().vfx.bounce}>
        <SliderField
          label={m().vfx.bounce}
          sliderLabel={m().vfx.bounce}
          value={col().bounce}
          min={0}
          max={1}
          slider={{ min: 0, max: 1, step: 0.01 }}
          commit={(bounce) => setCol({ bounce })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.friction}>
        <SliderField
          label={m().vfx.friction}
          sliderLabel={m().vfx.friction}
          value={col().friction}
          min={0}
          max={1}
          slider={{ min: 0, max: 1, step: 0.01 }}
          commit={(friction) => setCol({ friction })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.killOnHit}>
        <Checkbox
          label={m().vfx.killOnHit}
          checked={col().killOnHit}
          onChange={(killOnHit) => setCol({ killOnHit })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.collisionThickness}>
        <NumberField
          label={m().vfx.collisionThickness}
          min={0}
          value={col().thickness}
          commit={(thickness) => setCol({ thickness })}
        />
      </PropertyRow>
      <OutgoingSubEmitterRow
        doc={props.doc}
        emitterIndex={props.emitterIndex}
        trigger="onCollision"
        onReplaceLink={props.onReplaceLink}
      />
    </>
  );
}

function RenderStageInspector(props: {
  emitter: VfxEmitterDoc;
  onUpdate: (fn: (em: VfxEmitterDoc) => VfxEmitterDoc) => void;
}): JSX.Element {
  const rn = () => props.emitter.render;
  const setRn = (patch: Partial<VfxEmitterDoc["render"]>) =>
    props.onUpdate((e) => ({ ...e, render: { ...e.render, ...patch } }));
  const ribbon = () => rn().ribbon ?? defaultRibbonDoc();

  return (
    <>
      <PropertyRow label={m().vfx.renderMode}>
        <Select
          label={m().vfx.renderMode}
          translate="no"
          value={rn().mode}
          onChange={(v) => {
            const mode = v as VfxRenderMode;
            setRn({
              mode,
              ...(mode === "ribbon" && !rn().ribbon ? { ribbon: defaultRibbonDoc() } : {}),
            });
          }}
        >
          <For each={VFX_RENDER_MODES}>{(mode) => <option value={mode}>{mode}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.blendMode}>
        <Select
          label={m().vfx.blendMode}
          translate="no"
          value={rn().blend}
          onChange={(v) => setRn({ blend: v as VfxBlendMode })}
        >
          <For each={VFX_BLEND_MODES}>{(b) => <option value={b}>{b}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.sortMode}>
        <Select
          label={m().vfx.sortMode}
          translate="no"
          value={rn().sortMode}
          onChange={(v) => setRn({ sortMode: v as VfxSortMode })}
        >
          <For each={VFX_SORT_MODES}>{(s) => <option value={s}>{s}</option>}</For>
        </Select>
      </PropertyRow>
      <PropertyRow label={m().vfx.softParticleFade}>
        <NumberField
          label={m().vfx.softParticleFade}
          min={0}
          value={rn().softParticleFade}
          commit={(softParticleFade) => setRn({ softParticleFade })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.lit}>
        <Checkbox label={m().vfx.lit} checked={rn().lit} onChange={(lit) => setRn({ lit })} />
      </PropertyRow>
      <PropertyRow label={m().vfx.castShadow}>
        <Checkbox
          label={m().vfx.castShadow}
          checked={rn().castShadow}
          onChange={(castShadow) => setRn({ castShadow })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.texture}>
        <input
          class="icicle-input"
          type="text"
          translate="no"
          aria-label={m().vfx.texture}
          value={rn().texture ?? ""}
          onChange={(e) => {
            const v = e.currentTarget.value.trim();
            setRn({ texture: v.length > 0 ? v : undefined });
          }}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.flipbookGrid}>
        <VectorField
          label={m().vfx.flipbookGrid}
          integer
          min={1}
          value={rn().flipbook}
          commit={(i, v) => {
            const next: [number, number] = [...rn().flipbook];
            next[i] = v;
            setRn({ flipbook: next });
          }}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.velocityStretch}>
        <NumberField
          label={m().vfx.velocityStretch}
          min={0}
          value={rn().velocityStretch}
          commit={(velocityStretch) => setRn({ velocityStretch })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.minStretchLength}>
        <NumberField
          label={m().vfx.minStretchLength}
          min={0}
          value={rn().minStretchLength}
          commit={(minStretchLength) => setRn({ minStretchLength })}
        />
      </PropertyRow>
      <PropertyRow label={m().vfx.mesh}>
        <input
          class="icicle-input"
          type="text"
          translate="no"
          aria-label={m().vfx.mesh}
          value={rn().mesh ?? ""}
          onChange={(e) => {
            const v = e.currentTarget.value.trim();
            setRn({ mesh: v.length > 0 ? v : undefined });
          }}
        />
      </PropertyRow>
      <Show when={rn().mode === "ribbon"}>
        <PropertyRow label={m().vfx.ribbonWidth}>
          <NumberField
            label={m().vfx.ribbonWidth}
            min={0.01}
            value={ribbon().width}
            commit={(width) => setRn({ ribbon: { ...ribbon(), width } })}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.ribbonUvMode}>
          <Select
            label={m().vfx.ribbonUvMode}
            translate="no"
            value={ribbon().uvMode}
            onChange={(v) => setRn({ ribbon: { ...ribbon(), uvMode: v as VfxRibbonUvMode } })}
          >
            <For each={VFX_RIBBON_UV_MODES}>{(mode) => <option value={mode}>{mode}</option>}</For>
          </Select>
        </PropertyRow>
        <PropertyRow label={m().vfx.ribbonUvTileLength}>
          <NumberField
            label={m().vfx.ribbonUvTileLength}
            min={0.01}
            value={ribbon().uvTileLength}
            commit={(uvTileLength) => setRn({ ribbon: { ...ribbon(), uvTileLength } })}
          />
        </PropertyRow>
        <PropertyRow label={m().vfx.ribbonMinVertexDistance}>
          <NumberField
            label={m().vfx.ribbonMinVertexDistance}
            min={0}
            value={ribbon().minVertexDistance}
            commit={(minVertexDistance) => setRn({ ribbon: { ...ribbon(), minVertexDistance } })}
          />
        </PropertyRow>
      </Show>
    </>
  );
}
