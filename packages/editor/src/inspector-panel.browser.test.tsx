// The inspector laid out by Chromium: its vector rows follow its width.
import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { cleanup, render, screen } from "@solidjs/testing-library";
import { afterEach, expect, test } from "vitest";
import type { Session } from "./app-sessions.ts";
import { componentClipboard } from "./component-clipboard.ts";
import { entityTree } from "./entity-tree.ts";
import { inspector } from "./inspector.ts";
import { InspectorPanel } from "./inspector-panel.tsx";
import type { CommandUi } from "./menu.tsx";
import { undoStack } from "./undo-stack.ts";

afterEach(cleanup);

/** The inspector, `width` pixels wide, on an Entity with a Transform. */
async function inspectAt(width: number) {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { components: schemas } = await client.call("registry.schema");
  await client.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  const session = {
    client,
    schemas,
    tree: entityTree(client),
    inspect: inspector(client),
    undo: undoStack(client),
    report: (e: Error) => {
      throw e;
    },
  } as unknown as Session;
  await session.inspect.select("crate");
  render(() => (
    <div style={{ width: `${width}px` }}>
      <InspectorPanel
        session={session}
        ui={{ mac: false } as CommandUi}
        clipboard={componentClipboard(navigator.clipboard, () => {})}
      />
    </div>
  ));
  const name = screen.getByText("rotation").getBoundingClientRect();
  const fields = ["rotation[0]", "rotation[3]"].map((label) =>
    screen.getByLabelText(label).getBoundingClientRect(),
  );
  return { name, fields };
}

test("in a narrow inspector a vector's numbers go under its name, each wide enough to read", async () => {
  const { name, fields } = await inspectAt(320);
  for (const field of fields) {
    expect(field.top).toBeGreaterThanOrEqual(name.bottom);
    expect(field.width).toBeGreaterThan(56);
  }
});

test("in a wide inspector a vector's numbers sit beside its name", async () => {
  const { name, fields } = await inspectAt(480);
  for (const field of fields) {
    expect(field.left).toBeGreaterThanOrEqual(name.right);
    expect(field.top).toBeLessThan(name.bottom);
  }
});
