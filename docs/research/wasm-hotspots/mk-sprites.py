# TS fix of sprite extract: words from columns to the record, no cursor, no record object.
p = "render/src/extract/sprites.ts"
s = read(p)
s = s.replace("""  sort(): void {
    if (this.sorted.update())""", """  writeRow(e: Entity, sc: Column, sb: number, gc: Column, gb: number, hi: number, lo: number): void {
    let slot = this.#slots.get(e);
    if (slot === undefined) {
      this.allocate(e);
      slot = this.#slots.get(e) as number;
    }
    const at = slot * recordWords;
    const { u32: out, f32: outF } = this.#words;
    const { u32, f32 } = sc;
    const a = sc.at as Record<string, number>;
    let changed = 0;
    const put = (to: number, bits: number) => {
      changed |= (out[at + to] as number) ^ bits;
      out[at + to] = bits;
    };
    const gu = gc.u32;
    for (let i = 0; i < 12; i++) put(oTransform + i, gu[gb + i] as number);
    for (let i = 0; i < 4; i++) put(oColor + i, (u32[sb + (a.color as number) + i] as number) ^ 0x3f800000);
    for (let i = 0; i < 4; i++) put(oRect + i, (u32[sb + (a.rect as number) + i] as number) ^ (i > 1 ? 0x3f800000 : 0));
    for (let i = 0; i < 2; i++) put(oAnchor + i, (u32[sb + (a.anchor as number) + i] as number) ^ 0x3f000000);
    let w = f32[sb + (a.size as number)] as number;
    let h = f32[sb + (a.size as number) + 1] as number;
    const texture = u32[sb + (a.texture as number)] as number;
    const image = u32[sb + (a.source as number)] as number;
    if (w === 0 && h === 0) {
      const size = this.textureSize(texture);
      w = size[0] * (outF[at + oRect + 2] as number);
      h = size[1] * (outF[at + oRect + 3] as number);
    }
    pair[0] = w;
    pair[1] = h;
    put(oSize, pairU[0] as number);
    put(oSize + 1, pairU[1] as number);
    put(oTexture, image ? this.imageHandle(u32[sb + (a.image as number)] as number) : this.textureHandle(texture));
    const material = this.materialSlot(u32[sb + (a.material as number)] as number);
    put(oMaterial, material);
    put(oFlags, u32[sb + (a.flags as number)] as number);
    if (changed !== 0) this.#dirty.add(slot);
    this.sorted.set(slot, { hi, lo } as SortKey, this.drawBucket(material));
  }

  sort(): void {
    if (this.sorted.update())""")
s = s.replace("const recordWords = recordBytes / 4;", """const recordWords = recordBytes / 4;
const wordAt = (n: string) => (offsets[n] as number) / 4;
const [oTransform, oColor, oRect, oAnchor, oSize, oTexture, oMaterial, oFlags] = ["transform", "color", "rect", "anchor", "size", "texture", "material", "flags"].map(wordAt) as [number, number, number, number, number, number, number, number];
const pair = new Float32Array(2);
const pairU = new Uint32Array(pair.buffer);
type Column = any;""")
a = s.index("    sprites.forEach((sprite, global, key, inherited, e) => {")
b = s.index("    p.sort();\n  },")
s = s[:a] + """    sprites.forEachChunk((chunk, from, to) => {
      const sc = chunk.column(Sprite) as Column;
      const gc = chunk.column(GlobalTransform) as Column;
      const kc = chunk.column(SortKey) as Column;
      const vc = chunk.column(InheritedVisibility) as Column;
      for (let row = from; row < to; row++) {
        const e = chunk.entities[row] as Entity;
        const state = InheritedVisibility.fields.state.read(vc, row * vc.stride + (vc.at.state as number));
        if (!(state === "visible" && (!hidden || hidden.entities.has(e) === hidden.only))) {
          p.free(e);
          continue;
        }
        p.writeRow(e, sc, row * sc.stride, gc, row * gc.stride, kc.u32[row * kc.stride + kc.at.hi], kc.u32[row * kc.stride + kc.at.lo]);
      }
    });
""" + s[b:]
write("ts", p, s)
