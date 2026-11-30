import { AppBuildError, createApp, type JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { ParticlePlugin } from "./particles.ts";

const build = (config: JsonObject) =>
  createApp({ plugins: [ParticlePlugin], configure: { "icicle.particles": config } });

test("the particle arena's Residency Budget is a whole number of bytes, none by default", () => {
  expect(() => build({})).not.toThrow();
  expect(() => build({ budget: 1 << 20 })).not.toThrow();
  let error: unknown;
  try {
    build({ budget: -1 });
  } catch (e) {
    error = e;
  }
  expect(error).toBeInstanceOf(AppBuildError);
  expect((error as AppBuildError).issues.map((i) => [i.code, i.message])).toEqual([
    [
      "plugin/config-invalid",
      'Config of Plugin "icicle.particles" is invalid: budget must be a whole number of bytes >= 0.',
    ],
  ]);
});
