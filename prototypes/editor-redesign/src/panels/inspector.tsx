import {
  Activity,
  Box,
  ChevronDown,
  ChevronRight,
  Ellipsis,
  Move3d,
  Pause,
  Play,
  Plus,
  RotateCw,
  Shapes,
  Weight,
} from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { createSignal, For, onCleanup, Repeat, Show } from "solid-js";
import { m } from "../i18n.ts";
import { findEntity, selection } from "../state.ts";
import { Checkbox, EmptyState, IconButton, NumberField, Select, scrub } from "../ui.tsx";

function Section(props: { name: string; icon: JSX.Element; children: JSX.Element; open?: boolean; data?: boolean }): JSX.Element {
  const [open, setOpen] = createSignal(props.open ?? true);
  return (
    <section class="comp">
      <header class="comp-head" onClick={() => setOpen((o) => !o)}>
        <span class="twisty">{open() ? <ChevronDown size={14} /> : <ChevronRight size={14} />}</span>
        <span class="comp-icon">{props.icon}</span>
        <span class="comp-name" translate={props.data ? "no" : undefined}>
          {props.name}
        </span>
        <span class="comp-menu" onClick={(e) => e.stopPropagation()}>
          <IconButton label={m().inspector.componentMenu({ component: props.name })}>
            <Ellipsis size={16} />
          </IconButton>
        </span>
      </header>
      <Show when={open()}>
        <div class="comp-body">{props.children}</div>
      </Show>
    </section>
  );
}

let uid = 0;
/** A property row; numeric rows make the label a scrub handle. */
function Prop(props: {
  label: string;
  children: (id: string) => JSX.Element;
  scrub?: [number, number, (v: number) => void];
  wide?: boolean;
}): JSX.Element {
  const id = `f${++uid}`;
  return (
    <div class={`prop ${props.wide ? "wide" : ""}`}>
      <label
        for={id}
        class={`prop-label ${props.scrub ? "scrubbable" : ""}`}
        translate="no"
        title={props.label}
        onPointerDown={(e) => props.scrub && scrub(e, props.scrub[0], props.scrub[1], props.scrub[2])}
      >
        {props.label}
      </label>
      <div class="prop-field">{props.children(id)}</div>
    </div>
  );
}

function Vec(props: { label: string; value: number[]; set: (v: number[]) => void; step?: number }): JSX.Element {
  const axes = ["x", "y", "z", "w"] as const;
  return (
    <Prop label={props.label} wide>
      {(id) => (
        <div class="vec">
          <Repeat count={props.value.length}>
            {(i) => (
              <NumberField
                id={i === 0 ? id : undefined}
                label={`${props.label}[${i}]`}
                axis={axes[i]}
                step={props.step}
                value={props.value[i]}
                onChange={(v) => props.set(props.value.map((o, j) => (j === i ? v : o)))}
              />
            )}
          </Repeat>
        </div>
      )}
    </Prop>
  );
}

const hex = (c: number[]) =>
  `#${c
    .map((v) => Math.round(Math.min(1, Math.max(0, v)) * 255).toString(16).padStart(2, "0"))
    .join("")
    .toUpperCase()}`;

function PosePreview(): JSX.Element {
  const length = 1.2;
  const [clip, setClip] = createSignal("Run");
  const [t, setT] = createSignal(0.42);
  const [playing, setPlaying] = createSignal(false);
  const [loop, setLoop] = createSignal(true);
  let raf = 0;
  let last = 0;
  const tick = (now: number) => {
    const dt = last ? (now - last) / 1000 : 0;
    last = now;
    setT((v) => (v + dt > length ? (loop() ? (v + dt) % length : length) : v + dt));
    raf = requestAnimationFrame(tick);
  };
  const toggle = () => {
    if (playing()) cancelAnimationFrame(raf);
    else {
      last = 0;
      raf = requestAnimationFrame(tick);
    }
    setPlaying(!playing());
  };
  onCleanup(() => cancelAnimationFrame(raf));
  const ticks = Array.from({ length: 13 }, (_, i) => i / 10);
  return (
    <Section name={m().inspector.poseTitle} icon={<Activity size={16} />}>
      <Prop label={m().inspector.poseClip}>
        {(id) => (
          <div class="pose-clip">
            <Select
              id={id}
              value={clip()}
              onChange={setClip}
              options={["Idle", "Run", "Jump"].map((c) => ({ value: c, label: `hero.glb#${c}`, data: true }))}
            />
            <IconButton label={playing() ? m().inspector.posePause : m().inspector.posePlay} onClick={toggle}>
              {playing() ? <Pause size={16} /> : <Play size={16} />}
            </IconButton>
          </div>
        )}
      </Prop>
      <Prop label={m().inspector.poseTime} scrub={[t(), 0.01, (v) => setT(Math.min(length, Math.max(0, v)))]}>
        {(id) => (
          <div class="slider-row">
            <input
              id={id}
              type="range"
              class="slider"
              min="0"
              max={length}
              step="0.01"
              value={t()}
              aria-label={m().inspector.poseTimeLabel}
              style={{ "--fill": `${(t() / length) * 100}%` }}
              onInput={(e) => setT(Number(e.currentTarget.value))}
            />
            <NumberField value={t()} step={0.01} label={m().inspector.poseTimeLabel} onChange={(v) => setT(Math.min(length, Math.max(0, v)))} />
          </div>
        )}
      </Prop>
      <div class="timeline" aria-hidden="true">
        <For each={ticks}>
          {(s) => (
            <span class={`tick ${Math.round(s * 10) % 5 === 0 ? "major" : ""}`} style={{ left: `${(s / length) * 100}%` }}>
              <Show when={Math.round(s * 10) % 5 === 0}>
                <span class="tick-label">{s.toFixed(1)}</span>
              </Show>
            </span>
          )}
        </For>
        <span class="playhead" style={{ left: `${(t() / length) * 100}%` }} />
      </div>
      <Prop label={m().inspector.poseLoop}>{(id) => <Checkbox id={id} checked={loop()} onChange={setLoop} />}</Prop>
      <p class="hint">{m().inspector.poseHint}</p>
    </Section>
  );
}

export function InspectorPanel(): JSX.Element {
  const [pos, setPos] = createSignal([0, 0.5, -2.25]);
  const [rot, setRot] = createSignal([0, 0.383, 0, 0.924]);
  const [scl, setScl] = createSignal([1, 1, 1]);
  const [speed, setSpeed] = createSignal(1.5);
  const [axis, setAxis] = createSignal("Y");
  const [spinOn, setSpinOn] = createSignal(true);
  const [shadows, setShadows] = createSignal(true);
  const [tint, setTint] = createSignal([0.91, 0.66, 0.33, 1]);
  const [kind, setKind] = createSignal("Dynamic");
  const [mass, setMass] = createSignal(72);
  const [damping, setDamping] = createSignal(0.05);
  const entity = () => {
    const id = selection();
    return id ? findEntity(id) : undefined;
  };
  return (
    <Show when={entity()} fallback={<EmptyState icon={<Box size={32} strokeWidth={1.5} />} title={m().inspector.empty} />}>
      <div class="inspector">
        <div class="insp-head">
          <h2 translate="no" title={entity()?.name}>
            {entity()?.name}
          </h2>
          <Show when={entity()?.name === "Player"}>
            <div class="insp-sub">{m().inspector.sceneInstance({ scene: "characters/hero.scene.json" })}</div>
          </Show>
        </div>
        <Section name="Transform" data icon={<Move3d size={16} />}>
          <Vec label="translation" value={pos()} set={setPos} />
          <Vec label="rotation" value={rot()} set={setRot} step={0.01} />
          <Vec label="scale" value={scl()} set={setScl} step={0.01} />
        </Section>
        <Section name="fixture.Spin" data icon={<RotateCw size={16} />}>
          <Prop label="speed" scrub={[speed(), 0.05, setSpeed]}>
            {(id) => <NumberField id={id} value={speed()} step={0.05} onChange={setSpeed} />}
          </Prop>
          <Prop label="axis">
            {(id) => <Select id={id} value={axis()} onChange={setAxis} options={["X", "Y", "Z"].map((a) => ({ value: a, label: a, data: true }))} />}
          </Prop>
          <Prop label="enabled">{(id) => <Checkbox id={id} checked={spinOn()} onChange={setSpinOn} />}</Prop>
        </Section>
        <Section name="render.Mesh" data icon={<Shapes size={16} />}>
          <Prop label="mesh">
            {(id) => (
              <button id={id} type="button" class="asset-ref" translate="no" title="characters/hero.glb#Body">
                <Box size={14} />
                <span>hero.glb#Body</span>
              </button>
            )}
          </Prop>
          <Prop label="tint">
            {(id) => (
              <div class="color">
                <span class="swatch" style={{ "--c": hex(tint().slice(0, 3)) }} />
                <input
                  id={id}
                  class="hex"
                  type="text"
                  spellcheck={false}
                  translate="no"
                  value={hex(tint())}
                  onChange={(e) => {
                    const h = e.currentTarget.value.replace("#", "");
                    if (/^[0-9a-f]{6}([0-9a-f]{2})?$/i.test(h))
                      setTint((h.match(/../g) ?? []).map((p) => parseInt(p, 16) / 255).concat(h.length === 6 ? [1] : []));
                  }}
                />
              </div>
            )}
          </Prop>
          <Prop label="castShadows">{(id) => <Checkbox id={id} checked={shadows()} onChange={setShadows} />}</Prop>
        </Section>
        <Section name="physics.RigidBody" data icon={<Weight size={16} />} open={true}>
          <Prop label="kind">
            {(id) => (
              <Select id={id} value={kind()} onChange={setKind} options={["Dynamic", "Kinematic", "Static"].map((a) => ({ value: a, label: a, data: true }))} />
            )}
          </Prop>
          <Prop label="mass" scrub={[mass(), 0.5, setMass]}>
            {(id) => <NumberField id={id} value={mass()} step={0.5} onChange={setMass} />}
          </Prop>
          <Prop label="linearDamping" scrub={[damping(), 0.01, setDamping]}>
            {(id) => <NumberField id={id} value={damping()} step={0.01} onChange={setDamping} />}
          </Prop>
        </Section>
        <PosePreview />
        <div class="add-comp">
          <button type="button" class="btn">
            <Plus size={16} />
            <span>{m().inspector.addComponent}</span>
          </button>
        </div>
      </div>
    </Show>
  );
}
