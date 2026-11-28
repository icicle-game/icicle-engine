/** What the Editor window shows when no Project is open: recent Projects, new Project, or open. */
import type { Optional } from "@icicle-engine/core/protocol-client";
import "../theme/theme.css";
import "../ui/field.css";
import "./start-screen.css";
import { render } from "@solidjs/web";
import { createSignal, For, Show } from "solid-js";
import { locale, m } from "../i18n/i18n.ts";
import { X } from "../theme/icons.ts";
import { themeCss } from "../theme/tokens.ts";
import { Banner } from "../ui/banner.tsx";
import { Button } from "../ui/button.tsx";
import type { UserFiles } from "../user-files.ts";
import { applyTheme, type UserSettings } from "../user-settings.ts";
import { type ProjectTemplate, projectTemplates } from "./templates.ts";

export { type ProjectTemplate, projectTemplates } from "./templates.ts";

/** One entry of the recent Projects list, with what its directory holds on disk. */
export interface RecentProject {
  readonly path: string;
  readonly name: string;
  readonly state: "project" | "old" | "none";
}

/** What comes of asking the server to create a Project. */
export type CreateProjectResponse =
  | { dir: string }
  | { error: "bad-name" | "bad-parent" | "exists" | "bad-template" | "failed"; message?: string };

/** The start screen's calls to the dev server: recent Projects and creating new ones. */
export interface StartProjects {
  recent(): Promise<{ projects: readonly RecentProject[]; parent: string }>;
  forget(path: string): Promise<void>;
  /** Resolves to the new Project's directory, or the reason the server refused. */
  create(request: {
    parent: string;
    name: string;
    template: ProjectTemplate;
  }): Promise<CreateProjectResponse>;
}

/** The Shell's calls the start screen makes. */
export interface StartShell {
  /** A Project picked by its Project Manifest in a native dialog: its directory, none if cancelled. */
  pickProject(text: { title: string; filterName: string }): Promise<Optional<string>>;
  /** A directory picked in a native dialog, such as where to create a Project; none if cancelled. */
  pickFolder(text: { title: string }): Promise<Optional<string>>;
  /** Shows `dir`'s Project in this window in place of the start screen. */
  openProject(dir: string): Promise<void>;
}

/** Why the start screen shows in place of the Project the Editor was to open. */
export type StartError =
  | { error: "not-a-project" | "old-project"; path: string }
  | { error: "server-exited"; code: number };

/** A name, the same in every language. */
const productName = "icicle editor";
const productVersion = "v0.6.2";
const defaultProjectName = "my-game";

/** Splits a path so CSS can ellipsize its middle while keeping the leaf directory name visible. */
function splitPathMiddle(path: string): [string, string] {
  const cut = Math.max(path.lastIndexOf("/"), path.lastIndexOf("\\"));
  if (cut <= 0) return [path, ""];
  return [path.slice(0, cut), path.slice(cut)];
}

/** Joins `parent` and `name` for the live destination preview without doubling separators. */
function joinPreview(parent: string, name: string): string {
  const p = parent.trim();
  const n = name.trim();
  if (!p) return n;
  if (!n) return p;
  if (p === "/" || p === "\\") return `${p}${n}`;
  const sep = p.includes("\\") && !p.includes("/") ? "\\" : "/";
  return `${p.replace(/[\\/]+$/, "")}${sep}${n}`;
}

/** Shows the start screen in `root`, in the theme the user chose; without a Shell, it opens nothing. */
export function showStartScreen(
  root: HTMLElement,
  options: {
    projects: StartProjects;
    shell?: Optional<StartShell>;
    error?: Optional<StartError>;
    /** Loaded user settings, whose theme is shown on the start screen. */
    settings: Pick<UserSettings, "theme">;
    /** User files; any buffered boot error is reported to `console.warn`. */
    userFiles?: Optional<UserFiles>;
  },
): void {
  const { projects, shell, error } = options;
  const doc = root.ownerDocument;
  doc.documentElement.lang = locale();
  applyTheme(doc, options.settings.theme());
  options.userFiles?.reportTo(console.warn);

  const [recent, setRecent] = createSignal<readonly RecentProject[]>([]);
  const [defaultParent, setDefaultParent] = createSignal("");
  const [view, setView] = createSignal<"recent" | "new">("recent");

  const [template, setTemplate] = createSignal<ProjectTemplate>("3d");
  const [name, setName] = createSignal(defaultProjectName);
  const [parent, setParent] = createSignal("");
  const [creating, setCreating] = createSignal(false);
  const [formError, setFormError] =
    createSignal<Optional<Extract<CreateProjectResponse, { error: string }>>>(undefined);

  let newProjectBtn: Optional<HTMLButtonElement>;
  let nameInput: Optional<HTMLInputElement>;
  const recentBtns = new Map<string, HTMLButtonElement>();
  const radioBtns = new Map<ProjectTemplate, HTMLButtonElement>();

  function focusInitial(list: readonly RecentProject[]) {
    if (view() !== "recent") return;
    if (doc.activeElement && doc.activeElement !== doc.body) return;
    const first = list.find((item) => item.state === "project");
    if (first && shell) {
      recentBtns.get(first.path)?.focus();
      return;
    }
    newProjectBtn?.focus();
  }

  void projects
    .recent()
    .then((data) => {
      setRecent(data.projects);
      setDefaultParent(data.parent);
      if (parent() === "") setParent(data.parent);
      queueMicrotask(() => focusInitial(data.projects));
    })
    .catch((e) => {
      console.warn("Could not load recent Projects:", e);
      queueMicrotask(() => focusInitial([]));
    });

  async function pickAndOpen(s: StartShell) {
    const dir = await s.pickProject({
      title: m().start.pickProjectTitle,
      filterName: m().start.projectFilter,
    });
    if (dir) await s.openProject(dir);
  }

  function openNewForm() {
    if (creating()) return;
    setTemplate("3d");
    setName(defaultProjectName);
    setParent(defaultParent());
    setFormError(undefined);
    setCreating(false);
    setView("new");
    queueMicrotask(() => nameInput?.focus());
  }

  function cancelNewForm() {
    if (creating()) return;
    setFormError(undefined);
    setView("recent");
    queueMicrotask(() => newProjectBtn?.focus());
  }

  async function forget(path: string) {
    try {
      await projects.forget(path);
      setRecent((list) => list.filter((item) => item.path !== path));
    } catch (err) {
      console.warn(err);
    }
  }

  async function browseFolder(s: StartShell) {
    const picked = await s.pickFolder({ title: m().start.pickLocationTitle });
    if (picked) {
      setParent(picked);
      if (formError()?.error === "bad-parent") setFormError(undefined);
    }
  }

  async function submitNewForm(event: SubmitEvent) {
    event.preventDefault();
    if (creating() || !name().trim() || !parent().trim()) return;
    setCreating(true);
    setFormError(undefined);
    try {
      const result = await projects.create({
        parent: parent().trim(),
        name: name().trim(),
        template: template(),
      });
      if ("dir" in result) {
        await shell?.openProject(result.dir);
        return;
      }
      setCreating(false);
      setFormError(result);
    } catch (err) {
      setCreating(false);
      setFormError({
        error: "failed",
        message: err instanceof Error ? err.message : String(err),
      });
    }
  }

  function onTemplateKeyDown(event: KeyboardEvent) {
    if (creating()) return;
    const step =
      event.key === "ArrowRight" || event.key === "ArrowDown"
        ? 1
        : event.key === "ArrowLeft" || event.key === "ArrowUp"
          ? -1
          : 0;
    if (step === 0) return;
    event.preventDefault();
    const index = projectTemplates.indexOf(template());
    const next =
      projectTemplates[(index + step + projectTemplates.length) % projectTemplates.length];
    if (!next) return;
    setTemplate(next);
    radioBtns.get(next)?.focus();
  }

  const errorMessage = (e: StartError) =>
    e.error === "server-exited"
      ? m().start.serverExited({ code: e.code })
      : e.error === "old-project"
        ? m().start.oldProject({ path: e.path })
        : m().start.notAProject({ path: e.path });

  const nameError = () => {
    const err = formError();
    if (err?.error === "bad-name") return m().start.badName;
    if (err?.error === "exists") return m().start.exists;
    return undefined;
  };

  const parentError = () => (formError()?.error === "bad-parent" ? m().start.badParent : undefined);

  const generalError = () => {
    const err = formError();
    if (err?.error === "failed") return m().start.createFailed({ message: err.message ?? "" });
    if (err?.error === "bad-template") return m().start.createFailed({ message: err.error });
    return undefined;
  };

  const templateTitle = (tpl: ProjectTemplate) => {
    switch (tpl) {
      case "3d":
        return m().start.template3d;
      case "2d":
        return m().start.template2d;
      case "virtual-geometry":
        return m().start.templateVirtualGeometry;
      case "realtime-gi":
        return m().start.templateRealtimeGi;
      case "particles":
        return m().start.templateParticles;
      case "showcase":
        return m().start.templateShowcase;
      case "ui-upscale":
        return m().start.templateUiUpscale;
    }
  };

  const templateHint = (tpl: ProjectTemplate) => {
    switch (tpl) {
      case "3d":
        return m().start.template3dHint;
      case "2d":
        return m().start.template2dHint;
      case "virtual-geometry":
        return m().start.templateVirtualGeometryHint;
      case "realtime-gi":
        return m().start.templateRealtimeGiHint;
      case "particles":
        return m().start.templateParticlesHint;
      case "showcase":
        return m().start.templateShowcaseHint;
      case "ui-upscale":
        return m().start.templateUiUpscaleHint;
    }
  };

  const canCreate = () => !creating() && name().trim().length > 0 && parent().trim().length > 0;

  render(
    () => (
      <main class="icicle-start">
        <style>{themeCss()}</style>
        <div class="icicle-start-shell">
          <Show when={error}>{(e) => <Banner tone="error">{errorMessage(e())}</Banner>}</Show>
          <div class="icicle-start-body">
            <aside class="icicle-start-rail">
              <div class="icicle-start-brand">
                <h1 translate="no">{productName}</h1>
                <p class="icicle-start-version" translate="no">
                  {productVersion}
                </p>
              </div>
              <Show when={shell}>
                {(s) => (
                  <div class="icicle-start-actions">
                    <button
                      ref={newProjectBtn}
                      type="button"
                      class="icicle-button"
                      data-variant="primary"
                      disabled={creating()}
                      onClick={openNewForm}
                    >
                      {m().start.newProject}
                    </button>
                    <Button variant="default" onClick={() => void pickAndOpen(s())}>
                      {m().start.openProject}
                    </Button>
                  </div>
                )}
              </Show>
            </aside>

            <section class="icicle-start-main">
              <Show
                when={view() === "new"}
                fallback={
                  <>
                    <h2>{m().start.recent}</h2>
                    <Show
                      when={recent().length > 0}
                      fallback={<p class="icicle-start-empty">{m().start.recentEmpty}</p>}
                    >
                      <ul class="icicle-start-recent">
                        <For each={recent()}>
                          {(item) => {
                            const [head, tail] = splitPathMiddle(item.path);
                            const disabled = () => item.state !== "project" || !shell;
                            return (
                              <li class="icicle-start-recent-row">
                                <button
                                  ref={(el) => recentBtns.set(item.path, el)}
                                  type="button"
                                  class="icicle-start-recent-item"
                                  aria-disabled={disabled() ? "true" : undefined}
                                  onClick={() => {
                                    if (!disabled() && shell) void shell.openProject(item.path);
                                  }}
                                >
                                  <span class="icicle-start-recent-head">
                                    <span class="icicle-start-recent-name">{item.name}</span>
                                    <Show when={item.state === "old"}>
                                      <span class="icicle-start-badge" data-state="old">
                                        {m().start.recentOld}
                                      </span>
                                    </Show>
                                    <Show when={item.state === "none"}>
                                      <span class="icicle-start-badge" data-state="none">
                                        {m().start.recentMissing}
                                      </span>
                                    </Show>
                                  </span>
                                  <span class="icicle-start-path" title={item.path}>
                                    <span class="icicle-start-path-head">{head}</span>
                                    <span class="icicle-start-path-tail">{tail}</span>
                                  </span>
                                  <Show when={item.state === "old"}>
                                    <span class="icicle-start-recent-hint">
                                      {m().start.recentOldHint}
                                    </span>
                                  </Show>
                                </button>
                                <button
                                  type="button"
                                  class="icicle-start-forget"
                                  aria-label={m().start.forget({ name: item.name })}
                                  title={m().start.forget({ name: item.name })}
                                  onClick={() => void forget(item.path)}
                                >
                                  <X />
                                </button>
                              </li>
                            );
                          }}
                        </For>
                      </ul>
                    </Show>
                  </>
                }
              >
                <h2>{m().start.newTitle}</h2>
                <form
                  class="icicle-start-form"
                  onSubmit={(e) => void submitNewForm(e)}
                  onKeyDown={(e) => {
                    if (e.key === "Escape") {
                      e.preventDefault();
                      cancelNewForm();
                    }
                  }}
                >
                  <div class="icicle-start-field">
                    <span class="icicle-start-label">{m().start.template}</span>
                    <div
                      class="icicle-start-templates"
                      role="radiogroup"
                      aria-label={m().start.template}
                    >
                      <For each={projectTemplates}>
                        {(tpl) => (
                          // biome-ignore lint/a11y/useSemanticElements: card radio with title and description
                          <button
                            ref={(el) => radioBtns.set(tpl, el)}
                            type="button"
                            role="radio"
                            class="icicle-start-template"
                            aria-checked={template() === tpl ? "true" : "false"}
                            tabindex={template() === tpl ? 0 : -1}
                            disabled={creating()}
                            onClick={() => setTemplate(tpl)}
                            onKeyDown={onTemplateKeyDown}
                          >
                            <span class="icicle-start-template-title">{templateTitle(tpl)}</span>
                            <span class="icicle-start-template-hint">{templateHint(tpl)}</span>
                          </button>
                        )}
                      </For>
                    </div>
                  </div>

                  <div class="icicle-start-field">
                    <label for="icicle-start-name" class="icicle-start-label">
                      {m().start.name}
                    </label>
                    <input
                      ref={nameInput}
                      id="icicle-start-name"
                      type="text"
                      class="icicle-input"
                      value={name()}
                      disabled={creating()}
                      aria-invalid={nameError() ? "true" : undefined}
                      aria-describedby={nameError() ? "icicle-start-name-error" : undefined}
                      onInput={(e) => {
                        setName(e.currentTarget.value);
                        const err = formError()?.error;
                        if (err === "bad-name" || err === "exists") setFormError(undefined);
                      }}
                    />
                    <Show when={nameError()}>
                      {(text) => (
                        <p id="icicle-start-name-error" class="icicle-start-field-error">
                          {text()}
                        </p>
                      )}
                    </Show>
                  </div>

                  <div class="icicle-start-field">
                    <label for="icicle-start-location" class="icicle-start-label">
                      {m().start.location}
                    </label>
                    <div class="icicle-start-location-row">
                      <input
                        id="icicle-start-location"
                        type="text"
                        class="icicle-input"
                        value={parent()}
                        disabled={creating()}
                        aria-invalid={parentError() ? "true" : undefined}
                        aria-describedby={parentError() ? "icicle-start-location-error" : undefined}
                        onInput={(e) => {
                          setParent(e.currentTarget.value);
                          if (formError()?.error === "bad-parent") setFormError(undefined);
                        }}
                      />
                      <Show when={shell}>
                        {(s) => (
                          <button
                            type="button"
                            class="icicle-button"
                            data-variant="default"
                            disabled={creating()}
                            onClick={() => void browseFolder(s())}
                          >
                            {m().start.browse}
                          </button>
                        )}
                      </Show>
                    </div>
                    <Show when={parentError()}>
                      {(text) => (
                        <p id="icicle-start-location-error" class="icicle-start-field-error">
                          {text()}
                        </p>
                      )}
                    </Show>
                  </div>

                  <p class="icicle-start-preview">
                    {m().start.willCreate({ dir: joinPreview(parent(), name()) })}
                  </p>

                  <Show when={generalError()}>
                    {(text) => <Banner tone="error">{text()}</Banner>}
                  </Show>

                  <div class="icicle-start-form-actions">
                    <button
                      type="button"
                      class="icicle-button"
                      data-variant="default"
                      disabled={creating()}
                      onClick={cancelNewForm}
                    >
                      {m().start.cancel}
                    </button>
                    <button
                      type="submit"
                      class="icicle-button"
                      data-variant="primary"
                      disabled={!canCreate()}
                    >
                      {creating() ? m().start.creating : m().start.create}
                    </button>
                  </div>
                </form>
              </Show>
            </section>
          </div>
        </div>
      </main>
    ),
    root,
  );
}
