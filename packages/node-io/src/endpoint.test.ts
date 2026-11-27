import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { endpointFile, IcicleError } from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";
import { createEndpointFile, endpointUrl } from "./index.ts";

async function tempDir() {
  const dir = await mkdtemp(join(tmpdir(), "icicle-node-io-endpoint-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

test("createEndpointFile writes serialized atomic updates and removes its own file on close", async () => {
  const root = await tempDir();
  const handle = createEndpointFile(root);
  const url = "http://127.0.0.1:4100/__icicle/rpc";

  const first = handle.write(url, ["edit"]);
  const second = handle.write(url, ["edit", "play"]);
  await Promise.all([first, second]);

  const raw = await readFile(join(root, endpointFile), "utf8");
  expect(JSON.parse(raw)).toEqual({
    format: "icicle.endpoint@1",
    url,
    apps: ["edit", "play"],
  });

  await handle.close();
  await expect(readFile(join(root, endpointFile), "utf8")).rejects.toMatchObject({
    code: "ENOENT",
  });
});

test("close leaves the Endpoint File when another server has written a different url", async () => {
  const root = await tempDir();
  const first = createEndpointFile(root);
  const second = createEndpointFile(root);

  await first.write("http://127.0.0.1:4101/__icicle/rpc", ["main"]);
  await second.write("http://127.0.0.1:4102/__icicle/rpc", ["main"]);
  await first.close();

  const kept = JSON.parse(await readFile(join(root, endpointFile), "utf8"));
  expect(kept.url).toBe("http://127.0.0.1:4102/__icicle/rpc");
  await second.close();
});

test("close completes without throwing when the Endpoint File is missing, corrupt JSON, or null", async () => {
  const root = await tempDir();
  const file = join(root, endpointFile);

  const unused = createEndpointFile(root);
  await expect(unused.close()).resolves.toBeUndefined();

  for (const contents of ["{not-valid-json", "", "null", "42"]) {
    const handle = createEndpointFile(root);
    await handle.write("http://127.0.0.1:4103/__icicle/rpc", ["main"]);
    await writeFile(file, contents, "utf8");
    await expect(handle.close(), JSON.stringify(contents)).resolves.toBeUndefined();
    expect(await readFile(file, "utf8")).toBe(contents);
  }

  const missing = createEndpointFile(root);
  await missing.write("http://127.0.0.1:4104/__icicle/rpc", ["main"]);
  await rm(file);
  await expect(missing.close()).resolves.toBeUndefined();
});

test("write after close does not recreate the Endpoint File", async () => {
  const root = await tempDir();
  const handle = createEndpointFile(root);
  await handle.write("http://127.0.0.1:4105/__icicle/rpc", ["main"]);
  await handle.close();
  await handle.write("http://127.0.0.1:4105/__icicle/rpc", ["main"]);
  await expect(readFile(join(root, endpointFile), "utf8")).rejects.toMatchObject({
    code: "ENOENT",
  });
});

test("onError captures write failures without rejecting", async () => {
  const root = await tempDir();
  // Put a directory where the Endpoint File goes so rename fails with EISDIR.
  await mkdir(join(root, endpointFile), { recursive: true });
  const errors: Error[] = [];
  const handle = createEndpointFile(root, { onError: (e) => errors.push(e) });
  await handle.write("http://127.0.0.1:4106/__icicle/rpc", ["main"]);
  expect(errors).toHaveLength(1);
  await handle.close();
});

test("endpointUrl resolves auto and auto/<appId> from the Endpoint File and passes explicit urls through", async () => {
  const root = await tempDir();
  expect(await endpointUrl("http://127.0.0.1:15710/__icicle/rpc", root)).toBe(
    "http://127.0.0.1:15710/__icicle/rpc",
  );
  await expect(endpointUrl("auto", root)).rejects.toBeInstanceOf(IcicleError);
  await expect(endpointUrl("auto", root)).rejects.toMatchObject({ kind: "icicle.disconnected" });

  const handle = createEndpointFile(root);
  await handle.write("http://127.0.0.1:4107/__icicle/rpc", ["edit"]);
  expect(await endpointUrl("auto", root)).toBe("http://127.0.0.1:4107/__icicle/rpc");
  expect(await endpointUrl("auto/edit", root)).toBe("http://127.0.0.1:4107/__icicle/rpc/edit");
  await handle.close();
});

test("endpointUrl rejects with icicle.disconnected when the Endpoint File has corrupt JSON or no valid url", async () => {
  const root = await tempDir();
  const file = join(root, endpointFile);
  await mkdir(join(root, ".icicle"), { recursive: true });

  for (const contents of ["{not-valid-json", "", "null", "{}", '{"url":123}', '{"url":""}']) {
    await writeFile(file, contents, "utf8");
    await expect(endpointUrl("auto", root), JSON.stringify(contents)).rejects.toBeInstanceOf(
      IcicleError,
    );
    await expect(endpointUrl("auto", root), JSON.stringify(contents)).rejects.toMatchObject({
      kind: "icicle.disconnected",
    });
  }
});
