# TS fix: globalMatrix without typed arrays.
p = "core/src/transform.ts"
s = read(p)
a = s.index("  const local = new Float64Array(12);\n  writeLocal(tx, ty, tz, x, y, z, w, sx, sy, sz, local, 0);")
b = s.index("/** The determinant of a 3x4")
s = s[:a] + """  const b0 = (1 - 2 * (y * y + z * z)) * sx;
  const b1 = 2 * (x * y - w * z) * sy;
  const b2 = 2 * (x * z + w * y) * sz;
  const b4 = 2 * (x * y + w * z) * sx;
  const b5 = (1 - 2 * (x * x + z * z)) * sy;
  const b6 = 2 * (y * z - w * x) * sz;
  const b8 = 2 * (x * z - w * y) * sx;
  const b9 = 2 * (y * z + w * x) * sy;
  const b10 = (1 - 2 * (x * x + y * y)) * sz;
  if (!parent) return [b0, b1, b2, tx, b4, b5, b6, ty, b8, b9, b10, tz];
  const [p0, p1, p2, p3, p4, p5, p6, p7, p8, p9, p10, p11] = parent as Tuple<number, 12>;
  return [
    p0 * b0 + p1 * b4 + p2 * b8,
    p0 * b1 + p1 * b5 + p2 * b9,
    p0 * b2 + p1 * b6 + p2 * b10,
    p0 * tx + p1 * ty + p2 * tz + p3,
    p4 * b0 + p5 * b4 + p6 * b8,
    p4 * b1 + p5 * b5 + p6 * b9,
    p4 * b2 + p5 * b6 + p6 * b10,
    p4 * tx + p5 * ty + p6 * tz + p7,
    p8 * b0 + p9 * b4 + p10 * b8,
    p8 * b1 + p9 * b5 + p10 * b9,
    p8 * b2 + p9 * b6 + p10 * b10,
    p8 * tx + p9 * ty + p10 * tz + p11,
  ];
}

""" + s[b:]
write("ts", p, s)
p = "core/src/spring-bone.ts"
s = read(p)
s = s.replace("scaled(a, 1 / (Math.hypot(...a) || 1))", "scaled(a, 1 / (Math.hypot(a[0], a[1], a[2]) || 1))")
write("ts", p, s)
