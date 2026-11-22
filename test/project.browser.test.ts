import { expect, test } from "vitest";
import { commands } from "vitest/browser";
import type { ProjectRun } from "./project-page/main.ts";

declare module "vitest/browser" {
  interface BrowserCommands {
    runProjectPage(serve: "dev" | "build", csp?: string): Promise<ProjectRun>;
  }
}

// Each run builds or cold-starts a server and starts an App that renders; slow on a CI runner.
const timeout = 120_000;

test("a production build of a Project starts its Edit App from icicle.json, and its Play App steps to the same World Hash as on the dev server", {
  timeout,
}, async () => {
  const dev = await commands.runProjectPage("dev");
  expect(dev.x).toBeGreaterThan(0);
  expect(dev.warnings).toEqual([]);
  const built = await commands.runProjectPage("build");
  expect(built.worldHash).toBe(dev.worldHash);
  expect(built.x).toBe(dev.x);
  expect(built.warnings).toEqual([]);
});

test("when the page's Content Security Policy forbids data: imports and compiling Wasm, the App still starts and its log warns of each", {
  timeout,
}, async () => {
  const { warnings } = await commands.runProjectPage("build", "script-src 'self'");
  expect(warnings).toEqual([
    expect.stringContaining("data:"),
    expect.stringContaining("'wasm-unsafe-eval'"),
  ]);
});
