import {
  AudioLines,
  CircleCheck,
  CircleX,
  Clapperboard,
  FileCode,
  Folder,
  Image,
  Layers,
  Palette,
  RotateCw,
  Shapes,
  TriangleAlert,
} from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { createSignal, For, Show } from "solid-js";
import { m } from "../i18n.ts";
import { type AssetFile, assetFiles, assetSel, setAssetSel } from "../state.ts";
import { Checkbox, IconButton, NumberField, SearchBox, Select } from "../ui.tsx";

const icons: Record<AssetFile["kind"], (s: number) => JSX.Element> = {
  folder: (s) => <Folder size={s} />,
  scene: (s) => <Layers size={s} />,
  model: (s) => <Shapes size={s} />,
  texture: (s) => <Image size={s} />,
  clip: (s) => <Clapperboard size={s} />,
  material: (s) => <Palette size={s} />,
  script: (s) => <FileCode size={s} />,
  audio: (s) => <AudioLines size={s} />,
};

const base = (p: string) => p.split("/").at(-1) ?? p;

function Details(props: { file: AssetFile }): JSX.Element {
  const [scale, setScale] = createSignal(1);
  const [tangents, setTangents] = createSignal(true);
  const [comp, setComp] = createSignal("meshopt");
  return (
    <div class="details">
      <div class="details-head">
        <span class="details-icon">{icons[props.file.kind](16)}</span>
        <span class="details-name" translate="no" title={props.file.path}>
          {base(props.file.path)}
        </span>
      </div>
      <div class="details-path" translate="no">
        {props.file.path}
      </div>
      <Show
        when={props.file.error}
        fallback={
          <div class="status-line ok">
            <CircleCheck size={14} />
            <span>{m().assets.imported}</span>
            <Show when={props.file.warnings}>
              <span class="sep">·</span>
              <TriangleAlert size={14} class="warn-icon" />
              <span>{m().assets.warnings({ count: props.file.warnings ?? 0 })}</span>
            </Show>
          </div>
        }
      >
        <div class="banner error" role="alert">
          <CircleX size={16} />
          <div>
            <div class="banner-title">{m().assets.failed}</div>
            <div class="banner-text" translate="no">
              {props.file.error}
            </div>
          </div>
        </div>
      </Show>
      <dl class="facts">
        <dt>{m().assets.importer}</dt>
        <dd translate="no">{props.file.importer}</dd>
        <dt>{m().assets.size}</dt>
        <dd>{props.file.size ? m().assets.sizeValue({ bytes: props.file.size }) : "—"}</dd>
        <Show when={props.file.deps?.length}>
          <dt>{m().assets.dependencies}</dt>
          <dd>
            <For each={props.file.deps}>
              {(d) => (
                <div class="link" translate="no">
                  {d}
                </div>
              )}
            </For>
          </dd>
        </Show>
        <Show when={props.file.subs?.length}>
          <dt>{m().assets.subAssets}</dt>
          <dd class="chips">
            <For each={props.file.subs}>
              {(d) => (
                <span class="chip" translate="no">
                  {d}
                </span>
              )}
            </For>
          </dd>
        </Show>
      </dl>
      <Show when={props.file.kind === "model"}>
        <div class="subhead">{m().assets.importSettings}</div>
        <div class="prop">
          <label class="prop-label" translate="no" for="imp-scale">
            scale
          </label>
          <div class="prop-field">
            <NumberField id="imp-scale" value={scale()} step={0.01} onChange={setScale} />
          </div>
        </div>
        <div class="prop">
          <label class="prop-label" translate="no" for="imp-tan">
            generateTangents
          </label>
          <div class="prop-field">
            <Checkbox id="imp-tan" checked={tangents()} onChange={setTangents} />
          </div>
        </div>
        <div class="prop">
          <label class="prop-label" translate="no" for="imp-comp">
            compression
          </label>
          <div class="prop-field">
            <Select
              id="imp-comp"
              value={comp()}
              onChange={setComp}
              options={["none", "meshopt", "draco"].map((v) => ({ value: v, label: v, data: true }))}
            />
          </div>
        </div>
        <div class="details-actions">
          <button type="button" class="btn primary">
            {m().common.apply}
          </button>
        </div>
      </Show>
    </div>
  );
}

export function AssetsPanel(): JSX.Element {
  const [q, setQ] = createSignal("");
  const files = () => assetFiles.filter((f) => f.path.toLowerCase().includes(q().toLowerCase()));
  const sel = () => assetFiles.find((f) => f.path === assetSel());
  return (
    <div class="assets">
     <div class="assets-inner">
      <div class="assets-list">
        <div class="assets-bar">
          <nav class="crumbs" aria-label={m().assets.breadcrumbLabel}>
            <Folder size={14} />
            <span translate="no">assets</span>
          </nav>
          <SearchBox placeholder={m().assets.searchPlaceholder} value={q()} onInput={setQ} />
        </div>
        <div class="grid" role="listbox" aria-label={m().assets.filesLabel}>
          <For each={files()}>
            {(f) => (
              <div
                role="option"
                class={`tile ${f.error ? "has-error" : ""}`}
                translate="no"
                aria-selected={String(assetSel() === f.path) as "true"}
                title={f.path}
                onClick={() => setAssetSel(f.path)}
              >
                <div class={`thumb kind-${f.kind}`}>
                  {icons[f.kind](24)}
                  <Show when={f.error}>
                    <span class="thumb-badge err">
                      <CircleX size={12} />
                    </span>
                  </Show>
                </div>
                <div class="tile-name" translate="no">
                  {base(f.path)}
                </div>
              </div>
            )}
          </For>
        </div>
      </div>
      <Show when={sel()} fallback={<div class="details empty-line">{m().assets.noSelection}</div>}>
        {(f) => <Details file={f()} />}
      </Show>
     </div>
    </div>
  );
}

export function AssetsActions(): JSX.Element {
  return (
    <IconButton label={m().assets.refresh}>
      <RotateCw size={16} />
    </IconButton>
  );
}

