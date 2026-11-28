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
    baseColor: [0.28, 0.72, 0.98],
    metallic: 0.25,
    roughness: 0.34,
    emissive: [0.0, 0.0, 0.0],
  };
}

/**
 * Tactile LookDev Material Editor with real-time GPU analytical 3D lit sphere preview
 * (PBR specular + Fresnel rim / Unlit / Toon cel bands) and Blender-style filled PBR sliders.
 */
export function buildMaterialPanelUi(options: {
  readonly state: EditorMaterialState;
  readonly rect: LayoutRect;
  readonly onChange: () => void;
  readonly theme?: Optional<UiTheme>;
}): readonly UiNode[] {
  const theme = options.theme ?? darkEditorTheme;
  const { state, rect } = options;
  const models: readonly {
    readonly id: EditorShadingModel;
    readonly label: string;
    readonly code: 0 | 1 | 2;
  }[] = [
    { id: "icicle.pbr@1", label: "PBR", code: 0 },
    { id: "icicle.unlit@1", label: "Unlit", code: 1 },
    { id: "icicle.toon@1", label: "Toon", code: 2 },
  ];
  const modelCode = models.find((m) => m.id === state.shadingModel)?.code ?? 0;

  return [
    {
      id: "mat-panel-root",
      kind: "box",
      style: {
        width: rect.width,
        height: rect.height,
        padding: 10,
        gap: 10,
        flexDirection: "column",
        alignItems: "stretch",
      },
      children: [
        // Live 3D lit sphere preview stage (Unity Material Inspector style)
        {
          id: "mat-preview-card",
          kind: "box",
          style: {
            width: "100%",
            padding: 10,
            gap: 12,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: theme.radiusSm,
            backgroundColor: theme.bgInput,
            borderColor: theme.border,
            borderWidth: 1,
          },
          children: [
            {
              id: "mat-swatch",
              kind: "box",
              style: {
                width: 68,
                height: 68,
                backgroundColor: [state.baseColor[0], state.baseColor[1], state.baseColor[2], 1],
                materialSphere: {
                  metallic: state.metallic,
                  roughness: state.roughness,
                  shadingModel: modelCode,
                },
                flexShrink: 0,
              },
            },
            {
              id: "mat-meta-col",
              kind: "box",
              style: { flexDirection: "column", gap: 4, flexGrow: 1 },
              children: [
                {
                  id: "mat-name",
                  kind: "text",
                  text: state.name,
                  style: {
                    fontSize: theme.fontSizeSm,
                    fontWeight: "semibold",
                    color: theme.textPrimary,
                  },
                },
                {
                  id: "mat-model-sub",
                  kind: "text",
                  text: state.shadingModel,
                  style: {
                    fontSize: theme.fontSizeXs,
                    fontFamily: "mono",
                    color: theme.accentHover,
                  },
                },
                {
                  id: "mat-summary",
                  kind: "text",
                  text: `M ${state.metallic.toFixed(2)} · R ${state.roughness.toFixed(2)}`,
                  style: {
                    fontSize: theme.fontSizeXs,
                    fontFamily: "mono",
                    color: theme.textMuted,
                  },
                },
              ],
            },
          ],
        },
        // Segmented shading model picker
        {
          id: "mat-model-row",
          kind: "box",
          style: {
            width: "100%",
            padding: 3,
            gap: 3,
            flexDirection: "row",
            borderRadius: 7,
            backgroundColor: theme.bgInput,
            borderColor: theme.borderSubtle,
            borderWidth: 1,
          },
          children: models.map((m) => ({
            id: `mat-model-${m.id}`,
            kind: "button",
            text: m.label,
            style: {
              flexGrow: 1,
              height: 24,
              borderRadius: 5,
              backgroundColor: state.shadingModel === m.id ? theme.accent : [0, 0, 0, 0],
              hoverBackgroundColor: state.shadingModel === m.id ? theme.accent : theme.bgHover,
              color: state.shadingModel === m.id ? [1, 1, 1, 1] : theme.textSecondary,
              fontSize: theme.fontSizeSm - 1,
              fontWeight: state.shadingModel === m.id ? "semibold" : "normal",
              textAlign: "center",
            },
            onClick: () => {
              state.shadingModel = m.id;
              options.onChange();
            },
          })),
        },
        // PBR parameters card
        {
          id: "mat-params-card",
          kind: "box",
          style: {
            width: "100%",
            padding: 10,
            gap: 8,
            flexDirection: "column",
            borderRadius: theme.radiusMd,
            backgroundColor: theme.glassCard,
            borderColor: theme.borderSubtle,
            borderWidth: 1,
          },
          children: [
            buildVec3Field({
              id: "mat-albedo",
              label: "反照率",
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
            buildDragNumber({
              id: "mat-metallic",
              label: "金属度 Metallic",
              value: state.metallic,
              min: 0,
              max: 1,
              step: 0.01,
              width: "100%",
              onChange: (v) => {
                state.metallic = v;
                options.onChange();
              },
              theme,
            }),
            buildDragNumber({
              id: "mat-roughness",
              label: "粗糙度 Roughness",
              value: state.roughness,
              min: 0.04,
              max: 1,
              step: 0.01,
              width: "100%",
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
  ];
}
