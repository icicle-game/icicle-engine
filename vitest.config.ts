import { defineConfig, type ViteUserConfig } from "vitest/config";

const config: ViteUserConfig = defineConfig({
  test: {
    projects: [
      {
        test: {
          name: "unit",
          environment: "node",
          include: ["packages/*/src/**/*.test.ts", "test/**/*.test.ts"],
          exclude: ["**/*.gpu.test.ts", "**/*.browser.test.ts"],
        },
      },
      {
        test: {
          name: "gpu-node",
          environment: "node",
          // A native Dawn crash takes down one child process, not the runner.
          pool: "forks",
          include: ["packages/*/src/**/*.gpu.test.ts", "test/**/*.gpu.test.ts"],
          setupFiles: ["test/setup/gpu-node.ts"],
        },
      },
    ],
  },
});

export default config;
