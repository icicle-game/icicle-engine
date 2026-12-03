import { describe, expect, test } from "vitest";
import { createApp } from "./app.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { createMemoryStorage, createSaveStore, StoragePlugin, StorageResource } from "./storage.ts";

describe("HostStorage & SaveStore", () => {
  test("saves, loads, lists, removes, and migrates versioned save slots", async () => {
    const storage = createMemoryStorage();
    let tick = 1000;
    const v1 = createSaveStore<{ hp: number }>(storage, {
      namespace: "rpg",
      version: 1,
      now: () => tick,
    });
    await v1.save("slot1", { hp: 80 });
    tick = 2000;
    await v1.save("slot2", { hp: 100 });
    expect(await v1.listSlots()).toEqual(["slot1", "slot2"]);

    // Upgrade to schema v2 with migration
    const v2 = createSaveStore<{ hp: number; mp: number }>(storage, {
      namespace: "rpg",
      version: 2,
      migrate: (_from, raw) => ({ hp: (raw as { hp: number }).hp, mp: 50 }),
    });
    const loaded = await v2.load("slot1");
    expect(loaded).toEqual({ version: 2, savedAt: 1000, data: { hp: 80, mp: 50 } });

    await v2.remove("slot1");
    expect(await v2.load("slot1")).toBeUndefined();
    expect(await v2.listSlots()).toEqual(["slot2"]);
  });

  test("StoragePlugin exposes storage.* Inspection Methods", async () => {
    const app = createApp({ plugins: [InspectionPlugin, StoragePlugin] });
    await app.start();
    expect(app.world.resource(StorageResource)?.backend).toBe("memory");

    const client = createInspectionClient(serveInspection(app));
    await client.call("storage.set", { key: "cfg:volume", value: "0.75" });
    expect(await client.call("storage.get", { key: "cfg:volume" })).toEqual({
      key: "cfg:volume",
      value: "0.75",
    });
    expect(await client.call("storage.list", { prefix: "cfg:" })).toEqual({
      backend: "memory",
      keys: ["cfg:volume"],
    });
    await client.call("storage.remove", { key: "cfg:volume" });
    expect(await client.call("storage.get", { key: "cfg:volume" })).toEqual({ key: "cfg:volume" });

    await app.dispose();
  });
});
