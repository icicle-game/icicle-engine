// biome-ignore-all lint/style/noNonNullAssertion: glTF arrays are indexed within their lengths.
// biome-ignore-all lint/suspicious/noExplicitAny: raw glTF JSON is untyped.
import {
  type Accessor,
  type Document,
  type ILogger,
  type JSONDocument,
  type Node,
  type Primitive,
  WebIO,
} from "@gltf-transform/core";
import {
  KHRMaterialsEmissiveStrength,
  KHRMaterialsUnlit,
  KHRMeshQuantization,
  KHRTextureTransform,
} from "@gltf-transform/extensions";
import {
  type ImportContext,
  type Importer,
  type JsonObject,
  type MaterialMapContext,
  type Schema,
  schema,
  shortestF32,
} from "@icicle-engine/core";
import { type BakedMesh, encodeBakedMesh, type SamplerKind } from "@icicle-engine/render";
import { bakeMesh } from "./bake-mesh.ts";
import { bakeWrappedTexture } from "./image-importer.ts";

/** Import Settings of a glTF, GLB or VRM file. */
export interface GltfSettings {
  /** Bake Outline Normals; defaults to on for VRM files, off otherwise. */
  readonly outlineNormals?: boolean | undefined;
}

const settings: Schema<GltfSettings> = schema.object({
  outlineNormals: schema.optional(schema.boolean()),
});

type Raw = Record<string, any>;
const utf8 = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
const triangles = 4;
const triangleStrip = 5;
const triangleFan = 6;
const nearest = 9728;
const clampToEdge = 33071;

/** `<prefix>/<name>` where the name is usable and unique among the items, `<prefix>/<index>` otherwise. */
function names(items: readonly { name?: string }[], prefix: string): string[] {
  return items.map(({ name }, i) => {
    const usable =
      typeof name === "string" &&
      name !== "" &&
      !/[#:\\]/.test(name) &&
      items.filter((x) => x.name === name).length === 1;
    return `${prefix}/${usable ? name : i}`;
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
    if (taken.has(id)) id = `${id}.${index}`;
    taken.add(id);
    ids.set(node, id);
    for (const child of node.listChildren()) visit(child, `${id}/`);
  };
  for (const node of roots) visit(node, "");
  return ids;
}

/** The node hierarchy as Scene JSON: Transform, ChildOf and MeshRenderer per node. */
function sceneJson(ids: Map<Node, string>, meshRef: (n: Node) => string | undefined) {
  const f32s = (v: number[]) => v.map((x) => shortestF32(Math.fround(x)));
  const same = (a: number[], b: number[]) => a.every((x, i) => x === b[i]);
  const entities = [...ids].map(([node, id]) => {
    const parent = node.getParentNode();
    const mesh = meshRef(node);
    const t = node.getTranslation();
    const r = node.getRotation();
    const s = node.getScale();
    return {
      id,
      components: {
        ...(parent && { "icicle.ChildOf": { parent: ids.get(parent) } }),
        ...(mesh && { "icicle.MeshRenderer": { mesh } }),
        "icicle.Transform": {
          ...(!same(t, [0, 0, 0]) && { translation: f32s(t) }),
          ...(!same(r, [0, 0, 0, 1]) && { rotation: f32s(r) }),
          ...(!same(s, [1, 1, 1]) && { scale: f32s(s) }),
        },
      },
    };
  });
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

const element = (a: Accessor | null, i: number, size: number, fallback: number[]): number[] =>
  a ? a.getElement(i, new Array(size)) : fallback;
const unorm8 = (c: number) => Math.round(Math.min(Math.max(c, 0), 1) * 255);

interface Streams {
  positions: number[];
  normals: number[];
  uvs: number[];
  colors: number[];
  joints: number[];
  weights: number[];
  morphs: { positions: number[]; normals: number[] }[];
}

/** Appends a primitive's vertices to the Mesh's streams and returns its triangles as Mesh vertices. */
function appendPrimitive(p: Primitive, into: Streams, targetCount: number): number[] {
  const position = p.getAttribute("POSITION")!;
  const normal = p.getAttribute("NORMAL");
  const list = triangleList(
    p.getMode(),
    p.getIndices()?.getArray() ?? [...Array(position.getCount()).keys()],
  );
  // Without normals each corner gets its own vertex, carrying its triangle's flat normal.
  const vertices = normal ? [...Array(position.getCount()).keys()] : list;
  const base = into.positions.length / 3;
  const color = p.getAttribute("COLOR_0");
  const joints = p.getAttribute("JOINTS_0");
  const weights = p.getAttribute("WEIGHTS_0");
  const targets = p.listTargets();
  for (const [k, v] of vertices.entries()) {
    into.positions.push(...element(position, v, 3, []));
    if (normal) into.normals.push(...element(normal, v, 3, []));
    else {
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
      into.normals.push(n[0]! / length, n[1]! / length, n[2]! / length);
    }
    // shortcut: a missing tangent stays zero; generate MikkTSpace tangents when normal maps need them.
    into.normals.push(...element(p.getAttribute("TANGENT"), v, 4, [0, 0, 0, 0]));
    into.uvs.push(...element(p.getAttribute("TEXCOORD_0"), v, 2, [0, 0]));
    const [r, g, b, a = 1] = element(color, v, color?.getElementSize() ?? 4, [1, 1, 1, 1]);
    into.colors.push(
      (unorm8(r!) | (unorm8(g!) << 8) | (unorm8(b!) << 16) | (unorm8(a) << 24)) >>> 0,
    );
    into.joints.push(...element(joints, v, 4, [0, 0, 0, 0]));
    into.weights.push(...element(weights, v, 4, [0, 0, 0, 0]).map((w) => Math.round(w * 65535)));
    for (let t = 0; t < targetCount; t++) {
      const target = targets[t];
      into.morphs[t]!.positions.push(
        ...element(target?.getAttribute("POSITION") ?? null, v, 3, [0, 0, 0]),
      );
      into.morphs[t]!.normals.push(
        ...element(target?.getAttribute("NORMAL") ?? null, v, 3, [0, 0, 0]),
      );
    }
  }
  return normal ? list.map((i) => i + base) : list.map((_, i) => i + base);
}

/** glTF 2.0 and VRM 1.0: Meshes, Materials through the Material Mappers, Textures, `#scene` and `#vrm`. */
export const gltfImporter: Importer<GltfSettings> = {
  id: "icicle.gltf",
  version: 1,
  extensions: [".gltf", ".glb", ".vrm"],
  produces: ["icicle.mesh", "icicle.material", "icicle.texture", "icicle.scene", "icicle.vrm"],
  kindOf: (name) => `icicle.${name.split("/", 1)[0]}`,
  settings,
  defaults: {},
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
      const mapper = ctx.materialMappers.find((x) => x.extension === (claimed[0] ?? ""));
      if (!mapper) throw new Error(`No Material Mapper takes ${name}.`);
      const mapCtx: MaterialMapContext = {
        warn: where,
        texture(source, colorSpace) {
          const info = source as Raw | undefined;
          if (typeof info?.index !== "number") return undefined;
          if ((info.texCoord ?? 0) !== 0)
            where(`a texture reads texCoord ${info.texCoord}; only texCoord 0 is read.`);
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
    let defaultMaterial: string | undefined;
    const materialOf = (p: Primitive): string => {
      const m = p.getMaterial();
      if (m) return ref("icicle.material", materialNames[root.listMaterials().indexOf(m)]!);
      if (!defaultMaterial) {
        // A source material named "default" keeps its name; the default one then takes the next index.
        defaultMaterial = materialNames.includes("material/default")
          ? `material/${materialRaws.length}`
          : "material/default";
        mapMaterial({}, defaultMaterial);
      }
      return ref("icicle.material", defaultMaterial);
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
    const meshes = root.listMeshes();
    const meshNames = names(json.meshes ?? [], "mesh");
    const outlineNormals = ctx.settings.outlineNormals ?? vrm;
    for (const [i, mesh] of meshes.entries()) {
      const primitives = mesh.listPrimitives().filter((p) => {
        const ok =
          [triangles, triangleStrip, triangleFan].includes(p.getMode()) &&
          p.getAttribute("POSITION");
        if (!ok) warn(`${meshNames[i]}: a primitive is not triangles; not imported.`);
        return ok;
      });
      if (primitives.some((p) => p.getAttribute("JOINTS_1"))) {
        warn(`${meshNames[i]}: only the first 4 joint influences of a vertex are kept.`);
      }
      const targetCount = Math.max(0, ...primitives.map((p) => p.listTargets().length));
      const streams: Streams = {
        positions: [],
        normals: [],
        uvs: [],
        colors: [],
        joints: [],
        weights: [],
        morphs: Array.from({ length: targetCount }, () => ({ positions: [], normals: [] })),
      };
      const sections = primitives.map((p) => ({
        material: materialOf(p),
        indices: new Uint32Array(appendPrimitive(p, streams, targetCount)),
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
      const skin = root
        .listNodes()
        .find((n) => n.getMesh() === mesh && n.getSkin())
        ?.getSkin();
      const baked: BakedMesh = {
        ...(await bakeMesh({ positions, sections }, { outlineNormals })),
        positions,
        normals: new Float32Array(streams.normals),
        attributes,
        ...(skinned && {
          joints: new Uint16Array(streams.joints),
          weights: new Uint16Array(streams.weights),
        }),
        ...(skin && {
          skin: {
            joints: skin.listJoints().map((j) => ids.get(j) ?? null),
            inverseBindMatrices: new Float32Array(skin.getInverseBindMatrices()?.getArray() ?? []),
          },
        }),
        ...(targetCount > 0 && {
          morphTargets: streams.morphs.map((m, t) => ({
            name: primitives.map((p) => p.listTargets()[t]?.getName()).find(Boolean) ?? `${t}`,
            weight: mesh.getWeights()[t] ?? 0,
            positions: new Float32Array(m.positions),
            ...(primitives.some((p) => p.listTargets()[t]?.getAttribute("NORMAL")) && {
              normals: new Float32Array(m.normals),
            }),
          })),
        }),
      };
      assets[meshNames[i]!] = encodeBakedMesh(baked);
    }

    const meshRef = (n: Node) => {
      const m = n.getMesh();
      const name = m && meshNames[meshes.indexOf(m)];
      return name && name in assets ? ref("icicle.mesh", name) : undefined;
    };
    assets.scene = new TextEncoder().encode(sceneJson(ids, meshRef));
    if (vrm) {
      const vrmc = Object.entries(extensions).filter(([k]) => k.startsWith("VRMC_"));
      // Node indices in the VRM extensions resolve to Scene Ids through `nodes`.
      const nodes = root.listNodes().map((n) => ids.get(n) ?? null);
      assets.vrm = utf8({ ...Object.fromEntries(vrmc), nodes });
    }
    return assets;
  },
};
