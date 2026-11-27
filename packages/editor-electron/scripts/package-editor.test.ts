import { readFileSync } from "node:fs";
import { NtExecutable, NtExecutableResource, Resource } from "resedit";
import { expect, test } from "vitest";
import {
  buildHostProblems,
  bundledPackages,
  nativeProblems,
  stampExe,
  windowsFileVersion,
  zipProblems,
} from "./package-editor.ts";

/** The first bytes of a 64-bit little-endian ELF file for `machine` (0x3e: x86-64, 0xb7: arm64). */
function elf(machine: number): Uint8Array {
  const header = new Uint8Array(64);
  header.set([0x7f, 0x45, 0x4c, 0x46, 2, 1, 1]);
  new DataView(header.buffer).setUint16(18, machine, true);
  return header;
}

/** The first bytes of a PE file for `machine` (0x8664: x86-64) with a PE32+ (or PE32) header. */
function pe(machine: number, magic = 0x20b): Uint8Array {
  const header = new Uint8Array(512);
  const view = new DataView(header.buffer);
  header.set([0x4d, 0x5a]);
  view.setUint32(0x3c, 0x80, true);
  header.set([0x50, 0x45, 0, 0], 0x80);
  view.setUint16(0x84, machine, true);
  view.setUint16(0x98, magic, true);
  return header;
}

const linuxBindings = [
  "node_modules/@rolldown/binding-linux-x64-gnu/rolldown-binding.linux-x64-gnu.node",
  "node_modules/lightningcss-linux-x64-gnu/lightningcss.linux-x64-gnu.node",
  "node_modules/@solidjs/compiler-linux-x64-gnu/compiler.linux-x64-gnu.node",
];

test("Linux x86-64 bindings for rolldown, lightningcss and the Solid compiler pass", () => {
  const files = linuxBindings.map((path) => ({ path, header: elf(0x3e) }));
  expect(nativeProblems(files, "linux")).toEqual([]);
});

test("a native module built for another machine or format is named", () => {
  const files = [
    ...linuxBindings.map((path) => ({ path, header: elf(0x3e) })),
    { path: "node_modules/a/arm.node", header: elf(0xb7) },
    { path: "node_modules/b/win.node", header: pe(0x8664) },
    { path: "node_modules/c/short.node", header: new Uint8Array(3) },
  ];
  expect(nativeProblems(files, "linux")).toEqual([
    "node_modules/a/arm.node is not a Linux x86-64 module",
    "node_modules/b/win.node is not a Linux x86-64 module",
    "node_modules/c/short.node is not a Linux x86-64 module",
  ]);
});

test("Windows modules must be PE32+ x86-64", () => {
  const files = [
    { path: "node_modules/@rolldown/binding-win32-x64-msvc/rolldown-binding.win32-x64-msvc.node" },
    { path: "node_modules/lightningcss-win32-x64-msvc/lightningcss.win32-x64-msvc.node" },
    { path: "node_modules/@solidjs/compiler-win32-x64-msvc/compiler.win32-x64-msvc.node" },
  ].map(({ path }) => ({ path, header: pe(0x8664) }));
  expect(nativeProblems(files, "win32")).toEqual([]);
  const wrong = [
    { path: "node_modules/a/pe32.node", header: pe(0x8664, 0x10b) },
    { path: "node_modules/a/arm64.node", header: pe(0xaa64) },
    { path: "node_modules/a/elf.node", header: elf(0x3e) },
  ];
  expect(nativeProblems([...files, ...wrong], "win32")).toEqual([
    "node_modules/a/pe32.node is not a Windows x86-64 module",
    "node_modules/a/arm64.node is not a Windows x86-64 module",
    "node_modules/a/elf.node is not a Windows x86-64 module",
  ]);
});

test("a missing binding Vite needs is named", () => {
  const files = [{ path: linuxBindings[1] as string, header: elf(0x3e) }];
  expect(nativeProblems(files, "linux")).toEqual([
    "no rolldown binding for Linux x86-64",
    "no Solid compiler binding for Linux x86-64",
  ]);
});

test("the artifact bundles every engine package but the Node-only ones", () => {
  const manifests = {
    core: { name: "@icicle-engine/core", dependencies: { "smol-toml": "1" } },
    cli: {
      name: "@icicle-engine/cli",
      dependencies: { "@icicle-engine/host-node": "workspace:^" },
    },
    "host-node": { name: "@icicle-engine/host-node" },
    mcp: { name: "@icicle-engine/mcp" },
    editor: {
      name: "@icicle-engine/editor",
      dependencies: { "@icicle-engine/core": "workspace:^" },
    },
    types: { name: "@icicle-engine/types" },
  };
  expect(bundledPackages(manifests)).toEqual(["core", "editor", "types"]);
});

test("a bundled package that depends on a Node-only one fails the build", () => {
  const manifests = {
    core: { name: "@icicle-engine/core" },
    "host-node": { name: "@icicle-engine/host-node" },
    render: {
      name: "@icicle-engine/render",
      peerDependencies: { "@icicle-engine/host-node": "^" },
    },
  };
  expect(() => bundledPackages(manifests)).toThrow(
    "render depends on @icicle-engine/host-node, which the Editor does not ship",
  );
});

const linuxHost = { platform: "linux", arch: "x64", staticLibc: true } as const;

test("a build machine with every tool has no problems", () => {
  expect(buildHostProblems({ ...linuxHost, onPath: () => true })).toEqual([]);
});

test("every missing build tool is listed, not only the first", () => {
  const host = { ...linuxHost, staticLibc: false, onPath: (tool: string) => tool === "git" };
  expect(buildHostProblems(host)).toEqual([
    "pnpm is not on PATH",
    "cc is not on PATH",
    "unzip is not on PATH",
    "tar is not on PATH",
    "xz is not on PATH",
    "zip is not on PATH",
    "cc has no static glibc (libc6-dev)",
  ]);
});

test("the build machine must be Linux x86-64", () => {
  const onPath = () => true;
  expect(buildHostProblems({ ...linuxHost, arch: "arm64", onPath })).toEqual([
    "the build machine is linux-arm64, not Linux x86-64",
  ]);
  expect(buildHostProblems({ ...linuxHost, platform: "win32", onPath })).toEqual([
    "the build machine is win32-x64, not Linux x86-64",
  ]);
});

test("the Windows file version is the version's first three numbers and a zero", () => {
  expect(windowsFileVersion("0.5.0")).toBe("0.5.0.0");
  expect(windowsFileVersion("1.12.3-14-gabc1234")).toBe("1.12.3.0");
  expect(windowsFileVersion("2.0.0-rc.1")).toBe("2.0.0.0");
});

test("a version Windows cannot hold becomes 0.0.0.0", () => {
  expect(windowsFileVersion("abc1234")).toBe("0.0.0.0");
  expect(windowsFileVersion("1.2")).toBe("0.0.0.0");
  expect(windowsFileVersion("70000.0.0")).toBe("0.0.0.0");
});

/** A PE32+ exe whose version information names Electron, as Electron's own does. */
function electronLike(): ArrayBuffer {
  const exe = NtExecutable.createEmpty(false, false);
  const resources = NtExecutableResource.from(exe);
  const strings = {
    CompanyName: "GitHub, Inc.",
    FileDescription: "Electron",
    OriginalFilename: "electron.exe",
    SquirrelAwareVersion: "1",
  };
  Resource.VersionInfo.create({
    lang: 1033,
    fixedInfo: {},
    strings: [{ lang: 1033, codepage: 1200, values: strings }],
  }).outputToResourceEntries(resources.entries);
  resources.outputResource(exe);
  return exe.generate();
}

test("the stamped exe names the Editor, its version and its icon, and not Electron", () => {
  const icon = readFileSync(new URL("../assets/icon.ico", import.meta.url));
  const exe = NtExecutable.from(stampExe(electronLike(), "0.5.0-3-gabc1234", icon));
  const entries = NtExecutableResource.from(exe).entries;
  const [info] = Resource.VersionInfo.fromEntries(entries);
  expect(info?.getAllLanguagesForStringValues()).toEqual([{ lang: 1033, codepage: 1200 }]);
  expect(info?.getStringValues({ lang: 1033, codepage: 1200 })).toEqual({
    ProductName: "icicle editor",
    FileDescription: "icicle editor",
    InternalName: "icicle-editor",
    OriginalFilename: "icicle-editor.exe",
    FileVersion: "0.5.0.0",
    ProductVersion: "0.5.0-3-gabc1234",
  });
  expect(info?.fixedInfo).toMatchObject({
    fileVersionMS: 5,
    fileVersionLS: 0,
    productVersionMS: 5,
    productVersionLS: 0,
  });
  const groups = Resource.IconGroupEntry.fromEntries(entries);
  expect(groups.map((g) => g.icons.map((i) => i.width || 256))).toEqual([[16, 32, 48, 256]]);
});

test("a stamped Electron exe keeps one icon group: the Editor's replaces Electron's", () => {
  const icon = readFileSync(new URL("../assets/icon.ico", import.meta.url));
  const blank = new Uint8Array(NtExecutable.createEmpty(false, false).generate());
  const twice = stampExe(stampExe(blank, "1.0.0", icon), "1.0.1", icon);
  const entries = NtExecutableResource.from(NtExecutable.from(twice)).entries;
  expect(Resource.IconGroupEntry.fromEntries(entries)).toHaveLength(1);
  expect(Resource.VersionInfo.fromEntries(entries)).toHaveLength(1);
});

const app = "icicle-editor-0.5.0-win-x64/resources/app";
const main = "packages/editor-electron/src/electron-main.ts";

test("a zip with one top directory whose app's main is in it has no problems", () => {
  const entries = ["icicle-editor-0.5.0-win-x64/", `${app}/package.json`, `${app}/${main}`];
  expect(zipProblems(entries, "icicle-editor-0.5.0-win-x64", { main })).toEqual([]);
});

test("entries outside the top directory and a main the zip lacks are named", () => {
  const entries = ["icicle-editor-0.5.0-win-x64/", "stray.txt", "other/a", `${app}/package.json`];
  expect(zipProblems(entries, "icicle-editor-0.5.0-win-x64", { main })).toEqual([
    "stray.txt is outside icicle-editor-0.5.0-win-x64/",
    "other/a is outside icicle-editor-0.5.0-win-x64/",
    `resources/app/package.json names main ${main}, which the zip lacks`,
  ]);
  expect(zipProblems([], "icicle-editor-0.5.0-win-x64", {})).toEqual([
    "resources/app/package.json names no main",
  ]);
});
