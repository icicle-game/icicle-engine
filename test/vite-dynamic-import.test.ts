import { fileURLToPath } from "node:url";
import { createLogger, createServer } from "vite";
import { expect, test } from "vitest";

test("a Vite dev server serves the modules that import Plugins and Executors by address without warnings", {
  timeout: 30_000,
}, async () => {
  const warnings: string[] = [];
  const customLogger = createLogger();
  customLogger.warn = (message) => void warnings.push(message);
  customLogger.warnOnce = customLogger.warn;
  const server = await createServer({
    root: fileURLToPath(new URL("..", import.meta.url)),
    configFile: false,
    customLogger,
    server: { middlewareMode: true, ws: false, watch: null },
    optimizeDeps: { noDiscovery: true },
  });
  try {
    await server.transformRequest("/packages/core/src/plugin.ts");
    await server.transformRequest("/packages/core/src/executor.ts");
  } finally {
    await server.close();
  }
  expect(warnings).toEqual([]);
});
