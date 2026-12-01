import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { createWordCommands } from "./commands.ts";
import { digestStructure, digestTransforms, type Makers } from "./ecs-random.fixture.ts";
import { pageMemory } from "./kernels.ts";
import { TransformPlugin } from "./transform.ts";
import { createWorld, type WorldData } from "./world.ts";

// What the same changes gave when the storage was all TypeScript.
const untracked = [
  "f2f5a2f2ecf786d9",
  "49917d10eea84aec",
  "53b4da651f4a549c",
  "a80b203b75512421",
  "85f41ad626eba3c8",
  "3f7afda3da4b6dc6",
  "b68ea782fb7fd2ee",
  "4c4d5eed8f93cb15",
];
const tracked = [
  "bc5f02e17a60347a",
  "856f6d5ad187d29c",
  "190f216f7c2e9e52",
  "f2c5308e36ddaed2",
  "fe13b9dc580da991",
  "62210de36675f8f8",
  "7bc262f8bdc88a93",
  "1b3e1690f25e2c32",
];
const transforms = [
  "e753564164fd1fd6",
  "b82155d8adbbdec7",
  "64b05bcac437affd",
  "4f02139ad209d154",
  "8efad04160c13f5a",
  "ae375c069931a808",
  "6d03f2cf4c6b0fa2",
  "7e94a2854f1de5df",
  "1af849d741d91452",
  "103cf2b4316a60d5",
  "06f1d1218b6a82cd",
  "477bd6169724b212",
  "11c89e03824edf8d",
  "1f8409ad666eeab9",
  "10de1b3507e60052",
  "b7ca9ce8b75b3dbe",
  "7af43e348125044f",
  "99abf7da23e49183",
  "929de3bcfe6f4f25",
  "30e4dcb6f8f5c6a0",
  "beb4b16cf59a26cc",
  "37e5c10599a6acb5",
  "b41570cc6c462058",
  "33d231fc88a53c42",
  "621dc144125dafd2",
  "562eb0f8104148df",
  "c2f4bc83e97583ea",
  "87322e1792897b3c",
  "066e5d4b8f77316a",
  "3dd7437dd3696746",
  "977053ca26681661",
  "ae5955b60b313294",
  "8d8c6f20a7872efb",
  "fab0f5c50fbefbab",
  "0e484ffb9e1711ef",
  "10c410a24a6ca7ac",
  "6959d51d6cad44a0",
  "a74846afe829baa4",
  "59fc5336e6f9a1c0",
  "c04e386fc0ce673f",
];

const make: Makers = {
  world: (registry, chunkRows) =>
    createWorld(registry, { chunkRows, pageBytes: 4096, memory: pageMemory() }) as WorldData,
  commands: createWordCommands,
};

test.each([
  ["", false, untracked],
  ["tracked ", true, tracked],
] as const)(
  "random changes of %sComponents leave every row, tick and link as they always did",
  (_, track, expected) => {
    expect(expected.map((_, i) => digestStructure(i + 1, track, make))).toEqual(expected);
  },
);

test("random Transforms and Hierarchies give every GlobalTransform and change tick the bits they always had", async () => {
  const found: string[] = [];
  for (let seed = 1; seed <= transforms.length; seed++) {
    const app = createApp({ plugins: [TransformPlugin], executor: "single" });
    await app.start();
    found.push(digestTransforms(seed, app));
    await app.dispose();
  }
  expect(found).toEqual(transforms);
});
