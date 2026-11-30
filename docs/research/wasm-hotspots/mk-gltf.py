# TS fix of glTF assembly, for both variants (run by mk-variants.py when GLTF is set).
p = "importers/src/gltf-importer.ts"
s = read(p)
a = s.index("    const corners = (at: (v: number, k: number) => number[]) =>")
b = s.index("    // MikkTSpace's v axis points up")
s = s[:a] + """    const scratch: number[] = [];
    const fill = (acc: Accessor, size: number) => {
      const out = new Float32Array(list.length * size);
      for (let k = 0; k < list.length; k++) {
        acc.getElement(list[k]!, scratch);
        for (let c = 0; c < size; c++) out[k * size + c] = scratch[c]!;
      }
      return out;
    };
    tangents = generateTangents(
      fill(position, 3),
      normal ? fill(normal, 3) : Float32Array.from(list.flatMap((v, k) => normalOf(v, k))),
      fill(tangentUvs, 2),
    );
""" + s[b:]
a = s.index("    const byKey = new Map<string, number>();")
b = s.index("  const providedTangents = normal")
s = s[:a] + """    vertices = [];
    if (!normal) {
      vertices = list.slice();
      for (let k = 0; k < list.length; k++) firstCorners.push(k);
      corners = list.map((_, k) => k);
    } else {
      const t = tangents!;
      const bits = new Int32Array(t.buffer, t.byteOffset, t.length);
      // -0 and 0 are the same text, so the same tangent.
      for (let i = 0; i < t.length; i++) if (t[i] === 0) t[i] = 0;
      let cap = 16;
      while (cap < list.length * 2) cap *= 2;
      const slots = new Int32Array(cap).fill(-1);
      corners = new Array<number>(list.length);
      for (let k = 0; k < list.length; k++) {
        const v = list[k]!;
        let h = Math.imul(v, 0x9e3779b1);
        for (let c = 0; c < 4; c++) h = Math.imul(h ^ bits[4 * k + c]!, 0x5f356495) ^ (h >>> 13);
        let at = (h ^ (h >>> 15)) & (cap - 1);
        for (; ; at = (at + 1) & (cap - 1)) {
          const vertex = slots[at]!;
          if (vertex < 0) {
            slots[at] = vertices.length;
            corners[k] = vertices.length;
            vertices.push(v);
            firstCorners.push(k);
            break;
          }
          const f = firstCorners[vertex]!;
          if (vertices[vertex] === v && bits[4 * f] === bits[4 * k] && bits[4 * f + 1] === bits[4 * k + 1] && bits[4 * f + 2] === bits[4 * k + 2] && bits[4 * f + 3] === bits[4 * k + 3]) {
            corners[k] = vertex;
            break;
          }
        }
      }
    }
  }
""" + s[b:]
s = s.replace("""        uvs.set(streams.uvs.slice(v * 2, v * 2 + 2), v * 3);
""", """        uvs[v * 3] = streams.uvs[v * 2]!;
        uvs[v * 3 + 1] = streams.uvs[v * 2 + 1]!;
""")
# No array per attribute per vertex.
s = s.replace("into.positions.push(...element(position, v, 3, []));", "push(into.positions, position, v, 3);")
s = s.replace("into.normals.push(...normalOf(v, k));", "if (normal) push(into.normals, normal, v, 3);\n    else into.normals.push(...normalOf(v, k));")
s = s.replace("""    into.uvs.push(...element(p.getAttribute("TEXCOORD_0"), v, 2, [0, 0]));
    into.uv1.push(...element(p.getAttribute("TEXCOORD_1"), v, 2, [0, 0]));""", """    if (uv0Of) push(into.uvs, uv0Of, v, 2);
    else into.uvs.push(0, 0);
    if (uv1Of) push(into.uv1, uv1Of, v, 2);
    else into.uv1.push(0, 0);""")
s = s.replace("""  for (const [i, v] of vertices.entries()) {
    // Unset where""", """  const uv0Of = p.getAttribute("TEXCOORD_0");
  const uv1Of = p.getAttribute("TEXCOORD_1");
  const item: number[] = [];
  const push = (to: number[], a: Accessor, v: number, size: number) => {
    a.getElement(v, item);
    for (let c = 0; c < size; c++) to.push(item[c]!);
  };
  for (const [i, v] of vertices.entries()) {
    // Unset where""")
for v in ("ts", "wasm"):
    write(v, p, s)
p = "importers/src/bake-mesh.ts"
s = read(p)
a = s.index("  const axes = [0, 1, 2]")
b = s.index("  const sdfs =")
s = s[:a] + """  const bounds = new Float32Array([Infinity, Infinity, Infinity, -Infinity, -Infinity, -Infinity]);
  for (let i = 0; i < source.positions.length; i++) {
    const v = source.positions[i] as number;
    const k = i % 3;
    if (v < (bounds[k] as number)) bounds[k] = v;
    if (v > (bounds[k + 3] as number)) bounds[k + 3] = v;
  }
""" + s[b:]
for v in ("ts", "wasm"):
    write(v, p, s)
