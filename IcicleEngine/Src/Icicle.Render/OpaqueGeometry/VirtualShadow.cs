using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>What the <see cref="SunPages"/> of a View did in its last frame.</summary>
/// <param name="Wanted">Pages that something looked at.</param>
/// <param name="Drawn">Those that were not there yet, or in which something had moved.</param>
/// <param name="Missing">Those the map, or their clusters the lists of the frame, had no room for; coarser ones took their place.</param>
/// <param name="Clusters">How many clusters were to be drawn, once for each page they touch.</param>
/// <param name="MostClusters">How many there is room for.</param>
public sealed record SunPageStats(uint Wanted, uint Drawn, uint Missing, uint Clusters, uint MostClusters);

/// <summary>
/// Keeps the <see cref="SunPages"/> of each View. After the scene is drawn it notes which pages the pixels look at, finds a place in the
/// shadow map for those that have none, and lists the clusters to draw into them and into those in which something moved. All other pages
/// stay as they are, also while nothing looks at them, until others need their place.
/// </summary>
internal sealed class VirtualShadow : IDisposable
{
    /// <summary>By how many levels the pages for what is in the air are coarser than those for surfaces.</summary>
    public const int CoarserInAir = 2;

    /// <summary>The feature of a device that lets a triangle end where its page does.</summary>
    public const string ClipFeature = "clip-distances";

    /// <summary>A slot of the instance pool and one of the shadow map share a word.</summary>
    private const int InstanceBits = 20;
    private const int MostInstances = 1 << InstanceBits;
    private const int MostPages = 1 << (32 - InstanceBits);

    private const int Cells = SunPages.Levels * SunPages.Grid * SunPages.Grid;
    private const int HeaderWords = 16;
    private const int RowsAt = HeaderWords + Cells;
    private const int SlotsAt = RowsAt + SunPages.Levels * SunPages.Grid;
    private const int ChunkWords = 3;
    private const int PairWords = 3;

    /// <summary>Pixels of the View along a side for each ray through the air that is looked at.</summary>
    private const uint AirStep = 32;

    // shortcut: fine pages wait for the next frame when more clusters than this are to be drawn; draw in several rounds when scenes reach it.
    private const int MostPairs = 1 << 21;

    private static readonly string FrameWesl = $$"""
import icicle_view::{View, SunPages, page_at, page_place, page_level, page_levels, page_grid, page_inner, page_border, page_texels, finest_texel};

struct PageFrame {
  world_from_clip: mat4x4f,
  // Places for pages in the map.
  slots: u32,
  // Spheres in which something changed since the last frame.
  changes: u32,
  // Whether no page is right any more.
  none_left: u32,
  // Whether something in the air looks at pages.
  air: u32,
  instances: u32,
  shadow_pass: u32,
  buckets: u32,
  // How many texels a simplified mesh may be off, 0 to draw the most detailed one.
  most_error: f32,
  most_chunks: u32,
  most_pairs: u32,
}

// What the work buffer holds: counts, a word for each place in the table of pages, a bit for each page to draw in a window around the
// camera, for each layer the slots to draw, the free slots, how many clusters each list has, and the chunks of clusters to look at.
const drawn_count = 0u;
const drawn_in_layer = 1u;
const drawn_levels = 5u;
const wanted_count = 6u;
const missing_count = 7u;
const chunk_count = 8u;
const pair_count = 9u;
const asked_count = 10u;
const cells_at = {{HeaderWords}}u;
const rows_at = {{RowsAt}}u;
const drawn_at = {{SlotsAt}}u;

// A word of the table: whether something looks at the page, whether it is to be drawn, and above that its slot + 1.
const cell_wanted = 1u;
const cell_drawn = 2u;
const cell_slot = 2u;

// What is noted of each place in the map. First, whether it is free and empty, or has a page that nothing looks at.
const free_empty = 1u;
const free_unseen = 2u;
// Then how many clusters are to be drawn into its page, or that there is no room for them in this frame.
const no_room = 0xffffffffu;

const cells_per_level = {{SunPages.Grid * SunPages.Grid}}u;
const max_dispatch_x = 65535u;

fn cell_of(page: vec2i, level: u32) -> u32 {
  let at = vec2u(page_place(page, level));
  return cells_at + at.y * {{SunPages.Grid}}u + at.x;
}

// The cells of the table from those of the coarsest level on.
fn coarse_first(number: u32) -> u32 {
  return (page_levels - 1u - number / cells_per_level) * cells_per_level + number % cells_per_level;
}

fn window_start(v: SunPages, level: u32) -> vec2i {
  return page_at(v.eye, level) - page_grid / 2;
}

fn texel_width(level: u32) -> f32 {
  return finest_texel * exp2(f32(level));
}

fn folded(groups: u32) -> vec2u {
  return vec2u(min(groups, max_dispatch_x), select(1u, (groups + max_dispatch_x - 1u) / max_dispatch_x, groups > 0u));
}
""";

    private static readonly string AssignWesl = $$"""
import icicle_view::{View, page_at, page_level, page_levels, page_grid, page_inner, page_border};
import icicle_shadow_pages::{
  PageFrame, cell_of, window_start, cells_at, rows_at, drawn_at, cells_per_level, cell_wanted, cell_drawn, cell_slot,
  drawn_count, drawn_in_layer, drawn_levels, wanted_count, missing_count, free_empty, free_unseen, texel_width, coarse_first,
};

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<uniform> frame: PageFrame;
@group(0) @binding(2) var depth: texture_depth_2d;
@group(0) @binding(3) var<storage, read_write> work: array<atomic<u32>>;
// The page in each place of the map: where it is, its level, and 0 if there is none, else the bits of the highest depth in it + 1.
@group(0) @binding(4) var<storage, read_write> slots: array<vec4i>;
@group(0) @binding(5) var<storage, read> changes: array<vec4f>;
@group(0) @binding(6) var<storage, read_write> args: array<u32>;

@compute @workgroup_size(256) fn reset(@builtin(global_invocation_id) id: vec3u) {
  if (id.x < drawn_at) { atomicStore(&work[id.x], 0u); }
}

// Returns how wide the page at that point is, in meters.
fn want(world: vec3f, coarser: u32) -> f32 {
  let away = -(view.view_from_world * vec4f(world, 1.0)).z;
  let at = (view.light_clip_from_world * vec4f(world, 1.0)).xy;
  let fit = page_level(view.pages, at, away);
  let level = min(u32(ceil(fit)) + coarser, page_levels - 1u);
  if (away < view.shadow.distance && fit <= f32(page_levels - 1u)) {
    let cell = cell_of(page_at(at, level), level);
    if (atomicLoad(&work[cell]) == 0u) { atomicStore(&work[cell], cell_wanted); }
  }
  return texel_width(level) * page_inner;
}

fn unprojected(uv: vec2f, z: f32) -> vec3f {
  let h = frame.world_from_clip * vec4f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, z, 1.0);
  return h.xyz / h.w;
}

@compute @workgroup_size(8, 8) fn want_seen(@builtin(global_invocation_id) id: vec3u) {
  let size = textureDimensions(depth);
  if (any(id.xy >= size)) { return; }
  let z = textureLoad(depth, id.xy, 0);
  if (z > 0.0) { _ = want(unprojected((vec2f(id.xy) + 0.5) / vec2f(size), z), 0u); }
}

// Along a ray up to the farthest that is seen near it, in steps by which a page is not missed.
@compute @workgroup_size(8, 8) fn want_air(@builtin(global_invocation_id) id: vec3u) {
  let size = textureDimensions(depth);
  let corner = id.xy * {{AirStep}}u;
  if (frame.air == 0u || any(corner >= size)) { return; }
  var farthest = 1.0;
  for (var i = 0u; i < 16u; i++) {
    let px = corner + vec2u(i % 4u, i / 4u) * {{AirStep / 4}}u + {{AirStep / 8}}u;
    farthest = min(farthest, textureLoad(depth, min(px, size - 1u), 0));
  }
  let uv = (vec2f(corner) + {{AirStep / 2}}.0) / vec2f(size);
  let near = unprojected(uv, 1.0);
  let ray = unprojected(uv, 0.5) - near;
  let start = -(view.view_from_world * vec4f(near, 1.0)).z;
  let per_step = -(view.view_from_world * vec4f(ray, 0.0)).z;
  var end = view.shadow.distance;
  if (farthest > 0.0) { end = min(end, -(view.view_from_world * vec4f(unprojected(uv, farthest), 1.0)).z); }
  let per_meter = per_step / length(ray);
  var away = start;
  for (var i = 0u; i < 64u && away < end; i++) { away += per_meter * want(near + ray * ((away - start) / per_step), {{CoarserInAir}}u); }
  _ = want(near + ray * ((end - start) / per_step), {{CoarserInAir}}u);
}

// The page of a level that has a place in the table, by its number in the level.
fn page_in(cell: u32, level: u32) -> vec2i {
  let first = window_start(view.pages, level);
  return first + ((vec2i(vec2u(cell % {{SunPages.Grid}}u, cell / {{SunPages.Grid}}u)) - first) & vec2i(page_grid - 1));
}

// Under each page something looks at, those of all coarser levels, to find what casts wider and wider blurs, and to fall back on.
@compute @workgroup_size(256) fn want_coarser(@builtin(local_invocation_index) index: u32) {
  for (var level = 0u; level + 1u < page_levels; level++) {
    for (var cell = index; cell < cells_per_level; cell += 256u) {
      if (atomicLoad(&work[cells_at + cells_per_level * level + cell]) != 0u) {
        atomicStore(&work[cell_of(page_in(cell, level) >> vec2u(1u), level + 1u)], cell_wanted);
      }
    }
    storageBarrier();
  }
}

// Of more pages than there are places for, those of coarse levels are the ones to have: finer ones can do without. Which they are does not
// depend on what is there already.
@compute @workgroup_size(256) fn limit(@builtin(local_invocation_index) index: u32) {
  let cells_each = {{Cells / 256}}u;
  var count = 0u;
  for (var i = 0u; i < cells_each; i++) { count += u32(atomicLoad(&work[cells_at + coarse_first(index * cells_each + i)]) != 0u); }
  if (count > 0u) { atomicAdd(&work[wanted_count], count); }
  counts[index] = count;
  workgroupBarrier();
  var rank = before(index);
  for (var i = 0u; i < cells_each; i++) {
    let cell = cells_at + coarse_first(index * cells_each + i);
    if (atomicLoad(&work[cell]) == 0u) { continue; }
    if (rank >= frame.slots) {
      atomicStore(&work[cell], 0u);
      atomicAdd(&work[missing_count], 1u);
    }
    rank++;
  }
}

fn changed(page: vec4i) -> bool {
  let scale = exp2(-f32(page.z));
  let middle = (vec2f(page.xy) + 0.5);
  let reach = 0.5 + page_border / page_inner;
  let per_meter = scale * length(vec3f(view.light_clip_from_world[0].x, view.light_clip_from_world[1].x, view.light_clip_from_world[2].x));
  for (var i = 0u; i < frame.changes; i++) {
    let sphere = changes[i];
    let at = (view.light_clip_from_world * vec4f(sphere.xyz, 1.0)).xy * scale;
    let away = max(abs(at - middle) - reach, vec2f(0.0));
    let radius = sphere.w * per_meter;
    if (dot(away, away) <= radius * radius) { return true; }
  }
  return false;
}

// Keeps the pages that are looked at in their places.
@compute @workgroup_size(64) fn keep(@builtin(global_invocation_id) id: vec3u) {
  let slot = id.x;
  if (slot >= frame.slots) { return; }
  var page = slots[slot];
  if (frame.none_left != 0u) { page.w = 0; }
  if (page.w != 0) {
    let level = u32(page.z);
    let first = window_start(view.pages, level);
    let cell = cell_of(page.xy, level);
    let is_changed = changed(page);
    if (all(page.xy >= first) && all(page.xy < first + page_grid) && atomicLoad(&work[cell]) != 0u) {
      atomicStore(&work[cell], ((slot + 1u) << cell_slot) | select(0u, cell_drawn, is_changed) | cell_wanted);
      atomicStore(&work[drawn_at + frame.slots + slot], 0u);
      return;
    }
    if (is_changed) { page.w = 0; }
  }
  slots[slot] = page;
  atomicStore(&work[drawn_at + frame.slots + slot], select(free_empty, free_unseen, page.w != 0));
}

var<workgroup> counts: array<u32, 256>;

// How many the invocations before one counted.
fn before(index: u32) -> u32 {
  var sum = 0u;
  for (var i = 0u; i < index; i++) { sum += counts[i]; }
  return sum;
}

// Gives the wanted pages without a place the free ones.
@compute @workgroup_size(256) fn assign(@builtin(local_invocation_index) index: u32) {
  let slots_each = (frame.slots + 255u) / 256u;
  let first_slot = index * slots_each;
  let end_slot = min(first_slot + slots_each, frame.slots);
  let is_free = drawn_at + frame.slots;
  let free_list = is_free + frame.slots;
  var free = 0u;
  // Empty places, then those whose pages nothing looks at.
  for (var kind = free_empty; kind <= free_unseen; kind++) {
    var count = 0u;
    for (var slot = first_slot; slot < end_slot; slot++) { count += u32(atomicLoad(&work[is_free + slot]) == kind); }
    counts[index] = count;
    workgroupBarrier();
    var next = free + before(index);
    for (var slot = first_slot; slot < end_slot; slot++) {
      if (atomicLoad(&work[is_free + slot]) != kind) { continue; }
      atomicStore(&work[free_list + next], slot);
      next++;
    }
    free += before(256u);
    workgroupBarrier();
  }
  storageBarrier();

  let cells_each = {{Cells / 256}}u;
  var count = 0u;
  for (var i = 0u; i < cells_each; i++) { count += u32(atomicLoad(&work[cells_at + index * cells_each + i]) == cell_wanted); }
  counts[index] = count;
  workgroupBarrier();
  var next = before(index);
  for (var i = 0u; i < cells_each; i++) {
    let number = index * cells_each + i;
    if (atomicLoad(&work[cells_at + number]) != cell_wanted) { continue; }
    let slot = atomicLoad(&work[free_list + next]);
    let level = number / cells_per_level;
    slots[slot] = vec4i(page_in(number % cells_per_level, level), i32(level), 1);
    atomicStore(&work[is_free + slot], 0u);
    atomicStore(&work[cells_at + number], ((slot + 1u) << cell_slot) | cell_drawn | cell_wanted);
    next++;
  }
}

// What is to be drawn: the places of each layer, and a bit in the row of a page.
@compute @workgroup_size(256) fn list(@builtin(global_invocation_id) id: vec3u) {
  let level = id.x / cells_per_level;
  let number = id.x % cells_per_level;
  let cell = atomicLoad(&work[cells_at + id.x]);
  if ((cell & cell_drawn) == 0u) { return; }
  let slot = (cell >> cell_slot) - 1u;
  let layer = slot / (view.pages.tiles * view.pages.tiles);
  let place = atomicAdd(&work[drawn_in_layer + layer], 1u);
  atomicStore(&work[drawn_at + layer * view.pages.tiles * view.pages.tiles + place], slot);
  let in_window = vec2u(page_in(number, level) - window_start(view.pages, level));
  atomicOr(&work[rows_at + level * {{SunPages.Grid}}u + in_window.y], 1u << in_window.x);
  atomicOr(&work[drawn_levels], 1u << level);
  atomicAdd(&work[drawn_count], 1u);
}

// How many instances to look at, for each layer the squares that empty its pages, and then a row for each layer of the pages it draws.
@compute @workgroup_size(1) fn prepare() {
  args[0] = select(0u, (frame.instances + 63u) / 64u, atomicLoad(&work[drawn_count]) > 0u);
  args[1] = 1u;
  args[2] = 1u;
  args[3] = 0u;
  var most = 0u;
  for (var layer = 0u; layer < {{SunPages.Layers}}u; layer++) {
    let count = atomicLoad(&work[drawn_in_layer + layer]);
    most = max(most, count);
    args[4u + 4u * layer] = 6u;
    args[5u + 4u * layer] = count;
    args[6u + 4u * layer] = 0u;
    args[7u + 4u * layer] = layer * view.pages.tiles * view.pages.tiles;
  }
  args[{{4 + 4 * SunPages.Layers}}] = most;
  args[{{5 + 4 * SunPages.Layers}}] = {{SunPages.Layers}}u;
  args[{{6 + 4 * SunPages.Layers}}] = 1u;
  for (var list = 0u; list < {{SunPages.Layers}}u * frame.buckets; list++) { atomicStore(&work[drawn_at + 3u * frame.slots + list], 0u); }
}
""";

    /// <summary>Which of the pages to draw a sphere touches, for modules that bind <c>view</c>, <c>frame</c>, and <c>work</c>.</summary>
    private static readonly string TouchWesl = $$"""
// The pages of a level that a sphere of the world may cast a shadow into: the first and the last in the window.
struct Touched {
  first: vec2i,
  last: vec2i,
}

fn touched(sphere: vec4f, level: u32) -> Touched {
  let at = view.light_clip_from_world * vec4f(sphere.xyz, 1.0);
  let radius = sphere.w / (texel_width(level) * page_inner) + page_border / page_inner;
  let deep = sphere.w / view.shadow.depth;
  // Past the ends of the depths nothing is drawn, and what is not as wide as a texel is left to chance: leave it out.
  if (at.z < -deep || at.z > 1.0 + deep || 2.0 * sphere.w < texel_width(level)) { return Touched(vec2i(1), vec2i(0)); }
  let middle = at.xy * exp2(-f32(level)) - vec2f(window_start(view.pages, level));
  return Touched(
    vec2i(clamp(floor(middle - radius), vec2f(0.0), vec2f({{SunPages.Grid}}.0))),
    vec2i(clamp(floor(middle + radius), vec2f(-1.0), vec2f({{SunPages.Grid - 1}}.0))),
  );
}

// Those of a row that are to be drawn, a bit for each.
fn drawn_in_row(t: Touched, level: u32, row: i32) -> u32 {
  let span = (0xffffffffu >> u32({{SunPages.Grid - 1}} - t.last.x)) & (0xffffffffu << u32(t.first.x));
  return span & atomicLoad(&work[rows_at + level * {{SunPages.Grid}}u + u32(row)]);
}
""";

    private static readonly string InstancesWesl = $$"""
import icicle_view::{View, page_inner, page_border};
import icicle_instance_pool::{Instance, instance_deformed, instance_without_shadow};
import icicle_geometry::no_page_base;
import icicle_cluster_cull::{max_world_scale};
import icicle_shadow_pages::{PageFrame, window_start, texel_width, folded, rows_at, drawn_at, drawn_levels, chunk_count, pair_count, asked_count};

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<uniform> frame: PageFrame;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read_write> work: array<atomic<u32>>;
@group(0) @binding(4) var<storage, read_write> cluster_args: array<u32>;

{{TouchWesl}}

fn touches_drawn(sphere: vec4f) -> bool {
  var levels = atomicLoad(&work[drawn_levels]);
  while (levels != 0u) {
    let level = firstTrailingBit(levels);
    levels &= levels - 1u;
    let t = touched(sphere, level);
    if (t.first.x > t.last.x) { continue; }
    for (var row = t.first.y; row <= t.last.y; row++) {
      if (drawn_in_row(t, level, row) != 0u) { return true; }
    }
  }
  return false;
}

@compute @workgroup_size(64) fn cull_instances(@builtin(global_invocation_id) id: vec3u) {
  let slot = id.x;
  if (slot >= frame.instances) { return; }
  let inst = instances[slot];
  if (inst.cluster_count == 0u || (inst.flags & instance_without_shadow) != 0u) { return; }
  let sphere = vec4f(vec4f(inst.bounds.xyz, 1.0) * inst.world, inst.bounds.w * max_world_scale(inst.world));
  if (!touches_drawn(sphere)) { return; }
  let leaves = select(inst.leaf_cluster_count, inst.cluster_count, inst.leaf_cluster_count == 0u);
  let is_deformed = (inst.flags & instance_deformed) != 0u;
  let count = select(inst.cluster_count, leaves, is_deformed || (frame.most_error == 0.0 && inst.page_base == no_page_base));
  let chunks = (count + 63u) / 64u;
  let first = atomicAdd(&work[chunk_count], chunks);
  for (var k = 0u; k < chunks && first + k < frame.most_chunks; k++) {
    let o = drawn_at + 3u * frame.slots + {{SunPages.Layers}}u * frame.buckets + {{ChunkWords}}u * (first + k);
    atomicStore(&work[o], slot);
    atomicStore(&work[o + 1u], inst.first_cluster + 64u * k);
    atomicStore(&work[o + 2u], min(64u, count - 64u * k));
  }
}

@compute @workgroup_size(1) fn prepare_clusters() {
  let groups = folded(min(atomicLoad(&work[chunk_count]), frame.most_chunks));
  cluster_args[0] = groups.x;
  cluster_args[1] = groups.y;
  cluster_args[2] = 1u;
}

// Where all clusters had room they are not looked at again; else what was listed is forgotten.
@compute @workgroup_size(1) fn prepare_again() {
  let count = atomicLoad(&work[pair_count]);
  atomicStore(&work[asked_count], count);
  if (count <= frame.most_pairs) {
    cluster_args[0] = 0u;
    return;
  }
  atomicStore(&work[pair_count], 0u);
  for (var key = 0u; key < {{SunPages.Layers}}u * frame.buckets; key++) { atomicStore(&work[drawn_at + 3u * frame.slots + key], 0u); }
}
""";

    private static readonly string ClustersWesl = $$"""
import icicle_view::{View, page_inner, page_border};
import icicle_geometry::{cluster_bounds, cluster_lod, ClusterLod, cluster_lod_is_leaf, cluster_lod_is_root, page_is_resident, no_page_base};
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::{draw_bucket, no_draw_bucket};
import icicle_cluster_cull::{max_world_scale, vertices_per_cluster};
import icicle_shadow_pages::{
  PageFrame, cell_of, window_start, texel_width, folded, max_dispatch_x, rows_at, drawn_at, cell_slot, drawn_levels, chunk_count, pair_count, no_room,
  missing_count, cells_at, cell_drawn, coarse_first,
};

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<uniform> frame: PageFrame;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(5) var<storage, read> bases: array<u32>;
@group(0) @binding(6) var<storage, read_write> work: array<atomic<u32>>;
// An instance and above it a slot of the map, a cluster, and the list to draw it with.
@group(0) @binding(7) var<storage, read_write> pairs: array<u32>;
@group(0) @binding(8) var<storage, read_write> draws: array<u32>;
@group(0) @binding(9) var<storage, read_write> sort_args: array<u32>;

{{TouchWesl}}

// Whether a cluster is of the level of detail for texels of a width, whatever the camera sees: a page outlasts where it is now.
fn on_cut(lod: ClusterLod, inst: Instance, scale: f32, width: f32) -> bool {
  let is_streamed = inst.page_base != no_page_base;
  let per_meter = select(1e30, scale / (width * frame.most_error), frame.most_error > 0.0);
  let is_root = (lod.packed_meta & cluster_lod_is_root) != 0u || lod.parent_error < 0.0;
  if (!is_root && lod.parent_error * per_meter <= 1.0) { return false; }
  if ((lod.packed_meta & cluster_lod_is_leaf) != 0u || lod.lod_error * per_meter <= 1.0) { return true; }
  let child = lod.packed_pages >> 16u;
  return is_streamed && child != 0xffffu && !page_is_resident(inst.page_base + child);
}

// Lists a cluster for each page it touches: first for all, whose clusters it counts, and again for those that `fit` left if not all had room.
fn cull(wg: vec3u, index: u32, is_again: bool) {
  let chunk = wg.x + wg.y * max_dispatch_x;
  if (chunk >= min(atomicLoad(&work[chunk_count]), frame.most_chunks)) { return; }
  let counts_at = drawn_at + 3u * frame.slots;
  let o = counts_at + {{SunPages.Layers}}u * frame.buckets + {{ChunkWords}}u * chunk;
  if (index >= atomicLoad(&work[o + 2u])) { return; }
  let slot = atomicLoad(&work[o]);
  let c = atomicLoad(&work[o + 1u]) + index;
  let inst = instances[slot];
  let bucket = draw_bucket(inst.material, frame.shadow_pass);
  if (bucket == no_draw_bucket) { return; }
  let is_deformed = (inst.flags & instance_deformed) != 0u;
  let is_streamed = !is_deformed && inst.page_base != no_page_base;
  let is_whole = is_deformed || (frame.most_error == 0.0 && !is_streamed);
  let lod = cluster_lod(c);
  if (is_streamed && !page_is_resident(inst.page_base + (lod.packed_pages & 0xffffu))) { return; }
  let bounds = cluster_bounds(c).sphere;
  let scale = max_world_scale(inst.world);
  let sphere = select(
    vec4f(vec4f(inst.bounds.xyz, 1.0) * inst.world, inst.bounds.w * scale),
    vec4f(vec4f(bounds.xyz, 1.0) * inst.world, bounds.w * scale),
    !is_deformed && bounds.w > 0.0,
  );
  let list = bases[64u * bucket + 3u];
  let per_layer = view.pages.tiles * view.pages.tiles;

  var levels = atomicLoad(&work[drawn_levels]);
  while (levels != 0u) {
    let level = firstTrailingBit(levels);
    levels &= levels - 1u;
    if (!is_whole && !on_cut(lod, inst, scale, texel_width(level))) { continue; }
    let t = touched(sphere, level);
    if (t.first.x > t.last.x) { continue; }
    let first = window_start(view.pages, level);
    for (var row = t.first.y; row <= t.last.y; row++) {
      var found = drawn_in_row(t, level, row);
      while (found != 0u) {
        let column = i32(firstTrailingBit(found));
        found &= found - 1u;
        let place = (atomicLoad(&work[cell_of(first + vec2i(column, row), level)]) >> cell_slot) - 1u;
        let in_page = drawn_at + frame.slots + place;
        if (!is_again) { atomicAdd(&work[in_page], 1u); }
        else if (atomicLoad(&work[in_page]) == no_room) { continue; }
        let pair = atomicAdd(&work[pair_count], 1u);
        if (pair >= frame.most_pairs) { continue; }
        let key = place / per_layer * frame.buckets + list;
        pairs[3u * pair] = slot | (place << {{InstanceBits}}u);
        pairs[3u * pair + 1u] = c;
        pairs[3u * pair + 2u] = key;
        atomicAdd(&work[counts_at + key], 1u);
      }
    }
  }
}

@compute @workgroup_size(64) fn cull_clusters(@builtin(workgroup_id) wg: vec3u, @builtin(local_invocation_index) index: u32) {
  cull(wg, index, false);
}

@compute @workgroup_size(64) fn cull_again(@builtin(workgroup_id) wg: vec3u, @builtin(local_invocation_index) index: u32) {
  cull(wg, index, true);
}

var<workgroup> counts: array<u32, 256>;

// Leaves out the pages that there is no room for all clusters of in this frame, those of fine levels first.
@compute @workgroup_size(256) fn fit(@builtin(local_invocation_index) index: u32) {
  let cells_each = {{Cells / 256}}u;
  var count = 0u;
  for (var i = 0u; i < cells_each; i++) {
    let cell = atomicLoad(&work[cells_at + coarse_first(index * cells_each + i)]);
    if ((cell & cell_drawn) != 0u) { count += atomicLoad(&work[drawn_at + frame.slots + (cell >> cell_slot) - 1u]); }
  }
  counts[index] = count;
  workgroupBarrier();
  var last = 0u;
  for (var i = 0u; i < index; i++) { last += counts[i]; }
  for (var i = 0u; i < cells_each; i++) {
    let cell = atomicLoad(&work[cells_at + coarse_first(index * cells_each + i)]);
    if ((cell & cell_drawn) == 0u) { continue; }
    let in_page = drawn_at + frame.slots + (cell >> cell_slot) - 1u;
    last += atomicLoad(&work[in_page]);
    if (last > frame.most_pairs) {
      atomicStore(&work[in_page], no_room);
      atomicAdd(&work[missing_count], 1u);
    }
  }
}

// Gives each list its part of the sorted pairs. From here on its count is where its next one goes.
@compute @workgroup_size(1) fn order() {
  let counts_at = drawn_at + 3u * frame.slots;
  var first = 0u;
  for (var key = 0u; key < {{SunPages.Layers}}u * frame.buckets; key++) {
    let count = atomicLoad(&work[counts_at + key]);
    draws[4u * key] = vertices_per_cluster;
    draws[4u * key + 1u] = count;
    draws[4u * key + 2u] = 0u;
    draws[4u * key + 3u] = first;
    atomicStore(&work[counts_at + key], first);
    first += count;
  }
  let groups = folded((first + 63u) / 64u);
  sort_args[0] = groups.x;
  sort_args[1] = groups.y;
  sort_args[2] = 1u;
}
""";

    private static readonly string SortWesl = $$"""
import icicle_shadow_pages::{PageFrame, drawn_at, pair_count, max_dispatch_x};

@group(0) @binding(0) var<uniform> frame: PageFrame;
@group(0) @binding(1) var<storage, read_write> work: array<atomic<u32>>;
@group(0) @binding(2) var<storage, read> pairs: array<u32>;
@group(0) @binding(3) var<storage, read_write> visible: array<vec2u>;

@compute @workgroup_size(64) fn sort(@builtin(workgroup_id) wg: vec3u, @builtin(local_invocation_index) index: u32) {
  let pair = (wg.x + wg.y * max_dispatch_x) * 64u + index;
  if (pair >= min(atomicLoad(&work[pair_count]), frame.most_pairs)) { return; }
  let place = atomicAdd(&work[drawn_at + 3u * frame.slots + pairs[3u * pair + 2u]], 1u);
  visible[place] = vec2u(pairs[3u * pair], pairs[3u * pair + 1u]);
}
""";

    private static readonly string TableWesl = $$"""
import icicle_view::{View, page_levels, page_texels};
import icicle_shadow_pages::{cells_at, drawn_at, drawn_in_layer, cells_per_level, cell_slot, no_room};

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var map: texture_depth_2d_array;
@group(0) @binding(2) var nearest: sampler;
@group(0) @binding(3) var<storage, read> work: array<u32>;
@group(0) @binding(4) var<storage, read_write> slots: array<vec4i>;
@group(0) @binding(5) var table: texture_storage_2d<rg32uint, write>;

var<workgroup> highest: atomic<u32>;

// Notes how near to the sun the highest thing in each page is that was drawn, or that it is to be drawn again. The bits of positive numbers
// are in their order.
@compute @workgroup_size(256) fn find_highest(@builtin(workgroup_id) wg: vec3u, @builtin(local_invocation_index) index: u32) {
  let layer = wg.y;
  let is_there = wg.x < work[drawn_in_layer + layer];
  let slot = work[drawn_at + layer * view.pages.tiles * view.pages.tiles + select(0u, wg.x, is_there)];
  if (index == 0u) { atomicStore(&highest, 0u); }
  workgroupBarrier();
  if (is_there) {
    let in_layer = slot % (view.pages.tiles * view.pages.tiles);
    let corner = vec2f(vec2u(in_layer % view.pages.tiles, in_layer / view.pages.tiles)) * page_texels + vec2f(vec2u(index % 16u, index / 16u) * 8u);
    var most = 0.0;
    for (var i = 0u; i < 16u; i++) {
      let four = textureGather(map, nearest, (corner + vec2f(vec2u(i % 4u, i / 4u) * 2u + 1u)) / f32(textureDimensions(map).x), layer);
      most = max(most, max(max(four.x, four.y), max(four.z, four.w)));
    }
    atomicMax(&highest, bitcast<u32>(most));
  }
  workgroupBarrier();
  if (is_there && index == 0u) {
    let had_room = work[drawn_at + {{SunPages.Layers}}u * view.pages.tiles * view.pages.tiles + slot] != no_room;
    slots[slot].w = select(0, i32(atomicLoad(&highest)) + 1, had_room);
  }
}

// The table for the shaders that look shadows up.
@compute @workgroup_size(8, 8) fn write_table(@builtin(global_invocation_id) id: vec3u) {
  let level = id.y / {{SunPages.Grid}}u;
  let entry = work[cells_at + level * cells_per_level + (id.y % {{SunPages.Grid}}u) * {{SunPages.Grid}}u + id.x] >> cell_slot;
  var there = 0;
  if (entry != 0u) { there = slots[entry - 1u].w; }
  textureStore(table, id.xy, select(vec4u(0u), vec4u(entry, u32(there - 1), 0u, 0u), there != 0));
}
""";

    private static readonly string EmptyWesl = $$"""
import icicle_view::{View, page_texels};
import icicle_shadow_pages::drawn_at;

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<storage, read> work: array<u32>;

@vertex fn page(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> @builtin(position) vec4f {
  let in_layer = work[drawn_at + i] % (view.pages.tiles * view.pages.tiles);
  let corner = vec2u(u32(v == 1u || v >= 4u), u32(v == 2u || v == 3u || v == 5u));
  let at = vec2f(vec2u(in_layer % view.pages.tiles, in_layer / view.pages.tiles) + corner) / f32(view.pages.tiles);
  return vec4f(at.x * 2.0 - 1.0, 1.0 - at.y * 2.0, 0.0, 1.0);
}

@vertex fn layer(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  return vec4f(f32(v & 1u) * 4.0 - 1.0, f32(v >> 1u) * 4.0 - 1.0, 0.0, 1.0);
}
""";

    /// <summary>How a draw of pages reads its list, and where in the map a point of the world goes for the page it is drawn for.</summary>
    public static readonly string DrawWesl = $$"""
struct PagePlace {
  clip: vec4f,
  // How far within the page it is, on each side.
  inside: vec4f,
}

// `at` is from `light_clip_from_world`, `page` one of the `slots` above.
fn place_on_map(v: SunPages, at: vec4f, slot: u32, page: vec4i) -> PagePlace {
  let texel = (at.xy * exp2(-f32(page.z)) - vec2f(page.xy)) * page_inner + page_border;
  let in_layer = slot % (v.tiles * v.tiles);
  let place = (vec2f(vec2u(in_layer % v.tiles, in_layer / v.tiles)) + texel / page_texels) / f32(v.tiles);
  return PagePlace(vec4f(place.x * 2.0 - 1.0, 1.0 - place.y * 2.0, at.z, 1.0), vec4f(texel, page_texels - texel));
}

const page_instance = {{MostInstances - 1}}u;
const page_slot_shift = {{InstanceBits}}u;
""";

    internal static readonly ShaderLibrary Library = new(
        "icicle_shadow_pages",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = FrameWesl + DrawWesl,
            ["./assign.wesl"] = AssignWesl,
            ["./instances.wesl"] = InstancesWesl,
            ["./clusters.wesl"] = ClustersWesl,
            ["./sort.wesl"] = SortWesl,
            ["./table.wesl"] = TableWesl,
            ["./empty.wesl"] = EmptyWesl,
        });

    /// <summary>What a View keeps from frame to frame.</summary>
    private sealed class Kept(GpuSession session, VirtualShadow owner, string viewId, int size) : IDisposable
    {
        public readonly ChangedPlaces Changed = owner.Watch();
        public readonly GrowableBuffer Work = new(session, $"icicle.shadowPageWork.{viewId}", GpuBufferUsage.Storage | GpuBufferUsage.CopySrc);
        public readonly IGpuBuffer Slots = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = $"icicle.shadowPageSlots.{viewId}",
            Size = 16UL * (ulong)PagesOf(size),
            Usage = GpuBufferUsage.Storage,
        });
        public IGpuTexture? Map;
        public SunPages? Pages;
        public (int Pipelines, int Shapes, int Images) Drawn;
        public List<Vector4> Posed = [];
        public bool NoneLeft = true;

        /// <summary>Whether a frame was set up that is not drawn yet. One that never is leaves the pages without what changed for it.</summary>
        public bool IsPending;
        public uint MostClusters;

        /// <summary>The map, with a layer for the lamps from the first frame on that has one.</summary>
        public IGpuTexture MapFor(bool lamps)
        {
            var layers = (uint)(SunPages.Layers + (lamps ? 1 : 0));
            if (Map is not null && Map.DepthOrArrayLayers >= layers) return Map;
            Release(Map);
            NoneLeft = true;
            return Map = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = $"icicle.shadowPages.{viewId}",
                Format = GpuTextureFormat.Depth32Float,
                Size = new GpuExtent3D((uint)size, (uint)size, layers),
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.TextureBinding,
            });
        }

        private static void Release(IGpuTexture? map)
        {
            map?.Destroy();
            map?.Dispose();
        }

        public void Dispose()
        {
            owner.Forget(viewId, this);
            Release(Map);
            Slots.Destroy();
            Slots.Dispose();
            Work.Dispose();
        }
    }

    /// <summary>What to draw into the map: the sorted clusters, the draws of each layer and list, and what empties the pages before.</summary>
    public readonly record struct Lists(GraphBuffer Draws, GraphBuffer Visible, GraphBuffer Slots, GraphBuffer Work, GraphBuffer Args);

    private readonly GpuSession _session;
    private readonly GeometryPool _geometry;
    private readonly InstancePool _instances;
    private readonly VirtualGeometryOptions _detail;
    private readonly int _size;
    private readonly Dictionary<string, Kept> _kept = new(StringComparer.Ordinal);
    private readonly IGpuBindGroupLayout[] _layouts;
    private readonly IGpuPipelineLayout[] _pipelineLayouts;
    private readonly CachedPipeline<IGpuComputePipeline>[] _assign;
    private readonly CachedPipeline<IGpuComputePipeline>[] _cullInstances;
    private readonly CachedPipeline<IGpuComputePipeline>[] _cullClusters;
    private readonly CachedPipeline<IGpuComputePipeline> _sort;
    private readonly CachedPipeline<IGpuComputePipeline>[] _table;
    private readonly IGpuSampler _nearest;
    private readonly CachedPipeline<IGpuRenderPipeline> _emptyPages;
    private readonly CachedPipeline<IGpuRenderPipeline> _emptyLayer;

    private static int PagesOf(int size) => SunPages.Layers * (size / SunPages.PageTexels) * (size / SunPages.PageTexels);

    /// <summary>Whether a device can draw pages into a map of this size.</summary>
    public static bool Fits(GpuSession session, int size) =>
        session.Tier != CapabilityTier.T0 && session.Features.Contains(ClipFeature) &&
        size % SunPages.PageTexels == 0 && PagesOf(size) is > 0 and <= MostPages;

    /// <param name="size">Texels along a side of the shadow map.</param>
    public VirtualShadow(GpuSession session, GeometryPool geometry, InstancePool instances, VirtualGeometryOptions detail, int size)
    {
        (_session, _geometry, _instances, _detail, _size) = (session, geometry, instances, detail, size);
        var device = session.Device;
        var libraries = new ShaderLibraries();
        foreach (var library in new[] { ViewUniform.Library, GeometryPool.Library, InstancePool.Library, MaterialTable.Library, ClusterCuller.CullLibrary, Library })
            libraries.Add(library);

        GpuBindGroupLayoutEntry Buffer(uint binding, GpuBufferBindingType type) =>
            new() { Binding = binding, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = type } };
        GpuBindGroupLayoutEntry Uniform(uint binding) => Buffer(binding, GpuBufferBindingType.Uniform);
        GpuBindGroupLayoutEntry Read(uint binding) => Buffer(binding, GpuBufferBindingType.ReadOnlyStorage);
        GpuBindGroupLayoutEntry Write(uint binding) => Buffer(binding, GpuBufferBindingType.Storage);
        IGpuBindGroupLayout Layout(string name, params GpuBindGroupLayoutEntry[] entries) =>
            device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor { Label = $"icicle.shadowPages.{name}", Entries = entries });
        _layouts =
        [
            Layout(
                "assign", Uniform(0), Uniform(1),
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth } },
                Write(3), Write(4), Read(5), Write(6)),
            Layout("instances", Uniform(0), Uniform(1), Read(2), Write(3), Write(4)),
            Layout("clusters", Uniform(0), Uniform(1), Read(2), Read(3), Read(4), Read(5), Write(6), Write(7), Write(8), Write(9)),
            Layout("sort", Uniform(0), Write(1), Read(2), Write(3)),
            Layout(
                "table", Uniform(0),
                new() { Binding = 1, Visibility = GpuShaderStage.Compute, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Depth, ViewDimension = GpuTextureViewDimension.D2Array } },
                new() { Binding = 2, Visibility = GpuShaderStage.Compute, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.NonFiltering } },
                Read(3), Write(4),
                new() { Binding = 5, Visibility = GpuShaderStage.Compute, StorageTexture = new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.Rg32Uint } }),
        ];
        _pipelineLayouts = [.. _layouts.Select(layout => device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [layout] }))];

        CachedPipeline<IGpuComputePipeline>[] Compute(int layout, string module, IReadOnlyDictionary<string, int> constants, params string[] entries) =>
            [.. entries.Select(entry => session.Pipelines.Compute(
                $"icicle.shadowPages.{entry}/{session.Tier}",
                new ComputePipelineRequest(
                    () => libraries.Link($"icicle_shadow_pages::{module}", session.Tier, device.Features, constants: constants, entryPoints: [entry]),
                    new ComputePipelineState
                    {
                        Label = $"icicle.shadowPages.{entry}",
                        Layout = _pipelineLayouts[layout],
                        Compute = new ComputeStageState { EntryPoint = entry },
                    })))];
        // Modules that import others get the bindings of those too, which these do not use.
        var constants = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["geometry_group"] = 0, ["geometry_binding"] = 2,
            ["materials_group"] = 0, ["materials_binding"] = 4,
            ["bases_group"] = 0, ["bases_binding"] = 5,
        };
        _assign = Compute(0, "assign", constants, "reset", "want_seen", "want_air", "want_coarser", "limit", "keep", "assign", "list", "prepare");
        _cullInstances = Compute(1, "instances", constants, "cull_instances", "prepare_clusters", "prepare_again");
        _cullClusters = Compute(2, "clusters", constants, "cull_clusters", "fit", "cull_again", "order");
        _sort = Compute(3, "sort", constants, "sort")[0];
        _table = Compute(4, "table", constants, "find_highest", "write_table");
        _nearest = device.CreateSampler(new GpuSamplerDescriptor { Label = "icicle.shadowPages.nearest" });

        CachedPipeline<IGpuRenderPipeline> Empty(string entry) => session.Pipelines.Render(
            $"icicle.shadowPages.empty.{entry}/{session.Tier}",
            new RenderPipelineRequest(
                () => libraries.Link("icicle_shadow_pages::empty", session.Tier, device.Features, constants: constants, entryPoints: [entry]),
                new RenderPipelineState
                {
                    Label = $"icicle.shadowPages.empty.{entry}",
                    Vertex = new VertexStageState { EntryPoint = entry },
                    DepthStencil = new GpuDepthStencilState { Format = GpuTextureFormat.Depth32Float, DepthWriteEnabled = true, DepthCompare = GpuCompareFunction.Always },
                }));
        _emptyPages = Empty("page");
        _emptyLayer = Empty("layer");
    }

    private bool IsReady =>
        _assign.Concat(_cullInstances).Concat(_cullClusters).Concat(_table).Append(_sort).All(static p => p.Pipeline is not null) &&
        _emptyPages.Pipeline is not null && _emptyLayer.Pipeline is not null;

    private ChangedPlaces Watch()
    {
        var changed = new ChangedPlaces();
        _instances.Watching.Add(changed);
        _geometry.Watching.Add(changed);
        return changed;
    }

    private void Forget(string viewId, Kept kept)
    {
        _instances.Watching.Remove(kept.Changed);
        _geometry.Watching.Remove(kept.Changed);
        _kept.Remove(viewId);
    }

    /// <summary>The pages of a View for this frame, and the map they are in; null while shaders for them compile.</summary>
    /// <param name="lamps">Whether the map needs a layer for other lights.</param>
    /// <param name="drawn">Numbers of which each stays the same as long as what is drawn into pages would look the same.</param>
    public (SunPages Pages, GraphTexture Map)? Place(
        IGraphBuilder graph, CameraView view, Vector3 toSun, SunShadowSettings settings, bool lamps, (int Pipelines, int Shapes, int Images) drawn)
    {
        if (!IsReady || _instances.Length > MostInstances) return null;
        var kept = graph.PerView("icicle.shadowPages", () => _kept[view.Id] = new Kept(_session, this, view.Id, _size));
        var pages = SunPages.Place(view, toSun, settings, _size / SunPages.PageTexels, kept.Pages);
        kept.NoneLeft |= kept.IsPending || kept.Pages is null || !pages.HasGridOf(kept.Pages) || kept.Drawn != drawn;
        (kept.Pages, kept.Drawn) = (pages, drawn);
        return (pages, graph.ImportTexture(PublishedResources.ShadowMap, kept.MapFor(lamps)));
    }

    /// <summary>Finds the pages to draw after the scene's depth is known, and lists what to draw into them.</summary>
    /// <param name="air">Whether something in front of the surfaces looks shadows up.</param>
    /// <param name="buckets">How many Draw Buckets the pass of <paramref name="shadowPass"/> has.</param>
    public Lists Setup(
        IGraphBuilder graph, string viewId, GraphTexture depth, (uint Width, uint Height) size, float[] clipFromWorld, bool air, int shadowPass, int buckets, int clusters, IGpuBuffer bases)
    {
        var kept = _kept[viewId];
        var changes = Changes(kept);
        var slots = PagesOf(_size);
        var lists = SunPages.Layers * Math.Max(1, buckets);
        var mostChunks = ClusterCuller.ComputeWorkChunkBudget(_instances.Length, clusters, 0);
        var mostPairs = (int)Math.Clamp(16L * clusters, 1 << 18, MostPairs);
        var workBytes = 4UL * ((ulong)(SlotsAt + 3 * slots + lists) + ChunkWords * (ulong)mostChunks);
        if (kept.Work.Size < workBytes) kept.Work.Grow(workBytes);

        Span<uint> frame = stackalloc uint[28];
        frame.Clear();
        MemoryMarshal.Cast<float, uint>(ViewMath.Invert(clipFromWorld)).CopyTo(frame);
        ReadOnlySpan<uint> numbers =
        [
            (uint)slots, (uint)changes.Count, kept.NoneLeft ? 1u : 0u, air ? 1u : 0u,
            (uint)_instances.Length, (uint)shadowPass, (uint)buckets,
            BitConverter.SingleToUInt32Bits(_detail.EnableLodCut ? _detail.ShadowLodErrorThreshold : 0f),
            (uint)mostChunks, (uint)mostPairs,
        ];
        numbers.CopyTo(frame[16..]);
        (kept.NoneLeft, kept.IsPending, kept.MostClusters) = (false, true, (uint)mostPairs);

        var view = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.View), GraphBufferUsage.Uniform);
        var instances = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.InstancePool), GraphBufferUsage.Storage);
        var frameBuffer = GraphAccess.Read(graph.UploadBuffer<uint>("icicle.shadowPageFrame", frame), GraphBufferUsage.Uniform);
        var spheres = graph.UploadBuffer<Vector4>("icicle.shadowPageChanges", changes.Count > 0 ? CollectionsMarshal.AsSpan(changes) : [default]);
        var work = graph.ImportBuffer("icicle.shadowPageWork", kept.Work.Buffer);
        var slotBuffer = graph.ImportBuffer("icicle.shadowPageSlots", kept.Slots);
        var args = graph.CreateBuffer("icicle.shadowPageArgs", new GraphBufferDescriptor(16 * (2 + SunPages.Layers)));
        var clusterArgs = graph.CreateBuffer("icicle.shadowPageClusterArgs", new GraphBufferDescriptor(16));
        var sortArgs = graph.CreateBuffer("icicle.shadowPageSortArgs", new GraphBufferDescriptor(16));
        var pairs = graph.CreateBuffer("icicle.shadowPagePairs", new GraphBufferDescriptor(4UL * PairWords * (ulong)mostPairs));
        var visible = graph.CreateBuffer("icicle.shadowPageVisible", new GraphBufferDescriptor(8UL * (ulong)mostPairs));
        var draws = graph.CreateBuffer("icicle.shadowPageDraws", new GraphBufferDescriptor(16UL * (ulong)lists));

        const uint rays = 8 * AirStep;
        ReadOnlySpan<Workgroups> groups =
        [
            new((SlotsAt + 255) / 256), new((size.Width + 7) / 8, (size.Height + 7) / 8), new((size.Width + rays - 1) / rays, (size.Height + rays - 1) / rays),
            new(1), new(1), new((uint)(slots + 63) / 64), new(1), new(Cells / 256), new(1),
        ];
        var stages = new List<ComputeStage>();
        for (var i = 0; i < _assign.Length; i++)
        {
            if (air || i != 2) stages.Add(new(_assign[i], groups[i]));
        }
        ComputePass.Add(graph, new ComputePassSpec
        {
            Name = "shadowPages",
            Layout = _layouts[0],
            Stages = stages,
            Bindings = new Dictionary<uint, PassBinding>
            {
                [0] = view,
                [1] = frameBuffer,
                [2] = GraphAccess.Read(depth, GraphTextureUsage.Sampled),
                [3] = GraphAccess.Write(work, GraphBufferUsage.Storage),
                [4] = GraphAccess.Write(slotBuffer, GraphBufferUsage.Storage),
                [5] = GraphAccess.Read(spheres, GraphBufferUsage.Storage),
                [6] = GraphAccess.Write(args, GraphBufferUsage.Storage),
            },
        });
        void Instances(string name, params ComputeStage[] stages) => ComputePass.Add(graph, new ComputePassSpec
        {
            Name = name,
            Layout = _layouts[1],
            Stages = stages,
            Bindings = new Dictionary<uint, PassBinding>
            {
                [0] = view,
                [1] = frameBuffer,
                [2] = instances,
                [3] = GraphAccess.Write(work, GraphBufferUsage.Storage),
                [4] = GraphAccess.Write(clusterArgs, GraphBufferUsage.Storage),
            },
        });
        void Clusters(string name, params ComputeStage[] stages) => ComputePass.Add(graph, new ComputePassSpec
        {
            Name = name,
            Layout = _layouts[2],
            Stages = stages,
            Bindings = new Dictionary<uint, PassBinding>
            {
                [0] = view,
                [1] = frameBuffer,
                [2] = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.GeometryPool), GraphBufferUsage.Storage),
                [3] = instances,
                [4] = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.Materials), GraphBufferUsage.Storage),
                [5] = GraphAccess.Read(graph.ImportBuffer("icicle.shadowPageBases", bases), GraphBufferUsage.Storage),
                [6] = GraphAccess.Write(work, GraphBufferUsage.Storage),
                [7] = GraphAccess.Write(pairs, GraphBufferUsage.Storage),
                [8] = GraphAccess.Write(draws, GraphBufferUsage.Storage),
                [9] = GraphAccess.Write(sortArgs, GraphBufferUsage.Storage),
            },
        });
        Instances("shadowPagesInstances", new(_cullInstances[0], Workgroups.From(args)), new(_cullInstances[1], new(1)));
        Clusters("shadowPagesClusters", new(_cullClusters[0], Workgroups.From(clusterArgs)), new(_cullClusters[1], new(1)));
        Instances("shadowPagesFit", new ComputeStage(_cullInstances[2], new(1)));
        Clusters("shadowPagesAgain", new(_cullClusters[2], Workgroups.From(clusterArgs)), new(_cullClusters[3], new(1)));
        ComputePass.Add(graph, new ComputePassSpec
        {
            Name = "shadowPagesSort",
            Layout = _layouts[3],
            Stages = [new(_sort, Workgroups.From(sortArgs))],
            Bindings = new Dictionary<uint, PassBinding>
            {
                [0] = frameBuffer,
                [1] = GraphAccess.Write(work, GraphBufferUsage.Storage),
                [2] = GraphAccess.Read(pairs, GraphBufferUsage.Storage),
                [3] = GraphAccess.Write(visible, GraphBufferUsage.Storage),
            },
        });
        return new Lists(draws, visible, slotBuffer, work, args);
    }

    /// <summary>Notes that the pages for this frame are drawn.</summary>
    public void Drew(string viewId) => _kept[viewId].IsPending = false;

    /// <summary>Publishes the table of pages, after they are drawn.</summary>
    public void Publish(IGraphBuilder graph, Lists lists, GraphTexture map)
    {
        var table = graph.CreateTexture(PublishedResources.ShadowPages, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Rg32Uint,
            Size = [SunPages.Grid, SunPages.Grid * SunPages.Levels],
        });
        ComputePass.Add(graph, new ComputePassSpec
        {
            Name = "shadowPagesTable",
            Layout = _layouts[4],
            Stages = [new(_table[0], Workgroups.From(lists.Args, 16 * (1 + SunPages.Layers))), new(_table[1], new(SunPages.Grid / 8, SunPages.Grid * SunPages.Levels / 8))],
            Bindings = new Dictionary<uint, PassBinding>
            {
                [0] = GraphAccess.Read(graph.Published<GraphBuffer>(PublishedResources.View), GraphBufferUsage.Uniform),
                [1] = new PassBinding(GraphAccess.Read(map, GraphTextureUsage.Sampled)) { View = new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array } },
                [2] = PassBinding.Of(_nearest),
                [3] = GraphAccess.Read(lists.Work, GraphBufferUsage.Storage),
                [4] = GraphAccess.Write(lists.Slots, GraphBufferUsage.Storage),
                [5] = GraphAccess.Write(table, GraphTextureUsage.Storage),
            },
        });
        graph.Publish(PublishedResources.ShadowPages, table);
    }

    // Where something changed since the last frame; nothing when everything did.
    private List<Vector4> Changes(Kept kept)
    {
        var changed = kept.Changed;
        var posed = _instances.PosedSpheres();
        List<Vector4> all = [.. changed.Spheres, .. kept.Posed, .. posed];
        if (changed.Sections.Count > 0) _instances.AddSpheresOf(changed.Sections, all);
        kept.Posed = posed;
        kept.NoneLeft |= changed.Everywhere || all.Count > ChangedPlaces.Most;
        changed.Clear();
        return kept.NoneLeft ? [] : all;
    }

    /// <summary>Empties the pages to draw in one layer of the map.</summary>
    public void Empty(IGpuRenderPassEncoder pass, IPassResources r, Lists lists, GraphBuffer view, int layer)
    {
        if (_emptyPages.Pipeline is not { } pipeline) return;
        pass.SetPipeline(pipeline);
        pass.SetBindGroup(0, r.TrackTransient(_session.Device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = pipeline.GetBindGroupLayout(0),
            Entries = [GpuBindGroupEntry.FromBuffer(0, r.Buffer(view)), GpuBindGroupEntry.FromBuffer(1, r.Buffer(lists.Work))],
        })));
        pass.DrawIndirect(r.Buffer(lists.Args), (ulong)(16 * (1 + layer)));
    }

    /// <summary>Empties the layer of the map for other lights, which nothing clears: it is in a texture that stays.</summary>
    public void EmptyLayer(IGpuRenderPassEncoder pass)
    {
        if (_emptyLayer.Pipeline is not { } pipeline) return;
        pass.SetPipeline(pipeline);
        pass.Draw(3);
    }

    public async Task<SunPageStats?> ReadStatsAsync(string viewId)
    {
        if (!_kept.TryGetValue(viewId, out var kept) || !kept.Work.IsAllocated) return null;
        var bytes = await _session.ReadBufferAsync(kept.Work.Buffer, 0, HeaderWords * 4).ConfigureAwait(false);
        var counts = MemoryMarshal.Cast<byte, uint>(bytes);
        return new SunPageStats(counts[6], counts[0], counts[7], counts[10], kept.MostClusters);
    }

    public void Dispose()
    {
        _nearest.Dispose();
        foreach (var layout in _pipelineLayouts) layout.Dispose();
        foreach (var layout in _layouts) layout.Dispose();
    }
}
