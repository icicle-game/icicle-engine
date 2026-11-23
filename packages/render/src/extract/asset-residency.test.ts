import { AppBuildError, createApp, type JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { AssetResidencyPlugin } from "./asset-residency.ts";

/** The build issues of an App configuring AssetResidencyPlugin with `config`. */
function issues(config: JsonObject) {
  try {
    createApp({
      plugins: [AssetResidencyPlugin],
      configure: { "icicle.assetResidency": config },
    });
  } catch (error) {
    if (error instanceof AppBuildError) return error.issues.map((i) => [i.code, i.message]);
    throw error;
  }
  return [];
}

test("budgets keyed by Texture Page Group and the Geometry Pool build", () => {
  expect(
    issues({
      budgets: {
        "wrap/rgba8unorm-srgb/2048": 22369620,
        "atlas/rgba8unorm-srgb/2048": 0,
        geometry: 1 << 20,
      },
    }),
  ).toEqual([]);
});

test("a budget for no Texture Page Group, a negative budget or an unknown config key fails the build at its path", () => {
  const invalid = (path: string, why: string) => [
    [
      "plugin/config-invalid",
      `Config of Plugin "icicle.assetResidency" is invalid: ${path} ${why}.`,
    ],
  ];
  expect(issues({ budgets: { "wrap/rgba8unorm-srgb/4096": 1 } })).toEqual(
    invalid("budgets.wrap/rgba8unorm-srgb/4096", "is not a known property"),
  );
  expect(issues({ budgets: { geometry: -1 } })).toEqual(
    invalid("budgets.geometry", "must be a whole number of bytes >= 0"),
  );
  expect(issues({ budgets: { "wrap/rgba8unorm/256": 1.5 } })).toEqual(
    invalid("budgets.wrap/rgba8unorm/256", "must be a whole number of bytes >= 0"),
  );
  expect(issues({ budget: {} })).toEqual(invalid("budget", "is not a known property"));
});
