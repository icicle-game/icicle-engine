import { expect, expectTypeOf, test } from "vitest";
import type { Nullable, Optional } from "./index.ts";
import * as typesModule from "./index.ts";

test("Optional<T> is equivalent to T | undefined", () => {
  expectTypeOf<Optional<number>>().toEqualTypeOf<number | undefined>();
  expectTypeOf<Optional<string>>().toEqualTypeOf<string | undefined>();
  expectTypeOf<Optional<null>>().toEqualTypeOf<null | undefined>();
  expectTypeOf<Optional<undefined>>().toEqualTypeOf<undefined>();
  expectTypeOf<Optional<never>>().toEqualTypeOf<undefined>();
  expectTypeOf<Optional<unknown>>().toEqualTypeOf<unknown>();
});

test("Nullable<T> is equivalent to T | null", () => {
  expectTypeOf<Nullable<number>>().toEqualTypeOf<number | null>();
  expectTypeOf<Nullable<string>>().toEqualTypeOf<string | null>();
  expectTypeOf<Nullable<undefined>>().toEqualTypeOf<undefined | null>();
  expectTypeOf<Nullable<null>>().toEqualTypeOf<null>();
  expectTypeOf<Nullable<never>>().toEqualTypeOf<null>();
  expectTypeOf<Nullable<unknown>>().toEqualTypeOf<unknown>();
});

test("exports no runtime values", () => {
  expect(Object.keys(typesModule)).toEqual([]);
});
