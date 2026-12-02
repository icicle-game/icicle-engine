import type { Optional } from "@icicle-engine/core";
import type { GpuSession, GraphBuffer, GraphBuilder, GraphTexture } from "@icicle-engine/gpu";
import type { MaterialTable } from "../materials/material-table.ts";
import { type InstancePool, instancePoolLibrary } from "../pools/instance-pool.ts";
import { type MeshSdfPool, meshSdfLibrary } from "../pools/mesh-sdf-pool.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable } from "../textures/texture-table.ts";
import { giMaterialLibrary } from "./gi-material-table.ts";
import { globalSdfWesl } from "./global-sdf.wesl.ts";
import { instanceSdfLibrary } from "./instance-sdf.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** Stacked 3D `rgba16float` Global SDF: `.r` = signed distance (meters), `.gba` = HDR emissive. */
    "icicle.globalSdf": GraphTexture;
    /** Stacked 3D `rgba8unorm` Surface Voxel Cache: `.rgb` = sqrt(albedo), `.a` = roughness. */
    "icicle.globalSurface": GraphTexture;
    /** `GlobalSdfUniforms` buffer describing cascade origins, voxel sizes and counts. */
    "icicle.globalSdfUniforms": GraphBuffer;
  }
}

export interface GlobalSdfOptions {
  readonly session: GpuSession;
  readonly instances: InstancePool;
  readonly meshSdf: MeshSdfPool;
  readonly materials: MaterialTable;
  readonly pages: TexturePages;
  readonly textures: TextureTable;
  /** Number of cascades (1..4); 1 by default. */
  readonly cascadeCount?: Optional<number>;
  /** Voxels per cascade edge (e.g. 32, 48, 64, 128); 32 by default. */
  readonly resolution?: Optional<number>;
  /** Half-extent (radius in meters) of each cascade; defaults to [8, 24, 72, 216]. */
  readonly cascadeRadii?: Optional<readonly number[]>;
}

export interface GlobalSdfUpdateParams {
  readonly cameraPos: readonly [number, number, number];
  readonly cameraForward?: Optional<readonly [number, number, number]>;
}

export interface GlobalSdfGraphHandles {
  /** Whether the volumes hold this frame's scene; false while the pipeline that fills them compiles. */
  readonly compiled: boolean;
  readonly sdf: GraphTexture;
  readonly surface: GraphTexture;
  readonly uniforms: GraphBuffer;
  /** `r32uint`: 1 + the index in `instances` of the Mesh Instance nearest each voxel, or 0. */
  readonly nearest: GraphTexture;
  readonly instances: GraphBuffer;
  readonly meshSdf: GraphBuffer;
}

export interface GlobalSdf {
  readonly cascadeCount: number;
  readonly resolution: number;
  readonly cascadeRadii: readonly number[];
  readonly sdfTexture: GPUTexture;
  readonly surfaceTexture: GPUTexture;
  readonly uniformBuffer: GPUBuffer;
  /** Updates camera origin snapping for the next dispatch. */
  update(params: GlobalSdfUpdateParams): void;
  /** Reconfigures cascade count, resolution or radii, recreating 3D textures as needed. */
  reconfigure(config: {
    readonly cascadeCount: number;
    readonly resolution: number;
    readonly cascadeRadii: readonly number[];
  }): void;
  /** Records the `gi.global_sdf` compute pass into `graph` and publishes its resources. */
  record(graph: GraphBuilder, markOutputs?: boolean): GlobalSdfGraphHandles;
  ready(): Promise<void>;
  destroy(): void;
}

const DEFAULT_RADII = [8, 24, 72, 216] as const;
const UNIFORM_BYTES = 96;

const injectShader = /* wgsl */ `
import icicle_instance_pool::Instance;
import icicle_instance_sdf::instance_sdf;
import icicle_gi_material::GiMaterial;
import icicle_texture::sample;
import icicle_global_sdf_local::GlobalSdfUniforms;

@group(0) @binding(0) var<uniform> cfg: GlobalSdfUniforms;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
// Binding 2: mesh_sdf, from link constants.
@group(0) @binding(3) var<storage, read> gi_materials: array<GiMaterial>;
@group(0) @binding(4) var global_sdf: texture_storage_3d<rgba16float, write>;
@group(0) @binding(5) var global_surface: texture_storage_3d<rgba8unorm, write>;
@group(0) @binding(6) var global_instances: texture_storage_3d<r32uint, write>;

@compute @workgroup_size(4, 4, 4) fn inject(@builtin(global_invocation_id) id: vec3u) {
  let n = cfg.info.y;
  let cascade_count = cfg.info.x;
  if (id.x >= n * cascade_count || id.y >= n || id.z >= n) { return; }

  let cascade = id.x / n;
  let vx = id.x - cascade * n;
  let c = cfg.cascades[cascade];
  let voxel_size = c.w;
  let world_p = c.xyz + (vec3f(f32(vx), f32(id.y), f32(id.z)) + 0.5 - 0.5 * f32(n)) * voxel_size;
  let min_radius = cfg.min_radii[cascade];

  var best_d = 0.5 * f32(n) * voxel_size;
  var best_inst = 0xffffffffu;
  var best_uv = vec2f(0.0);

  let inst_count = cfg.info.z;
  for (var i = 0u; i < inst_count; i++) {
    let inst = instances[i];
    if (inst.cluster_count == 0u || inst.sdf_id == 0u) { continue; }

    let sx = length(vec3f(inst.world[0].x, inst.world[1].x, inst.world[2].x));
    let sy = length(vec3f(inst.world[0].y, inst.world[1].y, inst.world[2].y));
    let sz = length(vec3f(inst.world[0].z, inst.world[1].z, inst.world[2].z));
    let world_r = inst.bounds.w * max(sx, max(sy, sz));
    if (world_r < min_radius) { continue; }

    let world_center = vec4f(inst.bounds.xyz, 1.0) * inst.world;
    if (length(world_p - world_center) - world_r >= max(best_d, 0.0)) { continue; }

    let hit = instance_sdf(inst, world_p);
    if (!hit.valid) { continue; }
    let world_d = hit.distance;

    var take = false;
    if (best_d < 0.0 && world_d < 0.0) {
      // Overlapping interiors keep the shallower negative distance for stable escape gradients.
      if (world_d > best_d) {
        take = true;
      }
    } else if (world_d < best_d) {
      take = true;
    }
    if (take) {
      best_d = world_d;
      best_inst = i;
      best_uv = hit.uv;
    }
  }

  var albedo = vec3f(0.0);
  var emissive = vec3f(0.0);
  var roughness = 1.0;

  if (best_inst != 0xffffffffu && abs(best_d) <= 4.0 * voxel_size) {
    let mat = gi_materials[instances[best_inst].material];
    let uv_scale = unpack2x16float(mat.textures_uv.z);
    let uv_offset = unpack2x16float(mat.textures_uv.w);
    let uv = best_uv * uv_scale + uv_offset;
    let grad_x = vec2f(0.125, 0.0);
    let grad_y = vec2f(0.0, 0.125);

    albedo = mat.base_color_roughness.rgb;
    if (mat.textures_uv.x != 0u) {
      albedo *= sample(mat.textures_uv.x, uv, grad_x, grad_y).rgb;
    }
    albedo = clamp(albedo, vec3f(0.0), vec3f(0.95));

    emissive = mat.emissive_flags.rgb;
    if (mat.textures_uv.y != 0u) {
      emissive *= sample(mat.textures_uv.y, uv, grad_x, grad_y).rgb;
    }
    emissive = max(emissive, vec3f(0.0));
    roughness = saturate(mat.base_color_roughness.a);
  }

  let coord = vec3u(id.x, id.y, id.z);
  textureStore(global_sdf, coord, vec4f(best_d, emissive));
  textureStore(global_surface, coord, vec4f(sqrt(albedo), roughness));
  textureStore(global_instances, coord, vec4u(best_inst + 1u));
}
`;

export function createGlobalSdf(options: GlobalSdfOptions): GlobalSdf {
  const { session, instances, meshSdf, materials, pages, textures } = options;
  const { device, tier } = session;

  const maxResFor = (count: number) =>
    Math.max(8, Math.floor(device.limits.maxTextureDimension3D / count / 4) * 4);
  let cascadeCount = Math.max(1, Math.min(4, options.cascadeCount ?? 1));
  let resolution = Math.max(8, Math.min(maxResFor(cascadeCount), options.resolution ?? 32));
  let cascadeRadii = normalizeRadii(cascadeCount, options.cascadeRadii);
  let cameraPos: readonly [number, number, number] = [0, 0, 0];
  let cameraForward: readonly [number, number, number] = [0, 0, 0];

  const libraries = new ShaderLibraries();
  libraries.register(instancePoolLibrary);
  libraries.register(meshSdfLibrary);
  libraries.register(instanceSdfLibrary);
  libraries.register(giMaterialLibrary);
  libraries.register(pages.library);
  libraries.register({
    name: "icicle_global_sdf_local",
    edition: "2026_pre",
    modules: {
      "./lib.wesl": globalSdfWesl,
      "./inject.wesl": injectShader,
    },
  });

  const group0Layout = device.createBindGroupLayout({
    label: "icicle.gi.globalSdf.g0",
    entries: [
      { binding: 0, visibility: GPUShaderStage.COMPUTE, buffer: { type: "uniform" } },
      { binding: 1, visibility: GPUShaderStage.COMPUTE, buffer: { type: "read-only-storage" } },
      { binding: 2, visibility: GPUShaderStage.COMPUTE, buffer: { type: "read-only-storage" } },
      { binding: 3, visibility: GPUShaderStage.COMPUTE, buffer: { type: "read-only-storage" } },
      {
        binding: 4,
        visibility: GPUShaderStage.COMPUTE,
        storageTexture: { access: "write-only", format: "rgba16float", viewDimension: "3d" },
      },
      {
        binding: 5,
        visibility: GPUShaderStage.COMPUTE,
        storageTexture: { access: "write-only", format: "rgba8unorm", viewDimension: "3d" },
      },
      {
        binding: 6,
        visibility: GPUShaderStage.COMPUTE,
        storageTexture: { access: "write-only", format: "r32uint", viewDimension: "3d" },
      },
    ],
  });

  const pipelineLayout = device.createPipelineLayout({
    label: "icicle.gi.globalSdf",
    bindGroupLayouts: [group0Layout, pages.layout],
  });

  const injectPipe = session.pipelines.compute(`icicle.gi.global_sdf/${tier}`, {
    shader: () =>
      libraries.link({
        root: "icicle_global_sdf_local::inject",
        tier,
        features: device.features,
        constants: { mesh_sdf_group: 0, mesh_sdf_binding: 2 },
      }),
    descriptor: {
      label: "icicle.gi.global_sdf",
      layout: pipelineLayout,
      compute: { entryPoint: "inject" },
    },
  });

  const uniformBuffer = session.createBuffer({
    label: "icicle.globalSdfUniforms",
    size: UNIFORM_BYTES,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });

  const createVolumes = () => {
    const size: [number, number, number] = [resolution * cascadeCount, resolution, resolution];
    const usage =
      GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.STORAGE_BINDING | GPUTextureUsage.COPY_SRC;
    return {
      sdf: session.createTexture({
        label: "icicle.globalSdf",
        dimension: "3d",
        format: "rgba16float",
        size,
        usage,
      }),
      surface: session.createTexture({
        label: "icicle.globalSurface",
        dimension: "3d",
        format: "rgba8unorm",
        size,
        usage,
      }),
      instances: session.createTexture({
        label: "icicle.globalInstances",
        dimension: "3d",
        format: "r32uint",
        size,
        usage,
      }),
    };
  };

  let volumes = createVolumes();

  function writeUniforms(): void {
    const buf = new ArrayBuffer(UNIFORM_BYTES);
    const u32 = new Uint32Array(buf);
    const f32 = new Float32Array(buf);
    u32[0] = cascadeCount;
    u32[1] = resolution;
    u32[2] = instances.length;
    for (let c = 0; c < 4; c++) {
      const radius = cascadeRadii[Math.min(c, cascadeRadii.length - 1)] ?? DEFAULT_RADII[c] ?? 8;
      const voxelSize = (2 * radius) / resolution;
      const snap = 4 * voxelSize;
      const shift = 0.45 * radius;
      const ox = Math.round((cameraPos[0] + cameraForward[0] * shift) / snap) * snap;
      const oy = Math.round((cameraPos[1] + cameraForward[1] * shift * 0.5) / snap) * snap;
      const oz = Math.round((cameraPos[2] + cameraForward[2] * shift) / snap) * snap;
      const base = 4 + c * 4;
      f32[base] = ox;
      f32[base + 1] = oy;
      f32[base + 2] = oz;
      f32[base + 3] = voxelSize;
      // Cascade 0 includes all objects; coarser cascades skip objects smaller than one voxel.
      f32[20 + c] = c === 0 ? 0 : voxelSize;
    }
    device.queue.writeBuffer(uniformBuffer, 0, buf);
  }

  function record(graph: GraphBuilder, markOutputs = false): GlobalSdfGraphHandles {
    writeUniforms();
    const uniforms = graph.importBuffer("icicle.globalSdfUniforms", uniformBuffer);
    const instBuf = graph.importBuffer("icicle.gi.instances", instances.upload(session));
    const sdfPoolBuf = graph.importBuffer("icicle.gi.meshSdf", meshSdf.buffer);
    const giMatBuf = graph.importBuffer(
      "icicle.gi.materials",
      materials.giMaterials.upload(session),
    );
    const texTableBuf = graph.importBuffer("icicle.gi.texturePages", textures.upload(session));
    const sdfTex = graph.importTexture("icicle.globalSdf", volumes.sdf);
    const surfTex = graph.importTexture("icicle.globalSurface", volumes.surface);
    const instTex = graph.importTexture("icicle.globalInstances", volumes.instances);

    const groupsX = Math.ceil((resolution * cascadeCount) / 4);
    const groupsYZ = Math.ceil(resolution / 4);

    graph.computePass(
      "gi.global_sdf",
      {
        reads: [
          [uniforms, "uniform"],
          [instBuf, "storage"],
          [sdfPoolBuf, "storage"],
          [giMatBuf, "storage"],
          [texTableBuf, "storage"],
        ],
        writes: [
          [sdfTex, "storage"],
          [surfTex, "storage"],
          [instTex, "storage"],
        ],
      },
      (pass, r) => {
        if (!injectPipe.pipeline) return;
        const g0 = device.createBindGroup({
          label: "icicle.gi.globalSdf.g0",
          layout: group0Layout,
          entries: [
            { binding: 0, resource: { buffer: r.buffer(uniforms) } },
            { binding: 1, resource: { buffer: r.buffer(instBuf) } },
            { binding: 2, resource: { buffer: r.buffer(sdfPoolBuf) } },
            { binding: 3, resource: { buffer: r.buffer(giMatBuf) } },
            { binding: 4, resource: r.texture(sdfTex).createView() },
            { binding: 5, resource: r.texture(surfTex).createView() },
            { binding: 6, resource: r.texture(instTex).createView() },
          ],
        });
        pass.setPipeline(injectPipe.pipeline);
        pass.setBindGroup(0, g0);
        pass.setBindGroup(1, pages.bindGroup(r.buffer(texTableBuf)));
        pass.dispatchWorkgroups(groupsX, groupsYZ, groupsYZ);
      },
    );

    graph.publish("icicle.globalSdf", sdfTex);
    graph.publish("icicle.globalSurface", surfTex);
    graph.publish("icicle.globalSdfUniforms", uniforms);
    if (markOutputs) {
      graph.output(sdfTex);
      graph.output(surfTex);
    }
    return {
      compiled: injectPipe.pipeline !== undefined,
      sdf: sdfTex,
      surface: surfTex,
      uniforms,
      nearest: instTex,
      instances: instBuf,
      meshSdf: sdfPoolBuf,
    };
  }

  return {
    get cascadeCount() {
      return cascadeCount;
    },
    get resolution() {
      return resolution;
    },
    get cascadeRadii() {
      return cascadeRadii;
    },
    get sdfTexture() {
      return volumes.sdf;
    },
    get surfaceTexture() {
      return volumes.surface;
    },
    uniformBuffer,
    update(params) {
      cameraPos = params.cameraPos;
      cameraForward = params.cameraForward ?? [0, 0, 0];
    },
    reconfigure(config) {
      const nextCount = Math.max(1, Math.min(4, config.cascadeCount));
      const nextRes = Math.max(8, Math.min(maxResFor(nextCount), config.resolution));
      const nextRadii = normalizeRadii(nextCount, config.cascadeRadii);
      const dimsChanged = nextCount !== cascadeCount || nextRes !== resolution;
      cascadeCount = nextCount;
      resolution = nextRes;
      cascadeRadii = nextRadii;
      if (dimsChanged) {
        volumes.sdf.destroy();
        volumes.surface.destroy();
        volumes.instances.destroy();
        volumes = createVolumes();
      }
    },
    record,
    async ready() {
      await session.pipelines.ready();
    },
    destroy() {
      volumes.sdf.destroy();
      volumes.surface.destroy();
      volumes.instances.destroy();
      uniformBuffer.destroy();
    },
  };
}

function normalizeRadii(count: number, input?: readonly number[]): number[] {
  const out: number[] = [];
  for (let i = 0; i < count; i++) {
    const v = input?.[i];
    out.push(typeof v === "number" && v > 0 ? v : (DEFAULT_RADII[i] ?? 8 * 3 ** i));
  }
  return out;
}
