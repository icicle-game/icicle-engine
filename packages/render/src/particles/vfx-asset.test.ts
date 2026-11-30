import {
  assetReferrers,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  parseToml,
  serveInspection,
  tomlText,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { RenderAssetsPlugin, VfxAssetKind } from "../extract/asset-kinds.ts";
import {
  bakeColorCurve,
  bakeSizeCurve,
  MAX_VFX_CURVE_STOPS,
  readVfxEffect,
  type VfxEffect,
  VfxError,
  vfxJsonSchema,
  writeVfxEffect,
} from "./vfx-asset.ts";

const sampleToml = `
format = "icicle.vfx@1"
boundsHalfExtent = [3.0, 3.0, 3.0]

[[emitters]]
name = "sparks"
capacity = 512
simulationSpace = "world"
duration = 2.0
looping = true
startDelay = 0.0
prewarm = false

[emitters.spawn]
rate = 60.0

[[emitters.spawn.bursts]]
time = 0.0
count = 16
cycles = 1
interval = 0.5

[emitters.shape]
kind = "cone"
radius = 0.25
angle = 0.45
thickness = 1.0

[emitters.init]
lifetime = [0.4, 0.9]
speed = [3.0, 7.5]
velocityBias = [0.0, 1.5, 0.0]
size = [0.06, 0.14]
rotation = [0.0, 6.283185]
angularVelocity = [-3.0, 3.0]
color = [1.0, 0.85, 0.4, 1.0]
colorB = [1.0, 0.45, 0.1, 1.0]
flipbookFrame = [0, 3]

[emitters.update]
gravity = [0.0, -9.8, 0.0]
drag = 1.2
alignToVelocity = true
sizeOverLife = [[0.0, 1.0], [0.7, 0.6], [1.0, 0.0]]
colorOverLife = [[0.0, 2.5, 1.8, 0.6, 1.0], [1.0, 0.3, 0.05, 0.0, 0.0]]

[emitters.update.turbulence]
strength = 2.0
frequency = 1.5
scrollSpeed = 0.8

[emitters.update.localForce]
kind = "vortex"
axis = [0.0, 1.0, 0.0]
strength = 4.0
falloff = 1.0

[emitters.update.collision]
mode = "plane"
planeNormal = [0.0, 1.0, 0.0]
planeDistance = 0.0
bounce = 0.5
friction = 0.2
killOnHit = false

[emitters.render]
mode = "stretchedBillboard"
blend = "additive"
texture = "icicle.texture:vfx/spark.png"
flipbook = [2, 2]
softParticleFade = 0.35
lit = false
sortMode = "none"
velocityStretch = 0.12
minStretchLength = 0.05

[[emitters]]
name = "impact_smoke"
capacity = 256
duration = 2.0
looping = true

[emitters.spawn]
rate = 0.0
subEmitter = { source = 0, trigger = "onCollision", count = 2, inheritVelocity = 0.2, inheritColor = false }

[emitters.render]
mode = "billboard"
blend = "premultiplied"
texture = "icicle.texture:vfx/smoke.png"
lit = true
sortMode = "byDistance"
`;

test("readVfxEffect parses multi-emitter TOML, fills defaults, and round-trips canonically", () => {
  const effect = readVfxEffect(parseToml(sampleToml));
  expect(effect.format).toBe("icicle.vfx@1");
  expect(effect.boundsHalfExtent).toEqual([3, 3, 3]);
  expect(effect.emitters).toHaveLength(2);
  expect(effect.emitters[0]?.name).toBe("sparks");
  expect(effect.emitters[0]?.topoDepth).toBe(0);
  expect(effect.emitters[1]?.name).toBe("impact_smoke");
  expect(effect.emitters[1]?.topoDepth).toBe(1);
  expect(effect.emitters[1]?.render.lit).toBe(true);
  expect(effect.topoOrder).toEqual([0, 1]);

  const json = writeVfxEffect(effect);
  const tomlA = tomlText(json, vfxJsonSchema);
  expect(tomlA).toContain("[[emitters]]");
  expect(tomlA).toContain("[[emitters.spawn.bursts]]");

  const reparsed = readVfxEffect(parseToml(tomlA));
  expect(reparsed).toEqual(effect);
  expect(tomlText(writeVfxEffect(reparsed), vfxJsonSchema)).toBe(tomlA);
});

test("readVfxEffect accepts string lit modes and normalizes to boolean", () => {
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      { name: "a", render: { lit: "lit" } },
      { name: "b", render: { lit: "unlit" } },
    ],
  });
  expect(effect.emitters[0]?.render.lit).toBe(true);
  expect(effect.emitters[1]?.render.lit).toBe(false);
});

test("readVfxEffect rejects sub-emitter cycles, self-loops, and out-of-range sources", () => {
  expect(() =>
    readVfxEffect({
      format: "icicle.vfx@1",
      emitters: [
        { name: "self", spawn: { subEmitter: { source: 0, trigger: "onDeath", count: 1 } } },
      ],
    }),
  ).toThrow(VfxError);

  expect(() =>
    readVfxEffect({
      format: "icicle.vfx@1",
      emitters: [
        { name: "a", spawn: { subEmitter: { source: 1, trigger: "onDeath", count: 2 } } },
        { name: "b", spawn: { subEmitter: { source: 0, trigger: "onCollision", count: 2 } } },
      ],
    }),
  ).toThrow(/cycle/i);

  expect(() =>
    readVfxEffect({
      format: "icicle.vfx@1",
      emitters: [{ name: "a", spawn: { subEmitter: { source: 5, trigger: "onDeath", count: 1 } } }],
    }),
  ).toThrow(VfxError);
});

test("readVfxEffect validates topological depth for multi-level DAG cascades", () => {
  const effect = readVfxEffect({
    format: "icicle.vfx@1",
    emitters: [
      { name: "smoke", spawn: { subEmitter: { source: 1, trigger: "onDeath", count: 1 } } },
      { name: "burst", spawn: { subEmitter: { source: 2, trigger: "onCollision", count: 4 } } },
      { name: "rocket", spawn: { rate: 1 } },
    ],
  });
  expect(effect.topoOrder).toEqual([2, 1, 0]);
  expect(effect.emitters[2]?.topoDepth).toBe(0);
  expect(effect.emitters[1]?.topoDepth).toBe(1);
  expect(effect.emitters[0]?.topoDepth).toBe(2);
});

test("readVfxEffect enforces curve stop limits, monotonic time, and mesh requirement", () => {
  expect(() =>
    readVfxEffect({
      format: "icicle.vfx@1",
      emitters: [
        {
          name: "too_many",
          update: {
            sizeOverLife: Array.from({ length: 9 }, (_, i) => [i / 8, 1]),
          },
        },
      ],
    }),
  ).toThrow(VfxError);

  expect(() =>
    readVfxEffect({
      format: "icicle.vfx@1",
      emitters: [
        {
          name: "unsorted",
          update: {
            colorOverLife: [
              [0.6, 1, 1, 1, 1],
              [0.2, 0, 0, 0, 0],
            ],
          },
        },
      ],
    }),
  ).toThrow(VfxError);

  expect(() =>
    readVfxEffect({
      format: "icicle.vfx@1",
      emitters: [{ name: "shard", render: { mode: "mesh" } }],
    }),
  ).toThrow(VfxError);
});

test("curve bakers pad stops to fixed 8-stop arrays with identity defaults when empty", () => {
  const emptySize = bakeSizeCurve([]);
  expect(emptySize.count).toBe(1);
  expect(emptySize.stops).toHaveLength(MAX_VFX_CURVE_STOPS);
  expect(emptySize.stops[0]).toEqual([0, 1]);

  const size = bakeSizeCurve([
    [0, 0.5],
    [1, 2.0],
  ]);
  expect(size.count).toBe(2);
  expect(size.stops[0]).toEqual([0, 0.5]);
  expect(size.stops[1]).toEqual([1, 2.0]);
  expect(size.stops[7]).toEqual([1, 2.0]);

  const emptyColor = bakeColorCurve([]);
  expect(emptyColor.count).toBe(1);
  expect(emptyColor.stops).toHaveLength(MAX_VFX_CURVE_STOPS);
  expect(emptyColor.stops[0]).toEqual([0, 1, 1, 1, 1]);

  const color = bakeColorCurve([
    [0, 2, 1, 0.5, 1],
    [1, 0, 0, 0, 0],
  ]);
  expect(color.count).toBe(2);
  expect(color.stops[7]).toEqual([1, 0, 0, 0, 0]);
});

test("VfxAssetKind integrates with asset loading, dependencies, authoring, broken_refs and preview", async () => {
  const source = memoryAssetSource("acme.files", {
    "vfx/fire.vfx.toml": sampleToml,
    "vfx/spark.png": new Uint8Array([1, 2, 3]),
  });
  const acme = definePlugin({
    name: "acme",
    requires: [RenderAssetsPlugin],
    register: [source],
  });
  const app = createApp({ plugins: [InspectionPlugin, acme] });
  await app.start();

  const handle = app.assets.load("icicle.vfx:vfx/fire.vfx.toml");
  await app.assets.settled();
  app.step(0);

  const loaded = app.assets.get(handle) as Optional<VfxEffect>;
  expect(loaded?.emitters).toHaveLength(2);
  expect(VfxAssetKind.extensions).toEqual([".vfx.toml"]);

  // Texture references declared in emitters are tracked as asset dependencies.
  const sparkTex = app.assets.load("icicle.texture:vfx/spark.png");
  expect(assetReferrers(app.world, sparkTex)).toEqual([{ asset: "icicle.vfx:vfx/fire.vfx.toml" }]);

  // asset.write writes canonical TOML through VfxAssetKind.author and asset.broken_refs scans it.
  const client = createInspectionClient(serveInspection(app));
  await client.call("asset.write", {
    path: "vfx/burst.vfx.toml",
    json: {
      format: "icicle.vfx@1",
      emitters: [
        {
          name: "pop",
          capacity: 64,
          render: {
            mode: "mesh",
            mesh: "icicle.mesh:missing.mesh",
          },
        },
      ],
    },
  });
  const writtenText = new TextDecoder().decode(await source.read("vfx/burst.vfx.toml"));
  expect(writtenText).toContain('format = "icicle.vfx@1"');
  expect(writtenText).toContain("[[emitters]]");

  const broken = await client.call("asset.broken_refs", {});
  expect(broken.broken.some((b) => b.ref === "icicle.mesh:missing.mesh")).toBe(true);

  // asset.move rewrites references inside .vfx.toml documents.
  const moveRes = await client.call("asset.move", {
    from: "vfx/spark.png",
    to: "textures/spark.png",
  });
  expect(moveRes.rewritten).toContain("vfx/fire.vfx.toml");
  expect(new TextDecoder().decode(await source.read("vfx/fire.vfx.toml"))).toContain(
    "icicle.texture:textures/spark.png",
  );

  // AssetPreview updates an asset in memory without writing to disk.
  await client.call("asset.preview", {
    ref: "icicle.vfx:vfx/fire.vfx.toml",
    json: {
      format: "icicle.vfx@1",
      emitters: [{ name: "preview_only", capacity: 32 }],
    },
  });
  await app.assets.settled();
  app.step(0);
  expect((app.assets.get(handle) as Optional<VfxEffect>)?.emitters[0]?.name).toBe("preview_only");

  await app.dispose();
});

test("asset.info shows a ready VFX Effect's canonical JSON, defaults filled in", async () => {
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "acme",
        requires: [RenderAssetsPlugin],
        register: [
          memoryAssetSource("acme.files", {
            "vfx/puff.vfx.toml": 'format = "icicle.vfx@1"\n[[emitters]]\nname = "puff"\n',
          }),
        ],
      }),
    ],
  });
  await app.start();
  app.assets.load("icicle.vfx:vfx/puff.vfx.toml");
  await app.assets.settled();
  app.step(0);
  const client = createInspectionClient(serveInspection(app));
  const { details } = await client.call("asset.info", { ref: "icicle.vfx:vfx/puff.vfx.toml" });
  expect(details).toMatchObject({
    format: "icicle.vfx@1",
    emitters: [{ name: "puff", capacity: 256, spawn: { rate: 10 }, shape: { kind: "point" } }],
  });
  await app.dispose();
});
