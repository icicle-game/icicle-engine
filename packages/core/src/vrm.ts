import type { Nullable, Optional } from "@icicle-engine/types";
import {
  AnimationPlugin,
  AnimationTarget,
  MorphWeights,
  readyInstance,
  targetId,
} from "./animation.ts";
import {
  type AssetContext,
  type AssetHandle,
  type AssetKind,
  AssetKindKind,
  type AssetStore,
  AssetsResource,
  asset,
} from "./asset.ts";
import {
  animatable,
  array,
  bounds,
  type Component,
  ComponentKind,
  component,
  type Entity,
  entity,
  enumOf,
  type Field,
  f32,
  slider,
  type Tuple,
  vec3f,
} from "./component.ts";
import { hash64 } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import { type InspectionMethod, InspectionMethodKind } from "./inspection-method.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import {
  type ExpressionLayer,
  livePreview,
  previewOf,
  previews,
  repose,
} from "./pose-preview-state.ts";
import {
  type ExpressionState,
  IcicleError,
  type InspectionMethods,
  type JsonObject,
} from "./protocol-client.ts";
import { query, read, write } from "./query.ts";
import { spawnSceneInstances } from "./scene-instance.ts";
import { First, PostUpdate } from "./schedule.ts";
import { schema } from "./schema.ts";
import {
  SpringChain,
  SpringCollider,
  SpringColliderWorld,
  SpringJoint,
  springBoneSystems,
} from "./spring-bone.ts";
import { commands, hierarchy, res, type System, system } from "./system.ts";
import {
  GlobalTransform,
  globalMatrix,
  multiplyRotations,
  POSE,
  placeSubtree,
  Transform,
} from "./transform.ts";
import type { World } from "./world.ts";
import { entityRef, resolveEntity } from "./world-methods.ts";

/** The preset Expressions, in the order of the VRM 1.0 schema; they take the first Expression indices. */
const PRESETS = [
  "happy",
  "angry",
  "sad",
  "relaxed",
  "surprised",
  "aa",
  "ih",
  "ou",
  "ee",
  "oh",
  "blink",
  "blinkLeft",
  "blinkRight",
  "lookUp",
  "lookDown",
  "lookLeft",
  "lookRight",
  "neutral",
] as const;
const MAX_EXPRESSIONS = 128;

/** The procedural kinds an Expression's overrides act on, and the presets of each. */
const KINDS = {
  overrideMouth: ["aa", "ih", "ou", "ee", "oh"],
  overrideBlink: ["blink", "blinkLeft", "blinkRight"],
  overrideLookAt: ["lookUp", "lookDown", "lookLeft", "lookRight"],
} as const;
type Override = "none" | "block" | "blend";
type OverrideKey = keyof typeof KINDS;

/** One Expression of an `icicle.vrm` Asset; a node is the Target Id of its Animation Target. */
export interface VrmExpression {
  readonly name: string;
  readonly isBinary: boolean;
  readonly overrideMouth: Override;
  readonly overrideBlink: Override;
  readonly overrideLookAt: Override;
  readonly morphTargetBinds: readonly { node: number; index: number; weight: number }[];
  /** `material` is the bound Material's reference. */
  readonly materialColorBinds: readonly MaterialColorBind[];
  /** `material` is the bound Material's reference. */
  readonly textureTransformBinds: readonly TextureTransformBind[];
}

/** The Material values a Material color bind can set, as VRM 1.0 names them. */
const COLOR_TYPES = [
  "color",
  "emissionColor",
  "shadeColor",
  "matcapColor",
  "rimColor",
  "outlineColor",
] as const;

/** Moves one color of a Material toward `targetValue` by its Expression's weight. */
export interface MaterialColorBind {
  readonly material: string;
  readonly type: (typeof COLOR_TYPES)[number];
  readonly targetValue: Tuple<number, 4>;
}

/** Moves the UV scale and offset of a Material's UV-sampled textures toward these by its Expression's weight. */
export interface TextureTransformBind {
  readonly material: string;
  readonly scale: Tuple<number, 2>;
  readonly offset: Tuple<number, 2>;
}

/** The data of an `icicle.vrm` Asset: a VRM 1.0 model's definitions, nodes named by Target Id. */
export interface Vrm {
  /** By index into `icicle.vrm.Expressions.weights`: the 18 presets, then custom ones in file order. */
  readonly expressions: readonly VrmExpression[];
  /** The Target Id of each humanoid bone's node, by bone name. */
  readonly humanoid: Readonly<Record<string, number>>;
  readonly lookAt: VrmLookAt;
  /** Static rotation bases baked by the Importer, absent in older assets. */
  readonly lookAtRest?: LookAtRest;
  /** `VRMC_springBone` as in the file, its `node` and `center` fields made Target Ids. */
  readonly springBone?: JsonObject;
}

/** Turns a Look At angle in degrees into an eye angle in degrees or an Expression weight. */
export interface RangeMap {
  readonly inputMaxValue: number;
  readonly outputScale: number;
}

/** How a VRM's eyes follow a Look At target. */
export interface VrmLookAt {
  readonly type: "bone" | "expression";
  /** From the head Joint to between the eyes, in the head's space. */
  readonly offsetFromHeadBone: readonly [number, number, number];
  readonly rangeMapHorizontalInner: RangeMap;
  readonly rangeMapHorizontalOuter: RangeMap;
  readonly rangeMapVerticalDown: RangeMap;
  readonly rangeMapVerticalUp: RangeMap;
}

// biome-ignore lint/suspicious/noExplicitAny: raw VRM JSON is checked field by field.
type Raw = any;
type Rotation = Readonly<Tuple<number, 4>>;

interface EyeRest {
  readonly local: Rotation;
  readonly parent: Rotation;
}

interface LookAtRest {
  readonly head: Rotation;
  readonly leftEye: Optional<EyeRest>;
  readonly rightEye: Optional<EyeRest>;
}

const identityRotation: Rotation = [0, 0, 0, 1];
const inverseRotation = ([x, y, z, w]: Rotation): Tuple<number, 4> => [-x, -y, -z, w];

function readRotation(value: unknown): Optional<Rotation> {
  if (!Array.isArray(value) || value.length !== 4 || !value.every(Number.isFinite)) return;
  const length = Math.hypot(...value);
  if (!length || !Number.isFinite(length)) return;
  const [x, y, z, w] = value as Tuple<number, 4>;
  return [x / length, y / length, z / length, w / length];
}

function readEyeRest(value: Raw): Optional<EyeRest> {
  const local = readRotation(value?.local);
  const parent = readRotation(value?.parent);
  return local && parent && { local, parent };
}

export const VrmKind: AssetKind<Vrm> = {
  id: "icicle.vrm",
  decode(bytes: Uint8Array, ctx: AssetContext): Vrm {
    const raw: Raw = JSON.parse(new TextDecoder().decode(bytes));
    const nodes: Nullable<string>[] = raw.nodes ?? [];
    const materials: Nullable<string>[] = raw.materials ?? [];
    const target = (node: unknown): Optional<number> => {
      const id = typeof node === "number" ? nodes[node] : undefined;
      return typeof id === "string" ? targetId(id) : undefined;
    };
    const { preset = {}, custom = {} } = raw.VRMC_vrm?.expressions ?? {};
    const names = [...PRESETS, ...Object.keys(custom).filter((n) => !PRESETS.includes(n as never))];
    if (names.length > MAX_EXPRESSIONS) {
      ctx.warn(`${names.length} Expressions; kept the first ${MAX_EXPRESSIONS}.`);
    }
    const expressions = names.slice(0, MAX_EXPRESSIONS).map((name): VrmExpression => {
      const e: Raw = preset[name] ?? (PRESETS.includes(name as never) ? {} : custom[name]);
      const override = (v: unknown): Override => (v === "block" || v === "blend" ? v : "none");
      return {
        name,
        isBinary: e.isBinary === true,
        overrideMouth: override(e.overrideMouth),
        overrideBlink: override(e.overrideBlink),
        overrideLookAt: override(e.overrideLookAt),
        morphTargetBinds: (e.morphTargetBinds ?? []).flatMap((b: Raw) => {
          const node = target(b.node);
          if (node === undefined || !(b.index >= 0 && b.index < MAX_EXPRESSIONS)) {
            ctx.warn(
              `Expression "${name}" binds Morph Target ${b.index} of node ${b.node}, which is not imported; ignored.`,
            );
            return [];
          }
          return [{ node, index: b.index, weight: b.weight ?? 0 }];
        }),
        materialColorBinds: (e.materialColorBinds ?? []).flatMap((b: Raw) => {
          const material = typeof b.material === "number" ? materials[b.material] : undefined;
          if (typeof material !== "string") {
            ctx.warn(
              `Expression "${name}" binds a ${b.type} of material ${b.material}, which is not imported; ignored.`,
            );
            return [];
          }
          if (!COLOR_TYPES.includes(b.type)) {
            ctx.warn(
              `Expression "${name}" binds a "${b.type}" of material ${b.material}, which VRM 1.0 does not define; ignored.`,
            );
            return [];
          }
          return [{ material, type: b.type, targetValue: b.targetValue ?? [0, 0, 0, 0] }];
        }),
        textureTransformBinds: (e.textureTransformBinds ?? []).flatMap((b: Raw) => {
          const material = typeof b.material === "number" ? materials[b.material] : undefined;
          if (typeof material !== "string") {
            ctx.warn(
              `Expression "${name}" binds a texture transform of material ${b.material}, which is not imported; ignored.`,
            );
            return [];
          }
          return [{ material, scale: b.scale ?? [1, 1], offset: b.offset ?? [0, 0] }];
        }),
      };
    });
    const humanoid: Record<string, number> = {};
    for (const [bone, b] of Object.entries<Raw>(raw.VRMC_vrm?.humanoid?.humanBones ?? {})) {
      const node = target(b?.node);
      if (node !== undefined) humanoid[bone] = node;
    }
    const l: Raw = raw.VRMC_vrm?.lookAt ?? {};
    const type = l.type === "expression" ? "expression" : "bone";
    // shortcut: unspecified range maps take 90° to 10° (bone) or to weight 1 (expression), as common implementations do.
    const range = (r: Raw): RangeMap => ({
      inputMaxValue: r?.inputMaxValue ?? 90,
      outputScale: r?.outputScale ?? (type === "bone" ? 10 : 1),
    });
    const lookAt: VrmLookAt = {
      type,
      offsetFromHeadBone: l.offsetFromHeadBone ?? [0, 0, 0],
      rangeMapHorizontalInner: range(l.rangeMapHorizontalInner),
      rangeMapHorizontalOuter: range(l.rangeMapHorizontalOuter),
      rangeMapVerticalDown: range(l.rangeMapVerticalDown),
      rangeMapVerticalUp: range(l.rangeMapVerticalUp),
    };
    const head = readRotation(raw.lookAtRest?.head);
    const lookAtRest = head && {
      head,
      leftEye: readEyeRest(raw.lookAtRest.leftEye),
      rightEye: readEyeRest(raw.lookAtRest.rightEye),
    };
    const sb: Raw = raw.VRMC_springBone;
    const groupCount = sb?.colliderGroups?.length ?? 0;
    if (groupCount > 32) {
      ctx.warn(
        `${groupCount} Spring Bone collider groups; springs collide with the first 32 only.`,
      );
    }
    const springBone = sb && {
      ...sb,
      colliders: (sb.colliders ?? []).map((c: Raw) => ({ ...c, node: target(c.node) ?? null })),
      springs: (sb.springs ?? []).map((s: Raw) => ({
        ...s,
        joints: (s.joints ?? []).map((j: Raw) => ({ ...j, node: target(j.node) ?? null })),
        ...(s.center !== undefined && { center: target(s.center) ?? null }),
      })),
    };
    return {
      expressions,
      humanoid,
      lookAt,
      ...(lookAtRest && { lookAtRest }),
      ...(springBone && { springBone }),
    };
  },
  describe: ({ expressions, humanoid, lookAt }) => ({
    expressions: expressions.map((e) => e.name),
    humanoid,
    lookAt: lookAt as unknown as JsonObject,
  }),
};

/** The weight of each Expression of a VRM root, by its index in the `icicle.vrm` Asset. */
export const Expressions: Component<{ readonly weights: Field<Tuple<number, 128>> }> = component(
  "icicle.vrm.Expressions",
  1,
  {
    weights: animatable(
      array(slider(bounds(f32, { min: 0, max: 1 }), { min: 0, max: 1 }), MAX_EXPRESSIONS),
    ),
  },
);

/** Makes its Entity the root of a VRM model: Expressions and Look At find its nodes in its subtree by Target Id. */
export const VrmModel: Component<{ readonly vrm: Field<AssetHandle> }> = component(
  "icicle.vrm.Model",
  1,
  { vrm: asset(VrmKind.id) },
  { requires: [Expressions] },
);

/**
 * The input weights of a VRM root's Expressions, by index, while the Edit Mode pose preview has an
 * Expression layer on it; the renderer blends the bound Materials by them.
 */
export const ExpressionPreview: Component<{ readonly weights: Field<Tuple<number, 128>> }> =
  component(
    "icicle.vrm.ExpressionPreview",
    1,
    { weights: array(f32, MAX_EXPRESSIONS) },
    {
      derived: true,
    },
  );

/**
 * Where a VRM root's eyes look: at `target`'s position, at `point` in world space, or `off` to
 * leave the eyes to Clips and gameplay.
 */
export const LookAt: Component<{
  readonly mode: Field<"off" | "entity" | "point">;
  readonly target: Field<Entity>;
  readonly point: Field<Tuple<number, 3>>;
}> = component("icicle.vrm.LookAt", 1, {
  mode: enumOf("off", "entity", "point"),
  target: entity,
  point: vec3f,
});

/** Sets the weight of a VRM root's preset Expression by name. */
function setExpression(
  world: World,
  root: Entity,
  name: (typeof PRESETS)[number],
  weight: number,
): void {
  const weights = [
    ...(world.get(root, Expressions)?.weights ?? new Array(MAX_EXPRESSIONS).fill(0)),
  ];
  weights[PRESETS.indexOf(name)] = weight;
  world.insert(root, Expressions, { weights: weights as Tuple<number, 128> });
}

/** Helpers that only write VRM Components. */
export const vrm: { readonly setExpression: typeof setExpression } = { setExpression };

/** Each Expression's weight after isBinary and the overrides, as VRM 1.0 evaluates them. */
export function evaluateExpressions(model: Vrm, weights: readonly number[]): number[] {
  const { expressions } = model;
  const output = expressions.map((e, i) => {
    const w = Math.min(Math.max(weights[i] ?? 0, 0), 1);
    return e.isBinary ? Number(w > 0.5) : w;
  });
  const kindOf = (name: string) =>
    (Object.keys(KINDS) as OverrideKey[]).find((k) =>
      (KINDS[k] as readonly string[]).includes(name),
    );
  const factor = { overrideMouth: 1, overrideBlink: 1, overrideLookAt: 1 };
  expressions.forEach((e, i) => {
    const w = output[i] as number;
    for (const k of Object.keys(KINDS) as OverrideKey[]) {
      // An override of the Expression's own kind does nothing.
      if (kindOf(e.name) === k) continue;
      factor[k] -= e[k] === "block" ? Number(w > 0) : e[k] === "blend" ? w : 0;
    }
  });
  return expressions.map((e, i) => {
    const k = kindOf(e.name);
    const w = (output[i] as number) * (k ? Math.max(factor[k], 0) : 1);
    // A binary Expression that is overridden at all is suppressed.
    return e.isBinary && w < 1 ? 0 : w;
  });
}

/** Indexes the Animation Targets in `root`'s subtree by Target Id. */
function targetsUnder(
  root: Entity,
  children: (e: Entity) => readonly Entity[],
  idOf: (e: Entity) => Optional<number>,
): Map<number, Entity> {
  const found = new Map<number, Entity>();
  const visit = (e: Entity) => {
    const id = idOf(e);
    if (id !== undefined && !found.has(id)) found.set(id, e);
    for (const child of children(e)) visit(child);
  };
  visit(root);
  return found;
}

/**
 * The Morph weights that Expressions with these input weights set, by node, then Morph Target
 * index: each the sum of its binds' weights times their Expressions' evaluated weights. Only the
 * bound Morph Targets are set; the others stay with Clips and gameplay.
 */
function morphBinds(model: Vrm, weights: readonly number[]): Map<number, Map<number, number>> {
  const evaluated = evaluateExpressions(model, weights);
  const sums = new Map<number, Map<number, number>>();
  model.expressions.forEach((e, i) => {
    for (const b of e.morphTargetBinds) {
      const sum = sums.get(b.node) ?? new Map<number, number>();
      sums.set(
        b.node,
        sum.set(b.index, (sum.get(b.index) ?? 0) + b.weight * (evaluated[i] as number)),
      );
    }
  });
  return sums;
}

const expressionsSystem: System = system(
  "icicle.vrm.expressions",
  {
    roots: query([read(VrmModel), read(Expressions)]),
    targets: query([read(AnimationTarget)]),
    morphs: query([write(MorphWeights)]),
    hierarchy: hierarchy(),
    assets: res(AssetsResource),
  },
  ({ roots, targets, morphs, hierarchy, assets }) => {
    roots.forEach((model, expressions, root) => {
      const data = model.vrm === 0 ? undefined : (assets.get(model.vrm) as Optional<Vrm>);
      if (!data) return;
      const nodes = targetsUnder(root, hierarchy.children, (e) => targets.get(e)?.[0].id);
      for (const [node, sum] of morphBinds(data, expressions.weights)) {
        const e = nodes.get(node);
        const row = e === undefined ? undefined : morphs.get(e);
        if (!row) continue;
        const w = row[0].weights;
        for (const [index, value] of sum) w[index] = value;
        row[0].weights = w;
      }
    });
  },
  { edit: "skip" },
);

/** A range map applied to the size of an angle in degrees. */
function mapRange(angle: number, { inputMaxValue, outputScale }: RangeMap): number {
  // A 0 input range maps any angle but 0 to the full output, without dividing by 0.
  const max = Math.max(inputMaxValue, 0.001);
  return (Math.min(Math.abs(angle), max) / max) * outputScale;
}

/** The quaternion of `yaw` degrees about Y after `pitch` degrees about X. */
function yawPitch(yaw: number, pitch: number): Tuple<number, 4> {
  const [y, p] = [(yaw * Math.PI) / 360, (pitch * Math.PI) / 360];
  const [sy, cy, sp, cp] = [Math.sin(y), Math.cos(y), Math.sin(p), Math.cos(p)];
  return [cy * sp, sy * cp, -sy * sp, cy * cp];
}

/** The bits of collider groups `groups`; a group past the 32nd has no bit. */
const groupBits = (groups: readonly number[]) =>
  groups.reduce((m, g) => (g >= 0 && g < 32 ? (m | (1 << g)) >>> 0 : m), 0);

/**
 * Gives each VRM root's subtree the Spring Bone Components its `springBone` defines, where they
 * are missing: a chain on each spring's first Joint, a Joint on each but the last, which is only
 * its Head's tail, and a child Entity per collider.
 */
const spawnSprings: System = system(
  "icicle.vrm.springBone.spawn",
  {
    roots: query([read(VrmModel)]),
    targets: query([read(AnimationTarget)]),
    joints: query([read(SpringJoint)]),
    chains: query([read(SpringChain)]),
    colliders: query([read(SpringCollider)]),
    hierarchy: hierarchy(),
    assets: res(AssetsResource),
    commands: commands(),
  },
  ({ roots, targets, joints, chains, colliders, hierarchy, assets, commands }) => {
    roots.forEach((model, root) => {
      const sb: Raw = model.vrm === 0 ? undefined : (assets.get(model.vrm) as Vrm)?.springBone;
      if (!sb) return;
      const at = targetsUnder(root, hierarchy.children, (e) => targets.get(e)?.[0].id);
      const node = (id: unknown) => (typeof id === "number" ? at.get(id) : undefined);
      const groups = (sb.colliderGroups ?? []).map((g: Raw) => g.colliders ?? []);
      // Commands apply later, so every collider of a node spawns in the same run.
      sb.colliders?.forEach((c: Raw, i: number) => {
        const e = node(c.node);
        if (e === undefined || hierarchy.children(e).some((x) => colliders.get(x))) return;
        const capsule = c.shape?.capsule;
        const shape = capsule ?? c.shape?.sphere ?? {};
        const ofCollider = groups.flatMap((g: number[], k: number) => (g.includes(i) ? [k] : []));
        commands.spawn(
          [
            SpringCollider,
            {
              model: root,
              groups: groupBits(ofCollider),
              shape: capsule ? "capsule" : "sphere",
              offset: shape.offset ?? [0, 0, 0],
              tail: capsule?.tail ?? [0, 0, 0],
              radius: shape.radius ?? 0,
            },
          ],
          [Transform],
          [ChildOf, { parent: e }],
        );
      });
      for (const s of sb.springs ?? []) {
        const list: Raw[] = s.joints ?? [];
        const nodes = list.map((j) => node(j.node));
        list.forEach((j, k) => {
          const [e, next] = [nodes[k], nodes[k + 1]];
          if (e === undefined || next === undefined || joints.get(e)) return;
          commands.insert(e, SpringJoint, {
            next,
            stiffness: j.stiffness ?? 1,
            gravityPower: j.gravityPower ?? 0,
            gravityDir: j.gravityDir ?? [0, -1, 0],
            dragForce: j.dragForce ?? 0.5,
            hitRadius: j.hitRadius ?? 0,
          });
        });
        const first = nodes[0];
        if (first === undefined || chains.get(first)) continue;
        const center = node(s.center);
        commands.insert(first, SpringChain, {
          root: first,
          model: root,
          colliderGroups: groupBits(s.colliderGroups ?? []),
          ...(center !== undefined && { space: "center", center }),
        });
      }
    });
  },
  { edit: "skip" },
);

const LOOK_UP = PRESETS.indexOf("lookUp");
const [prepareSprings, springBone] = springBoneSystems;

const lookAtSystem: System = system(
  "icicle.vrm.lookAt",
  {
    roots: query([read(VrmModel), read(LookAt), write(Expressions)]),
    targets: query([read(AnimationTarget)]),
    globals: query([read(GlobalTransform)]),
    nodes: query([write(Transform), write(GlobalTransform)]),
    parents: query([read(ChildOf)]),
    hierarchy: hierarchy(),
    assets: res(AssetsResource),
  },
  ({ roots, targets, globals, nodes, parents, hierarchy, assets }) => {
    roots.forEach((model, look, expressions, root) => {
      const data = model.vrm === 0 ? undefined : (assets.get(model.vrm) as Optional<Vrm>);
      if (!data || look.mode === "off") return;
      const at = targetsUnder(root, hierarchy.children, (e) => targets.get(e)?.[0].id);
      const head = at.get(data.humanoid.head ?? -1);
      const m = head === undefined ? undefined : globals.get(head)?.[0].matrix;
      const t = look.mode === "entity" ? globals.get(look.target)?.[0].matrix : undefined;
      const point = look.mode === "point" ? look.point : t && ([t[3], t[7], t[11]] as const);
      if (!m || !point) return;
      const [px, py, pz] = point;
      const [a, b, c, tx, d, e, f, ty, g, h, i, tz] = globalMatrix(
        {
          translation: [...data.lookAt.offsetFromHeadBone],
          rotation: inverseRotation(data.lookAtRest?.head ?? identityRotation),
          scale: [1, 1, 1],
        },
        m,
      );
      // Invert the Look At transform for the direction from between the eyes to the target.
      const [dx, dy, dz] = [px - tx, py - ty, pz - tz];
      const [ca, cb, cc] = [e * i - f * h, f * g - d * i, d * h - e * g];
      const det = a * ca + b * cb + c * cc;
      if (!det) return;
      const x = (ca * dx + (c * h - b * i) * dy + (b * f - c * e) * dz) / det;
      const y = (cb * dx + (a * i - c * g) * dy + (c * d - a * f) * dz) / det;
      const z = (cc * dx + (b * g - a * h) * dy + (a * e - b * d) * dz) / det;
      const yaw = (Math.atan2(x, z) * 180) / Math.PI;
      const pitch = (Math.atan2(-y, Math.hypot(x, z)) * 180) / Math.PI;
      const { rangeMapHorizontalInner: inner, rangeMapHorizontalOuter: outer } = data.lookAt;
      const vertical =
        pitch > 0
          ? mapRange(pitch, data.lookAt.rangeMapVerticalDown)
          : -mapRange(pitch, data.lookAt.rangeMapVerticalUp);
      if (data.lookAt.type === "expression") {
        const w = expressions.weights;
        const horizontal = mapRange(yaw, outer);
        w.splice(
          LOOK_UP,
          4,
          Math.max(-vertical, 0),
          Math.max(vertical, 0),
          yaw > 0 ? horizontal : 0,
          yaw > 0 ? 0 : horizontal,
        );
        expressions.weights = w;
        return;
      }
      // Looking left turns the left eye outward and the right eye inward.
      for (const [bone, left, right] of [
        ["leftEye", outer, inner],
        ["rightEye", inner, outer],
      ] as const) {
        const eye = at.get(data.humanoid[bone] ?? -1);
        const row = eye === undefined ? undefined : nodes.get(eye);
        if (eye === undefined || !row) continue;
        const delta = yawPitch(yaw > 0 ? mapRange(yaw, left) : -mapRange(yaw, right), vertical);
        const rest = data.lookAtRest?.[bone];
        // Express the model-space turn in the eye parent's rest axes, then apply it to the eye.
        row[0].rotation = rest
          ? multiplyRotations(
              multiplyRotations(inverseRotation(rest.parent), delta),
              multiplyRotations(rest.parent, rest.local),
            )
          : delta;
        const parent = parents.get(eye)?.[0].parent;
        placeSubtree(
          eye,
          nodes,
          hierarchy,
          parent === undefined ? undefined : globals.get(parent)?.[0].matrix,
        );
      }
    });
  },
  { edit: "skip" },
);

type Method<M extends keyof InspectionMethods> = InspectionMethod<
  InspectionMethods[M]["params"],
  InspectionMethods[M]["result"]
>;

const invalid = (path: string, message: string): IcicleError =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${path}" ${message}.`, { path });

const clamp01 = (w: Optional<number>) => Math.fround(Math.min(Math.max(w ?? 0, 0), 1));

/** The Expression layer of `root`'s preview: it sets the bound Morph weights as Expressions do. */
function expressionLayer(root: Entity, model: Vrm, weights: readonly number[]): ExpressionLayer {
  return {
    weights,
    apply(world, write) {
      const nodes = targetsUnder(
        root,
        (e) => world.children(e),
        (e) => world.get(e, AnimationTarget)?.id,
      );
      for (const [node, sum] of morphBinds(model, weights)) {
        const e = nodes.get(node);
        const value = e === undefined ? undefined : world.get(e, MorphWeights);
        if (e === undefined || !value) continue;
        const w = [...value.weights] as Tuple<number, 128>;
        for (const [index, v] of sum) w[index] = v;
        write(e, MorphWeights, { weights: w });
      }
      world.insert(root, ExpressionPreview, { weights: weights as Tuple<number, 128> });
    },
    end(world) {
      if (world.alive(root)) world.remove(root, ExpressionPreview);
    },
  };
}

/** The `icicle.vrm` Asset and its canonical reference of VRM root `root`, if it is one and the Asset is ready. */
function vrmOf(world: World, root: Entity): Optional<[Vrm, string]> {
  const handle = world.get(root, VrmModel)?.vrm;
  if (!handle) return;
  const store = world.resource(AssetsResource) as AssetStore;
  const data = store.get(handle) as Optional<Vrm>;
  return data && [data, store.info(handle).ref];
}

/** What `vrm.expression_state` reads of `root`, or null when it is no VRM root with a ready Asset. */
function expressionState(world: World, edit: boolean, root: Entity): Nullable<ExpressionState> {
  const [model, ref] = vrmOf(world, root) ?? [];
  if (!model || ref === undefined) return null;
  const p = previews.get(world);
  const layer = edit && p?.entity === root && livePreview(world, p) ? p.expressions : undefined;
  const source = edit ? layer?.weights : world.get(root, Expressions)?.weights;
  const input = model.expressions.map((_, i) => clamp01(source?.[i]));
  const effective = evaluateExpressions(model, input);
  return {
    entity: root,
    vrm: ref,
    preview: layer !== undefined,
    expressions: model.expressions.map((e, i) => ({
      name: e.name,
      isBinary: e.isBinary,
      overrideMouth: e.overrideMouth,
      overrideBlink: e.overrideBlink,
      overrideLookAt: e.overrideLookAt,
      input: input[i] as number,
      effective: effective[i] as number,
    })),
  };
}

const override = schema.enum("none", "block", "blend");
const expressionStateSchema = schema.object({
  entity: schema.integer(),
  vrm: schema.string(),
  preview: schema.boolean(),
  expressions: schema.array(
    schema.object({
      name: schema.string(),
      isBinary: schema.boolean(),
      overrideMouth: override,
      overrideBlink: override,
      overrideLookAt: override,
      input: schema.number(),
      effective: schema.number(),
    }),
  ),
});

const previewExpressions: Method<"vrm.preview_expressions"> = {
  id: "vrm.preview_expressions",
  summary:
    "In Edit Mode, sets the Expression layer of the pose preview on a VRM root that is a Scene Instance: the bound Morph weights of its subtree become what Expressions with these input weights give. Expressions left out weigh 0; an empty list ends the layer and keeps the pose layer.",
  effect: "write",
  params: schema.object({
    entity: entityRef,
    weights: schema.array(schema.object({ name: schema.string(), weight: schema.number() })),
  }),
  result: expressionStateSchema,
  handle(params, app) {
    if (app.mode !== "edit") {
      throw new IcicleError("icicle.bad_state", "Expression previews run only in Edit Mode.");
    }
    const { world } = app;
    const root = resolveEntity(world, params.entity, "entity");
    const handle = world.get(root, VrmModel)?.vrm;
    if (handle === undefined) throw invalid("entity", `is Entity ${root}, which is not a VRM root`);
    readyInstance(world, root);
    const [model] = vrmOf(world, root) ?? [];
    if (!model) {
      const { ref, state, error } = (world.resource(AssetsResource) as AssetStore).info(handle);
      throw new IcicleError(
        "icicle.bad_state",
        `VRM "${ref}" is ${state}${error === undefined ? "" : `: ${error}`}.`,
        {
          path: "entity",
          details: { state },
          ...(state === "loading" && { hint: "Step the App until it is ready, then call again." }),
        },
      );
    }
    const input = new Array<number>(MAX_EXPRESSIONS).fill(0);
    const seen = new Set<string>();
    params.weights.forEach(({ name, weight }, i) => {
      const index = model.expressions.findIndex((e) => e.name === name);
      if (index < 0) throw invalid(`weights.${i}.name`, `names no Expression of this VRM`);
      if (seen.has(name)) throw invalid(`weights.${i}.name`, `names an Expression given before`);
      seen.add(name);
      input[index] = clamp01(weight);
    });
    const kept = previewOf(world, root);
    kept?.expressions?.end?.(world);
    const layer = params.weights.length > 0 ? expressionLayer(root, model, input) : undefined;
    repose(world, root, kept?.pose, layer);
    return expressionState(world, true, root) as ExpressionState;
  },
};

const expressionStateMethod: Method<"vrm.expression_state"> = {
  id: "vrm.expression_state",
  summary:
    "Reads each Expression of a VRM root: its input weight, from the Edit Mode preview or from icicle.vrm.Expressions in Play Mode, and its weight after isBinary and the overrides; with the cursor of an earlier read, only when they changed. Subscribe to follow them.",
  effect: "read",
  params: schema.object({ entity: entityRef, since: schema.optional(schema.string()) }),
  result: schema.object({
    cursor: schema.string(),
    updates: schema.array(schema.union(expressionStateSchema, schema.literal(null))),
  }),
  handle({ entity, since }, app) {
    const { world } = app;
    let state: Nullable<ExpressionState> = null;
    try {
      state = expressionState(world, app.mode === "edit", resolveEntity(world, entity, "entity"));
    } catch {} // A gone Entity reads as null.
    const cursor = hash64(JSON.stringify(state));
    return { cursor, updates: cursor === since ? [] : [state] };
  },
};

/** The `icicle.vrm` Asset Kind, the VRM Components, and Expression evaluation in postUpdate. */
export const VrmPlugin: Plugin = definePlugin({
  name: "icicle.vrm",
  requires: [AnimationPlugin],
  build(app) {
    app
      .add(AssetKindKind, VrmKind as AssetKind)
      .add(ComponentKind, VrmModel)
      .add(ComponentKind, Expressions)
      .add(ComponentKind, LookAt)
      .add(ComponentKind, ExpressionPreview)
      .add(InspectionMethodKind, previewExpressions)
      .add(InspectionMethodKind, expressionStateMethod)
      .add(ComponentKind, SpringJoint)
      .add(ComponentKind, SpringChain)
      .add(ComponentKind, SpringColliderWorld)
      .add(ComponentKind, SpringCollider)
      .addSystems(First, [spawnSprings], { after: [spawnSceneInstances.id] })
      .addSystems(PostUpdate, [lookAtSystem], { in: [POSE] })
      .addSystems(PostUpdate, [prepareSprings], { in: [POSE], after: [lookAtSystem.id] })
      .addSystems(PostUpdate, [springBone], { in: [POSE], after: [prepareSprings.id] })
      // After Look At, which writes the look Expressions; Clips, whose bound Morph Targets it overrides, run earlier still.
      .addSystems(PostUpdate, [expressionsSystem], { after: [POSE] });
  },
});
