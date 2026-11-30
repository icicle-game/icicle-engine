import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { decodePng } from "@icicle-engine/host-node";
import { Client } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";
import { afterAll, expect, test } from "vitest";

const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
const showcase = fileURLToPath(new URL("../../../examples/showcase", import.meta.url));

const client = new Client(
  { name: "test", version: "0.0.0" },
  { versionNegotiation: { mode: { pin: "2026-07-28" } } },
);
afterAll(() => client.close());

// biome-ignore lint/suspicious/noExplicitAny: tool results are untyped JSON.
const textOf = (result: any): any =>
  JSON.parse(result.content.find((c: { type: string }) => c.type === "text").text);

test("over MCP, the showcase spawns a probe, renders it, and picks it", async () => {
  await client.connect(
    new StdioClientTransport({ command: process.execPath, args: [bin, showcase] }),
  );
  const call = async (method: string, params: object = {}) => {
    const result = await client.callTool({ name: "icicle_call", arguments: { method, params } });
    expect([method, result.isError]).toEqual([method, undefined]);
    return textOf(result);
  };
  const mesh = "icicle.mesh:assets/models/props.glb#mesh/Box";
  // Halfway along the Camera's line of sight to (0, 0.8, 0), so it covers the middle pixel.
  await call("world.spawn_entity", {
    sceneId: "probe",
    components: {
      "icicle.MeshRenderer": { mesh },
      "icicle.Transform": { translation: [0, 1.76, 3], scale: [0.5, 0.5, 0.5] },
    },
  });
  // A load takes effect in a Step, and app.step does not wait for it: step until the mesh and
  // the Materials it loads, without which it draws nothing, are there.
  const material = "icicle.material:assets/models/props.glb#material/Crate";
  const loaded = async () => {
    await call("app.step", { frames: 1 });
    const states = [mesh, material].map(async (ref) => (await call("asset.info", { ref })).state);
    return Promise.all(states);
  };
  await expect.poll(loaded, { timeout: 20_000 }).toEqual(["ready", "ready"]);
  await call("app.step", { frames: 10 });

  const shot = await client.callTool({
    name: "icicle_screenshot",
    arguments: { name: "mcp-probe" },
  });
  const file = join(showcase, ".icicle/out/mcp-probe.png");
  expect(shot.structuredContent).toMatchObject({ likelyBlank: false });
  expect(shot.content).toEqual([
    { type: "image", mimeType: "image/png", data: expect.any(String) },
    expect.objectContaining({ type: "resource_link", uri: pathToFileURL(file).href }),
    { type: "text", text: expect.any(String) },
  ]);
  // The image is the preview, scaled down; the linked file is the full frame.
  const [image] = shot.content as { data: string }[];
  const preview = decodePng(Buffer.from(image?.data ?? "", "base64"));
  expect([preview.width, preview.height]).toEqual([256, 144]);
  const { width, height } = decodePng(await readFile(file));
  expect([width, height]).toEqual([320, 180]);
  expect(await call("render.pick", { x: 160, y: 90 })).toMatchObject({ sceneId: "probe" });
}, 60_000);
