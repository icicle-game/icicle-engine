import { expect, test } from "vitest";
import { commands } from "vitest/browser";
import type { ProjectRun } from "./project-page/main.ts";

declare module "vitest/browser" {
  interface BrowserCommands {
    runProjectPage(serve: "dev" | "build", csp?: string): Promise<ProjectRun>;
  }
}

// Each run builds or cold-starts a server and starts two Apps, each with its Task Pool Workers;
// on a machine the rest of the suite loads, that takes over a minute.
const timeout = 180_000;

test("a production build of a Project starts its Edit App from its Project Manifest, and its Play App steps to the same World Hash as on the dev server", {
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

test("when the page's Content Security Policy forbids data: imports, the App still starts and its log warns of it; when it forbids compiling Wasm, the error says what it lacks", {
  timeout,
}, async () => {
  const { warnings } = await commands.runProjectPage(
    "build",
    "script-src 'self' 'wasm-unsafe-eval'",
  );
  expect(warnings).toEqual([expect.stringContaining("data:")]);
  await expect(commands.runProjectPage("build", "script-src 'self'")).rejects.toThrow(
    "must have 'wasm-unsafe-eval' in its script-src",
  );
});
