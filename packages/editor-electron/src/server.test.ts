import { fileURLToPath } from "node:url";
import { expect, test } from "vitest";
import { serveProject } from "./server.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));

test("the Project's dev server serves the Editor page cross-origin isolated, with its modules", async () => {
  const server = await serveProject(project);
  try {
    const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
    const page = await fetch(`${base}/__icicle/editor/`);
    expect(page.status).toBe(200);
    expect(page.headers.get("cross-origin-opener-policy")).toBe("same-origin");
    expect(page.headers.get("cross-origin-embedder-policy")).toBe("require-corp");
    expect(await page.text()).toContain('src="./main.ts"');
    const main = await fetch(`${base}/__icicle/editor/main.ts`);
    expect(main.status).toBe(200);
    expect(await main.text()).toContain("startEditor");
  } finally {
    await server.close();
  }
});
