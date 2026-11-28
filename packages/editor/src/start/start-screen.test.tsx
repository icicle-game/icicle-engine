import { fireEvent, screen } from "@solidjs/testing-library";
import { afterEach, expect, test, vi } from "vitest";
import { type UserFileStore, userFiles } from "../user-files.ts";
import { createUserSettings } from "../user-settings.ts";
import {
  type RecentProject,
  type StartProjects,
  type StartShell,
  showStartScreen,
} from "./start-screen.tsx";

const noFiles: UserFileStore = { load: async () => undefined, save: async () => {} };
const defaultSettings = () => createUserSettings(userFiles(noFiles, vi.fn()));

function makeShell(overrides: Partial<StartShell> = {}): StartShell {
  return {
    pickProject: vi.fn(async () => "/games/space-race"),
    pickFolder: vi.fn(async () => "/picked/folder"),
    openProject: vi.fn(async () => {}),
    ...overrides,
  };
}

function makeProjects(
  list: readonly RecentProject[] = [],
  parent = "/home/me/games",
  overrides: Partial<StartProjects> = {},
): StartProjects {
  return {
    recent: vi.fn(async () => ({ projects: list, parent })),
    forget: vi.fn(async () => {}),
    create: vi.fn(async ({ parent: p, name }) => ({ dir: `${p}/${name.trim()}` })),
    ...overrides,
  };
}

afterEach(() => {
  document.body.replaceChildren();
  document.documentElement.removeAttribute("data-theme");
});

test("Open Project… picks a Project Manifest in the Shell's dialog and opens its directory", async () => {
  const shell = makeShell();
  showStartScreen(document.body, { shell, projects: makeProjects(), settings: defaultSettings() });
  expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("icicle editor");
  screen.getByRole("button", { name: "Open Project…" }).click();
  await vi.waitFor(() => expect(shell.openProject).toHaveBeenCalledWith("/games/space-race"));
  expect(shell.pickProject).toHaveBeenCalledWith({
    title: "Open Project",
    filterName: "icicle Project",
  });
});

test("a dialog the user cancels opens nothing", async () => {
  const shell = makeShell({ pickProject: vi.fn(async () => undefined) });
  showStartScreen(document.body, { shell, projects: makeProjects(), settings: defaultSettings() });
  screen.getByRole("button", { name: "Open Project…" }).click();
  await vi.waitFor(() => expect(shell.pickProject).toHaveBeenCalled());
  await Promise.resolve();
  expect(shell.openProject).not.toHaveBeenCalled();
});

test("without a Shell there are no New Project…, Open Project… or Browse… buttons", async () => {
  showStartScreen(document.body, { projects: makeProjects(), settings: defaultSettings() });
  expect(screen.getByRole("heading", { level: 1 }).textContent).toBe("icicle editor");
  await vi.waitFor(() => expect(screen.getByText("No recent Projects yet.")).toBeTruthy());
  expect(screen.queryByRole("button", { name: "New Project…" })).toBeNull();
  expect(screen.queryByRole("button", { name: "Open Project…" })).toBeNull();
  expect(screen.queryByRole("button", { name: "Browse…" })).toBeNull();
  expect(screen.queryByRole("alert")).toBeNull();
});

test("the start screen says why it shows in place of a Project", () => {
  showStartScreen(document.body, {
    projects: makeProjects(),
    settings: defaultSettings(),
    error: { error: "not-a-project", path: "/home/me/notes" },
  });
  expect(screen.getByRole("alert").textContent).toBe(
    "/home/me/notes is not a Project: it has no Project Manifest.",
  );
  document.body.replaceChildren();

  showStartScreen(document.body, {
    projects: makeProjects(),
    settings: defaultSettings(),
    error: { error: "server-exited", code: 1 },
  });
  expect(screen.getByRole("alert").textContent).toBe(
    "The Project's dev server stopped (exit code 1).",
  );
  document.body.replaceChildren();

  showStartScreen(document.body, {
    projects: makeProjects(),
    settings: defaultSettings(),
    error: { error: "old-project", path: "/home/me/old-demo" },
  });
  expect(screen.getByRole("alert").textContent).toBe(
    '/home/me/old-demo is a Project in an older format. Run icicle migrate "/home/me/old-demo", then open it again.',
  );
});

test("the start screen shows the loaded theme without reading settings.toml again", async () => {
  const setTheme = vi.fn();
  const load = vi.fn(async () => 'theme = "light"\n');
  const prefs = userFiles({ load, save: async () => {} });
  const settings = createUserSettings(prefs, { doc: document, setTheme });
  await settings.load();
  showStartScreen(document.body, { projects: makeProjects(), settings, userFiles: prefs });
  expect(document.documentElement.dataset.theme).toBe("light");
  expect(setTheme).toHaveBeenCalledTimes(1);
  expect(setTheme).toHaveBeenCalledWith("light");
  expect(load).toHaveBeenCalledTimes(1);
});

test("recent Projects show project, old and none states, open only valid ones, and can be forgotten", async () => {
  const shell = makeShell();
  const projects = makeProjects([
    { path: "/games/old-demo", name: "old-demo", state: "old" },
    { path: "/games/space-race", name: "space-race", state: "project" },
    { path: "/games/gone", name: "gone", state: "none" },
  ]);
  showStartScreen(document.body, { shell, projects, settings: defaultSettings() });

  const openable = await screen.findByRole("button", { name: /^space-race/ });
  // Initial focus lands on the first openable recent Project.
  await vi.waitFor(() => expect(document.activeElement).toBe(openable));

  const oldBtn = screen.getByRole("button", { name: /^old-demo/ });
  expect(oldBtn.getAttribute("aria-disabled")).toBe("true");
  expect(oldBtn.textContent).toContain("Old format");
  expect(oldBtn.textContent).toContain("Convert it with icicle migrate first.");
  oldBtn.click();

  const missingBtn = screen.getByRole("button", { name: /^gone/ });
  expect(missingBtn.getAttribute("aria-disabled")).toBe("true");
  expect(missingBtn.textContent).toContain("Not found");
  missingBtn.click();
  expect(shell.openProject).not.toHaveBeenCalled();

  openable.click();
  expect(shell.openProject).toHaveBeenCalledWith("/games/space-race");

  screen.getByRole("button", { name: "Remove old-demo from the list" }).click();
  await vi.waitFor(() => expect(projects.forget).toHaveBeenCalledWith("/games/old-demo"));
  await vi.waitFor(() => expect(screen.queryByRole("button", { name: /^old-demo/ })).toBeNull());
});

test("when there is no openable recent Project, initial focus lands on New Project…", async () => {
  const shell = makeShell();
  const projects = makeProjects([{ path: "/games/gone", name: "gone", state: "none" }]);
  showStartScreen(document.body, { shell, projects, settings: defaultSettings() });

  const newBtn = screen.getByRole("button", { name: "New Project…" });
  await vi.waitFor(() => expect(document.activeElement).toBe(newBtn));
});

test("new Project form defaults, template selection, live preview, folder browse, Esc and focus", async () => {
  const shell = makeShell({ pickFolder: vi.fn(async () => "/other/dir") });
  const projects = makeProjects([], "/home/me/games");
  showStartScreen(document.body, { shell, projects, settings: defaultSettings() });

  const newBtn = screen.getByRole("button", { name: "New Project…" });
  await vi.waitFor(() => expect(projects.recent).toHaveBeenCalled());
  newBtn.click();

  const nameInput = (await screen.findByLabelText("Name")) as HTMLInputElement;
  const locationInput = screen.getByLabelText("Location") as HTMLInputElement;
  await vi.waitFor(() => expect(document.activeElement).toBe(nameInput));
  expect(nameInput.value).toBe("my-game");
  expect(locationInput.value).toBe("/home/me/games");
  expect(screen.getByText("Creates /home/me/games/my-game")).toBeTruthy();

  // Template radiogroup defaults to 3D, lists all built-in example templates, and switches with arrow keys.
  const radio3d = screen.getByRole("radio", { name: /^3D/ });
  const radio2d = screen.getByRole("radio", { name: /^2D/ });
  expect(screen.getByRole("radio", { name: /Virtual Geometry/ })).toBeTruthy();
  expect(screen.getByRole("radio", { name: /Real-Time GI/ })).toBeTruthy();
  expect(screen.getByRole("radio", { name: /Particles & VFX/ })).toBeTruthy();
  expect(screen.getByRole("radio", { name: /Showcase/ })).toBeTruthy();
  expect(radio3d.getAttribute("aria-checked")).toBe("true");
  expect(radio2d.getAttribute("aria-checked")).toBe("false");
  fireEvent.keyDown(radio3d, { key: "ArrowRight" });
  await vi.waitFor(() => expect(radio2d.getAttribute("aria-checked")).toBe("true"));
  expect(document.activeElement).toBe(radio2d);

  // Live preview updates as name or location changes.
  fireEvent.input(nameInput, { target: { value: "star-hop" } });
  await vi.waitFor(() => expect(screen.getByText("Creates /home/me/games/star-hop")).toBeTruthy());

  screen.getByRole("button", { name: "Browse…" }).click();
  await vi.waitFor(() => expect(locationInput.value).toBe("/other/dir"));
  expect(shell.pickFolder).toHaveBeenCalledWith({ title: "Choose Where to Create the Project" });
  expect(screen.getByText("Creates /other/dir/star-hop")).toBeTruthy();

  // Empty name or location disables Create.
  const createBtn = screen.getByRole("button", { name: "Create" }) as HTMLButtonElement;
  fireEvent.input(nameInput, { target: { value: "   " } });
  await vi.waitFor(() => expect(createBtn.disabled).toBe(true));
  fireEvent.input(nameInput, { target: { value: "star-hop" } });
  await vi.waitFor(() => expect(createBtn.disabled).toBe(false));

  // Esc cancels the form and returns focus to New Project….
  fireEvent.keyDown(nameInput, { key: "Escape" });
  await vi.waitFor(() => expect(screen.queryByLabelText("Name")).toBeNull());
  await vi.waitFor(() => expect(document.activeElement).toBe(newBtn));
});

test("new Project form shows server errors on the matching field with aria-describedby, disables while creating, and opens on success", async () => {
  let resolveCreate!: (
    value:
      | { dir: string }
      | {
          error: "bad-name" | "bad-parent" | "exists" | "bad-template" | "failed";
          message?: string;
        },
  ) => void;
  const create = vi.fn(
    () =>
      new Promise<
        | { dir: string }
        | {
            error: "bad-name" | "bad-parent" | "exists" | "bad-template" | "failed";
            message?: string;
          }
      >((r) => {
        resolveCreate = r;
      }),
  );
  const shell = makeShell();
  const projects = makeProjects([], "/home/me/games", { create });
  showStartScreen(document.body, { shell, projects, settings: defaultSettings() });
  await vi.waitFor(() => expect(projects.recent).toHaveBeenCalled());

  screen.getByRole("button", { name: "New Project…" }).click();
  const nameInput = (await screen.findByLabelText("Name")) as HTMLInputElement;
  const locationInput = screen.getByLabelText("Location") as HTMLInputElement;

  const submit = () => fireEvent.submit(nameInput.form as HTMLFormElement);

  // 1. bad-name -> under Name with aria-describedby
  submit();
  const creatingBtn = (await screen.findByRole("button", {
    name: "Creating…",
  })) as HTMLButtonElement;
  expect(creatingBtn.disabled).toBe(true);
  resolveCreate({ error: "bad-name" });
  await vi.waitFor(() => expect(screen.getByRole("button", { name: "Create" })).toBeTruthy());
  const badNameId = nameInput.getAttribute("aria-describedby");
  expect(badNameId).toBeTruthy();
  expect(document.getElementById(badNameId as string)?.textContent).toBe(
    'The name becomes a folder name: no / \\ : * ? " < > |, and no dot or space at the end.',
  );

  // 2. exists -> under Name with aria-describedby
  submit();
  resolveCreate({ error: "exists" });
  await vi.waitFor(() =>
    expect(
      document.getElementById(nameInput.getAttribute("aria-describedby") ?? "")?.textContent,
    ).toBe("A folder with this name is already there and not empty."),
  );

  // 3. bad-parent -> under Location with aria-describedby
  submit();
  resolveCreate({ error: "bad-parent" });
  await vi.waitFor(() =>
    expect(
      document.getElementById(locationInput.getAttribute("aria-describedby") ?? "")?.textContent,
    ).toBe("This folder does not exist."),
  );

  // 4. failed -> shown above the buttons
  submit();
  resolveCreate({ error: "failed", message: "EACCES" });
  await vi.waitFor(() =>
    expect(screen.getByRole("alert").textContent).toBe("Could not create the Project: EACCES"),
  );

  // 5. success -> opens the created directory
  submit();
  resolveCreate({ dir: "/home/me/games/my-game" });
  await vi.waitFor(() => expect(shell.openProject).toHaveBeenCalledWith("/home/me/games/my-game"));
  expect(create).toHaveBeenLastCalledWith({
    parent: "/home/me/games",
    name: "my-game",
    template: "3d",
  });
});

test("while creating, New Project is disabled, and a rejected create unlocks the form with an error", async () => {
  let rejectCreate!: (reason: Error) => void;
  const create = vi.fn(
    () =>
      new Promise<{ dir: string }>((_, reject) => {
        rejectCreate = reject;
      }),
  );
  const shell = makeShell();
  const projects = makeProjects([], "/home/me/games", { create });
  showStartScreen(document.body, { shell, projects, settings: defaultSettings() });
  await vi.waitFor(() => expect(projects.recent).toHaveBeenCalled());

  const newBtn = screen.getByRole("button", { name: "New Project…" }) as HTMLButtonElement;
  newBtn.click();
  const nameInput = (await screen.findByLabelText("Name")) as HTMLInputElement;
  fireEvent.submit(nameInput.form as HTMLFormElement);

  await screen.findByRole("button", { name: "Creating…" });
  expect(newBtn.disabled).toBe(true);

  rejectCreate(new Error("network down"));
  await vi.waitFor(() =>
    expect(screen.getByRole("alert").textContent).toBe(
      "Could not create the Project: network down",
    ),
  );
  expect(newBtn.disabled).toBe(false);
  expect((screen.getByRole("button", { name: "Create" }) as HTMLButtonElement).disabled).toBe(
    false,
  );
});
