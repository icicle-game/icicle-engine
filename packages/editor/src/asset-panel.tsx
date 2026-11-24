import type { JsonObject } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { type Accessor, createMemo, For, onCleanup, onSettled, Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { type AssetBrowser, assetPathType, type Folder, folderTree } from "./asset-browser.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { fieldEditor, fieldPatch } from "./field-editor.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { m } from "./i18n/i18n.ts";
import { Field } from "./panels.tsx";
import { RotateCw } from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";

const css = `
.icicle-editor [data-panel=assets] { display: grid; grid-template: auto 1fr / 240px 1fr; gap: 0 8px; }
.icicle-editor [data-panel=assets] > header { grid-column: 1 / -1; }
.icicle-editor [data-panel=assets] > * { overflow: auto; min-height: 0; }
.icicle-editor [data-panel=assets] fieldset { margin: 0; }
.icicle-editor [data-panel=assets] dl { display: grid; grid-template-columns: 80px 1fr; gap: var(--space-2) var(--space-8); margin: var(--space-4) 0; }
.icicle-editor [data-panel=assets] dd { margin: 0; word-break: break-all; }
.icicle-editor [data-panel=assets] dt { color: var(--text-secondary); }
.icicle-editor [data-panel=assets] [data-thumbnail] { display: inline-block; width: 32px; height: 32px; object-fit: contain; image-rendering: pixelated; vertical-align: middle; margin-inline-end: var(--space-4); }
`;

const noEntities: ReadonlyMap<number, TreeEntity> = new Map();
const noFolder: Folder = { folders: new Map(), files: [] };

/** The Project's source files, and the import of the selected one with its Import Settings. */
export function AssetsPanel(props: { session: Session }): JSX.Element {
  const { assets: browser, subscribe, report } = props.session;
  // Only the rows in view draw Thumbnails, so a large Project keeps few Assets resident.
  const rows = new IntersectionObserver((entries) => {
    for (const { target, isIntersecting } of entries) {
      void browser.view((target as HTMLElement).dataset.path as string, isIntersecting);
    }
  });
  onCleanup(() => rows.disconnect());
  onSettled(() => {
    browser.load().catch(report);
    subscribe("asset.changes", ({ events }) => browser.changed(events)).catch(report);
  });
  const tree = createMemo(() => folderTree(browser.paths()));

  const folder = (f: Accessor<Folder>): JSX.Element => (
    <ul>
      <For each={[...f().folders.keys()]}>
        {(name) => (
          <li>
            <span translate="no">{name}/</span>
            {folder(() => f().folders.get(name) ?? noFolder)}
          </li>
        )}
      </For>
      <For each={f().files}>
        {(path) => (
          <li data-path={path} ref={(row) => rows.observe(row)}>
            <button
              type="button"
              draggable="true"
              translate="no"
              aria-current={path === browser.selected() ? "true" : "false"}
              onClick={() => browser.select(path).catch(report)}
              onDragStart={(event) => event.dataTransfer?.setData(assetPathType, path)}
            >
              <Show
                when={browser.thumbnails().get(path)}
                // Holds the place, so rows keep their height as Thumbnails come and go.
                fallback={<span data-thumbnail />}
              >
                {(src) => <img data-thumbnail src={src()} alt="" />}
              </Show>
              {path.slice(path.lastIndexOf("/") + 1)}
            </button>
          </li>
        )}
      </For>
    </ul>
  );

  return (
    <>
      <style>{css}</style>
      <header>
        <h2>{m().assets.title}</h2>
        <IconButton label={m().assets.refresh} onClick={() => browser.load().catch(report)}>
          <RotateCw />
        </IconButton>
      </header>
      <div data-files>{folder(tree)}</div>
      <div>
        <Show when={browser.selected() !== undefined}>
          <Details browser={browser} report={report} />
        </Show>
      </div>
    </>
  );
}

function Details(props: { browser: AssetBrowser; report: Session["report"] }): JSX.Element {
  const { browser, report } = props;
  const rows: [(msg: Messages) => string, () => string | undefined][] = [
    [(msg) => msg.assets.file, browser.selected],
    [(msg) => msg.assets.importer, () => browser.file()?.importer],
    [(msg) => msg.assets.error, () => browser.file()?.error],
    [(msg) => msg.assets.reads, () => browser.file()?.dependencies?.join(", ")],
    [(msg) => msg.assets.warnings, () => browser.file()?.warnings?.join("; ")],
  ];
  return (
    <>
      <dl>
        {rows.map(([term, value]) => (
          <Show when={value()}>
            {(value) => (
              <>
                <dt>{term(m())}</dt>
                <dd translate="no">{value()}</dd>
              </>
            )}
          </Show>
        ))}
      </dl>
      <Show when={(browser.file()?.assets.length ?? 0) > 0}>
        <ul data-assets aria-label={m().assets.fileAssetsLabel}>
          <For each={browser.file()?.assets} keyed={({ kind, path }) => `${kind}:${path}`}>
            {(asset) => (
              <li data-asset={asset().path}>
                <button
                  type="button"
                  draggable="true"
                  translate="no"
                  onDragStart={(event) => event.dataTransfer?.setData(assetPathType, asset().path)}
                >
                  {asset().path.includes("#")
                    ? asset().path.slice(asset().path.indexOf("#"))
                    : asset().path}
                </button>{" "}
                <code translate="no">{asset().kind}</code>{" "}
                <span data-state translate="no">
                  {asset().state}
                </span>
              </li>
            )}
          </For>
        </ul>
      </Show>
      {/* Made afresh for another Importer, whose settings take another form. */}
      <Show when={browser.file() && browser.importer()} keyed>
        {(importer) => {
          const settings = () =>
            (browser.file()?.settings ?? importer.defaults ?? {}) as JsonObject;
          return (
            <fieldset data-settings>
              <legend>{m().assets.importSettings}</legend>
              <Field
                path=""
                // Import Settings never refer to Entities.
                entities={noEntities}
                editor={fieldEditor(importer.settings)}
                value={settings()}
                // Only what changed, so an edit not yet read back is not written over.
                commit={(v) =>
                  browser.configure(fieldPatch(settings(), v) as JsonObject).catch(report)
                }
              />
            </fieldset>
          );
        }}
      </Show>
    </>
  );
}
