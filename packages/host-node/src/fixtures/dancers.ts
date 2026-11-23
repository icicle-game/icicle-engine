import {
  AnimationPlayer,
  AnimationPlugin,
  AnimationTarget,
  AssetSourceKind,
  AssetsResource,
  ChildOf,
  commands,
  definePlugin,
  encodeAnimationClip,
  MorphWeights,
  memoryAssetSource,
  type Plugin,
  res,
  Startup,
  system,
  Transform,
  targetId,
} from "@icicle-engine/core";

/** Players crossfading two clips over many Chunks of targets, which bind to them up the Hierarchy. */
const [HIPS, SPINE, FACE] = ["Hips", "Hips/Spine", "Face"].map(targetId) as [
  number,
  number,
  number,
];
const quarter = [0, 0, Math.SQRT1_2, Math.SQRT1_2];

const walk = encodeAnimationClip({
  channels: [
    { target: HIPS, path: "translation", times: [0, 0.4, 1], values: [0, 0, 0, 1, 2, 0, 0, 0, 3] },
    { target: SPINE, path: "rotation", times: [0, 1], values: [0, 0, 0, 1, ...quarter] },
    { target: FACE, path: "morphWeights", times: [0, 0.7], values: [0, 1, 1, 0.25] },
  ],
});
const wave = encodeAnimationClip({
  channels: [
    {
      target: SPINE,
      path: "rotation",
      interpolation: "cubicSpline",
      times: [0, 2],
      values: [0, 0, 0, 0, ...quarter, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0],
    },
    {
      target: HIPS,
      path: "scale",
      interpolation: "step",
      times: [0, 1],
      values: [1, 1, 1, 2, 2, 2],
    },
  ],
});

/** What the walk is reloaded as: longer strides, and the spine turning the other way. */
export const strideClip: Uint8Array = encodeAnimationClip({
  channels: [
    {
      target: HIPS,
      path: "translation",
      times: [0, 0.6, 1.2],
      values: [0, 0, 0, 3, 1, 0, 0, 0, 5],
    },
    { target: SPINE, path: "rotation", times: [0, 1.2], values: [0, 0, 0, 1, 0, 0, -0.6, 0.8] },
  ],
});

const seed = system(
  "dancers.seed",
  { assets: res(AssetsResource), cmd: commands() },
  ({ assets, cmd }) => {
    const clips = ["walk.clip", "wave.clip"].map((f) => assets.load(`icicle.animationClip:${f}`));
    for (let i = 0; i < 400; i++) {
      const player = cmd.spawn([
        AnimationPlayer,
        {
          clip: [clips[0] as number, clips[1] as number, 0, 0],
          time: [i * 0.01, 0, 0, 0],
          speed: [0.5 + (i % 7) / 7, 1, 1, 1],
          weight: [1, 0, 0, 0],
          weightRate: [-0.5, 0.5, 0, 0],
          mode: ["loop", i % 2 === 0 ? "once" : "loop", "loop", "loop"],
        },
      ]);
      const hips = cmd.spawn([Transform], [AnimationTarget, { id: HIPS }]);
      cmd.insert(hips, ChildOf, { parent: player });
      const spine = cmd.spawn([Transform], [AnimationTarget, { id: SPINE }]);
      cmd.insert(spine, ChildOf, { parent: hips });
      const face = cmd.spawn([MorphWeights], [AnimationTarget, { id: FACE }]);
      cmd.insert(face, ChildOf, { parent: hips });
    }
  },
);

export const DancersPlugin: Plugin = definePlugin({
  name: "dancers",
  requires: [AnimationPlugin],
  build(app) {
    app
      .add(
        AssetSourceKind,
        memoryAssetSource("dancers.clips", { "walk.clip": walk, "wave.clip": wave }),
      )
      .addSystems(Startup, [seed]);
  },
});
