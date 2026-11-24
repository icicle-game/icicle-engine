import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { expect, onTestFinished, test } from "vitest";
import { editorUrl, projectArg } from "./open-project.ts";

test("in development the first argument after the main file is the Project; switches anywhere are skipped", () => {
  const argv = ["/x/electron", "--no-sandbox", "src/electron-main.ts", "--lang=en-US", "/p/game"];
  expect(projectArg(argv, true, "/cwd")).toBe("/p/game");
  expect(projectArg(["/x/electron", "src/electron-main.ts", "--"], true, "/cwd")).toBeUndefined();
});

test("packaged, the first argument that is no switch is the Project", () => {
  expect(projectArg(["/opt/icicle-editor", "--no-sandbox", "/p/game", "/q"], undefined, "/c")).toBe(
    "/p/game",
  );
  expect(projectArg(["/opt/icicle-editor", "--no-sandbox"], undefined, "/c")).toBeUndefined();
});

test("a relative Project is taken from the given directory", () => {
  expect(projectArg(["/opt/icicle-editor", "../game"], undefined, "/home/me/work")).toBe(
    "/home/me/game",
  );
});

test("a file given as the Project opens the directory it is in", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-project-arg-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  await writeFile(join(dir, "notes.txt"), "{}");
  expect(projectArg(["/opt/icicle-editor", "notes.txt"], undefined, dir)).toBe(dir);
  expect(projectArg(["/opt/icicle-editor", "."], undefined, dir)).toBe(dir);
});

test("the Editor page of a Project carries the test query alone", () => {
  expect(editorUrl("http://127.0.0.1:4000", undefined, "")).toBe(
    "http://127.0.0.1:4000/__icicle/editor/",
  );
  expect(editorUrl("http://127.0.0.1:4000", undefined, "record&locale=en-US")).toBe(
    "http://127.0.0.1:4000/__icicle/editor/?record&locale=en-US",
  );
});

test("the start screen says why it shows in place of a Project", () => {
  const origin = "http://127.0.0.1:4000";
  expect(editorUrl(origin, {}, "")).toBe(`${origin}/__icicle/editor/?start`);
  expect(editorUrl(origin, { error: "not-a-project", path: "/a b/c&d" }, "locale=en-US")).toBe(
    `${origin}/__icicle/editor/?start&error=not-a-project&path=%2Fa%20b%2Fc%26d&locale=en-US`,
  );
  expect(editorUrl(origin, { error: "old-project", path: "/p" }, "")).toBe(
    `${origin}/__icicle/editor/?start&error=old-project&path=%2Fp`,
  );
  expect(editorUrl(origin, { error: "server-exited", code: 1 }, "")).toBe(
    `${origin}/__icicle/editor/?start&error=server-exited&code=1`,
  );
});
