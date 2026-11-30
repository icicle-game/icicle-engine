import type { UiColor, UiNode } from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { type FieldEdit, type FieldSpec, type Fields, MIXED, type Mixed } from "./fields.ts";

const LOOKS = ["normal", "hover", "focus", "modified", "disabled", "mixed"] as const;
type Look = (typeof LOOKS)[number];

/** The first node depth-first whose `look` variant there is, painted as if in that state. */
function pinFirst(node: UiNode, look: "hover" | "focusVisible"): [UiNode, boolean] {
  const v = node.variants?.[look];
  if (v) return [{ ...node, style: { ...node.style, ...v } }, true];
  let done = false;
  const children = node.children?.map((c) => {
    if (done) return c;
    const [pinned, hit] = pinFirst(c, look);
    done = hit;
    return pinned;
  });
  return [children ? { ...node, children } : node, done];
}

/**
 * A Panel showing every field in every look, default, hover, focus, modified, disabled and
 * mixed, side by side at the Inspector's width; the fields stay live, so they can be tried.
 */
export function createFieldGallery(fields: Fields, rebuild: () => void) {
  const values = new Map<string, unknown>();
  const starts = new Map<string, unknown>();
  const lock = { on: true };
  const value = <T>(key: string, initial: T | Mixed): T | Mixed =>
    values.has(key) ? (values.get(key) as T) : initial;
  /**
   * Applies an edit as the Inspector would: a gesture maps the value it began with; a mixed value
   * starts from `fallback`, as if every Entity had it.
   */
  const edit =
    <T>(key: string, initial: T | Mixed, fallback: T) =>
    (e: FieldEdit<T>) => {
      const held = value(key, initial);
      const now = held === MIXED || (Array.isArray(held) && held.includes(MIXED)) ? fallback : held;
      if (e.phase === "set" || e.phase === "step") values.set(key, e.apply(now));
      else {
        const start = (starts.has(key) ? starts.get(key) : now) as T;
        values.set(key, e.apply(start));
        if (e.phase === "drag") starts.set(key, start);
        else starts.delete(key);
      }
      rebuild();
    };

  const column = (ctx: BuildContext, look: Look): UiNode => {
    const { t } = ctx;
    /** Gallery texts, read by key. */
    const g = (key: keyof Messages["fieldGallery"]) => ctx.msg.fieldGallery[key];
    const changed = look === "modified";
    const mixed = look === "mixed";
    const disabled = look === "disabled" ? g("locked") : undefined;
    const pick = <T>(normal: T, modified: T): T | Mixed =>
      mixed ? MIXED : changed ? modified : normal;
    const common = <T>(
      key: string,
      label: string,
      normal: T,
      modified: T,
      def: T,
    ): FieldSpec<T> => {
      const k = `${look}/${key}`;
      const initial = pick(normal, modified);
      return {
        key: k,
        label,
        value: value(k, initial),
        default: def,
        ...(disabled !== undefined && { disabled }),
        onEdit: edit<T>(k, initial, def),
      };
    };
    const vector = (
      key: string,
      label: string,
      normal: number[],
      modified: number[],
      def: number[],
    ) => {
      const k = `${look}/${key}`;
      const initial = mixed ? [MIXED, normal[1] as number, MIXED] : changed ? modified : normal;
      return {
        key: k,
        label,
        value: (values.get(k) as readonly number[]) ?? initial,
        default: def,
        ...(disabled !== undefined && { disabled }),
        onEdit: edit<readonly number[]>(k, initial as readonly number[], def),
      };
    };
    const blend = [
      { value: "opaque", label: g("opaque") },
      { value: "masked", label: g("masked") },
      { value: "additive", label: g("additive") },
    ];
    const tint: UiColor = [0.14, 0.67, 0.91, 1];
    const rows = [
      fields.text(ctx, common("name", g("name"), "toon-mascot", "toon-mascot-2", "toon-mascot")),
      fields.number(ctx, common("speed", g("speed"), 0.65, 2.5, 0.65)),
      fields.number(ctx, {
        ...common("opacity", g("opacity"), 1, 0.4, 1),
        number: { min: 0, max: 1, softMin: 0, softMax: 1 },
      }),
      fields.vector(ctx, {
        ...vector("position", g("position"), [0, 0, 0], [0, 0, 0.7], [0, 0, 0]),
        number: { unit: "m" },
      }),
      fields.vector(ctx, {
        ...vector("rotation", g("rotation"), [0, 0, 0], [0, 45, 0], [0, 0, 0]),
        number: { unit: "°" },
      }),
      fields.vector(ctx, {
        ...vector("scale", g("scale"), [1, 1, 1], [2, 2, 2], [1, 1, 1]),
        lock: {
          on: lock.on,
          onToggle() {
            lock.on = !lock.on;
            rebuild();
          },
        },
      }),
      fields.checkbox(ctx, common("shadows", g("castShadows"), true, false, true)),
      fields.toggle(ctx, common("enabled", g("enabled"), false, true, false)),
      fields.color(ctx, common<UiColor>("tint", g("tint"), tint, [0.9, 0.35, 0.2, 1], tint)),
      fields.dropdown(ctx, {
        ...common("blend", g("blendMode"), "opaque", "additive", "opaque"),
        options: blend,
      }),
      fields.slider(ctx, { ...common("exposure", g("exposure"), 1, 3.5, 1), min: 0, max: 10 }),
    ];
    const shown =
      look === "hover" || look === "focus"
        ? rows.map((r) => pinFirst(r, look === "hover" ? "hover" : "focusVisible")[0])
        : rows;
    return {
      key: look,
      style: { width: 320, flexShrink: 0, flexDirection: "column", padding: [0, 0, 12, 0] },
      children: [
        {
          key: "heading",
          text: {
            content: g(look),
            style: {
              family: "ui",
              size: t.type.heading.fontSize,
              lineHeight: t.type.heading.lineHeight,
              weight: 600,
            },
          },
          style: { padding: [8, t.size.pad.panel], color: t.color.text.primary },
        },
        ...shown,
      ],
    };
  };

  return {
    build(ctx: BuildContext): UiNode {
      return {
        key: "field-gallery",
        style: {
          flexGrow: 1,
          minHeight: 0,
          overflow: "scroll",
          scrollAxis: "y",
          flexDirection: "row",
          flexWrap: "wrap",
          alignContent: "start",
          gap: [0, 8],
          padding: [4, 0],
        },
        children: LOOKS.map((look) => column(ctx, look)),
      };
    },
  };
}
