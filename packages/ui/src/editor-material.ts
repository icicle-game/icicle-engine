import type { Optional } from "@icicle-engine/core";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiNode } from "./ui-tree.ts";
import { buildDragNumber, buildVec3Field } from "./widgets.ts";

export type EditorShadingModel = "icicle.pbr@1" | "icicle.unlit@1" | "icicle.toon@1";

export interface EditorMaterialState {
  name: string;
  shadingModel: EditorShadingModel;
  baseColor: [number, number, number];
  metallic: number;
  roughness: number;
  emissive: [number, number, number];
}

export function createDefaultMaterialState(): EditorMaterialState {
  return {
    name: "pbr_hero.imaterial",
    shadingModel: "icicle.pbr@1",
    baseColor: [0.25, 0.72, 0.96],
    metallic: 0.15,
    roughness: 0.42,
    emissive: [0.0, 0.0, 0.0],
  };
}

/** Builds an interactive GPU Material Editor panel with live color swatch, shading model pills, and PBR sliders. */
export function buildMaterialPanelUi(options: {
  readonly state: EditorMaterialState;
  readonly rect: LayoutRect;
  readonly onChange: () => void;
  readonly theme?: Optional<UiTheme>;
}): readonly UiNode[] {
  const theme = options.theme ?? darkEditorTheme;
  const { state, rect } = options;
  const models: readonly EditorShadingModel[] = ["icicle.pbr@1", "icicle.unlit@1", "icicle.toon@1"];

  return [
    {
      id: "mat-panel-root",
      kind: "box",
      style: {
        width: rect.width,
        height: rect.height,
        padding: 8,
        gap: 8,
        flexDirection: "row",
        alignItems: "start",
      },
      children: [
        {
          id: "mat-preview-col",
          kind: "box",
          style: { width: 120, flexDirection: "column", gap: 6 },
          children: [
            {
              id: "mat-swatch",
              kind: "box",
              style: {
                width: 96,
                height: 64,
                borderRadius: theme.radiusMd,
                backgroundColor: [state.baseColor[0], state.baseColor[1], state.baseColor[2], 1],
                borderColor: theme.border,
                borderWidth: 2,
              },
            },
            {
              id: "mat-name",
              kind: "text",
              text: state.name,
              style: { fontSize: theme.fontSizeSm, color: theme.textSecondary },
            },
          ],
        },
        {
          id: "mat-controls-col",
          kind: "box",
          style: { flexGrow: 1, flexDirection: "column", gap: 6 },
          children: [
            {
              id: "mat-model-row",
              kind: "box",
              style: { flexDirection: "row", gap: 6, alignItems: "center" },
              children: models.map((m) => ({
                id: `mat-model-${m}`,
                kind: "button",
                text: m.replace("icicle.", ""),
                style: {
                  height: 22,
                  padding: [3, 8],
                  borderRadius: theme.radiusSm,
                  backgroundColor: state.shadingModel === m ? theme.accent : theme.bgSurface,
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
                  fontSize: theme.fontSizeSm,
                },
                onClick: () => {
                  state.shadingModel = m;
                  options.onChange();
                },
              })),
            },
            buildVec3Field({
              id: "mat-albedo",
              label: "Albedo",
              value: state.baseColor,
              step: 0.01,
              onChange: (next) => {
                state.baseColor = [
                  Math.max(0, Math.min(1, next[0])),
                  Math.max(0, Math.min(1, next[1])),
                  Math.max(0, Math.min(1, next[2])),
                ];
                options.onChange();
              },
              theme,
            }),
            {
              id: "mat-pbr-row",
              kind: "box",
              style: { flexDirection: "row", gap: 10, alignItems: "center" },
              children: [
                buildDragNumber({
                  id: "mat-metallic",
                  label: "Metal",
                  value: state.metallic,
                  min: 0,
                  max: 1,
                  step: 0.02,
                  width: 96,
                  onChange: (v) => {
                    state.metallic = v;
                    options.onChange();
                  },
                  theme,
                }),
                buildDragNumber({
                  id: "mat-roughness",
                  label: "Rough",
                  value: state.roughness,
                  min: 0.04,
                  max: 1,
                  step: 0.02,
                  width: 96,
                  onChange: (v) => {
                    state.roughness = v;
                    options.onChange();
                  },
                  theme,
                }),
              ],
            },
          ],
        },
      ],
    },
  ];
}
