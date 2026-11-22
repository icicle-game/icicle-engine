/** A Component Schema field type: its WGSL storage layout and the JS value it holds. */
export interface Field<V> {
  readonly align: number;
  readonly size: number;
  /** Type-only: the JS value of this field. */
  readonly value?: V;
}

export type Fields = Readonly<Record<string, Field<unknown>>>;

/** Byte layout of one column element, following WGSL host-shareable struct rules. */
export interface Layout {
  readonly size: number;
  readonly align: number;
  readonly offsets: Readonly<Record<string, number>>;
}

export interface Component<F extends Fields = Fields> {
  readonly id: string;
  readonly version: number;
  readonly fields: F;
  readonly layout: Layout;
}

/** A fixed-length array type; plain `T[]` when the length is not a literal. */
export type Tuple<T, N extends number, R extends T[] = []> = number extends N
  ? T[]
  : R["length"] extends N
    ? R
    : Tuple<T, N, [...R, T]>;

/** The JS value of a Component: one property per field. */
export type ComponentValue<C extends Component> = {
  -readonly [K in keyof C["fields"]]: C["fields"][K] extends Field<infer V> ? V : never;
};

const roundUp =(align: number, n: number): number => Math.ceil(n / align) * align;

const scalar: Field<number> = { align: 4, size: 4 };
const vec = <V>(n: number): Field<V> => ({ align: n === 2 ? 8 : 16, size: n * 4 });
// Each column is a vecR, so its stride is the vecR alignment.
const mat = <V>(c: number, r: number): Field<V> => {
  const column = vec(r);
  return { align: column.align, size: c * roundUp(column.align, column.size) };
};

/** An index plus a generation packed in one safe integer. */
export type Entity = number;

export const f32: Field<number> = scalar;
export const i32: Field<number> = scalar;
export const u32: Field<number> = scalar;
export const vec2f: Field<Tuple<number, 2>> = vec(2);
export const vec3f: Field<Tuple<number, 3>> = vec(3);
export const vec4f: Field<Tuple<number, 4>> = vec(4);
export const vec2i: Field<Tuple<number, 2>> = vec(2);
export const vec3i: Field<Tuple<number, 3>> = vec(3);
export const vec4i: Field<Tuple<number, 4>> = vec(4);
export const vec2u: Field<Tuple<number, 2>> = vec(2);
export const vec3u: Field<Tuple<number, 3>> = vec(3);
export const vec4u: Field<Tuple<number, 4>> = vec(4);
export const mat2x2f: Field<Tuple<number, 4>> = mat(2, 2);
export const mat2x3f: Field<Tuple<number, 6>> = mat(2, 3);
export const mat2x4f: Field<Tuple<number, 8>> = mat(2, 4);
export const mat3x2f: Field<Tuple<number, 6>> = mat(3, 2);
export const mat3x3f: Field<Tuple<number, 9>> = mat(3, 3);
export const mat3x4f: Field<Tuple<number, 12>> = mat(3, 4);
export const mat4x2f: Field<Tuple<number, 8>> = mat(4, 2);
export const mat4x3f: Field<Tuple<number, 12>> = mat(4, 3);
export const mat4x4f: Field<Tuple<number, 16>> = mat(4, 4);
/** Stored as two u32, laid out like a `vec2<u32>`. */
export const entity: Field<Entity> = vec(2);

/** A fixed-length array; each element is padded to its alignment. */
export function array<V, const N extends number>(of: Field<V>, length: N): Field<Tuple<V, N>> {
  return { align: of.align, size: length * roundUp(of.align, of.size) };
}

/** One of the given names, stored as its u32 index. */
export function enumOf<const N extends string>(...names: N[]): Field<N> {
  return { align: 4, size: 4 };
}

function layoutOf(fields: Fields): Layout {
  const offsets: Record<string, number> = {};
  let align = 4;
  let end = 0;
  for (const [name, field] of Object.entries(fields)) {
    offsets[name] = roundUp(field.align, end);
    end = offsets[name] + field.size;
    align = Math.max(align, field.align);
  }
  return { size: roundUp(align, end), align, offsets };
}

export function component<const F extends Fields>(
  id: string,
  version: number,
  fields: F,
): Component<F> {
  return { id, version, fields, layout: layoutOf(fields) };
}
