import { existsSync, readdirSync, readFileSync } from "node:fs";
import { basename, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test } from "vitest";

// The only internal runtime edges a package may have. A new package needs a row here first.
const allowedEdges: Record<string, readonly string[]> = {
  types: [],
  core: ["types"],
  audio: ["core"],
  gpu: ["types"],
  render: ["core", "gpu", "text"],
  ui: ["core", "gpu", "render", "text"],
  editor: ["core", "ui"],
  text: ["core"],
  physics: ["core"],
  "physics-jolt": ["core", "physics"],
  importers: ["core", "render"],
  "host-browser": ["core"],
  "host-node": ["core", "node-io", "webgpu-node"],
  "webgpu-node": [],
  "host-desktop": ["core", "host-node", "text"],
  "node-io": ["core"],
  cli: ["core", "editor", "host-browser", "host-desktop", "host-node", "node-io", "ui", "vite"],
  mcp: ["core", "host-node"],
  vite: ["core", "node-io"],
};
const examplesMayNotUseAtRuntime = [
  "host-node",
  "host-desktop",
  "node-io",
  "cli",
  "mcp",
  "webgpu-node",
];
const scope = "@icicle-engine/";
const root = fileURLToPath(new URL("..", import.meta.url));

interface Workspace {
  kind: "packages" | "examples";
  dir: string;
  name: string;
  runtime: string[];
  dev: string[];
  references: string[];
}

const readJson = (path: string): Record<string, unknown> =>
  JSON.parse(readFileSync(path, "utf8")) as Record<string, unknown>;

const depNames = (field: unknown): string[] => Object.keys((field ?? {}) as object);

const internal = (names: string[]): string[] =>
  names.filter((n) => n.startsWith(scope)).map((n) => n.slice(scope.length));

function readWorkspaces(kind: Workspace["kind"]): Workspace[] {
  return readdirSync(resolve(root, kind)).map((dir) => {
    const base = resolve(root, kind, dir);
    const pkg = readJson(resolve(base, "package.json"));
    const workspaceTsconfig = resolve(base, "tsconfig.workspace.json");
    const tsconfig = readJson(
      existsSync(workspaceTsconfig) ? workspaceTsconfig : resolve(base, "tsconfig.json"),
    );
    const references = ((tsconfig.references ?? []) as { path: string }[]).map((r) =>
      basename(resolve(base, r.path)),
    );
    return {
      kind,
      dir,
      name: String(pkg.name),
      runtime: [...depNames(pkg.dependencies), ...depNames(pkg.peerDependencies)],
      dev: depNames(pkg.devDependencies),
      references,
    };
  });
}

const packages = readWorkspaces("packages");
const examples = readWorkspaces("examples");

test("each package is named after its directory and has a row in the allowed-edge table", () => {
  const problems = packages.flatMap((p) => [
    ...(p.name === scope + p.dir ? [] : [`packages/${p.dir} must be named ${scope}${p.dir}`]),
    ...(p.dir in allowedEdges ? [] : [`${p.dir} has no row in the allowed-edge table`]),
  ]);
  expect(problems).toEqual([]);
});

test("packages depend only on the internal packages their row allows", () => {
  const problems = packages.flatMap((p) =>
    internal([...p.runtime, ...p.dev])
      .filter((dep) => !allowedEdges[p.dir]?.includes(dep))
      .map((dep) => `${p.dir} → ${dep} is not allowed`),
  );
  expect(problems).toEqual([]);
});

test("examples never depend on host-node or cli at runtime", () => {
  const problems = examples.flatMap((e) =>
    internal(e.runtime)
      .filter((dep) => examplesMayNotUseAtRuntime.includes(dep))
      .map((dep) => `examples/${e.dir} → ${dep} is not allowed at runtime`),
  );
  expect(problems).toEqual([]);
});

test("tsconfig references match internal dependencies", () => {
  const problems = [...packages, ...examples].flatMap((w) => {
    const deps = internal([...w.runtime, ...w.dev]);
    return [
      ...deps
        .filter((d) => !w.references.includes(d))
        .map(
          (d) => `${w.kind}/${w.dir} depends on ${d} but its tsconfig.json does not reference it`,
        ),
      ...w.references
        .filter((r) => !deps.includes(r))
        .map(
          (r) => `${w.kind}/${w.dir} references ${r} in tsconfig.json but does not depend on it`,
        ),
    ];
  });
  expect(problems).toEqual([]);
});

test("types has no runtime dependencies", () => {
  const types = packages.find((p) => p.dir === "types");
  expect(types?.runtime).toEqual([]);
});

test("core's only third-party runtime dependency is its TOML parser", () => {
  const core = packages.find((p) => p.dir === "core");
  expect(core?.runtime.filter((d) => !d.startsWith(scope))).toEqual(["smol-toml"]);
});

test("node-io has no third-party runtime dependencies", () => {
  const nodeIo = packages.find((p) => p.dir === "node-io");
  expect(nodeIo?.runtime.filter((d) => !d.startsWith(scope))).toEqual([]);
});

test("webgpu-node has no runtime dependencies", () => {
  const webgpuNode = packages.find((p) => p.dir === "webgpu-node");
  expect(webgpuNode?.runtime).toEqual([]);
});

test("no workspace package depends on legacy Electron, SolidJS, DOM docking, or npm webgpu libraries", () => {
  const retired = new Set([
    "solid-js",
    "@solidjs/web",
    "@solidjs/testing-library",
    "@solidjs/vite-plugin",
    "electron",
    "dockview-core",
    "webgpu",
  ]);
  const rootPkg = readJson(resolve(root, "package.json"));
  const rootDeps = [
    ...Object.keys((rootPkg.dependencies as Record<string, string> | undefined) ?? {}),
    ...Object.keys((rootPkg.devDependencies as Record<string, string> | undefined) ?? {}),
  ];
  const problems = [
    ...rootDeps
      .filter((dep) => retired.has(dep))
      .map((dep) => `root depends on retired package ${dep}`),
    ...[...packages, ...examples].flatMap((w) =>
      [...w.runtime, ...w.dev]
        .filter((dep) => retired.has(dep))
        .map((dep) => `${w.kind}/${w.dir} depends on retired package ${dep}`),
    ),
  ];
  expect(problems).toEqual([]);
});

test("the Editor lives only in packages/editor: packages/ui has no Editor module or Editor widget set and never imports it", () => {
  const uiSrc = resolve(root, "packages/ui/src");
  const files = readdirSync(uiSrc, { recursive: true, encoding: "utf8" });
  const problems = [
    ...files
      .filter((f) => /(^|\/)(editor-|dock\.|pie-session\.|widgets\.)/.test(f))
      .map((f) => `packages/ui/src/${f} is an Editor module; the Editor lives in packages/editor`),
    ...files
      .filter((f) => f.endsWith(".ts"))
      .filter((f) => readFileSync(resolve(uiSrc, f), "utf8").includes(`${scope}editor`))
      .map((f) => `packages/ui/src/${f} imports ${scope}editor`),
  ];
  expect(problems).toEqual([]);
});

test("@icicle-engine/ui exports no Editor", async () => {
  const exported = Object.keys(await import("@icicle-engine/ui"));
  expect(exported.filter((name) => /editor|dock|gizmo|pie/i.test(name))).toEqual([]);
});
