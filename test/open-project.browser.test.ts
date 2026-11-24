import type { IcicleError } from "@icicle-engine/core/protocol-client";
import { openProject } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";

test("opening a directory without a Project Manifest fails with icicle.invalid_input and points at icicle migrate", async () => {
  const error = await openProject({ root: "/test/no-such-project/" }).catch((e: IcicleError) => e);
  expect(error).toMatchObject({
    kind: "icicle.invalid_input",
    hint: expect.stringContaining("icicle migrate"),
  });
});
