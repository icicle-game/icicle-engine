import type { JsonObject, JsonValue } from "@icicle-engine/core/protocol-client";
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
import { fieldEditor } from "./field-editor.ts";
import { Field, type Session } from "./panels.tsx";

const css = `
.icicle-editor [data-panel=assets] { display: grid; grid-template: auto 1fr / 240px 1fr; gap: 0 8px; }
.icicle-editor [data-panel=assets] > header { grid-column: 1 / -1; }
.icicle-editor [data-panel=assets] > * { overflow: auto; min-height: 0; }
.icicle-editor [data-panel=assets] dl { display: grid; grid-template-columns: 80px 1fr; margin: 4px 0; }
.icicle-editor [data-panel=assets] dd { margin: 0; word-break: break-all; }
.icicle-editor [data-panel=assets] dt { color: var(--muted); }
`;

const noEntities: ReadonlyMap<number, TreeEntity> = new Map();

/** The Project's source files, and the import of the selected one with its Import Settings. */
export function AssetsPanel({ session }: { session: Session }): JSX.Element {
  const { client, report } = session;
  const browser = useMemo(() => assetBrowser(client), [client]);
  useEffect(() => {
    browser.load().catch(report);
  }, [browser, report]);
  const selected = browser.selected.value;

  const folder = ({ folders, files }: Folder): JSX.Element => (
    <ul>
      {[...folders].map(([name, sub]) => (
        <li key={name}>
          {name}/{folder(sub)}
        </li>
      ))}
      {files.map((path) => (
        <li key={path} data-path={path}>
          <button
            type="button"
            draggable
            aria-current={path === selected}
            onClick={() => browser.select(path).catch(report)}
            onDragStart={(event) => event.dataTransfer?.setData(assetPathType, path)}
          >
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
  const info = browser.info.value;
  const rows: [string, string | undefined][] = [
    ["File", browser.selected.value],
    ["Importer", importer && `${importer.id}@${importer.version}`],
    ["Asset", info?.ref],
    ["State", info?.state],
    ["Error", info?.error],
    ["Reads", info?.dependencies?.join(", ")],
    ["Sub-assets", info?.subAssets?.join(", ")],
    ["Warnings", info?.warnings?.join("; ")],
  ];
  const settings = (info?.settings ?? importer?.defaults ?? {}) as JsonObject;
  const fields = ((importer?.settings as JsonObject | undefined)?.properties ?? {}) as Record<
    string,
    JsonValue
  >;
  return (
    <>
      <dl>
        {rows.map(
          ([term, value]) =>
            value && [<dt key={`${term}:`}>{term}</dt>, <dd key={term}>{value}</dd>],
        )}
      </dl>
      {info && (
        <fieldset data-settings>
          <legend>Import Settings</legend>
          {Object.entries(fields).map(([key, schema]) => {
            const value = settings[key] ?? null;
            const editor = fieldEditor(schema);
            return (
              <div key={key} class="field">
                <span>{key}</span>
                <Field
                  label={key}
                  // Import Settings never refer to Entities.
                  entities={noEntities}
                  // An unset array setting, such as an optional nine-slice, is shown, not edited.
                  editor={value === null && editor.kind === "array" ? fieldEditor({}) : editor}
                  value={value}
                  commit={(v) => browser.configure(key, v).catch(report)}
                />
              </div>
            );
          })}
        </fieldset>
      )}
    </>
  );
}
