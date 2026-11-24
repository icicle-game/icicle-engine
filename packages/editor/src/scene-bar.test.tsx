import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { ScenePrompts } from "./scene-bar.tsx";
import { state } from "./state.ts";

afterEach(cleanup);

/** A Session of the Scene file `path` with an undo conflict, enough for the prompts. */
function session(path: string, conflict: string) {
  const open = vi.fn(async () => {});
  const s = {
    scene: { path: () => path, open, create: vi.fn(async () => {}) },
    undo: { conflict: () => ({ error: conflict }), clear: vi.fn(), resolve: vi.fn() },
    report: vi.fn(),
  } as unknown as Session;
  return { s, open };
}

test("during Play the recovery prompt reverts the Edit App's World, and the undo conflict is the Play App's", async () => {
  const edit = session("main.scene.json", "edit conflict");
  const play = session("play.scene.json", "play conflict");
  const recovering = state(true);
  render(() => (
    <ScenePrompts apps={{ session: () => play.s, edit: () => edit.s }} recovering={recovering} />
  ));
  expect(screen.getByText("play conflict")).toBeTruthy();
  expect(screen.queryByText("edit conflict")).toBeNull();

  fireEvent.click(screen.getByRole("button", { name: "Revert to File" }));
  await vi.waitFor(() => expect(edit.open).toHaveBeenCalledWith("main.scene.json"));
  expect(play.open).not.toHaveBeenCalled();
  flush();
  expect(recovering.get()).toBe(false);
});
