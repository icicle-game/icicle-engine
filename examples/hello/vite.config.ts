import { icicle } from "@icicle-engine/vite";
import { defineConfig, type UserConfig } from "vite";

const config: UserConfig = defineConfig({
  plugins: [icicle()],
  server: { forwardConsole: true },
});

export default config;
