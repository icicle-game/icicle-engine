#!/usr/bin/env python3
"""
Generates a minimal, spec-compliant SPIR-V 1.3 compute shader header
(`native/src/upscale_spirv.h`) for the native C++ Vulkan Compute FSR 3-compatible
temporal upscaler (jitter-aware bilinear reconstruction + neighborhood AABB clamp +
temporal accumulation, local_size(8, 8, 1)).
"""

import struct
from pathlib import Path

# SPIR-V constants
SPV_MAGIC = 0x07230203
SPV_VERSION_1_3 = 0x00010300

# Opcodes
OP_NOP = 0
OP_EXT_INST_IMPORT = 11
OP_EXT_INST = 12
OP_MEMORY_MODEL = 14
OP_ENTRY_POINT = 15
OP_EXECUTION_MODE = 16
OP_CAPABILITY = 17
OP_TYPE_VOID = 19
OP_TYPE_BOOL = 20
OP_TYPE_INT = 21
OP_TYPE_FLOAT = 22
OP_TYPE_VECTOR = 23
OP_TYPE_RUNTIME_ARRAY = 29
OP_TYPE_STRUCT = 30
OP_TYPE_POINTER = 32
OP_TYPE_FUNCTION = 33
OP_CONSTANT = 43
OP_FUNCTION = 54
OP_FUNCTION_END = 56
OP_VARIABLE = 59
OP_LOAD = 61
OP_STORE = 62
OP_ACCESS_CHAIN = 65
OP_DECORATE = 71
OP_MEMBER_DECORATE = 72
OP_COMPOSITE_EXTRACT = 81
OP_CONVERT_F_TO_S = 110
OP_CONVERT_S_TO_F = 111
OP_CONVERT_U_TO_F = 112
OP_I_ADD = 128
OP_F_ADD = 129
OP_I_SUB = 130
OP_F_SUB = 131
OP_I_MUL = 132
OP_F_MUL = 133
OP_F_DIV = 136
OP_VECTOR_TIMES_SCALAR = 142
OP_LOGICAL_OR = 166
OP_U_GREATER_THAN_EQUAL = 175
OP_SELECTION_MERGE = 247
OP_LABEL = 248
OP_BRANCH = 249
OP_BRANCH_CONDITIONAL = 250
OP_RETURN = 253

# GLSL.std.450 extended instructions
GLSL_FLOOR = 8
GLSL_FMIN = 37
GLSL_SMIN = 39
GLSL_FMAX = 40
GLSL_FCLAMP = 43
GLSL_SCLAMP = 45
GLSL_FMIX = 46

# Storage classes
SC_INPUT = 1
SC_PUSH_CONSTANT = 9
SC_STORAGE_BUFFER = 12

# Decorations
DEC_BLOCK = 2
DEC_ARRAY_STRIDE = 6
DEC_BUILTIN = 11
DEC_NON_WRITABLE = 24
DEC_NON_READABLE = 25
DEC_BINDING = 33
DEC_DESCRIPTOR_SET = 34
DEC_OFFSET = 35

BUILTIN_GLOBAL_INVOCATION_ID = 28


def encode_string(s: str) -> list[int]:
    b = s.encode("utf-8") + b"\x00"
    while len(b) % 4 != 0:
        b += b"\x00"
    return list(struct.unpack(f"<{len(b) // 4}I", b))


def inst(opcode: int, *operands: int) -> list[int]:
    word_count = 1 + len(operands)
    return [(word_count << 16) | opcode, *operands]


def f32_bits(val: float) -> int:
    return struct.unpack("<I", struct.pack("<f", val))[0]


def build_spirv() -> list[int]:
    next_id = 1

    def new_id() -> int:
        nonlocal next_id
        i = next_id
        next_id += 1
        return i

    decs: list[int] = []
    types: list[int] = []
    body: list[int] = []

    glsl_ext = new_id()
    main_fn = new_id()

    # Core types
    t_void = new_id()
    t_bool = new_id()
    t_u32 = new_id()
    t_i32 = new_id()
    t_f32 = new_id()
    t_uvec3 = new_id()
    t_vec4 = new_id()
    t_fn = new_id()

    types += inst(OP_TYPE_VOID, t_void)
    types += inst(OP_TYPE_BOOL, t_bool)
    types += inst(OP_TYPE_INT, t_u32, 32, 0)
    types += inst(OP_TYPE_INT, t_i32, 32, 1)
    types += inst(OP_TYPE_FLOAT, t_f32, 32)
    types += inst(OP_TYPE_VECTOR, t_uvec3, t_u32, 3)
    types += inst(OP_TYPE_VECTOR, t_vec4, t_f32, 4)
    types += inst(OP_TYPE_FUNCTION, t_fn, t_void)

    # Runtime array of vec4 + storage buffer struct
    t_vec4_arr = new_id()
    t_buf_struct = new_id()
    t_ptr_buf = new_id()
    t_ptr_sb_vec4 = new_id()
    types += inst(OP_TYPE_RUNTIME_ARRAY, t_vec4_arr, t_vec4)
    types += inst(OP_TYPE_STRUCT, t_buf_struct, t_vec4_arr)
    types += inst(OP_TYPE_POINTER, t_ptr_buf, SC_STORAGE_BUFFER, t_buf_struct)
    types += inst(OP_TYPE_POINTER, t_ptr_sb_vec4, SC_STORAGE_BUFFER, t_vec4)

    decs += inst(OP_DECORATE, t_vec4_arr, DEC_ARRAY_STRIDE, 16)
    decs += inst(OP_DECORATE, t_buf_struct, DEC_BLOCK)
    decs += inst(OP_MEMBER_DECORATE, t_buf_struct, 0, DEC_OFFSET, 0)

    # PushConstant struct: { u32 renderW, renderH, displayW, displayH; f32 jitterX, jitterY, blendAlpha, sharpness }
    t_pc_struct = new_id()
    t_ptr_pc = new_id()
    t_ptr_pc_u32 = new_id()
    t_ptr_pc_f32 = new_id()
    types += inst(OP_TYPE_STRUCT, t_pc_struct, t_u32, t_u32, t_u32, t_u32, t_f32, t_f32, t_f32, t_f32)
    types += inst(OP_TYPE_POINTER, t_ptr_pc, SC_PUSH_CONSTANT, t_pc_struct)
    types += inst(OP_TYPE_POINTER, t_ptr_pc_u32, SC_PUSH_CONSTANT, t_u32)
    types += inst(OP_TYPE_POINTER, t_ptr_pc_f32, SC_PUSH_CONSTANT, t_f32)

    decs += inst(OP_DECORATE, t_pc_struct, DEC_BLOCK)
    for member in range(8):
        decs += inst(OP_MEMBER_DECORATE, t_pc_struct, member, DEC_OFFSET, member * 4)

    # Input pointer for GlobalInvocationId
    t_ptr_in_uvec3 = new_id()
    types += inst(OP_TYPE_POINTER, t_ptr_in_uvec3, SC_INPUT, t_uvec3)

    # Constants
    c_i0 = new_id()
    c_i1 = new_id()
    c_i2 = new_id()
    c_i3 = new_id()
    c_i4 = new_id()
    c_i5 = new_id()
    c_i6 = new_id()
    c_i7 = new_id()
    c_f0 = new_id()
    c_f025 = new_id()
    c_f05 = new_id()
    c_f1 = new_id()
    types += inst(OP_CONSTANT, t_i32, c_i0, 0)
    types += inst(OP_CONSTANT, t_i32, c_i1, 1)
    types += inst(OP_CONSTANT, t_i32, c_i2, 2)
    types += inst(OP_CONSTANT, t_i32, c_i3, 3)
    types += inst(OP_CONSTANT, t_i32, c_i4, 4)
    types += inst(OP_CONSTANT, t_i32, c_i5, 5)
    types += inst(OP_CONSTANT, t_i32, c_i6, 6)
    types += inst(OP_CONSTANT, t_i32, c_i7, 7)
    types += inst(OP_CONSTANT, t_f32, c_f0, f32_bits(0.0))
    types += inst(OP_CONSTANT, t_f32, c_f025, f32_bits(0.25))
    types += inst(OP_CONSTANT, t_f32, c_f05, f32_bits(0.5))
    types += inst(OP_CONSTANT, t_f32, c_f1, f32_bits(1.0))

    # Global variables
    v_gid = new_id()
    v_pc = new_id()
    v_src = new_id()
    v_hist = new_id()
    v_dst = new_id()

    types += inst(OP_VARIABLE, t_ptr_in_uvec3, v_gid, SC_INPUT)
    types += inst(OP_VARIABLE, t_ptr_pc, v_pc, SC_PUSH_CONSTANT)
    types += inst(OP_VARIABLE, t_ptr_buf, v_src, SC_STORAGE_BUFFER)
    types += inst(OP_VARIABLE, t_ptr_buf, v_hist, SC_STORAGE_BUFFER)
    types += inst(OP_VARIABLE, t_ptr_buf, v_dst, SC_STORAGE_BUFFER)

    decs += inst(OP_DECORATE, v_gid, DEC_BUILTIN, BUILTIN_GLOBAL_INVOCATION_ID)
    decs += inst(OP_DECORATE, v_src, DEC_DESCRIPTOR_SET, 0)
    decs += inst(OP_DECORATE, v_src, DEC_BINDING, 0)
    decs += inst(OP_DECORATE, v_src, DEC_NON_WRITABLE)
    decs += inst(OP_DECORATE, v_hist, DEC_DESCRIPTOR_SET, 0)
    decs += inst(OP_DECORATE, v_hist, DEC_BINDING, 1)
    decs += inst(OP_DECORATE, v_hist, DEC_NON_WRITABLE)
    decs += inst(OP_DECORATE, v_dst, DEC_DESCRIPTOR_SET, 0)
    decs += inst(OP_DECORATE, v_dst, DEC_BINDING, 2)
    decs += inst(OP_DECORATE, v_dst, DEC_NON_READABLE)

    # Function body
    lbl_entry = new_id()
    lbl_oob = new_id()
    lbl_work = new_id()

    body += inst(OP_FUNCTION, t_void, main_fn, 0, t_fn)
    body += inst(OP_LABEL, lbl_entry)

    def load_pc_u32(idx_const: int) -> int:
        p = new_id()
        v = new_id()
        body.extend(inst(OP_ACCESS_CHAIN, t_ptr_pc_u32, p, v_pc, idx_const))
        body.extend(inst(OP_LOAD, t_u32, v, p))
        return v

    def load_pc_f32(idx_const: int) -> int:
        p = new_id()
        v = new_id()
        body.extend(inst(OP_ACCESS_CHAIN, t_ptr_pc_f32, p, v_pc, idx_const))
        body.extend(inst(OP_LOAD, t_f32, v, p))
        return v

    # gx, gy = GlobalInvocationId.xy
    gid_val = new_id()
    gx = new_id()
    gy = new_id()
    body += inst(OP_LOAD, t_uvec3, gid_val, v_gid)
    body += inst(OP_COMPOSITE_EXTRACT, t_u32, gx, gid_val, 0)
    body += inst(OP_COMPOSITE_EXTRACT, t_u32, gy, gid_val, 1)

    render_w = load_pc_u32(c_i0)
    render_h = load_pc_u32(c_i1)
    display_w = load_pc_u32(c_i2)
    display_h = load_pc_u32(c_i3)

    oob_x = new_id()
    oob_y = new_id()
    oob = new_id()
    body += inst(OP_U_GREATER_THAN_EQUAL, t_bool, oob_x, gx, display_w)
    body += inst(OP_U_GREATER_THAN_EQUAL, t_bool, oob_y, gy, display_h)
    body += inst(OP_LOGICAL_OR, t_bool, oob, oob_x, oob_y)
    body += inst(OP_SELECTION_MERGE, lbl_work, 0)
    body += inst(OP_BRANCH_CONDITIONAL, oob, lbl_oob, lbl_work)

    body += inst(OP_LABEL, lbl_oob)
    body += inst(OP_RETURN)

    body += inst(OP_LABEL, lbl_work)

    jitter_x = load_pc_f32(c_i4)
    jitter_y = load_pc_f32(c_i5)
    blend_alpha = load_pc_f32(c_i6)
    sharpness_raw = load_pc_f32(c_i7)

    def u2f(val: int) -> int:
        r = new_id()
        body.extend(inst(OP_CONVERT_U_TO_F, t_f32, r, val))
        return r

    def fbin(op: int, a: int, b: int) -> int:
        r = new_id()
        body.extend(inst(op, t_f32, r, a, b))
        return r

    def ibin(op: int, a: int, b: int) -> int:
        r = new_id()
        body.extend(inst(op, t_i32, r, a, b))
        return r

    def glsl(op: int, ty: int, *args: int) -> int:
        r = new_id()
        body.extend(inst(OP_EXT_INST, ty, r, glsl_ext, op, *args))
        return r

    f_gx = u2f(gx)
    f_gy = u2f(gy)
    f_rw = u2f(render_w)
    f_rh = u2f(render_h)
    f_dw = u2f(display_w)
    f_dh = u2f(display_h)

    # rx = (f_gx + 0.5) * (f_rw / f_dw) - 0.5 + jitter_x
    rx = fbin(OP_F_ADD, fbin(OP_F_SUB, fbin(OP_F_MUL, fbin(OP_F_ADD, f_gx, c_f05), fbin(OP_F_DIV, f_rw, f_dw)), c_f05), jitter_x)
    ry = fbin(OP_F_ADD, fbin(OP_F_SUB, fbin(OP_F_MUL, fbin(OP_F_ADD, f_gy, c_f05), fbin(OP_F_DIV, f_rh, f_dh)), c_f05), jitter_y)

    rx_fl = glsl(GLSL_FLOOR, t_f32, rx)
    ry_fl = glsl(GLSL_FLOOR, t_f32, ry)
    fx = glsl(GLSL_FCLAMP, t_f32, fbin(OP_F_SUB, rx, rx_fl), c_f0, c_f1)
    fy = glsl(GLSL_FCLAMP, t_f32, fbin(OP_F_SUB, ry, ry_fl), c_f0, c_f1)

    i_rx = new_id()
    i_ry = new_id()
    body += inst(OP_CONVERT_F_TO_S, t_i32, i_rx, rx_fl)
    body += inst(OP_CONVERT_F_TO_S, t_i32, i_ry, ry_fl)

    # Convert renderW/renderH (bitcast via i_sub with signed i32? Use convert_f_to_s or i32 directly)
    rw_i = new_id()
    rh_i = new_id()
    body += inst(OP_CONVERT_F_TO_S, t_i32, rw_i, f_rw)
    body += inst(OP_CONVERT_F_TO_S, t_i32, rh_i, f_rh)
    max_x = ibin(OP_I_SUB, rw_i, c_i1)
    max_y = ibin(OP_I_SUB, rh_i, c_i1)

    x0 = glsl(GLSL_SCLAMP, t_i32, i_rx, c_i0, max_x)
    y0 = glsl(GLSL_SCLAMP, t_i32, i_ry, c_i0, max_y)
    x1 = glsl(GLSL_SCLAMP, t_i32, ibin(OP_I_ADD, i_rx, c_i1), c_i0, max_x)
    y1 = glsl(GLSL_SCLAMP, t_i32, ibin(OP_I_ADD, i_ry, c_i1), c_i0, max_y)

    def load_src(ix: int, iy: int) -> int:
        idx = ibin(OP_I_ADD, ibin(OP_I_MUL, iy, rw_i), ix)
        p = new_id()
        v = new_id()
        body.extend(inst(OP_ACCESS_CHAIN, t_ptr_sb_vec4, p, v_src, c_i0, idx))
        body.extend(inst(OP_LOAD, t_vec4, v, p))
        return v

    c00 = load_src(x0, y0)
    c10 = load_src(x1, y0)
    c01 = load_src(x0, y1)
    c11 = load_src(x1, y1)

    def vmix(a: int, b: int, t_scalar: int) -> int:
        # a + (b - a) * t_scalar
        diff = new_id()
        scaled = new_id()
        out = new_id()
        body.extend(inst(OP_F_SUB, t_vec4, diff, b, a))
        body.extend(inst(OP_VECTOR_TIMES_SCALAR, t_vec4, scaled, diff, t_scalar))
        body.extend(inst(OP_F_ADD, t_vec4, out, a, scaled))
        return out

    top = vmix(c00, c10, fx)
    bot = vmix(c01, c11, fx)
    curr = vmix(top, bot, fy)

    # 2x2 neighborhood min/max AABB clamping
    mn0 = glsl(GLSL_FMIN, t_vec4, c00, c10)
    mn1 = glsl(GLSL_FMIN, t_vec4, c01, c11)
    mn4 = glsl(GLSL_FMIN, t_vec4, mn0, mn1)

    mx0 = glsl(GLSL_FMAX, t_vec4, c00, c10)
    mx1 = glsl(GLSL_FMAX, t_vec4, c01, c11)
    mx4 = glsl(GLSL_FMAX, t_vec4, mx0, mx1)

    # dst_idx = gy * displayW + gx
    dst_idx_mul = new_id()
    dst_idx = new_id()
    body += inst(OP_I_MUL, t_u32, dst_idx_mul, gy, display_w)
    body += inst(OP_I_ADD, t_u32, dst_idx, dst_idx_mul, gx)

    p_hist = new_id()
    prev = new_id()
    body += inst(OP_ACCESS_CHAIN, t_ptr_sb_vec4, p_hist, v_hist, c_i0, dst_idx)
    body += inst(OP_LOAD, t_vec4, prev, p_hist)

    # Contrast-adaptive unsharp detail boost clamped to 2x2 neighborhood AABB
    sharpness = glsl(GLSL_FCLAMP, t_f32, sharpness_raw, c_f0, c_f1)
    sum0 = new_id()
    sum1 = new_id()
    sum4 = new_id()
    avg4 = new_id()
    detail = new_id()
    sharp_scale = fbin(OP_F_MUL, sharpness, c_f05)
    boost = new_id()
    sharpened_raw = new_id()
    body += inst(OP_F_ADD, t_vec4, sum0, c00, c10)
    body += inst(OP_F_ADD, t_vec4, sum1, c01, c11)
    body += inst(OP_F_ADD, t_vec4, sum4, sum0, sum1)
    body += inst(OP_VECTOR_TIMES_SCALAR, t_vec4, avg4, sum4, c_f025)
    body += inst(OP_F_SUB, t_vec4, detail, curr, avg4)
    body += inst(OP_VECTOR_TIMES_SCALAR, t_vec4, boost, detail, sharp_scale)
    body += inst(OP_F_ADD, t_vec4, sharpened_raw, curr, boost)
    sharpened = glsl(GLSL_FCLAMP, t_vec4, sharpened_raw, mn4, mx4)

    clamped_prev = glsl(GLSL_FCLAMP, t_vec4, prev, mn4, mx4)
    out_val = vmix(clamped_prev, sharpened, blend_alpha)

    p_dst = new_id()
    body += inst(OP_ACCESS_CHAIN, t_ptr_sb_vec4, p_dst, v_dst, c_i0, dst_idx)
    body += inst(OP_STORE, p_dst, out_val)
    body += inst(OP_RETURN)
    body += inst(OP_FUNCTION_END)

    header = [
        SPV_MAGIC,
        SPV_VERSION_1_3,
        0,  # generator
        next_id,  # bound
        0,  # schema
    ]
    preamble: list[int] = []
    preamble += inst(OP_CAPABILITY, 1)  # Shader
    preamble += inst(OP_EXT_INST_IMPORT, glsl_ext, *encode_string("GLSL.std.450"))
    preamble += inst(OP_MEMORY_MODEL, 0, 1)  # Logical, GLSL450
    preamble += inst(OP_ENTRY_POINT, 5, main_fn, *encode_string("main"), v_gid)  # GLCompute = 5
    preamble += inst(OP_EXECUTION_MODE, main_fn, 17, 8, 8, 1)  # LocalSize = 17

    return header + preamble + decs + types + body


def main() -> None:
    words = build_spirv()
    out_path = Path(__file__).resolve().parent.parent / "native" / "src" / "upscale_spirv.h"
    lines = [
        "#pragma once",
        "// Generated by packages/host-desktop/scripts/gen-upscale-spirv.py",
        "// SPIR-V 1.3 Compute Shader (local_size 8x8x1): jitter-aware bilinear upsample,",
        "// 2x2 neighborhood AABB clamping, and temporal history accumulation.",
        "#include <cstdint>",
        "",
        "namespace icicle::desktop {",
        f"inline constexpr uint32_t kUpscaleComputeSpirv[{len(words)}] = {{",
    ]
    for i in range(0, len(words), 8):
        chunk = ", ".join(f"0x{w:08x}u" for w in words[i : i + 8])
        lines.append(f"    {chunk},")
    lines += [
        "};",
        "}  // namespace icicle::desktop",
        "",
    ]
    out_path.write_text("\n".join(lines), encoding="utf-8")
    print(f"Wrote {out_path} ({len(words)} SPIR-V words, {len(words) * 4} bytes)")


if __name__ == "__main__":
    main()
