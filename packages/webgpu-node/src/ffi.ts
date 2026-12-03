import { CString, dlopen, FFIType, type Pointer, suffix } from "bun:ffi";
import { existsSync, readdirSync } from "node:fs";
import { basename, dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const libFileName =
  process.platform === "win32" ? `icicle_webgpu.${suffix}` : `libicicle_webgpu.${suffix}`;

const wgpuFileName =
  process.platform === "win32" ? `wgpu_native.${suffix}` : `libwgpu_native.${suffix}`;

const nativeDir = resolve(join(dirname(fileURLToPath(import.meta.url)), "../native"));

export const defaultWebGpuLibPath: string = resolve(join(nativeDir, "build", libFileName));

/** Resolves a native library across direct build output, multi-config `Release/`, and executable sibling. */
function findBuiltLibrary(
  repoPath: string,
  execPath: string,
  libName: string,
  exists: (path: string) => boolean,
): string | undefined {
  const direct = resolve(repoPath);
  if (exists(direct)) return direct;
  const release = resolve(join(dirname(direct), "Release", basename(direct)));
  if (exists(release)) return release;
  const sibling = resolve(join(dirname(execPath), libName));
  if (exists(sibling)) return sibling;
  return undefined;
}

/** Resolves the WebGPU native shared library for repo, portable bundle, or compiled executable runs. */
export function resolveWebGpuLibPath(
  options: {
    readonly override?: string | undefined;
    readonly repoPath?: string;
    readonly execPath?: string;
    readonly libName?: string;
    readonly exists?: (path: string) => boolean;
  } = {},
): string {
  const {
    override = process.env.ICICLE_WEBGPU_LIB,
    repoPath = defaultWebGpuLibPath,
    execPath = process.execPath,
    libName = libFileName,
    exists = existsSync,
  } = options;
  if (override) return resolve(override);
  return findBuiltLibrary(repoPath, execPath, libName, exists) ?? resolve(repoPath);
}

/** A native shared library or license file packaged beside a standalone desktop executable. */
export interface NativeArtifactFile {
  readonly name: string;
  readonly path: string;
}

/** Built native libraries and license notices owned by `@icicle-engine/webgpu-node`. */
export interface WebGpuNativeArtifacts {
  readonly libraries: readonly NativeArtifactFile[];
  readonly licenses: readonly NativeArtifactFile[];
  readonly missing: readonly string[];
}

/** Locates `icicle_webgpu`, `wgpu_native`, and their third-party license files for packaging. */
export function webGpuNativeArtifacts(
  options: {
    readonly buildDir?: string;
    readonly licenseDir?: string;
    readonly execPath?: string;
    readonly exists?: (path: string) => boolean;
    readonly listDir?: (dir: string) => readonly string[];
  } = {},
): WebGpuNativeArtifacts {
  const {
    buildDir = join(nativeDir, "build"),
    licenseDir = nativeDir,
    execPath = process.execPath,
    exists = existsSync,
    listDir = (dir: string) => (exists(dir) ? readdirSync(dir) : []),
  } = options;

  const libraries: NativeArtifactFile[] = [];
  const missing: string[] = [];
  for (const name of [libFileName, wgpuFileName]) {
    const found = findBuiltLibrary(join(buildDir, name), execPath, name, exists);
    if (found) libraries.push({ name, path: found });
    else missing.push(name);
  }
  const licenses: NativeArtifactFile[] = [...listDir(licenseDir)]
    .filter((name) => name.startsWith("LICENSE"))
    .sort()
    .map((name) => ({ name, path: resolve(join(licenseDir, name)) }));
  return { libraries, licenses, missing };
}

const encoder = new TextEncoder();
const emptyCstr = new Uint8Array([0]);

const cstrCache = new Map<string, Uint8Array>();

export function cstr(s: string | undefined | null): Uint8Array {
  if (!s) return emptyCstr;
  return encoder.encode(`${s}\0`);
}

export function internCstr(s: string | undefined | null): Uint8Array {
  if (!s) return emptyCstr;
  const cached = cstrCache.get(s);
  if (cached) return cached;
  const encoded = encoder.encode(`${s}\0`);
  if (cstrCache.size < 256) {
    cstrCache.set(s, encoded);
  }
  return encoded;
}

export function readCString(p: Pointer | bigint | null): string {
  return p ? new CString(Number(p) as Pointer).toString() : "";
}

const SYMBOLS = {
  icicle_wgpu_last_error: { args: [], returns: FFIType.ptr },
  icicle_wgpu_create_instance: { args: [], returns: FFIType.u64 },
  icicle_wgpu_instance_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_request_adapter: {
    args: [FFIType.u64, FFIType.i32, FFIType.i32],
    returns: FFIType.ptr,
  },
  icicle_wgpu_adapter_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_adapter_request_device: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.ptr,
  },
  icicle_wgpu_device_poll: { args: [FFIType.u64, FFIType.i32], returns: FFIType.i32 },
  icicle_wgpu_device_has_pending_events: { args: [FFIType.u64], returns: FFIType.i32 },
  icicle_wgpu_device_drain_errors: { args: [FFIType.u64], returns: FFIType.ptr },
  icicle_wgpu_device_poll_lost: { args: [FFIType.u64], returns: FFIType.ptr },
  icicle_wgpu_device_destroy: { args: [FFIType.u64, FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_release: { args: [FFIType.u64, FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_get_vulkan_handles: {
    args: [FFIType.u64, FFIType.u64],
    returns: FFIType.ptr,
  },
  icicle_wgpu_device_push_error_scope: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_device_pop_error_scope: { args: [FFIType.u64], returns: FFIType.u64 },
  icicle_wgpu_async_status: { args: [FFIType.u64], returns: FFIType.i32 },
  icicle_wgpu_async_poll: { args: [FFIType.u64], returns: FFIType.ptr },
  icicle_wgpu_device_create_buffer: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.i32, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_buffer_map_async: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.u64,
  },
  icicle_wgpu_buffer_get_mapped_range: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.i32],
    returns: FFIType.ptr,
  },
  icicle_wgpu_buffer_unmap: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_buffer_destroy: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_buffer_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_texture: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_texture_create_view_default: {
    args: [FFIType.u64],
    returns: FFIType.u64,
  },
  icicle_wgpu_texture_create_view_bin: {
    args: [
      FFIType.u64,
      FFIType.ptr,
      FFIType.ptr,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u64,
      FFIType.ptr,
    ],
    returns: FFIType.u64,
  },
  icicle_wgpu_texture_get_vulkan_image: { args: [FFIType.u64], returns: FFIType.u64 },
  icicle_wgpu_texture_view_get_vulkan_image_view: { args: [FFIType.u64], returns: FFIType.u64 },
  icicle_wgpu_texture_destroy: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_texture_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_texture_view_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_sampler: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_sampler_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_bind_group_layout: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_bgl_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_pipeline_layout: {
    args: [FFIType.u64, FFIType.u32, FFIType.ptr, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_pipeline_layout_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_bind_group_bin: {
    args: [FFIType.u64, FFIType.u64, FFIType.u32, FFIType.ptr, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_bg_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_shader_module: {
    args: [FFIType.u64, FFIType.ptr, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_shader_module_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_compute_pipeline: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_compute_pipeline_get_bgl: {
    args: [FFIType.u64, FFIType.u32],
    returns: FFIType.u64,
  },
  icicle_wgpu_compute_pipeline_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_render_pipeline: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_render_pipeline_get_bgl: {
    args: [FFIType.u64, FFIType.u32],
    returns: FFIType.u64,
  },
  icicle_wgpu_render_pipeline_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_query_set: {
    args: [FFIType.u64, FFIType.ptr, FFIType.u32, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_query_set_destroy: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_query_set_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_queue_write_buffer: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.ptr, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_queue_write_texture: {
    args: [
      FFIType.u64,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.ptr,
      FFIType.ptr,
      FFIType.u64,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
    ],
    returns: FFIType.void,
  },
  icicle_wgpu_queue_submit: {
    args: [FFIType.u64, FFIType.u32, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_queue_on_submitted_work_done: { args: [FFIType.u64], returns: FFIType.u64 },
  icicle_wgpu_queue_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_command_encoder: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_encoder_begin_render_pass_bin: {
    args: [FFIType.u64, FFIType.ptr, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_encoder_begin_compute_pass: {
    args: [FFIType.u64, FFIType.ptr, FFIType.u64, FFIType.u32, FFIType.u32],
    returns: FFIType.u64,
  },
  icicle_wgpu_encoder_copy_buffer_to_buffer: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_copy_buffer_to_texture: {
    args: [
      FFIType.u64,
      FFIType.u64,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.ptr,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
    ],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_copy_texture_to_buffer: {
    args: [
      FFIType.u64,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.ptr,
      FFIType.u64,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
    ],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_copy_texture_to_texture: {
    args: [
      FFIType.u64,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.ptr,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
      FFIType.ptr,
      FFIType.u32,
      FFIType.u32,
      FFIType.u32,
    ],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_clear_buffer: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_resolve_query_set: {
    args: [FFIType.u64, FFIType.u64, FFIType.u32, FFIType.u32, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_transition_textures: {
    args: [FFIType.u64, FFIType.u32, FFIType.ptr, FFIType.u32, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_push_debug_group: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_pop_debug_group: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_encoder_insert_debug_marker: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_encoder_finish: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_encoder_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_command_buffer_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_compute_pass_set_pipeline: {
    args: [FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_compute_pass_set_bind_group: {
    args: [FFIType.u64, FFIType.u32, FFIType.u64, FFIType.u32, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_compute_pass_dispatch: {
    args: [FFIType.u64, FFIType.u32, FFIType.u32, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_compute_pass_dispatch_indirect: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_compute_pass_end: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_compute_pass_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_render_pass_set_pipeline: {
    args: [FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_set_bind_group: {
    args: [FFIType.u64, FFIType.u32, FFIType.u64, FFIType.u32, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_set_vertex_buffer: {
    args: [FFIType.u64, FFIType.u32, FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_set_index_buffer: {
    args: [FFIType.u64, FFIType.u64, FFIType.ptr, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_set_viewport: {
    args: [
      FFIType.u64,
      FFIType.f32,
      FFIType.f32,
      FFIType.f32,
      FFIType.f32,
      FFIType.f32,
      FFIType.f32,
    ],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_set_scissor_rect: {
    args: [FFIType.u64, FFIType.u32, FFIType.u32, FFIType.u32, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_set_blend_constant: {
    args: [FFIType.u64, FFIType.f64, FFIType.f64, FFIType.f64, FFIType.f64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_set_stencil_reference: {
    args: [FFIType.u64, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_draw: {
    args: [FFIType.u64, FFIType.u32, FFIType.u32, FFIType.u32, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_draw_indexed: {
    args: [FFIType.u64, FFIType.u32, FFIType.u32, FFIType.u32, FFIType.i32, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_draw_indirect: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_draw_indexed_indirect: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_multi_draw_indirect: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.u32, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_multi_draw_indexed_indirect: {
    args: [FFIType.u64, FFIType.u64, FFIType.u64, FFIType.u32, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_execute_bundles: {
    args: [FFIType.u64, FFIType.u32, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_begin_occlusion_query: {
    args: [FFIType.u64, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_render_pass_end_occlusion_query: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_render_pass_end: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_render_pass_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_device_create_render_bundle_encoder: {
    args: [FFIType.u64, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_rbe_set_pipeline: { args: [FFIType.u64, FFIType.u64], returns: FFIType.void },
  icicle_wgpu_rbe_set_bind_group: {
    args: [FFIType.u64, FFIType.u32, FFIType.u64, FFIType.u32, FFIType.ptr],
    returns: FFIType.void,
  },
  icicle_wgpu_rbe_set_vertex_buffer: {
    args: [FFIType.u64, FFIType.u32, FFIType.u64, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_rbe_set_index_buffer: {
    args: [FFIType.u64, FFIType.u64, FFIType.ptr, FFIType.u64, FFIType.u64],
    returns: FFIType.void,
  },
  icicle_wgpu_rbe_draw: {
    args: [FFIType.u64, FFIType.u32, FFIType.u32, FFIType.u32, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_rbe_draw_indexed: {
    args: [FFIType.u64, FFIType.u32, FFIType.u32, FFIType.u32, FFIType.i32, FFIType.u32],
    returns: FFIType.void,
  },
  icicle_wgpu_rbe_finish: { args: [FFIType.u64, FFIType.ptr], returns: FFIType.u64 },
  icicle_wgpu_rbe_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_rb_release: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_create_surface: {
    args: [FFIType.u64, FFIType.ptr, FFIType.ptr, FFIType.ptr],
    returns: FFIType.u64,
  },
  icicle_wgpu_surface_configure: {
    args: [
      FFIType.u64,
      FFIType.u64,
      FFIType.u64,
      FFIType.ptr,
      FFIType.u64,
      FFIType.u32,
      FFIType.u32,
      FFIType.ptr,
      FFIType.ptr,
    ],
    returns: FFIType.i32,
  },
  icicle_wgpu_surface_get_current_texture: { args: [FFIType.u64], returns: FFIType.ptr },
  icicle_wgpu_surface_present: { args: [FFIType.u64], returns: FFIType.i32 },
  icicle_wgpu_surface_unconfigure: { args: [FFIType.u64], returns: FFIType.void },
  icicle_wgpu_surface_destroy: { args: [FFIType.u64], returns: FFIType.void },
} as const;

export interface WebGpuSymbols {
  icicle_wgpu_last_error(): Pointer | bigint | null;
  icicle_wgpu_create_instance(): bigint;
  icicle_wgpu_instance_release(a0: bigint): void;
  icicle_wgpu_request_adapter(a0: bigint, a1: number, a2: number): Pointer | bigint | null;
  icicle_wgpu_adapter_release(a0: bigint): void;
  icicle_wgpu_adapter_request_device(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): Pointer | bigint | null;
  icicle_wgpu_device_poll(a0: bigint, a1: number): number;
  icicle_wgpu_device_has_pending_events(a0: bigint): number;
  icicle_wgpu_device_drain_errors(a0: bigint): Pointer | bigint | null;
  icicle_wgpu_device_poll_lost(a0: bigint): Pointer | bigint | null;
  icicle_wgpu_device_destroy(a0: bigint, a1: bigint): void;
  icicle_wgpu_device_release(a0: bigint, a1: bigint): void;
  icicle_wgpu_device_get_vulkan_handles(a0: bigint, a1: bigint): Pointer | bigint | null;
  icicle_wgpu_device_push_error_scope(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_device_pop_error_scope(a0: bigint): bigint;
  icicle_wgpu_async_status(a0: bigint): number;
  icicle_wgpu_async_poll(a0: bigint): Pointer | bigint | null;
  icicle_wgpu_device_create_buffer(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: number,
    a4: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_buffer_map_async(a0: bigint, a1: bigint, a2: bigint, a3: bigint): bigint;
  icicle_wgpu_buffer_get_mapped_range(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: number,
  ): Pointer | bigint | null;
  icicle_wgpu_buffer_unmap(a0: bigint): void;
  icicle_wgpu_buffer_destroy(a0: bigint): void;
  icicle_wgpu_buffer_release(a0: bigint): void;
  icicle_wgpu_device_create_texture(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_texture_create_view_default(a0: bigint): bigint;
  icicle_wgpu_texture_create_view_bin(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a3: number,
    a4: number,
    a5: number,
    a6: number,
    a7: number,
    a8: bigint,
    a9: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_texture_get_vulkan_image(a0: bigint): bigint;
  icicle_wgpu_texture_view_get_vulkan_image_view(a0: bigint): bigint;
  icicle_wgpu_texture_destroy(a0: bigint): void;
  icicle_wgpu_texture_release(a0: bigint): void;
  icicle_wgpu_texture_view_release(a0: bigint): void;
  icicle_wgpu_device_create_sampler(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_sampler_release(a0: bigint): void;
  icicle_wgpu_device_create_bind_group_layout(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_bgl_release(a0: bigint): void;
  icicle_wgpu_device_create_pipeline_layout(
    a0: bigint,
    a1: number,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a3: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_pipeline_layout_release(a0: bigint): void;
  icicle_wgpu_device_create_bind_group_bin(
    a0: bigint,
    a1: bigint,
    a2: number,
    a3: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a4: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_bg_release(a0: bigint): void;
  icicle_wgpu_device_create_shader_module(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_shader_module_release(a0: bigint): void;
  icicle_wgpu_device_create_compute_pipeline(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_compute_pipeline_get_bgl(a0: bigint, a1: number): bigint;
  icicle_wgpu_compute_pipeline_release(a0: bigint): void;
  icicle_wgpu_device_create_render_pipeline(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_render_pipeline_get_bgl(a0: bigint, a1: number): bigint;
  icicle_wgpu_render_pipeline_release(a0: bigint): void;
  icicle_wgpu_device_create_query_set(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a2: number,
    a3: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_query_set_destroy(a0: bigint): void;
  icicle_wgpu_query_set_release(a0: bigint): void;
  icicle_wgpu_queue_write_buffer(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a4: bigint,
  ): void;
  icicle_wgpu_queue_write_texture(
    a0: bigint,
    a1: bigint,
    a2: number,
    a3: number,
    a4: number,
    a5: number,
    a6: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a7: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a8: bigint,
    a9: bigint,
    a10: number,
    a11: number,
    a12: number,
    a13: number,
    a14: number,
  ): void;
  icicle_wgpu_queue_submit(
    a0: bigint,
    a1: number,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_queue_on_submitted_work_done(a0: bigint): bigint;
  icicle_wgpu_queue_release(a0: bigint): void;
  icicle_wgpu_device_create_command_encoder(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_encoder_begin_render_pass_bin(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_encoder_begin_compute_pass(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a2: bigint,
    a3: number,
    a4: number,
  ): bigint;
  icicle_wgpu_encoder_copy_buffer_to_buffer(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: bigint,
    a4: bigint,
    a5: bigint,
  ): void;
  icicle_wgpu_encoder_copy_buffer_to_texture(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: number,
    a4: number,
    a5: bigint,
    a6: number,
    a7: number,
    a8: number,
    a9: number,
    a10: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a11: number,
    a12: number,
    a13: number,
  ): void;
  icicle_wgpu_encoder_copy_texture_to_buffer(
    a0: bigint,
    a1: bigint,
    a2: number,
    a3: number,
    a4: number,
    a5: number,
    a6: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a7: bigint,
    a8: bigint,
    a9: number,
    a10: number,
    a11: number,
    a12: number,
    a13: number,
  ): void;
  icicle_wgpu_encoder_copy_texture_to_texture(
    a0: bigint,
    a1: bigint,
    a2: number,
    a3: number,
    a4: number,
    a5: number,
    a6: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a7: bigint,
    a8: number,
    a9: number,
    a10: number,
    a11: number,
    a12: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a13: number,
    a14: number,
    a15: number,
  ): void;
  icicle_wgpu_encoder_clear_buffer(a0: bigint, a1: bigint, a2: bigint, a3: bigint): void;
  icicle_wgpu_encoder_resolve_query_set(
    a0: bigint,
    a1: bigint,
    a2: number,
    a3: number,
    a4: bigint,
    a5: bigint,
  ): void;
  icicle_wgpu_encoder_transition_textures(
    a0: bigint,
    a1: number,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a3: number,
    a4: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_encoder_push_debug_group(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_encoder_pop_debug_group(a0: bigint): void;
  icicle_wgpu_encoder_insert_debug_marker(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_encoder_finish(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_encoder_release(a0: bigint): void;
  icicle_wgpu_command_buffer_release(a0: bigint): void;
  icicle_wgpu_compute_pass_set_pipeline(a0: bigint, a1: bigint): void;
  icicle_wgpu_compute_pass_set_bind_group(
    a0: bigint,
    a1: number,
    a2: bigint,
    a3: number,
    a4: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_compute_pass_dispatch(a0: bigint, a1: number, a2: number, a3: number): void;
  icicle_wgpu_compute_pass_dispatch_indirect(a0: bigint, a1: bigint, a2: bigint): void;
  icicle_wgpu_compute_pass_end(a0: bigint): void;
  icicle_wgpu_compute_pass_release(a0: bigint): void;
  icicle_wgpu_render_pass_set_pipeline(a0: bigint, a1: bigint): void;
  icicle_wgpu_render_pass_set_bind_group(
    a0: bigint,
    a1: number,
    a2: bigint,
    a3: number,
    a4: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_render_pass_set_vertex_buffer(
    a0: bigint,
    a1: number,
    a2: bigint,
    a3: bigint,
    a4: bigint,
  ): void;
  icicle_wgpu_render_pass_set_index_buffer(
    a0: bigint,
    a1: bigint,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a3: bigint,
    a4: bigint,
  ): void;
  icicle_wgpu_render_pass_set_viewport(
    a0: bigint,
    a1: number,
    a2: number,
    a3: number,
    a4: number,
    a5: number,
    a6: number,
  ): void;
  icicle_wgpu_render_pass_set_scissor_rect(
    a0: bigint,
    a1: number,
    a2: number,
    a3: number,
    a4: number,
  ): void;
  icicle_wgpu_render_pass_set_blend_constant(
    a0: bigint,
    a1: number,
    a2: number,
    a3: number,
    a4: number,
  ): void;
  icicle_wgpu_render_pass_set_stencil_reference(a0: bigint, a1: number): void;
  icicle_wgpu_render_pass_draw(a0: bigint, a1: number, a2: number, a3: number, a4: number): void;
  icicle_wgpu_render_pass_draw_indexed(
    a0: bigint,
    a1: number,
    a2: number,
    a3: number,
    a4: number,
    a5: number,
  ): void;
  icicle_wgpu_render_pass_draw_indirect(a0: bigint, a1: bigint, a2: bigint): void;
  icicle_wgpu_render_pass_draw_indexed_indirect(a0: bigint, a1: bigint, a2: bigint): void;
  icicle_wgpu_render_pass_multi_draw_indirect(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: number,
    a4: bigint,
    a5: bigint,
  ): void;
  icicle_wgpu_render_pass_multi_draw_indexed_indirect(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: number,
    a4: bigint,
    a5: bigint,
  ): void;
  icicle_wgpu_render_pass_execute_bundles(
    a0: bigint,
    a1: number,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_render_pass_begin_occlusion_query(a0: bigint, a1: number): void;
  icicle_wgpu_render_pass_end_occlusion_query(a0: bigint): void;
  icicle_wgpu_render_pass_end(a0: bigint): void;
  icicle_wgpu_render_pass_release(a0: bigint): void;
  icicle_wgpu_device_create_render_bundle_encoder(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_rbe_set_pipeline(a0: bigint, a1: bigint): void;
  icicle_wgpu_rbe_set_bind_group(
    a0: bigint,
    a1: number,
    a2: bigint,
    a3: number,
    a4: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): void;
  icicle_wgpu_rbe_set_vertex_buffer(
    a0: bigint,
    a1: number,
    a2: bigint,
    a3: bigint,
    a4: bigint,
  ): void;
  icicle_wgpu_rbe_set_index_buffer(
    a0: bigint,
    a1: bigint,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a3: bigint,
    a4: bigint,
  ): void;
  icicle_wgpu_rbe_draw(a0: bigint, a1: number, a2: number, a3: number, a4: number): void;
  icicle_wgpu_rbe_draw_indexed(
    a0: bigint,
    a1: number,
    a2: number,
    a3: number,
    a4: number,
    a5: number,
  ): void;
  icicle_wgpu_rbe_finish(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_rbe_release(a0: bigint): void;
  icicle_wgpu_rb_release(a0: bigint): void;
  icicle_wgpu_create_surface(
    a0: bigint,
    a1: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a2: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a3: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): bigint;
  icicle_wgpu_surface_configure(
    a0: bigint,
    a1: bigint,
    a2: bigint,
    a3: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a4: bigint,
    a5: number,
    a6: number,
    a7: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
    a8: Pointer | Uint8Array | BigUint64Array | Uint32Array | null,
  ): number;
  icicle_wgpu_surface_get_current_texture(a0: bigint): Pointer | bigint | null;
  icicle_wgpu_surface_present(a0: bigint): number;
  icicle_wgpu_surface_unconfigure(a0: bigint): void;
  icicle_wgpu_surface_destroy(a0: bigint): void;
}

const cache = new Map<string, WebGpuSymbols>();

export function loadWebGpuSymbols(): WebGpuSymbols {
  const libPath = resolveWebGpuLibPath();
  const existing = cache.get(libPath);
  if (existing) return existing;
  const syms = dlopen(libPath, SYMBOLS).symbols as unknown as WebGpuSymbols;
  cache.set(libPath, syms);
  return syms;
}
