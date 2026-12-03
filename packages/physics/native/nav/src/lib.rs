#![allow(clippy::too_many_arguments)]

use std::cmp::Ordering;
use std::collections::BinaryHeap;
use std::sync::Mutex;

#[derive(Clone, Copy)]
struct Span {
    y_min: f32,
    y_max: f32,
    walkable: bool,
}

#[derive(Clone, Copy)]
struct Portal {
    to: usize,
    ax: f32,
    az: f32,
    bx: f32,
    bz: f32,
    y: f32,
}

#[derive(Clone)]
struct NavPoly {
    min_x: f32,
    max_x: f32,
    min_z: f32,
    max_z: f32,
    y: f32,
    cx: f32,
    cz: f32,
    portals: Vec<Portal>,
}

struct NavMesh {
    polys: Vec<NavPoly>,
}

static MESHES: Mutex<Vec<Option<NavMesh>>> = Mutex::new(Vec::new());

#[no_mangle]
pub extern "C" fn alloc(len: usize) -> *mut u8 {
    let mut buf = Vec::<u8>::with_capacity(len.max(1));
    let ptr = buf.as_mut_ptr();
    std::mem::forget(buf);
    ptr
}

#[no_mangle]
pub unsafe extern "C" fn dealloc(ptr: *mut u8, len: usize) {
    if !ptr.is_null() {
        let _ = Vec::from_raw_parts(ptr, 0, len.max(1));
    }
}

fn edge_cross(ax: f32, az: f32, bx: f32, bz: f32, px: f32, pz: f32) -> f32 {
    (bx - ax) * (pz - az) - (bz - az) * (px - ax)
}

fn bake_internal(
    tris: &[f32],
    cell_size: f32,
    agent_radius: f32,
    agent_height: f32,
    max_climb: f32,
    max_slope_rad: f32,
) -> NavMesh {
    let tri_count = tris.len() / 9;
    if tri_count == 0 || cell_size <= 1e-4 {
        return NavMesh { polys: Vec::new() };
    }

    let mut min_x = f32::INFINITY;
    let mut max_x = f32::NEG_INFINITY;
    let mut min_z = f32::INFINITY;
    let mut max_z = f32::NEG_INFINITY;
    for t in 0..tri_count {
        let b = t * 9;
        for k in 0..3 {
            let x = tris[b + k * 3];
            let z = tris[b + k * 3 + 2];
            if x < min_x { min_x = x; }
            if x > max_x { max_x = x; }
            if z < min_z { min_z = z; }
            if z > max_z { max_z = z; }
        }
    }

    let pad = cell_size;
    min_x -= pad;
    min_z -= pad;
    max_x += pad;
    max_z += pad;

    let nx = (((max_x - min_x) / cell_size).ceil() as usize).clamp(1, 512);
    let nz = (((max_z - min_z) / cell_size).ceil() as usize).clamp(1, 512);
    let total_cells = nx * nz;
    let mut columns: Vec<Vec<Span>> = vec![Vec::new(); total_cells];

    let cos_max_slope = max_slope_rad.cos();

    // 1. Rasterize triangles into 2.5D vertical spans per XZ column.
    for t in 0..tri_count {
        let b = t * 9;
        let (ax, ay, az) = (tris[b], tris[b + 1], tris[b + 2]);
        let (bx, by, bz) = (tris[b + 3], tris[b + 4], tris[b + 5]);
        let (cx, cy, cz) = (tris[b + 6], tris[b + 7], tris[b + 8]);

        let e1x = bx - ax;
        let e1y = by - ay;
        let e1z = bz - az;
        let e2x = cx - ax;
        let e2y = cy - ay;
        let e2z = cz - az;
        let n_x = e1y * e2z - e1z * e2y;
        let n_y = e1z * e2x - e1x * e2z;
        let n_z = e1x * e2y - e1y * e2x;
        let n_len = (n_x * n_x + n_y * n_y + n_z * n_z).sqrt();
        if n_len < 1e-6 {
            continue;
        }
        let ny = n_y / n_len;
        let walkable = ny.abs() >= cos_max_slope && ny > 0.0;

        let tmin_x = ax.min(bx).min(cx);
        let tmax_x = ax.max(bx).max(cx);
        let tmin_z = az.min(bz).min(cz);
        let tmax_z = az.max(bz).max(cz);
        let tmin_y = ay.min(by).min(cy);
        let tmax_y = ay.max(by).max(cy);

        let gx0 = (((tmin_x - min_x) / cell_size).floor() as isize).clamp(0, (nx - 1) as isize) as usize;
        let gx1 = (((tmax_x - min_x) / cell_size).floor() as isize).clamp(0, (nx - 1) as isize) as usize;
        let gz0 = (((tmin_z - min_z) / cell_size).floor() as isize).clamp(0, (nz - 1) as isize) as usize;
        let gz1 = (((tmax_z - min_z) / cell_size).floor() as isize).clamp(0, (nz - 1) as isize) as usize;

        // Vertical wall triangles have zero XZ area: rasterize them along their XZ bounding box as blocking spans.
        let area2 = edge_cross(ax, az, bx, bz, cx, cz);
        if area2.abs() < 1e-6 {
            for gz in gz0..=gz1 {
                for gx in gx0..=gx1 {
                    let px = min_x + (gx as f32 + 0.5) * cell_size;
                    let pz = min_z + (gz as f32 + 0.5) * cell_size;
                    // Distance from cell center to triangle edges in XZ
                    let d = point_to_tri_xz_dist(px, pz, ax, az, bx, bz, cx, cz);
                    if d <= cell_size * 0.75 {
                        insert_span(&mut columns[gz * nx + gx], Span {
                            y_min: tmin_y,
                            y_max: tmax_y,
                            walkable: false,
                        }, max_climb * 0.25);
                    }
                }
            }
            continue;
        }

        let inv_area = 1.0 / area2;
        for gz in gz0..=gz1 {
            let pz = min_z + (gz as f32 + 0.5) * cell_size;
            for gx in gx0..=gx1 {
                let px = min_x + (gx as f32 + 0.5) * cell_size;
                let w0 = edge_cross(bx, bz, cx, cz, px, pz) * inv_area;
                let w1 = edge_cross(cx, cz, ax, az, px, pz) * inv_area;
                let w2 = 1.0 - w0 - w1;
                let eps = -1e-4;
                if w0 >= eps && w1 >= eps && w2 >= eps {
                    let y = w0 * ay + w1 * by + w2 * cy;
                    insert_span(&mut columns[gz * nx + gx], Span {
                        y_min: y - 0.02,
                        y_max: y,
                        walkable,
                    }, max_climb * 0.25);
                }
            }
        }
    }

    // 2. Filter open walkable spans by vertical clearance (`agent_height`).
    // Collect open walkable cells with their layer heights.
    struct OpenCell {
        gx: usize,
        gz: usize,
        y: f32,
        eroded: bool,
        visited: bool,
    }
    let mut open_cells: Vec<OpenCell> = Vec::new();
    let mut col_open_range: Vec<(usize, usize)> = vec![(0, 0); total_cells];

    for idx in 0..total_cells {
        let col = &mut columns[idx];
        col.sort_by(|a, b| a.y_max.partial_cmp(&b.y_max).unwrap_or(Ordering::Equal));
        let start = open_cells.len();
        for i in 0..col.len() {
            let s = col[i];
            if !s.walkable {
                continue;
            }
            let ceiling = if i + 1 < col.len() {
                col[i + 1].y_min
            } else {
                f32::INFINITY
            };
            if ceiling - s.y_max >= agent_height {
                open_cells.push(OpenCell {
                    gx: idx % nx,
                    gz: idx / nx,
                    y: s.y_max,
                    eroded: false,
                    visited: false,
                });
            }
        }
        col_open_range[idx] = (start, open_cells.len());
    }

    // Helper: find matching open cell in column (gx, gz) within max_climb of y.
    let find_open = |gx: isize, gz: isize, y: f32, open: &[OpenCell]| -> Option<usize> {
        if gx < 0 || gz < 0 || gx >= nx as isize || gz >= nz as isize {
            return None;
        }
        let (s, e) = col_open_range[gz as usize * nx + gx as usize];
        let mut best: Option<usize> = None;
        let mut best_dy = max_climb + 1e-4;
        for i in s..e {
            let dy = (open[i].y - y).abs();
            if dy < best_dy {
                best_dy = dy;
                best = Some(i);
            }
        }
        best
    };

    // 3. Erode walkable cells within `agent_radius` of any boundary / drop-off / obstacle.
    let erode_cells = (agent_radius / cell_size).floor() as isize;
    if erode_cells > 0 {
        let n_open = open_cells.len();
        let mut dist: Vec<i32> = vec![i32::MAX / 4; n_open];
        for i in 0..n_open {
            let gx = open_cells[i].gx as isize;
            let gz = open_cells[i].gz as isize;
            let y = open_cells[i].y;
            let neighbors = [(gx - 1, gz), (gx + 1, gz), (gx, gz - 1), (gx, gz + 1)];
            let mut is_border = false;
            for (ngx, ngz) in neighbors {
                if find_open(ngx, ngz, y, &open_cells).is_none() {
                    is_border = true;
                    break;
                }
            }
            if is_border {
                dist[i] = 0;
            }
        }
        // Multi-pass Manhattan distance field propagation up to `erode_cells`.
        for _ in 0..erode_cells {
            let prev = dist.clone();
            for i in 0..n_open {
                if prev[i] == 0 { continue; }
                let gx = open_cells[i].gx as isize;
                let gz = open_cells[i].gz as isize;
                let y = open_cells[i].y;
                let mut best = prev[i];
                for (ngx, ngz) in [(gx - 1, gz), (gx + 1, gz), (gx, gz - 1), (gx, gz + 1)] {
                    if let Some(ni) = find_open(ngx, ngz, y, &open_cells) {
                        best = best.min(prev[ni] + 1);
                    }
                }
                dist[i] = best;
            }
        }
        for i in 0..n_open {
            if dist[i] < erode_cells as i32 {
                open_cells[i].eroded = true;
            }
        }
    }

    // 4. Greedy maximal convex quad merging over non-eroded open cells.
    let mut polys: Vec<NavPoly> = Vec::new();
    let n_open = open_cells.len();
    for i in 0..n_open {
        if open_cells[i].eroded || open_cells[i].visited {
            continue;
        }
        let x0 = open_cells[i].gx;
        let z0 = open_cells[i].gz;
        let base_y = open_cells[i].y;

        // Expand +X while contiguous, unvisited, non-eroded, within max_climb.
        let mut x1 = x0;
        while x1 + 1 < nx {
            if let Some(ni) = find_open((x1 + 1) as isize, z0 as isize, base_y, &open_cells) {
                if !open_cells[ni].eroded && !open_cells[ni].visited && (open_cells[ni].y - base_y).abs() <= max_climb * 0.5 {
                    x1 += 1;
                    continue;
                }
            }
            break;
        }

        // Expand +Z row by row.
        let mut z1 = z0;
        'outer: while z1 + 1 < nz {
            for gx in x0..=x1 {
                match find_open(gx as isize, (z1 + 1) as isize, base_y, &open_cells) {
                    Some(ni) if !open_cells[ni].eroded && !open_cells[ni].visited && (open_cells[ni].y - base_y).abs() <= max_climb * 0.5 => {}
                    _ => break 'outer,
                }
            }
            z1 += 1;
        }

        // Mark cells visited and compute average height.
        let mut y_sum = 0.0f32;
        let mut count = 0u32;
        for gz in z0..=z1 {
            for gx in x0..=x1 {
                if let Some(ni) = find_open(gx as isize, gz as isize, base_y, &open_cells) {
                    open_cells[ni].visited = true;
                    y_sum += open_cells[ni].y;
                    count += 1;
                }
            }
        }

        let p_min_x = min_x + x0 as f32 * cell_size;
        let p_max_x = min_x + (x1 + 1) as f32 * cell_size;
        let p_min_z = min_z + z0 as f32 * cell_size;
        let p_max_z = min_z + (z1 + 1) as f32 * cell_size;
        let avg_y = if count > 0 { y_sum / count as f32 } else { base_y };
        polys.push(NavPoly {
            min_x: p_min_x,
            max_x: p_max_x,
            min_z: p_min_z,
            max_z: p_max_z,
            y: avg_y,
            cx: 0.5 * (p_min_x + p_max_x),
            cz: 0.5 * (p_min_z + p_max_z),
            portals: Vec::new(),
        });
    }

    // 5. Build portal adjacency graph between touching convex quads.
    let eps = cell_size * 0.05;
    let np = polys.len();
    for i in 0..np {
        for j in (i + 1)..np {
            let a = &polys[i];
            let b = &polys[j];
            if (a.y - b.y).abs() > max_climb + 1e-4 {
                continue;
            }
            let portal_y = 0.5 * (a.y + b.y);
            // Shared vertical X edge (a.max_x == b.min_x or b.max_x == a.min_x)
            if (a.max_x - b.min_x).abs() <= eps || (b.max_x - a.min_x).abs() <= eps {
                let z_lo = a.min_z.max(b.min_z);
                let z_hi = a.max_z.min(b.max_z);
                if z_hi - z_lo > eps {
                    let x = if (a.max_x - b.min_x).abs() <= eps { a.max_x } else { a.min_x };
                    let (ax, az, bx, bz) = if (a.max_x - b.min_x).abs() <= eps {
                        // Moving from a (+X) to b: left is -Z (z_lo), right is +Z (z_hi)
                        (x, z_lo, x, z_hi)
                    } else {
                        // Moving from a (-X) to b: left is +Z (z_hi), right is -Z (z_lo)
                        (x, z_hi, x, z_lo)
                    };
                    polys[i].portals.push(Portal { to: j, ax, az, bx, bz, y: portal_y });
                    polys[j].portals.push(Portal { to: i, ax: bx, az: bz, bx: ax, bz: az, y: portal_y });
                    continue;
                }
            }
            // Shared horizontal Z edge (a.max_z == b.min_z or b.max_z == a.min_z)
            if (a.max_z - b.min_z).abs() <= eps || (b.max_z - a.min_z).abs() <= eps {
                let x_lo = a.min_x.max(b.min_x);
                let x_hi = a.max_x.min(b.max_x);
                if x_hi - x_lo > eps {
                    let z = if (a.max_z - b.min_z).abs() <= eps { a.max_z } else { a.min_z };
                    let (ax, az, bx, bz) = if (a.max_z - b.min_z).abs() <= eps {
                        // Moving from a (+Z) to b: left is +X (x_hi), right is -X (x_lo)
                        (x_hi, z, x_lo, z)
                    } else {
                        // Moving from a (-Z) to b: left is -X (x_lo), right is +X (x_hi)
                        (x_lo, z, x_hi, z)
                    };
                    polys[i].portals.push(Portal { to: j, ax, az, bx, bz, y: portal_y });
                    polys[j].portals.push(Portal { to: i, ax: bx, az: bz, bx: ax, bz: az, y: portal_y });
                }
            }
        }
    }

    NavMesh { polys }
}

fn point_to_seg_dist(px: f32, pz: f32, ax: f32, az: f32, bx: f32, bz: f32) -> f32 {
    let dx = bx - ax;
    let dz = bz - az;
    let l2 = dx * dx + dz * dz;
    let t = if l2 < 1e-8 { 0.0 } else { (((px - ax) * dx + (pz - az) * dz) / l2).clamp(0.0, 1.0) };
    let cx = ax + t * dx;
    let cz = az + t * dz;
    ((px - cx) * (px - cx) + (pz - cz) * (pz - cz)).sqrt()
}

fn point_to_tri_xz_dist(px: f32, pz: f32, ax: f32, az: f32, bx: f32, bz: f32, cx: f32, cz: f32) -> f32 {
    point_to_seg_dist(px, pz, ax, az, bx, bz)
        .min(point_to_seg_dist(px, pz, bx, bz, cx, cz))
        .min(point_to_seg_dist(px, pz, cx, cz, ax, az))
}

fn insert_span(col: &mut Vec<Span>, s: Span, merge_eps: f32) {
    for existing in col.iter_mut() {
        if s.y_min <= existing.y_max + merge_eps && s.y_max >= existing.y_min - merge_eps {
            existing.y_min = existing.y_min.min(s.y_min);
            if s.y_max > existing.y_max {
                existing.y_max = s.y_max;
                existing.walkable = s.walkable;
            } else if (s.y_max - existing.y_max).abs() <= 1e-3 {
                existing.walkable = existing.walkable && s.walkable;
            }
            return;
        }
    }
    col.push(s);
}

fn nearest_poly(mesh: &NavMesh, x: f32, y: f32, z: f32) -> Option<(usize, f32, f32, f32)> {
    let mut best: Option<(usize, f32, f32, f32, f32)> = None;
    for (idx, p) in mesh.polys.iter().enumerate() {
        let cx = x.clamp(p.min_x, p.max_x);
        let cz = z.clamp(p.min_z, p.max_z);
        let dx = x - cx;
        let dy = y - p.y;
        let dz = z - cz;
        let d2 = dx * dx + dz * dz + dy * dy * 2.0;
        let better = match best {
            None => true,
            Some((_, _, _, _, bd2)) => d2 < bd2,
        };
        if better {
            best = Some((idx, cx, p.y, cz, d2));
        }
    }
    best.map(|(i, cx, cy, cz, _)| (i, cx, cy, cz))
}

#[derive(Copy, Clone)]
struct AStarNode {
    poly: usize,
    f: f32,
}

impl PartialEq for AStarNode {
    fn eq(&self, other: &Self) -> bool {
        self.poly == other.poly && self.f.to_bits() == other.f.to_bits()
    }
}
impl Eq for AStarNode {}

impl Ord for AStarNode {
    fn cmp(&self, other: &Self) -> Ordering {
        // Min-heap by f, deterministic tie-breaker by ascending poly index.
        other
            .f
            .total_cmp(&self.f)
            .then_with(|| other.poly.cmp(&self.poly))
    }
}
impl PartialOrd for AStarNode {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

fn tri_area2(ax: f32, az: f32, bx: f32, bz: f32, cx: f32, cz: f32) -> f32 {
    let abx = bx - ax;
    let abz = bz - az;
    let acx = cx - ax;
    let acz = cz - az;
    acx * abz - abx * acz
}

fn find_path_internal(
    mesh: &NavMesh,
    sx: f32,
    sy: f32,
    sz: f32,
    gx: f32,
    gy: f32,
    gz: f32,
) -> Vec<[f32; 3]> {
    let (start_poly, psx, psy, psz) = match nearest_poly(mesh, sx, sy, sz) {
        Some(v) => v,
        None => return Vec::new(),
    };
    let (goal_poly, pgx, pgy, pgz) = match nearest_poly(mesh, gx, gy, gz) {
        Some(v) => v,
        None => return Vec::new(),
    };

    if start_poly == goal_poly {
        return vec![[psx, psy, psz], [pgx, pgy, pgz]];
    }

    let n = mesh.polys.len();
    let mut g_score = vec![f32::INFINITY; n];
    let mut came_from: Vec<Option<(usize, Portal)>> = vec![None; n];
    let mut closed = vec![false; n];
    let mut open = BinaryHeap::new();

    let h = |p: usize| -> f32 {
        let poly = &mesh.polys[p];
        let dx = poly.cx - pgx;
        let dy = poly.y - pgy;
        let dz = poly.cz - pgz;
        (dx * dx + dy * dy + dz * dz).sqrt()
    };

    g_score[start_poly] = 0.0;
    open.push(AStarNode { poly: start_poly, f: h(start_poly) });

    let mut found = false;
    while let Some(AStarNode { poly: cur, .. }) = open.pop() {
        if cur == goal_poly {
            found = true;
            break;
        }
        if closed[cur] {
            continue;
        }
        closed[cur] = true;
        let cur_poly = &mesh.polys[cur];
        for portal in &cur_poly.portals {
            let next = portal.to;
            if closed[next] {
                continue;
            }
            let next_poly = &mesh.polys[next];
            let dx = next_poly.cx - cur_poly.cx;
            let dy = next_poly.y - cur_poly.y;
            let dz = next_poly.cz - cur_poly.cz;
            let tentative = g_score[cur] + (dx * dx + dy * dy + dz * dz).sqrt();
            if tentative < g_score[next] {
                g_score[next] = tentative;
                came_from[next] = Some((cur, *portal));
                open.push(AStarNode { poly: next, f: tentative + h(next) });
            }
        }
    }

    if !found {
        return Vec::new();
    }

    // Reconstruct portal corridor.
    let mut portals: Vec<Portal> = Vec::new();
    let mut cur = goal_poly;
    while let Some((prev, portal)) = came_from[cur] {
        portals.push(portal);
        cur = prev;
    }
    portals.reverse();

    // Simple Stupid Funnel Algorithm (SSFA) in XZ with Y interpolated from portals.
    let mut left_pts: Vec<[f32; 3]> = Vec::with_capacity(portals.len() + 2);
    let mut right_pts: Vec<[f32; 3]> = Vec::with_capacity(portals.len() + 2);
    left_pts.push([psx, psy, psz]);
    right_pts.push([psx, psy, psz]);
    for p in &portals {
        left_pts.push([p.ax, p.y, p.az]);
        right_pts.push([p.bx, p.y, p.bz]);
    }
    left_pts.push([pgx, pgy, pgz]);
    right_pts.push([pgx, pgy, pgz]);

    let mut out: Vec<[f32; 3]> = vec![[psx, psy, psz]];
    let mut apex = [psx, psy, psz];
    let mut left = left_pts[0];
    let mut right = right_pts[0];
    let mut apex_idx: usize;
    let mut left_idx = 0usize;
    let mut right_idx = 0usize;

    let mut i = 1usize;
    while i < left_pts.len() {
        let p_left = left_pts[i];
        let p_right = right_pts[i];

        // Update right vertex.
        if tri_area2(apex[0], apex[2], right[0], right[2], p_right[0], p_right[2]) <= 0.0 {
            let apex_eq_right = (apex[0] - right[0]).abs() < 1e-5 && (apex[2] - right[2]).abs() < 1e-5;
            if apex_eq_right || tri_area2(apex[0], apex[2], left[0], left[2], p_right[0], p_right[2]) > 0.0 {
                right = p_right;
                right_idx = i;
            } else {
                // Right crossed over left -> emit left as new apex.
                push_unique(&mut out, left);
                apex = left;
                apex_idx = left_idx;
                left = apex;
                right = apex;
                left_idx = apex_idx;
                right_idx = apex_idx;
                i = apex_idx + 1;
                continue;
            }
        }

        // Update left vertex.
        if tri_area2(apex[0], apex[2], left[0], left[2], p_left[0], p_left[2]) >= 0.0 {
            let apex_eq_left = (apex[0] - left[0]).abs() < 1e-5 && (apex[2] - left[2]).abs() < 1e-5;
            if apex_eq_left || tri_area2(apex[0], apex[2], right[0], right[2], p_left[0], p_left[2]) < 0.0 {
                left = p_left;
                left_idx = i;
            } else {
                // Left crossed over right -> emit right as new apex.
                push_unique(&mut out, right);
                apex = right;
                apex_idx = right_idx;
                left = apex;
                right = apex;
                left_idx = apex_idx;
                right_idx = apex_idx;
                i = apex_idx + 1;
                continue;
            }
        }

        i += 1;
    }

    push_unique(&mut out, [pgx, pgy, pgz]);
    out
}

fn push_unique(out: &mut Vec<[f32; 3]>, pt: [f32; 3]) {
    if let Some(last) = out.last() {
        let d2 = (last[0] - pt[0]).powi(2) + (last[1] - pt[1]).powi(2) + (last[2] - pt[2]).powi(2);
        if d2 < 1e-6 {
            return;
        }
    }
    out.push(pt);
}

#[no_mangle]
pub unsafe extern "C" fn bake_navmesh(
    tris_ptr: *const f32,
    tri_count: usize,
    cell_size: f32,
    agent_radius: f32,
    agent_height: f32,
    max_climb: f32,
    max_slope_rad: f32,
) -> u32 {
    let tris = if tris_ptr.is_null() || tri_count == 0 {
        &[]
    } else {
        std::slice::from_raw_parts(tris_ptr, tri_count * 9)
    };
    let mesh = bake_internal(tris, cell_size, agent_radius, agent_height, max_climb, max_slope_rad);
    let mut table = MESHES.lock().unwrap();
    for (idx, slot) in table.iter_mut().enumerate() {
        if slot.is_none() {
            *slot = Some(mesh);
            return (idx + 1) as u32;
        }
    }
    table.push(Some(mesh));
    table.len() as u32
}

#[no_mangle]
pub extern "C" fn nav_free(handle: u32) {
    if handle == 0 { return; }
    let mut table = MESHES.lock().unwrap();
    if let Some(slot) = table.get_mut((handle - 1) as usize) {
        *slot = None;
    }
}

#[no_mangle]
pub extern "C" fn nav_poly_count(handle: u32) -> u32 {
    if handle == 0 { return 0; }
    let table = MESHES.lock().unwrap();
    table.get((handle - 1) as usize).and_then(|s| s.as_ref()).map_or(0, |m| m.polys.len() as u32)
}

#[no_mangle]
pub extern "C" fn nav_portal_count(handle: u32) -> u32 {
    if handle == 0 { return 0; }
    let table = MESHES.lock().unwrap();
    table
        .get((handle - 1) as usize)
        .and_then(|s| s.as_ref())
        .map_or(0, |m| (m.polys.iter().map(|p| p.portals.len()).sum::<usize>() / 2) as u32)
}

#[no_mangle]
pub unsafe extern "C" fn nav_write_polys(handle: u32, out_ptr: *mut f32, max_polys: usize) -> u32 {
    if handle == 0 || out_ptr.is_null() { return 0; }
    let table = MESHES.lock().unwrap();
    let mesh = match table.get((handle - 1) as usize).and_then(|s| s.as_ref()) {
        Some(m) => m,
        None => return 0,
    };
    let count = mesh.polys.len().min(max_polys);
    let out = std::slice::from_raw_parts_mut(out_ptr, count * 5);
    for i in 0..count {
        let p = &mesh.polys[i];
        out[i * 5] = p.min_x;
        out[i * 5 + 1] = p.max_x;
        out[i * 5 + 2] = p.min_z;
        out[i * 5 + 3] = p.max_z;
        out[i * 5 + 4] = p.y;
    }
    count as u32
}

#[no_mangle]
pub unsafe extern "C" fn nearest_point(
    handle: u32,
    x: f32,
    y: f32,
    z: f32,
    out_ptr: *mut f32,
) -> i32 {
    if handle == 0 || out_ptr.is_null() { return 0; }
    let table = MESHES.lock().unwrap();
    let mesh = match table.get((handle - 1) as usize).and_then(|s| s.as_ref()) {
        Some(m) => m,
        None => return 0,
    };
    match nearest_poly(mesh, x, y, z) {
        Some((idx, nx, ny, nz)) => {
            let out = std::slice::from_raw_parts_mut(out_ptr, 4);
            out[0] = nx;
            out[1] = ny;
            out[2] = nz;
            out[3] = idx as f32;
            1
        }
        None => 0,
    }
}

#[no_mangle]
pub unsafe extern "C" fn find_path(
    handle: u32,
    sx: f32,
    sy: f32,
    sz: f32,
    gx: f32,
    gy: f32,
    gz: f32,
    out_ptr: *mut f32,
    max_points: usize,
) -> u32 {
    if handle == 0 || out_ptr.is_null() || max_points == 0 { return 0; }
    let table = MESHES.lock().unwrap();
    let mesh = match table.get((handle - 1) as usize).and_then(|s| s.as_ref()) {
        Some(m) => m,
        None => return 0,
    };
    let path = find_path_internal(mesh, sx, sy, sz, gx, gy, gz);
    let count = path.len().min(max_points);
    let out = std::slice::from_raw_parts_mut(out_ptr, count * 3);
    for i in 0..count {
        out[i * 3] = path[i][0];
        out[i * 3 + 1] = path[i][1];
        out[i * 3 + 2] = path[i][2];
    }
    count as u32
}
