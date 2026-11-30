import {
  createHostInputQueue,
  type HostInputEvent,
  InputModifier,
  type Optional,
} from "@icicle-engine/core";
import {
  builtinTheme,
  type LaidOutUiNode,
  oklch,
  resolveDesignTokens,
  type ThemeDefinition,
  type UiNode,
  UiSurface,
  UiTree,
} from "@icicle-engine/ui";
import { describe, expect, test } from "vitest";
import type { ShownAsset } from "../assets/catalogue.ts";
import { kindLook } from "../assets/looks.ts";
import type { BuildContext } from "../build-context.ts";
import { formatters } from "../i18n/format.ts";
import { catalog } from "../i18n/locale.ts";
import { type AssetFieldSpec, createFields, type FieldEdit, type Fields, MIXED } from "./fields.ts";

const t = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});
const ctx: BuildContext = {
  t,
  msg: catalog("en-US"),
  fmt: formatters("en-US"),
  locale: "en-US",
  commandTooltip: (id) => ({ title: id }),
};

/** Fields in a 320 px wide Panel, driven by Host events through its Surface. */
function setup(build: (fields: Fields) => UiNode, width = 320) {
  /** The names of the fields whose unreadable text was dropped. */
  const reverted: string[] = [];
  const fields = createFields({
    rebuild: () => tree.invalidate(),
    surface: () => surface,
    reverted: (name) => reverted.push(name),
  });
  const tree: UiTree = new UiTree(() => build(fields), width, 300);
  const surface: UiSurface = new UiSurface(tree);
  const host = createHostInputQueue();
  const frame = () => {
    tree.layout();
    surface.update(host);
    tree.layout();
  };
  frame();
  const send = (...events: Partial<HostInputEvent>[]) => {
    for (const e of events) {
      surface.dispatch({ window: "main", ...e } as HostInputEvent, host);
      frame();
    }
  };
  const all = () => tree.paintList;
  const find = (role: string, name?: string): LaidOutUiNode => {
    const found = all().find(
      (e) => e.node.role === role && (name === undefined || e.node.name === name),
    );
    if (!found) throw new Error(`No ${role} ${name ?? ""}`);
    return found;
  };
  const texts = () =>
    all().flatMap((e) => (typeof e.node.text?.content === "string" ? [e.node.text.content] : []));
  const pointer = (phase: "down" | "move" | "up", x: number, y: number, modifiers = 0) => ({
    kind: "pointer" as const,
    phase,
    pointerId: 1,
    x,
    y,
    button: phase === "move" ? -1 : 0,
    buttons: phase === "up" ? 0 : 1,
    modifiers,
  });
  const center = (e: LaidOutUiNode) => [e.x + e.width / 2, e.y + e.height / 2] as const;
  const click = (e: LaidOutUiNode) => {
    const [x, y] = center(e);
    send(pointer("down", x, y), pointer("up", x, y));
  };
  const key = (k: string, modifiers = 0) =>
    send({
      kind: "key",
      phase: "down",
      key: k,
      code: k.length === 1 ? `Key${k.toUpperCase()}` : k,
      repeat: false,
      modifiers,
    });
  const type = (text: string) => send({ kind: "text", text });
  return {
    tree,
    surface,
    host,
    send,
    find,
    texts,
    pointer,
    center,
    click,
    key,
    type,
    all,
    reverted,
  };
}

/** A value an Inspector keeps: a gesture's edits map the value it began with. */
function held<T>(initial: T) {
  const phases: string[] = [];
  let value = initial;
  let start: Optional<T>;
  return {
    phases,
    get value() {
      return value;
    },
    onEdit(edit: FieldEdit<T>) {
      phases.push(edit.phase);
      if (edit.phase === "set" || edit.phase === "step") {
        value = edit.apply(value);
        return;
      }
      start ??= value;
      value = edit.apply(start);
      if (edit.phase !== "drag") start = undefined;
    },
  };
}

describe("number field", () => {
  const speed = (v: ReturnType<typeof held<number>>, extra: object = {}) =>
    setup((f) =>
      f.number(ctx, {
        key: "speed",
        label: "Speed",
        value: v.value,
        default: 0,
        onEdit: (e) => v.onEdit(e),
        ...extra,
      }),
    );

  test("a press on the body scrubs once it moves 3 px, with the pointer locked; only sideways moves count", () => {
    const v = held(1);
    const s = speed(v);
    const [x, y] = s.center(s.find("slider", "Speed"));
    s.send(s.pointer("down", x, y), s.pointer("move", x + 2, y));
    expect(v.phases).toEqual([]);
    s.send(s.pointer("move", x + 3, y + 40));
    expect(s.host.pointerLocks.get("main")).toBe(true);
    // 0.01 a pixel from 1: 3 px is 0.03.
    expect(v.value).toBe(1.03);
    s.send({ ...s.pointer("move", x + 3, y), dx: 10, dy: 50 });
    expect(v.value).toBe(1.13);
    s.send(s.pointer("up", x + 3, y));
    expect(v.phases).toEqual(["drag", "drag", "end"]);
    expect(s.host.pointerLocks.get("main")).toBe(false);
    // A scrub is no click: the field does not start editing.
    expect(s.all().some((e) => e.node.textInput)).toBe(false);
  });

  test("Shift moves ten times as far and Ctrl a tenth, for the moves made while held", () => {
    const v = held(0);
    const s = speed(v);
    const [x, y] = s.center(s.find("slider", "Speed"));
    s.send(s.pointer("down", x, y), s.pointer("move", x + 4, y));
    s.send({ ...s.pointer("move", x + 4, y, InputModifier.Shift), dx: 2 });
    s.send({ ...s.pointer("move", x + 4, y, InputModifier.Control), dx: 5 });
    // 4 × 0.01 + 2 × 0.1 + 5 × 0.001, shown to the Ctrl precision.
    expect(v.value).toBe(0.245);
  });

  test("Esc during a scrub puts the value back and ends the gesture", () => {
    const v = held(2);
    const s = speed(v);
    const [x, y] = s.center(s.find("slider", "Speed"));
    s.send(s.pointer("down", x, y), s.pointer("move", x + 30, y));
    expect(v.value).not.toBe(2);
    s.key("Escape");
    expect([v.value, v.phases.at(-1)]).toEqual([2, "cancel"]);
  });

  test("a click edits the full-precision value; Enter evaluates the expression and commits once", () => {
    const v = held(Math.fround(0.1));
    const s = speed(v, { number: { unit: "m" } });
    s.click(s.find("slider", "Speed"));
    const input = s.find("textbox", "Speed");
    expect(input.node.textInput?.value).toBe("0.1");
    expect(s.surface.state.selection).toEqual([0, 3]);
    s.type("50cm + 2*0.25");
    s.key("Enter");
    expect([v.phases, v.value]).toEqual([["set"], 1]);
    expect(s.all().some((e) => e.node.textInput)).toBe(false);
  });

  test("+= adds to the value, and a bad expression shows where it fails and keeps editing", () => {
    const v = held(5);
    const s = speed(v);
    s.click(s.find("slider", "Speed"));
    s.type("+= (2");
    s.key("Enter");
    expect(v.phases).toEqual([]);
    expect(s.texts()).toContain("Incomplete expression at 6");
    s.type(")");
    s.key("Enter");
    expect(v.value).toBe(7);
  });

  test("Esc while editing puts the text back and commits nothing; leaving with a bad value reverts it", () => {
    const v = held(3);
    const s = speed(v);
    s.click(s.find("slider", "Speed"));
    s.type("9");
    s.key("Escape");
    expect(v.phases).toEqual([]);
    s.click(s.find("slider", "Speed"));
    s.type("1 +");
    s.surface.focus(null);
    s.tree.layout();
    expect([v.phases, s.all().some((e) => e.node.textInput)]).toEqual([[], false]);
    expect(s.reverted).toEqual(["Speed"]);
  });

  test("Up and Down step the focused value; Enter, F2 or a typed digit start editing", () => {
    const v = held(1);
    const s = speed(v);
    s.surface.focus(s.find("slider", "Speed").id);
    s.key("ArrowUp");
    s.key("ArrowDown", InputModifier.Shift);
    expect([v.phases, v.value]).toEqual([["step", "step"], 0.9]);
    s.key("7");
    const input = s.find("textbox", "Speed");
    expect(input.node.textInput?.value).toBe("7");
    expect(s.surface.state.selection).toEqual([1, 1]);
  });

  test("a default value reads secondary, a changed one primary with a reset button that restores the default", () => {
    const v = held(0);
    const s = speed(v);
    const shade = () =>
      s.all().find((e) => e.node.text?.content === (v.value === 0 ? "0.0" : "4.0"))?.node.style
        ?.color;
    expect(shade()).toEqual(t.color.text.secondary);
    expect(s.all().some((e) => e.node.name === "Reset to Default")).toBe(false);
    v.onEdit({ phase: "set", apply: () => 4 });
    s.tree.invalidate();
    s.tree.layout();
    expect(shade()).toEqual(t.color.text.primary);
    const reset = s.find("button", "Reset to Default");
    expect(reset.node.tooltip?.description).toBe("Default: 0.0");
    s.click(reset);
    expect(v.value).toBe(0);
  });

  test("a mixed value shows an em dash without unit; a scrub moves every value by the same amount", () => {
    const s = setup((f) =>
      f.number(ctx, {
        key: "x",
        label: "Speed",
        value: MIXED,
        default: 0,
        number: { unit: "m" },
        onEdit: (e) => edits.push(e),
      }),
    );
    const edits: FieldEdit<number>[] = [];
    expect(s.texts()).toContain("—");
    expect(s.texts()).not.toContain("m");
    expect(s.all().some((e) => e.node.name === "Reset to Default")).toBe(true);
    const [x, y] = s.center(s.find("slider", "Speed"));
    s.send(s.pointer("down", x, y), s.pointer("move", x + 10, y));
    const last = edits.at(-1) as FieldEdit<number>;
    expect([last.apply(1), last.apply(-2)]).toEqual([1.1, -1.9]);
  });

  test("a soft range stops a scrub but not typing, a hard range stops both, and a fill shows where the value sits", () => {
    const v = held(0.5);
    const s = speed(v, { number: { min: 0, softMin: 0, softMax: 1 } });
    const fill = s.all().find((e) => e.key === "fill");
    expect(fill?.node.style?.width).toBe("50%");
    const [x, y] = s.center(s.find("slider", "Speed"));
    s.send(s.pointer("down", x, y), s.pointer("move", x + 400, y), s.pointer("up", x + 400, y));
    expect(v.value).toBe(1);
    s.click(s.find("slider", "Speed"));
    s.type("5");
    s.key("Enter");
    expect(v.value).toBe(5);
    s.click(s.find("slider", "Speed"));
    s.type("-5");
    s.key("Enter");
    expect(v.value).toBe(0);
  });

  test("a label cut short by the label column shows its full text in a Tooltip", () => {
    const long = "Receive Shadows From Every Light";
    const s = setup((f) => ({
      key: "rows",
      children: [
        f.number(ctx, { key: "a", label: long, value: 1, onEdit: () => {} }),
        f.number(ctx, { key: "b", label: "Speed", value: 1, onEdit: () => {} }),
      ],
    }));
    const tips = s
      .all()
      .filter((e) => e.key === "label")
      .map((e) => e.node.tooltip?.title);
    expect(tips).toEqual([long, undefined]);
  });

  test("a disabled field takes no press and tells why in its Tooltip", () => {
    const v = held(1);
    const s = speed(v, { disabled: "Requires edit mode" });
    const body = s.find("slider", "Speed");
    expect(body.node.tooltip?.reason).toBe("Requires edit mode");
    const [x, y] = s.center(body);
    s.send(s.pointer("down", x, y), s.pointer("move", x + 20, y), s.pointer("up", x + 20, y));
    s.click(body);
    expect(v.phases).toEqual([]);
  });
});

describe("vector field", () => {
  const vector = (v: ReturnType<typeof held<readonly number[]>>, lock?: { on: boolean }) =>
    setup((f) =>
      f.vector(ctx, {
        key: "position",
        label: "Position",
        value: v.value,
        default: [0, 0, 0],
        number: { unit: "m" },
        onEdit: (e) => v.onEdit(e),
        ...(lock && { lock: { on: lock.on, onToggle: () => (lock.on = !lock.on) } }),
      }),
    );

  test("at 320 wide each component is at least 56 and beside its label; narrower, the label moves above them", () => {
    const wide = vector(held<readonly number[]>([1, 2, 3]));
    const label = (s: typeof wide) => s.all().find((e) => e.key === "label") as LaidOutUiNode;
    const xs = wide.all().filter((e) => e.node.role === "slider");
    expect(xs.map((e) => e.width >= 56)).toEqual([true, true, true]);
    expect(wide.center(xs[0] as LaidOutUiNode)[1]).toBe(wide.center(label(wide))[1]);

    const narrow = setup(
      (f) =>
        f.vector(ctx, {
          key: "position",
          label: "Position",
          value: [1, 2, 3],
          default: [0, 0, 0],
          onEdit: () => {},
        }),
      260,
    );
    const [x] = narrow.all().filter((e) => e.node.role === "slider");
    expect(x && x.y >= label(narrow).y + label(narrow).height).toBe(true);
    expect(x?.x).toBe(t.size.pad.panel);
    expect(x && x.width >= 56).toBe(true);
  });

  test("each component has its axis letter in the axis color and edits only its own value", () => {
    const v = held<readonly number[]>([1, 2, 3]);
    const s = vector(v);
    const letters = s.all().filter((e) => e.key === "axis");
    expect(letters.map((e) => [e.node.text?.content, e.node.style?.color])).toEqual([
      ["X", t.color.axis.x],
      ["Y", t.color.axis.y],
      ["Z", t.color.axis.z],
    ]);
    s.click(s.find("slider", "Position Y"));
    s.type("5");
    s.key("Enter");
    expect(v.value).toEqual([1, 5, 3]);
  });

  test("a scrub on the row label moves every component by the same amount; a click on it edits X", () => {
    const v = held<readonly number[]>([1, 2, 3]);
    const s = vector(v);
    const label = s.all().find((e) => e.key === "label") as LaidOutUiNode;
    const [x, y] = s.center(label);
    s.send(s.pointer("down", x, y), s.pointer("move", x + 10, y), s.pointer("up", x + 10, y));
    expect(v.value).toEqual([1.1, 2.1, 3.1]);
    s.click(label);
    expect(s.find("textbox", "Position X").node.textInput?.value).toBe("1.1");
  });

  test("with the ratio locked, changing one component scales the others with it", () => {
    const v = held<readonly number[]>([1, 2, 4]);
    const lock = { on: false };
    const s = vector(v, lock);
    s.click(s.find("button", "Lock Proportions"));
    expect(lock.on).toBe(true);
    s.tree.invalidate();
    s.tree.layout();
    s.click(s.find("slider", "Position X"));
    s.type("2");
    s.key("Enter");
    expect(v.value).toEqual([2, 4, 8]);
  });
});

describe("asset field", () => {
  const look = kindLook("icicle.mesh", { icon: "mesh", hue: "mesh" });
  const cube: ShownAsset = {
    name: "mascot › Mascot",
    kind: "icicle.mesh",
    look,
    path: "models/mascot.glb#mesh/Mascot",
    id: "mascat1aaa",
    missing: false,
  };
  const field = (asset: Optional<ShownAsset>, more: Partial<AssetFieldSpec> = {}, width = 320) =>
    setup(
      (f) =>
        f.asset(ctx, {
          key: "mesh",
          assetKind: "icicle.mesh",
          look,
          label: "Mesh",
          value: asset ? "icicle.mesh:mascat1aaa#mesh/Mascot" : null,
          asset,
          onEdit: () => {},
          onPick: () => {},
          ...more,
        }),
      width,
    );
  const button = (s: ReturnType<typeof field>) =>
    s.all().find((e) => e.key === "asset") as LaidOutUiNode;
  const texts = (s: ReturnType<typeof field>) =>
    s.all().flatMap((e) => (e.id.includes("/asset/") && e.node.text ? [e.node.text.content] : []));

  test("a reference reads as its name behind its type's icon and the color of the field's type, its path and Asset Id in the Tooltip", () => {
    const s = field(cube);
    expect(texts(s)).toEqual(["mascot › Mascot"]);
    expect(s.all().find((e) => e.key === "icon")?.node.icon?.name).toBe("mesh");
    expect(s.all().find((e) => e.key === "stripe")?.node.style?.background).toEqual(
      t.color.assetType.mesh,
    );
    expect(button(s).node).toMatchObject({
      name: "Mesh: mascot › Mascot, Mesh",
      tooltip: {
        title: "mascot › Mascot",
        description: "Mesh",
        data: ["models/mascot.glb#mesh/Mascot", "mascat1aaa"],
      },
    });
    // None is of the field's type too.
    expect(button(field(undefined)).node.name).toBe("Mesh: None, Mesh");
  });

  test("one another Asset of its kind is named like tells its folder too", () => {
    const s = field({ ...cube, folder: () => "models" });
    expect(texts(s)).toEqual(["mascot › Mascot", "models"]);
  });

  test("a reference no file has reads Missing and its Asset Id, as an error", () => {
    const s = field({ ...cube, name: "mascat1aaa", path: undefined, missing: true });
    expect(texts(s)).toEqual(["mascat1aaa", "Missing"]);
    expect(button(s).node.name).toBe("Mesh: Missing mascat1aaa, Mesh");
    for (const key of ["icon", "missing", "text"]) {
      const shown = s.all().find((e) => e.key === key && e.id.includes("/asset/"));
      expect(shown?.node.style?.color, key).toEqual(t.color.status.danger);
    }
  });

  test("a missing reference's Asset Id is whole in a narrow Panel, where the word beside it goes out of sight", () => {
    const s = field({ ...cube, name: "mascat1aaa", path: undefined, missing: true }, {}, 292);
    const shown = (key: string) =>
      s.all().find((e) => e.key === key && e.id.includes("/asset/")) as LaidOutUiNode;
    const [names, id, word] = [shown("names"), shown("text"), shown("missing")];
    const wide = field({ ...cube, name: "mascat1aaa", path: undefined, missing: true }, {}, 600);
    const whole = wide.all().find((e) => e.key === "text" && e.id.includes("/asset/"));
    expect(id.width).toBe(whole?.width);
    expect(id.x + id.width).toBeLessThanOrEqual(names.x + names.width);
    expect(word.y).toBeGreaterThanOrEqual(names.y + names.height);
  });

  test("Ctrl+V pastes into the focused field where no Shortcut does", async () => {
    const pasted: string[] = [];
    const s = field(cube, { onPaste: (text) => void pasted.push(text) });
    s.surface.copy("mascat1aaa");
    s.surface.focus(button(s).id);
    s.key("v", InputModifier.Control);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(pasted).toEqual(["mascat1aaa"]);
  });

  test("in a narrow Panel a long reference is cut short and its row keeps the field row height", () => {
    for (const width of [320, 292]) {
      for (const asset of [cube, { ...cube, folder: () => "a/long/folder/of/models" }]) {
        const s = field(asset, {}, width);
        const row = s.all().find((e) => e.key === "row") as LaidOutUiNode;
        expect(row.height, `${width}`).toBe(t.size.fieldRow);
      }
    }
  });
});

describe("text field", () => {
  test("Enter and leaving the field commit the text once; Esc commits nothing", () => {
    const v = held("mascot");
    const s = setup((f) =>
      f.text(ctx, { key: "name", label: "Name", value: v.value, onEdit: (e) => v.onEdit(e) }),
    );
    s.click(s.find("textbox", "Name"));
    s.type("-2");
    s.key("Enter");
    s.surface.focus(null);
    expect([v.phases, v.value]).toEqual([["set"], "mascot-2"]);
    s.click(s.find("textbox", "Name"));
    s.type("x");
    s.key("Escape");
    expect(v.phases).toEqual(["set"]);
  });

  test("text being composed in an input method is shown, not committed; its commit is typed once", () => {
    const v = held("");
    const s = setup((f) =>
      f.text(ctx, { key: "name", label: "Name", value: v.value, onEdit: (e) => v.onEdit(e) }),
    );
    const box = s.find("textbox", "Name");
    s.click(box);
    s.send({ kind: "ime", phase: "update", text: "ni" });
    expect(s.surface.displayTextFor(s.find("textbox", "Name"))).toBe("ni");
    s.key("Enter");
    expect(v.phases).toEqual([]);
    s.send({ kind: "ime", phase: "commit", text: "你" });
    s.key("Enter");
    expect(v.value).toBe("你");
  });
});

describe("choice fields", () => {
  test("a checkbox toggles its value; a mixed one turns on", () => {
    const v = held<boolean>(false);
    const s = setup((f) =>
      f.checkbox(ctx, {
        key: "c",
        label: "Cast Shadows",
        value: v.value,
        onEdit: (e) => v.onEdit(e),
      }),
    );
    s.click(s.find("checkbox", "Cast Shadows"));
    expect(v.value).toBe(true);
    const m = held<boolean>(false);
    const mixed = setup((f) =>
      f.checkbox(ctx, {
        key: "c",
        label: "Cast Shadows",
        value: MIXED,
        onEdit: (e) => m.onEdit(e),
      }),
    );
    expect(mixed.find("checkbox", "Cast Shadows").node.states?.checked).toBe("mixed");
    mixed.click(mixed.find("checkbox", "Cast Shadows"));
    expect(m.value).toBe(true);
  });

  test("a toggle switches with a click or Space", () => {
    const v = held<boolean>(false);
    const s = setup((f) =>
      f.toggle(ctx, { key: "e", label: "Enabled", value: v.value, onEdit: (e) => v.onEdit(e) }),
    );
    s.click(s.find("switch", "Enabled"));
    s.key(" ");
    expect(v.phases).toEqual(["set", "set"]);
  });

  test("a dropdown opens a list under itself with the current option highlighted, and a pick sets it", () => {
    const v = held("opaque");
    const s = setup((f) =>
      f.dropdown(ctx, {
        key: "blend",
        label: "Blend Mode",
        value: v.value,
        options: [
          { value: "opaque", label: "Opaque" },
          { value: "additive", label: "Additive" },
        ],
        onEdit: (e) => v.onEdit(e),
      }),
    );
    s.click(s.find("button", "Blend Mode"));
    expect(s.surface.state.focusedId).toBe(s.find("menuitem", "Opaque").id);
    s.click(s.find("menuitem", "Additive"));
    expect(v.value).toBe("additive");
    expect(s.all().some((e) => e.node.role === "menuitem")).toBe(false);
  });

  test("a color swatch opens a picker whose hex field and lightness slider change the color; Esc puts it back", () => {
    const v = held<readonly [number, number, number, number]>([1, 0, 0, 1]);
    const s = setup((f) =>
      f.color(ctx, { key: "tint", label: "Tint", value: v.value, onEdit: (e) => v.onEdit(e) }),
    );
    s.click(s.find("button", "Tint"));
    const hex = s.find("textbox", "Tint");
    expect(hex.node.textInput?.value).toBe("#FF0000");
    s.click(hex);
    s.key("a", InputModifier.Control);
    s.type("#00ff00");
    s.key("Enter");
    expect(v.value).toEqual([0, 1, 0, 1]);
    s.tree.invalidate();
    s.tree.layout();
    const track = s.find("slider", "L");
    s.send(s.pointer("down", track.x, track.y + 2), s.pointer("up", track.x, track.y + 2));
    // Lightness 0 is black, at any chroma and hue.
    expect(v.value.slice(0, 3).map((c) => Math.round(c * 255))).toEqual([0, 0, 0]);
    // Esc closes the picker and puts back the color it opened with.
    s.key("Escape");
    expect(v.value).toEqual([1, 0, 0, 1]);
    expect(s.all().some((e) => e.node.role === "dialog")).toBe(false);
  });

  test("a color field in OKLCH text shows and takes oklch()", () => {
    const v = held<readonly [number, number, number, number]>(oklch(0.7, 0.14, 235));
    const s = setup((f) =>
      f.color(ctx, {
        key: "accent",
        label: "Accent",
        value: v.value,
        format: "oklch",
        onEdit: (e) => v.onEdit(e),
      }),
    );
    expect(s.texts()).toContain("oklch(0.70 0.14 235)");
    s.click(s.find("button", "Accent"));
    const text = s.find("textbox", "Accent");
    expect(text.node.textInput?.value).toBe("oklch(0.70 0.14 235)");
    // Its hex beside it, which takes hex too.
    expect(s.find("textbox", "Hex").node.textInput?.value).toBe("#24ABE8");
    s.click(text);
    s.key("a", InputModifier.Control);
    s.type("oklch(0.5 0.1 120)");
    s.key("Enter");
    expect(v.value).toEqual(oklch(0.5, 0.1, 120));
  });

  test("a slider field drags its value across the track and shows it in a number box", () => {
    const v = held(0);
    const s = setup((f) =>
      f.slider(ctx, {
        key: "exp",
        label: "Exposure",
        value: v.value,
        min: 0,
        max: 10,
        onEdit: (e) => v.onEdit(e),
      }),
    );
    const track = s.find("slider", "Exposure");
    s.send(
      s.pointer("down", track.x, track.y + 2),
      s.pointer("move", track.x + track.width / 2, track.y + 2),
      s.pointer("up", track.x + track.width / 2, track.y + 2),
    );
    expect([v.phases, v.value]).toEqual([["drag", "drag", "end"], 5]);
  });
});
