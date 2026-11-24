import { screen } from "@solidjs/testing-library";
import { afterEach, expect, test, vi } from "vitest";
import type { UserFileStore } from "../user-files.ts";
import { type StartShell, showStartScreen } from "./start-screen.tsx";

const noFiles: UserFileStore = { load: async () => undefined, save: async () => {} };

afterEach(() => {
  document.body.replaceChildren();
  document.documentElement.removeAttribute("data-theme");
});

test("Open Project… picks a Project Manifest in the Shell's dialog and opens its directory", async () => {
  const shell: StartShell = {
    pickProject: vi.fn(async () => "/games/space-race"),
    openProject: vi.fn(async () => {}),
  };
  showStartScreen(document.body, { shell, userFiles: noFiles });
  expect(screen.getByRole("heading").textContent).toBe("icicle editor");
  screen.getByRole("button", { name: "Open Project…" }).click();
  await vi.waitFor(() => expect(shell.openProject).toHaveBeenCalledWith("/games/space-race"));
  expect(shell.pickProject).toHaveBeenCalledWith({
    title: "Open Project",
    filterName: "icicle Project",
  });
});

test("a dialog the user cancels opens nothing", async () => {
  const shell: StartShell = {
    pickProject: vi.fn(async () => undefined),
    openProject: vi.fn(async () => {}),
  };
  showStartScreen(document.body, { shell, userFiles: noFiles });
  screen.getByRole("button", { name: "Open Project…" }).click();
  await vi.waitFor(() => expect(shell.pickProject).toHaveBeenCalled());
  await Promise.resolve();
  expect(shell.openProject).not.toHaveBeenCalled();
});

test("without a Shell there is no Open Project… button", () => {
  showStartScreen(document.body, { userFiles: noFiles });
  expect(screen.getByRole("heading").textContent).toBe("icicle editor");
  expect(screen.queryByRole("button")).toBeNull();
  expect(screen.queryByRole("alert")).toBeNull();
});

test("the start screen says why it shows in place of a Project", () => {
  showStartScreen(document.body, {
    userFiles: noFiles,
    error: { error: "not-a-project", path: "/home/me/notes" },
  });
  expect(screen.getByRole("alert").textContent).toBe(
    "/home/me/notes is not a Project: it has no Project Manifest.",
  );
  document.body.replaceChildren();

  showStartScreen(document.body, {
    userFiles: noFiles,
    error: { error: "server-exited", code: 1 },
  });
  expect(screen.getByRole("alert").textContent).toBe(
    "The Project's dev server stopped (exit code 1).",
  );
  document.body.replaceChildren();

  showStartScreen(document.body, {
    userFiles: noFiles,
    error: { error: "old-project", path: "/home/me/old-demo" },
  });
  expect(screen.getByRole("alert").textContent).toBe(
    '/home/me/old-demo is a Project in an older format. Run icicle migrate "/home/me/old-demo", then open it again.',
  );
});

test("the start screen shows the theme the user chose, and tells the Shell", async () => {
  const setTheme = vi.fn();
  const userFiles: UserFileStore = { load: async () => 'theme = "light"\n', save: async () => {} };
  showStartScreen(document.body, { userFiles, setTheme });
  await vi.waitFor(() => expect(document.documentElement.dataset.theme).toBe("light"));
  expect(setTheme).toHaveBeenCalledWith("light");
});
