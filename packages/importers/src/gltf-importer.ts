// biome-ignore-all lint/style/noNonNullAssertion: glTF arrays are indexed within their lengths.
// biome-ignore-all lint/suspicious/noExplicitAny: raw glTF JSON is untyped.
import {
  type Accessor,
  type Animation,
  type Document,
  type ILogger,
  type JSONDocument,
  type Mesh,
  type Node,
  type Primitive,
  type Skin,
  WebIO,
} from "@gltf-transform/core";
import {
  KHRMaterialsEmissiveStrength,
  KHRMaterialsUnlit,
  KHRMeshQuantization,
  KHRTextureTransform,
} from "@gltf-transform/extensions";
import {
  AnimationClipKind,
  type ChannelData,
  type DefinedImporter,
  defineImporter,
  encodeAnimationClip,
  type ImportContext,
  type JsonObject,
  type MaterialMapContext,
  multiplyRotations,
  type Nullable,
  type Optional,
  type SceneEntity,
  type Schema,
  schema,
  shortestF32,
  targetId,
} from "@icicle-engine/core";
import { type BakedMesh, encodeBakedMesh, type SamplerKind } from "@icicle-engine/render";
import { bakeMesh, buildStreamedBakedMesh } from "./bake-mesh.ts";
import { bakeWrappedTexture } from "./image-importer.ts";

/** Import Settings of a glTF, GLB or VRM file. */
export interface GltfSettings {
  /** Bake Outline Normals; defaults to on for VRM files, off otherwise. */
  readonly outlineNormals?: Optional<boolean>;
  /** Target max-axis Mesh SDF voxel resolution (`"auto"` -> 16, `0` disables SDF baking). */
  readonly sdfResolution?: Optional<number | "auto">;
  /** Material references by the name after `material/`, drawn in place of those Materials; `""` keeps one. */
  readonly materials?: Optional<Readonly<Record<string, string>>>;
}

const materialRef = /^(icicle\.material:|$)/;

const settings: Schema<GltfSettings> = schema.object({
  outlineNormals: schema.optional(schema.boolean()),
  sdfResolution: schema.optional(
    schema.union(
      schema.literal("auto"),
      schema.raw<number>({ type: "integer", minimum: 0, maximum: 64 }, (value, path) =>
        Number.isSafeInteger(value) && (value as number) >= 0 && (value as number) <= 64
          ? undefined
          : { path, message: 'must be "auto" or an integer between 0 and 64' },
      ),
    ),
  ),
  materials: schema.optional(
    schema.raw<Record<string, string>>(
      {
        type: "object",
        additionalProperties: { type: "string", pattern: materialRef.source },
      },
      (value, path) => {
        if (typeof value !== "object" || value === null || Array.isArray(value))
          return { path, message: "must be an object" };
        for (const [name, ref] of Object.entries(value)) {
          if (typeof ref !== "string" || !materialRef.test(ref))
            return {
              path: `${path}.${name}`,
              message: 'must be an "icicle.material" reference or ""',
            };
        }
        return undefined;
      },
    ),
  ),
});

type Raw = Record<string, any>;
const utf8 = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
const triangles = 4;
const triangleStrip = 5;
const triangleFan = 6;
const nearest = 9728;
const clampToEdge = 33071;
const maxMorphTargets = 128;
const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

/**
 * `<prefix>/<name>` per item, or `<prefix>/<index>` without a usable name. The first item of a name
 * has it, later ones add ".1", ".2" and so on, so one more item renames none before it.
 */
function names(items: readonly { name?: string }[], prefix: string): string[] {
  const usable = items.map(({ name }) => (name && !/[#:\\]/.test(name) ? name : undefined));
  const taken = new Set(usable);
  const given = new Set<string>();
  return usable.map((own, i) => {
    let name = own ?? String(i);
    if (own !== undefined && !given.has(own)) given.add(own);
    else {
      for (let n = 1; taken.has(name); n++) {
        name = own === undefined ? `${i}${"_".repeat(n)}` : `${own}.${n}`;
      }
      taken.add(name);
    }
    return `${prefix}/${name}`;
  });
}

/** The raw JSON and its resources; a .gltf's external files are read through the context. */
async function readJson(io: WebIO, ctx: ImportContext<GltfSettings>): Promise<JSONDocument> {
  const bytes = await ctx.read(ctx.path);
  // "glTF" magic.
  if (new DataView(bytes.buffer, bytes.byteOffset).getUint32(0, true) === 0x46546c67) {
    return io.binaryToJSON(bytes);
  }
  const json = JSON.parse(new TextDecoder().decode(bytes));
  const dir = ctx.path.slice(0, ctx.path.lastIndexOf("/") + 1);
  const resources: Record<string, Uint8Array<ArrayBuffer>> = {};
  for (const { uri } of [...(json.buffers ?? []), ...(json.images ?? [])]) {
    if (typeof uri === "string" && !uri.startsWith("data:")) {
      resources[uri] = (await ctx.read(dir + decodeURIComponent(uri))) as Uint8Array<ArrayBuffer>;
    }
  }
  return { json, resources };
}

/** Scene Ids from the name path of each node of the default scene; undefined for the others. */
function sceneIds(doc: Document): Map<Node, string> {
  const root = doc.getRoot();
  const nodes = root.listNodes();
  const scene = root.getDefaultScene() ?? root.listScenes()[0];
  const roots = scene?.listChildren() ?? nodes.filter((n) => n.getParentNode() === null);
  const ids = new Map<Node, string>();
  const taken = new Set<string>();
  const visit = (node: Node, parent: string) => {
    const index = nodes.indexOf(node);
    const segment = node.getName().replace(/[^A-Za-z0-9_.:-]/g, "_") || `node${index}`;
    let id = parent + segment;
    // Scene Ids must be unique; a repeated name path falls back to the node's index.
    while (taken.has(id)) id = `${id}.${index}`;
    taken.add(id);
    ids.set(node, id);
    for (const child of node.listChildren()) visit(child, `${id}/`);
  };
  for (const node of roots) visit(node, "");
  return ids;
}

function animationTargets(ids: ReadonlyMap<Node, string>): Map<Node, number> {
  const targets = new Map<Node, number>();
  const paths = new Map<number, string>();
  for (const [node, path] of ids) {
    const target = targetId(path);
    const other = paths.get(target);
    if (other !== undefined)
      throw new Error(`Target Id ${target} collides for "${other}" and "${path}".`);
    paths.set(target, path);
    targets.set(node, target);
  }
  return targets;
}

/** Compose the local rest rotations along the node's path from the glTF Scene. */
function modelRotation(node: Nullable<Node>): ReturnType<Node["getRotation"]> {
  return node
    ? multiplyRotations(modelRotation(node.getParentNode()), node.getRotation())
    : [0, 0, 0, 1];
}

const interpolations = { STEP: "step", LINEAR: "linear", CUBICSPLINE: "cubicSpline" } as const;

function accessorValues(accessor: Accessor): number[] {
  if (!accessor.getNormalized()) return Array.from(accessor.getArray()!);
  const values: number[] = [];
  const element: number[] = [];
  for (let i = 0; i < accessor.getCount(); i++) values.push(...accessor.getElement(i, element));
  return values;
}

function clipValues(output: Accessor, path: string, samples: number): number[] {
  const values = accessorValues(output);
  const width = values.length / samples;
  if (path !== "weights" || width <= maxMorphTargets) return values;
  if (!Number.isInteger(width))
    throw new Error("The output does not contain whole Morph weight samples.");
  const kept: number[] = [];
  for (let i = 0; i < values.length; i += width) {
    kept.push(...values.slice(i, i + maxMorphTargets));
  }
  return kept;
}

function bakeClip(
  animation: Animation,
  ids: ReadonlyMap<Node, string>,
  targets: ReadonlyMap<Node, number>,
): Uint8Array {
  const channels: ChannelData[] = [];
  const targetPaths: Record<number, string> = {};
  for (const channel of animation.listChannels()) {
    const node = channel.getTargetNode();
    const sampler = channel.getSampler();
    const path = channel.getTargetPath();
    if (!node || !sampler || !path) continue;
    const target = targets.get(node);
    if (target === undefined) continue;
    const interpolation = interpolations[sampler.getInterpolation()];
    const times = accessorValues(sampler.getInput()!);
    targetPaths[target] = ids.get(node)!;
    channels.push({
      target,
      path: path === "weights" ? "morphWeights" : path,
      interpolation,
      times,
      values: clipValues(
        sampler.getOutput()!,
        path,
        times.length * (interpolation === "cubicSpline" ? 3 : 1),
      ),
    });
  }
  channels.sort((a, b) => a.target - b.target || (a.path < b.path ? -1 : Number(a.path > b.path)));
  return encodeAnimationClip({ channels, targetPaths });
}

/** One Skeleton per imported Scene, numbering its used Joints in Scene order. */
function skeletonJoints(ids: ReadonlyMap<Node, string>): Map<Node, number> {
  const joints = new Set<Node>();
  for (const node of ids.keys()) {
    for (const joint of node.getSkin()?.listJoints() ?? []) {
      if (!ids.has(joint)) throw new Error(`A joint of "${ids.get(node)}" is outside the Scene.`);
      joints.add(joint);
    }
  }
  return new Map([...ids.keys()].filter((n) => joints.has(n)).map((n, i) => [n, i]));
}

function bakedSkin(
  skin: Skin,
  ids: ReadonlyMap<Node, string>,
  jointIndices: ReadonlyMap<Node, number>,
): NonNullable<BakedMesh["skin"]> {
  const joints = skin.listJoints();
  const indices = joints.map((j) => jointIndices.get(j));
  const matrices = skin.getInverseBindMatrices()?.getArray();
  if (matrices && matrices.length < 16 * joints.length)
    throw new Error(
      "The inverse bind matrix accessor has fewer matrices than the Skin has Joints.",
    );
  return {
    joints: joints.map((j) => ids.get(j) ?? null),
    ...(indices.every((i): i is number => i !== undefined) && {
      skeletonIndices: Uint32Array.from(indices),
    }),
    inverseBindMatrices: matrices
      ? new Float32Array(matrices.slice(0, 16 * joints.length))
      : Float32Array.from(joints.flatMap(() => identity)),
  };
}

/** The node hierarchy as Scene JSON: Transform, ChildOf and MeshRenderer per node. */
function sceneJson(
  ids: ReadonlyMap<Node, string>,
  renderers: ReadonlyMap<Node, { mesh: string; morphCount: number }>,
  jointIndices: ReadonlyMap<Node, number>,
  targets: ReadonlyMap<Node, number>,
) {
  const f32s = (v: number[]) => v.map(shortestF32);
  const same = (a: number[], b: number[]) => a.every((x, i) => x === b[i]);
  const taken = new Set(ids.values());
  let skeleton = "Skeleton";
  while (taken.has(skeleton)) skeleton += "_";
  const entities: SceneEntity[] = [...ids].map(([node, id]) => {
    const parent = node.getParentNode();
    const renderer = renderers.get(node);
    const index = jointIndices.get(node);
    const defaults = node.getWeights();
    const weights = defaults.length > 0 ? defaults : node.getMesh()?.getWeights();
    const t = node.getTranslation();
    const r = node.getRotation();
    const s = node.getScale();
    return {
      id,
      components: {
        ...(parent && { "icicle.ChildOf": { parent: ids.get(parent)! } }),
        ...(renderer && { "icicle.MeshRenderer": { mesh: renderer.mesh } }),
        ...(renderer && node.getSkin() && { "icicle.SkinnedMesh": { skeleton } }),
        ...(renderer &&
          renderer.morphCount > 0 && {
            "icicle.MorphWeights": {
              weights: Array.from({ length: maxMorphTargets }, (_, i) =>
                i < renderer.morphCount ? shortestF32(weights?.[i] ?? 0) : 0,
              ),
            },
          }),
        ...(index !== undefined && { "icicle.Joint": { skeleton, index } }),
        "icicle.AnimationTarget": { player: null, id: targets.get(node)! },
        "icicle.Transform": {
          ...(!same(t, [0, 0, 0]) && { translation: f32s(t) }),
          ...(!same(r, [0, 0, 0, 1]) && { rotation: f32s(r) }),
          ...(!same(s, [1, 1, 1]) && { scale: f32s(s) }),
        },
      },
    };
  });
  if (jointIndices.size > 0) entities.push({ id: skeleton, components: { "icicle.Skeleton": {} } });
  const used = new Set(entities.flatMap((e) => Object.keys(e.components)));
  const components = Object.fromEntries([...used].sort().map((id) => [id, 1]));
  return `${JSON.stringify({ format: "icicle.scene@1", components, entities }, null, 2)}\n`;
}

/** A triangle list from a primitive's indices, whatever its triangle mode. */
function triangleList(mode: number, indices: ArrayLike<number>): number[] {
  if (mode === triangles) return Array.from(indices);
  const out: number[] = [];
  for (let i = 2; i < indices.length; i++) {
    if (mode === triangleFan) out.push(indices[0]!, indices[i - 1]!, indices[i]!);
    // Odd strip triangles swap two corners to keep the winding.
    else if (i % 2 === 0) out.push(indices[i - 2]!, indices[i - 1]!, indices[i]!);
    else out.push(indices[i - 1]!, indices[i - 2]!, indices[i]!);
  }
  return out;
}

const element = (a: Nullable<Accessor>, i: number, size: number, fallback: number[]): number[] =>
  a ? a.getElement(i, new Array(size)) : fallback;
const unorm8 = (c: number) => Math.round(Math.min(Math.max(c, 0), 1) * 255);

interface Streams {
  positions: number[];
  normals: number[];
  uvs: number[];
  uv1: number[];
  colors: number[];
  joints: number[];
  weights: number[];
  morphDeltas: { offsets: number[]; targets: number[]; positions: number[]; normals: number[] };
}

type Influence = { joint: number; weight: number };

function appendInfluences(
  sets: readonly { joints: Accessor; weights: Accessor }[],
  into: Streams,
  vertex: number,
  warn: () => void,
): void {
  if (!sets.length) {
    into.joints.push(0, 0, 0, 0);
    into.weights.push(65535, 0, 0, 0);
    return;
  }
  const influences: Influence[] = [];
  for (const set of sets) {
    const joints = set.joints.getElement(vertex, []);
    const weights = set.weights.getElement(vertex, []);
    for (const [i, weight] of weights.entries()) {
      if (!Number.isFinite(weight) || weight < 0)
        throw new Error("A joint weight must be finite and nonnegative.");
      influences.push({ joint: joints[i]!, weight });
    }
  }
  if (influences.filter(({ weight }) => weight > 0).length > 4) {
    influences.sort((a, b) => b.weight - a.weight);
    warn();
  }
  const kept = influences.filter(({ weight }) => weight > 0).slice(0, 4);
  const sum = kept.reduce((n, i) => n + i.weight, 0);
  if (sum === 0) throw new Error("A skinned vertex must have at least one nonzero joint weight.");
  // Quantize cumulative weights so the four integers always sum to 65535.
  let total = 0;
  let quantized = 0;
  for (let i = 0; i < 4; i++) {
    const influence = kept[i];
    total += influence?.weight ?? 0;
    const next = Math.round((total / sum) * 65535);
    into.joints.push(influence?.joint ?? 0);
    into.weights.push(next - quantized);
    quantized = next;
  }
}

type GenerateTangents = (
  positions: Float32Array,
  normals: Float32Array,
  uvs: Float32Array,
) => Float32Array;

/** A normal-mapped primitive without usable tangents; without normals, provided tangents are ignored. */
const needsTangents = (p: Primitive): boolean =>
  !!p.getMaterial()?.getNormalTexture() && !(p.getAttribute("NORMAL") && p.getAttribute("TANGENT"));

/**
 * Appends a primitive's vertices to the Mesh's streams and returns its triangles as Mesh vertices;
 * `generateTangents` computes MikkTSpace tangents where the primitive needs them.
 */
function appendPrimitive(
  p: Primitive,
  into: Streams,
  targetCount: number,
  warnInfluences: () => void,
  generateTangents?: GenerateTangents,
): number[] {
  const position = p.getAttribute("POSITION")!;
  const normal = p.getAttribute("NORMAL");
  const list = triangleList(
    p.getMode(),
    p.getIndices()?.getArray() ?? [...Array(position.getCount()).keys()],
  );
  const flatNormal = (k: number) => {
    const corner = (c: number) => element(position, list[k - (k % 3) + c]!, 3, []);
    const [a, b, c] = [corner(0), corner(1), corner(2)];
    const e1 = [b[0]! - a[0]!, b[1]! - a[1]!, b[2]! - a[2]!];
    const e2 = [c[0]! - a[0]!, c[1]! - a[1]!, c[2]! - a[2]!];
    const n = [
      e1[1]! * e2[2]! - e1[2]! * e2[1]!,
      e1[2]! * e2[0]! - e1[0]! * e2[2]!,
      e1[0]! * e2[1]! - e1[1]! * e2[0]!,
    ];
    const length = Math.hypot(n[0]!, n[1]!, n[2]!) || 1;
    return [n[0]! / length, n[1]! / length, n[2]! / length];
  };
  const normalOf = (v: number, k: number) => (normal ? element(normal, v, 3, []) : flatNormal(k));
  const texCoord = p.getMaterial()?.getNormalTextureInfo()?.getTexCoord() ?? 0;
  const tangentUvs = p.getAttribute(`TEXCOORD_${texCoord}`);
  let tangents: Optional<Float32Array>;
  if (generateTangents && tangentUvs && needsTangents(p)) {
    const corners = (at: (v: number, k: number) => number[]) =>
      Float32Array.from(list.flatMap((v, k) => at(v, k)));
    tangents = generateTangents(
      corners((v) => element(position, v, 3, [])),
      corners(normalOf),
      corners((v) => element(tangentUvs, v, 2, [])),
    );
    // MikkTSpace's v axis points up, glTF's down.
    for (let i = 3; i < tangents.length; i += 4) tangents[i] = -tangents[i]!;
  }
  // Mesh vertices as source vertices, and the corner each first came from where corners split them.
  let vertices = [...Array(position.getCount()).keys()];
  const firstCorners: number[] = [];
  let corners = list;
  if (!normal || tangents) {
    // Without normals each corner gets its own vertex, carrying its triangle's flat normal;
    // otherwise corners share one where their tangents agree.
    const byKey = new Map<string, number>();
    vertices = [];
    corners = list.map((v, k) => {
      const key = normal ? `${v} ${tangents!.subarray(4 * k, 4 * k + 4).join()}` : `${k}`;
      let vertex = byKey.get(key);
      if (vertex === undefined) {
        vertex = vertices.length;
        byKey.set(key, vertex);
        vertices.push(v);
        firstCorners.push(k);
      }
      return vertex;
    });
  }
  const providedTangents = normal && p.getAttribute("TANGENT");
  const base = into.positions.length / 3;
  const color = p.getAttribute("COLOR_0");
  const morphs = p
    .listTargets()
    .slice(0, targetCount)
    .map((target) => ({
      position: target.getAttribute("POSITION"),
      normal: target.getAttribute("NORMAL"),
    }));
  const zero = [0, 0, 0];
  const deltaPosition: number[] = [];
  const deltaNormal: number[] = [];
  const skinSets = p
    .listSemantics()
    .filter((name) => /^JOINTS_\d+$/.test(name))
    .sort((a, b) => Number(a.slice(7)) - Number(b.slice(7)))
    .map((name) => {
      const joints = p.getAttribute(name)!;
      const weights = p.getAttribute(`WEIGHTS_${name.slice(7)}`);
      if (!weights) throw new Error(`Joint attribute "${name}" has no matching weight attribute.`);
      return { joints, weights };
    });
  for (const [i, v] of vertices.entries()) {
    // Unset where Mesh vertices are the source's, which then read neither flat normals nor tangents.
    const k = firstCorners[i]!;
    into.positions.push(...element(position, v, 3, []));
    into.normals.push(...normalOf(v, k));
    into.normals.push(
      ...(tangents
        ? tangents.subarray(4 * k, 4 * k + 4)
        : element(providedTangents, v, 4, [0, 0, 0, 0])),
    );
    into.uvs.push(...element(p.getAttribute("TEXCOORD_0"), v, 2, [0, 0]));
    into.uv1.push(...element(p.getAttribute("TEXCOORD_1"), v, 2, [0, 0]));
    const [r, g, b, a = 1] = element(color, v, color?.getElementSize() ?? 4, [1, 1, 1, 1]);
    into.colors.push(
      (unorm8(r!) | (unorm8(g!) << 8) | (unorm8(b!) << 16) | (unorm8(a) << 24)) >>> 0,
    );
    appendInfluences(skinSets, into, v, warnInfluences);
    const deltas = into.morphDeltas;
    for (const [t, morph] of morphs.entries()) {
      const position = morph.position?.getElement(v, deltaPosition) ?? zero;
      const normal = morph.normal?.getElement(v, deltaNormal) ?? zero;
      if (!(position.some(Boolean) || normal.some(Boolean))) continue;
      deltas.targets.push(t);
      deltas.positions.push(...position);
      deltas.normals.push(...normal);
    }
    if (targetCount > 0) deltas.offsets.push(deltas.targets.length);
  }
  return corners.map((i) => i + base);
}

/** glTF 2.0 and VRM 1.0: Meshes, Materials, Textures, Animation Clips, `#scene` and `#vrm`. */
export const gltfImporter: DefinedImporter<GltfSettings> = defineImporter({
  id: "icicle.gltf",
  version: 11,
  extensions: [".gltf", ".glb", ".vrm"],
  produces: [
    "icicle.mesh",
    "icicle.material",
    "icicle.texture",
    "icicle.scene",
    "icicle.vrm",
    AnimationClipKind.id,
  ],
  look: { label: "Model", icon: "model", hue: "mesh" },
  kindOf: (name) =>
    name.startsWith("animation/") ? AnimationClipKind.id : `icicle.${name.split("/", 1)[0]}`,
  settings,
  defaults: {},
  remap: (name, ref) =>
    name.startsWith("material/")
      ? { materials: { [name.slice("material/".length)]: ref } }
      : undefined,
  async import(ctx) {
    const warned = new Set<string>();
    const warn = (message: string) => {
      if (!warned.has(message)) ctx.warn(message);
      warned.add(message);
    };
    // Silent: it warns about the extensions it leaves to the Material Mappers and the VRM JSON.
    const logger: ILogger = { debug() {}, info() {}, warn() {}, error() {} };
    const io = new WebIO()
      .setLogger(logger)
      .registerExtensions([
        KHRMaterialsEmissiveStrength,
        KHRMaterialsUnlit,
        KHRMeshQuantization,
        KHRTextureTransform,
      ]);
    const jsonDoc = await readJson(io, ctx);
    const json: Raw = jsonDoc.json;
    const doc = await io.readJSON(jsonDoc);
    const root = doc.getRoot();
    const extensions: Raw = json.extensions ?? {};
    const vrm = "VRMC_vrm" in extensions;
    if ("VRM" in extensions) warn("VRM 0.x is not supported; imported as plain glTF.");
    const ref = (kind: string, name: string) => `${kind}:${ctx.path}#${name}`;
    const material = (name: string) =>
      ctx.settings.materials?.[name.slice("material/".length)] || ref("icicle.material", name);
    const assets: Record<string, Uint8Array> = {};

    // Textures by glTF texture index and color space, as the Material Mappers ask for them.
    const textures = new Map<string, string>();
    const textureNames = new Set<string>();
    const materialRaws: Raw[] = json.materials ?? [];
    const materialNames = names(materialRaws, "material");
    const mapMaterial = (m: Raw, name: string) => {
      const where = (message: string) => warn(`${name}: ${message}`);
      const claimed = Object.keys(m.extensions ?? {})
        .filter((e) => ctx.materialMappers.some((x) => x.extension === e))
        // Vendor extensions such as MToon keep a KHR one alongside as a fallback.
        .sort(
          (a, b) => Number(a.startsWith("KHR_")) - Number(b.startsWith("KHR_")) || (a < b ? -1 : 1),
        );
      const extension = claimed[0] ?? "";
      const [mapper, rival] = ctx.materialMappers.filter((x) => x.extension === extension);
      if (!mapper) throw new Error(`No Material Mapper takes ${name}.`);
      if (rival) {
        const what = extension ? `${extension} materials` : "materials without a claimed extension";
        throw new Error(
          `Material Mappers "${mapper.id}" and "${rival.id}" both take ${what}; disable or replace one.`,
        );
      }
      const mapCtx: MaterialMapContext = {
        warn: where,
        texture(source, colorSpace) {
          const info = source as Optional<Raw>;
          if (typeof info?.index !== "number") return undefined;
          if ((info.texCoord ?? 0) > 1)
            where(`a texture reads texCoord ${info.texCoord}; only texCoord 0 and 1 are read.`);
          if (info.extensions?.KHR_texture_transform)
            where("KHR_texture_transform is not supported; ignored.");
          const key = `${info.index}:${colorSpace}`;
          let texture = textures.get(key);
          if (!texture) {
            texture = `texture/${info.index}`;
            if (textureNames.has(texture)) texture += `/${colorSpace}`;
            textureNames.add(texture);
            textures.set(key, texture);
          }
          return ref("icicle.texture", texture);
        },
      };
      assets[name] = utf8(mapper.map(m as JsonObject, mapCtx));
    };
    for (const [i, m] of materialRaws.entries()) mapMaterial(m, materialNames[i]!);
    let defaultMaterial: Optional<string>;
    const materialOf = (p: Primitive): string => {
      const m = p.getMaterial();
      if (m) return material(materialNames[root.listMaterials().indexOf(m)]!);
      if (!defaultMaterial) {
        // A source material named "default" keeps its name; the default one then takes the next index.
        defaultMaterial = materialNames.includes("material/default")
          ? `material/${materialRaws.length}`
          : "material/default";
        mapMaterial({}, defaultMaterial);
      }
      return material(defaultMaterial);
    };

    const images = root.listTextures();
    for (const [key, name] of textures) {
      const index = Number(key.split(":")[0]);
      const colorSpace = key.split(":")[1] as "srgb" | "linear";
      const t: Raw = json.textures?.[index] ?? {};
      const image = images[t.source];
      const mime = image?.getMimeType();
      if (!image?.getImage() || (mime !== "image/png" && mime !== "image/jpeg")) {
        warn(`texture/${index} is not a PNG or JPEG image; not imported.`);
        continue;
      }
      const s: Raw = json.samplers?.[t.sampler] ?? {};
      const clamp = s.wrapS === clampToEdge && s.wrapT === clampToEdge;
      const sampler = `${s.magFilter === nearest ? "nearest" : "linear"}-${clamp ? "clamp" : "repeat"}`;
      assets[name] = bakeWrappedTexture(image.getImage()!, colorSpace, sampler as SamplerKind);
    }

    const ids = sceneIds(doc);
    const jointIndices = skeletonJoints(ids);
    const targets = animationTargets(ids);
    const meshes = root.listMeshes();
    const meshNames = names(json.meshes ?? [], "mesh");
    const takenMeshNames = new Set(meshNames);
    const meshNodes = new Map<Mesh, Node[]>();
    for (const node of root.listNodes()) {
      const mesh = node.getMesh();
      if (!mesh) continue;
      const nodes = meshNodes.get(mesh);
      if (nodes) nodes.push(node);
      else meshNodes.set(mesh, [node]);
    }
    const renderers = new Map<Node, { mesh: string; morphCount: number }>();
    const outlineNormals = ctx.settings.outlineNormals ?? vrm;
    for (const [i, mesh] of meshes.entries()) {
      const primitives = mesh.listPrimitives().filter((p) => {
        const ok =
          [triangles, triangleStrip, triangleFan].includes(p.getMode()) &&
          p.getAttribute("POSITION");
        if (!ok) warn(`${meshNames[i]}: a primitive is not triangles; not imported.`);
        return ok;
      });
      const warnInfluences = () =>
        warn(
          `${meshNames[i]}: more than 4 joint influences on a vertex; kept the strongest 4 and normalized their weights.`,
        );
      const generateTangents = primitives.some(needsTangents)
        ? (await import("mikktspace")).generateTangents
        : undefined;
      const sourceTargetCount = Math.max(0, ...primitives.map((p) => p.listTargets().length));
      const targetCount = Math.min(maxMorphTargets, sourceTargetCount);
      if (sourceTargetCount > targetCount)
        warn(
          `${meshNames[i]}: ${sourceTargetCount} Morph Targets; kept the first ${maxMorphTargets}.`,
        );
      const streams: Streams = {
        positions: [],
        normals: [],
        uvs: [],
        uv1: [],
        colors: [],
        joints: [],
        weights: [],
        morphDeltas: { offsets: [0], targets: [], positions: [], normals: [] },
      };
      const sections = primitives.map((p) => ({
        material: materialOf(p),
        indices: new Uint32Array(
          appendPrimitive(p, streams, targetCount, warnInfluences, generateTangents),
        ),
      }));
      if (sections.length === 0) continue;
      const positions = new Float32Array(streams.positions);
      const attributes = new Uint32Array(streams.colors.length * 3);
      const uvs = new Float32Array(attributes.buffer);
      for (const [v, color] of streams.colors.entries()) {
        uvs.set(streams.uvs.slice(v * 2, v * 2 + 2), v * 3);
        attributes[v * 3 + 2] = color;
      }
      const skinned = primitives.some((p) => p.getAttribute("JOINTS_0"));
      const name = meshNames[i]!;
      const nodes = meshNodes.get(mesh) ?? [];
      const inScene = nodes.filter((n) => ids.has(n));
      const skins = [...new Set(inScene.map((n) => n.getSkin()).filter((s) => s !== null))];
      const primary = skins[0] ?? nodes.find((n) => n.getSkin())?.getSkin();
      const canStream = !skinned && targetCount === 0 && skins.length === 0 && !primary;
      const clustered = await bakeMesh(
        { positions, uvs: new Float32Array(streams.uvs), sections },
        { outlineNormals, sdfResolution: ctx.settings.sdfResolution, streaming: canStream },
      );
      const { pages, ...clusteredData } = clustered;
      const baked: BakedMesh = {
        ...clusteredData,
        positions,
        normals: new Float32Array(streams.normals),
        attributes,
        ...(primitives.some((p) => p.getAttribute("TEXCOORD_1")) && {
          uv1: new Float32Array(streams.uv1),
        }),
        ...(skinned && {
          joints: new Uint16Array(streams.joints),
          weights: new Uint16Array(streams.weights),
        }),
        ...(targetCount > 0 && {
          morphTargets: Array.from({ length: targetCount }, (_, t) => ({
            name: primitives[0]!.listTargets()[t]?.getName() || `${t}`,
            weight: mesh.getWeights()[t] ?? 0,
          })),
          morphDeltas: {
            offsets: Uint32Array.from(streams.morphDeltas.offsets),
            targets: Uint8Array.from(streams.morphDeltas.targets),
            positions: Float32Array.from(streams.morphDeltas.positions),
            normals: Float32Array.from(streams.morphDeltas.normals),
          },
        }),
      };
      if (pages && pages.length > 1) {
        const { mesh: streamed, pageChunks } = buildStreamedBakedMesh(baked, pages, name);
        for (const [chunkId, bytes] of Object.entries(pageChunks)) {
          ctx.emitChunk?.(chunkId, bytes);
        }
        assets[name] = encodeBakedMesh(streamed);
      } else {
        assets[name] = encodeBakedMesh(
          primary ? { ...baked, skin: bakedSkin(primary, ids, jointIndices) } : baked,
        );
      }
      const skinNames = new Map<Skin, string>();
      // Mesh geometry may be reused with different glTF palettes. Keep the base Asset for the first one.
      for (const [i, skin] of skins.entries()) {
        let variant = name;
        if (i > 0) {
          variant = `${name}/skin/${i}`;
          while (takenMeshNames.has(variant)) variant += "_";
          takenMeshNames.add(variant);
          assets[variant] = encodeBakedMesh({ ...baked, skin: bakedSkin(skin, ids, jointIndices) });
        }
        skinNames.set(skin, variant);
      }
      for (const node of inScene) {
        const skin = node.getSkin();
        const variant = (skin && skinNames.get(skin)) || name;
        renderers.set(node, { mesh: ref("icicle.mesh", variant), morphCount: targetCount });
      }
    }
    assets.scene = new TextEncoder().encode(sceneJson(ids, renderers, jointIndices, targets));
    const animationNames = names(json.animations ?? [], "animation");
    for (const [i, animation] of root.listAnimations().entries()) {
      assets[animationNames[i]!] = bakeClip(animation, ids, targets);
    }
    if (vrm) {
      const vrmc = Object.entries(extensions).filter(([k]) => k.startsWith("VRMC_"));
      // Node indices in the VRM extensions resolve to Scene Ids through `nodes`, material indices through `materials`.
      const gltfNodes = root.listNodes();
      const nodes = gltfNodes.map((n) => ids.get(n) ?? null);
      const materials = materialNames.map(material);
      const bone = (name: string) => {
        const index = extensions.VRMC_vrm?.humanoid?.humanBones?.[name]?.node;
        const node = typeof index === "number" ? gltfNodes[index] : undefined;
        return node && ids.has(node) ? node : undefined;
      };
      const eyeRest = (name: string) => {
        const eye = bone(name);
        return eye && { local: eye.getRotation(), parent: modelRotation(eye.getParentNode()) };
      };
      const head = bone("head");
      const lookAtRest = head && {
        head: modelRotation(head),
        leftEye: eyeRest("leftEye"),
        rightEye: eyeRest("rightEye"),
      };
      assets.vrm = utf8({ ...Object.fromEntries(vrmc), nodes, materials, lookAtRest });
    }
    // The whole file first when it draws a Mesh: the asset browser shows a file's first Asset it can draw.
    return renderers.size > 0 ? { scene: assets.scene, ...assets } : assets;
  },
});
