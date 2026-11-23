import type { JsonObject } from "@icicle-engine/core/protocol-client";
import type { JSX } from "preact";
import { useEffect, useMemo } from "preact/hooks";
import {
  type AssetBrowser,
  assetBrowser,
  assetPathType,
  type Folder,
  folderTree,
} from "./asset-browser.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { fieldEditor, fieldPatch } from "./field-editor.ts";
import { Field, type Session } from "./panels.tsx";

const css = `
.icicle-editor [data-panel=assets] { display: grid; grid-template: auto 1fr / 240px 1fr; gap: 0 8px; }
.icicle-editor [data-panel=assets] > header { grid-column: 1 / -1; }
.icicle-editor [data-panel=assets] > * { overflow: auto; min-height: 0; }
.icicle-editor [data-panel=assets] dl { display: grid; grid-template-columns: 80px 1fr; margin: 4px 0; }
.icicle-editor [data-panel=assets] dd { margin: 0; word-break: break-all; }
.icicle-editor [data-panel=assets] dt { color: var(--muted); }
.icicle-editor [data-panel=assets] [data-thumbnail] { display: inline-block; width: 32px; height: 32px; object-fit: contain; image-rendering: pixelated; vertical-align: middle; margin-right: 4px; }
`;

const noEntities: ReadonlyMap<number, TreeEntity> = new Map();

/** The Project's source files, and the import of the selected one with its Import Settings. */
export function AssetsPanel({ session }: { session: Session }): JSX.Element {
  const { client, subscribe, report } = session;
  const browser = useMemo(() => assetBrowser(client), [client]);
  // Only the rows in view draw Thumbnails, so a large Project keeps few Assets resident.
  const rows = useMemo(
    () =>
      new IntersectionObserver((entries) => {
        for (const { target, isIntersecting } of entries) {
          void browser.view((target as HTMLElement).dataset.path as string, isIntersecting);
        }
      }),
    [browser],
  );
  useEffect(() => () => rows.disconnect(), [rows]);
  useEffect(() => {
    browser.load().catch(report);
    subscribe("asset.changes", ({ events }) => browser.changed(events)).catch(report);
  }, [browser, subscribe, report]);
  const selected = browser.selected.value;
  const thumbnails = browser.thumbnails.value;

  const folder = ({ folders, files }: Folder): JSX.Element => (
    <ul>
      {[...folders].map(([name, sub]) => (
        <li key={name}>
          {name}/{folder(sub)}
        </li>
      ))}
      {files.map((path) => (
        <li
          key={path}
          data-path={path}
          ref={(row) => {
            if (row) rows.observe(row);
          }}
        >
          <button
            type="button"
            draggable
            aria-current={path === selected}
            onClick={() => browser.select(path).catch(report)}
            onDragStart={(event) => event.dataTransfer?.setData(assetPathType, path)}
          >
            {thumbnails.has(path) ? (
              <img data-thumbnail src={thumbnails.get(path)} alt="" />
            ) : (
              // Holds the place, so rows keep their height as Thumbnails come and go.
              <span data-thumbnail />
            )}
            {path.slice(path.lastIndexOf("/") + 1)}
          </button>
        </li>
      ))}
    </ul>
  );

  return (
    <>
      <style>{css}</style>
      <header>
        <h2>Assets</h2>
        <button
          type="button"
          aria-label="Refresh Assets"
          onClick={() => browser.load().catch(report)}
        >
          ↻
        </button>
      </header>
      <div>{folder(folderTree(browser.paths.value))}</div>
      <div>{selected !== undefined && <Details browser={browser} report={report} />}</div>
    </>
  );
}

function Details({ browser, report }: { browser: AssetBrowser; report: Session["report"] }) {
  const importer = browser.importer.value;
  const file = browser.file.value;
  const rows: [string, string | undefined][] = [
    ["File", browser.selected.value],
    ["Importer", file?.importer],
    ["Error", file?.error],
    ["Reads", file?.dependencies?.join(", ")],
    ["Warnings", file?.warnings?.join("; ")],
  ];
  const settings = (file?.settings ?? importer?.defaults ?? {}) as JsonObject;
  return (
    <>
      <dl>
        {rows.map(
          ([term, value]) =>
            value && [<dt key={`${term}:`}>{term}</dt>, <dd key={term}>{value}</dd>],
        )}
      </dl>
      {file && file.assets.length > 0 && (
        <ul data-assets aria-label="Assets of the file">
          {file.assets.map(({ path, kind, state }) => (
            <li key={`${kind}:${path}`} data-asset={path}>
              <button
                type="button"
                draggable
                onDragStart={(event) => event.dataTransfer?.setData(assetPathType, path)}
              >
                {path.includes("#") ? path.slice(path.indexOf("#")) : path}
              </button>{" "}
              <code>{kind}</code> <span data-state>{state}</span>
            </li>
          ))}
        </ul>
      )}
      {importer && file && (
        <fieldset data-settings>
          <legend>Import Settings</legend>
          <Field
            label=""
            // Import Settings never refer to Entities.
            entities={noEntities}
            editor={fieldEditor(importer.settings)}
            value={settings}
            // Only what changed, so an edit not yet read back is not written over.
            commit={(v) => browser.configure(fieldPatch(settings, v) as JsonObject).catch(report)}
          />
        </fieldset>
      )}
    </>
  );
}
