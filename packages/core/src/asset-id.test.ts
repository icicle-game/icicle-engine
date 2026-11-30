import { expect, test } from "vitest";
import {
  assetIdOf,
  derivedAssetId,
  isAssetId,
  newAssetId,
  withAssetId,
  withoutAssetId,
} from "./asset-id.ts";

const none = () => false;
const utf8 = (s: string) => new TextEncoder().encode(s);

test("an Asset Id has one spelling: ten of Crockford's lowercase digits, a letter first and a digit after", () => {
  for (const id of ["k7m2qx9rtv", "a000000000", "zzzzzzzzz0", "abcdefgh1j"]) {
    expect(isAssetId(id), id).toBe(true);
  }
  for (const id of [
    "K7m2qx9rtv",
    "k7m2qx9rtV",
    "k7m2qx9rt",
    "k7m2qx9rtva",
    "7km2qx9rtv",
    "kmqxrtvabc",
    "k7m2qi9rtv",
    "k7m2ql9rtv",
    "k7m2qo9rtv",
    "k7m2qu9rtv",
    "k7m2qx9rt ",
    "k7m2qx9rtv\n",
    "k7m2-x9rtv",
    "",
  ]) {
    expect(isAssetId(id), JSON.stringify(id)).toBe(false);
  }
});

test("every id generated is one", () => {
  for (let i = 0; i < 2000; i++) expect(isAssetId(newAssetId(none))).toBe(true);
});

test("a new id is drawn again while it is taken, has no digit, or starts unevenly", () => {
  const draws = [
    [255, 1, 1, 1, 1, 1, 1, 1, 1, 1],
    [0, 10, 10, 10, 10, 10, 10, 10, 10, 10],
    [0, 1, 1, 1, 1, 1, 1, 1, 1, 1],
    [1, 2, 2, 2, 2, 2, 2, 2, 2, 34],
  ];
  const random = () => Uint8Array.from(draws.shift() as number[]);
  expect(newAssetId((id) => id === "a111111111", random)).toBe("b222222222");
  expect(draws).toEqual([]);
});

test("the id a file without one gets depends on its path in any case and its contents with any line ends", () => {
  const id = derivedAssetId("Models/Crate.gltf", utf8("{\n}\n"), none);
  expect(isAssetId(id)).toBe(true);
  // Every checkout must give the file this id, so it never changes.
  expect(id).toBe("a5f7t868f2");
  expect(derivedAssetId("models/crate.gltf", utf8("{\r\n}\r\n"), none)).toBe(id);
  expect(derivedAssetId("models/crate2.gltf", utf8("{\n}\n"), none)).not.toBe(id);
  expect(derivedAssetId("models/crate.gltf", utf8("{}\n"), none)).not.toBe(id);
  const salted = derivedAssetId("models/crate.gltf", utf8("{\n}\n"), (x) => x === id);
  expect(salted).not.toBe(id);
  expect(isAssetId(salted)).toBe(true);
  // Line ends of binary data are data.
  const binary = (s: string) => derivedAssetId("a.png", utf8(`\0${s}`), none);
  expect(binary("\r\n")).not.toBe(binary("\n"));
});

test("the id line is the first but for comments and blank lines, and only a valid id is one", () => {
  expect(assetIdOf('id = "k7m2qx9rtv"\nformat = 1\n')).toBe("k7m2qx9rtv");
  expect(assetIdOf('﻿# a comment\r\n\r\n  id="k7m2qx9rtv" # mine\r\nformat = 1\r\n')).toBe(
    "k7m2qx9rtv",
  );
  expect(assetIdOf('id = "k7m2qx9rtv"')).toBe("k7m2qx9rtv");
  expect(assetIdOf('format = 1\nid = "k7m2qx9rtv"\n')).toBeUndefined();
  expect(assetIdOf('id = "hero"\n')).toBeUndefined();
  expect(assetIdOf('id = "k7m2qx9rtv" x\n')).toBeUndefined();
  expect(assetIdOf('[a]\nid = "k7m2qx9rtv"\n')).toBeUndefined();
  expect(assetIdOf('idx = "k7m2qx9rtv"\n')).toBeUndefined();
});

test("taking the id line out keeps every other line's number, and putting it back gives the text again", () => {
  const text = '# head\r\nid = "k7m2qx9rtv"\r\nformat = 1\r\n';
  expect(withoutAssetId(text)).toBe("# head\r\n\r\nformat = 1\r\n");
  const canonical = 'id = "k7m2qx9rtv"\nformat = 1\n';
  expect(withoutAssetId(canonical)).toBe("\nformat = 1\n");
  expect(withAssetId(withoutAssetId(canonical), "k7m2qx9rtv")).toBe(canonical);
  expect(withAssetId(canonical, "a111111111")).toBe('id = "a111111111"\nformat = 1\n');
  expect(withAssetId("format = 1\n", "a111111111")).toBe('id = "a111111111"\nformat = 1\n');
  expect(withAssetId("﻿format = 1\r\n", "a111111111")).toBe('﻿id = "a111111111"\r\nformat = 1\r\n');
  expect(withAssetId("", "a111111111")).toBe('id = "a111111111"\n');
  expect(withoutAssetId('id = "hero"\n')).toBe('id = "hero"\n');
});
