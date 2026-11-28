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

/**
 * Builds a clean vertical-stack GPU Material Editor panel tailored for narrow Inspector docks
 * (Unreal / Godot / Blender style: color preview banner, segmented shading model bar, PBR controls).
 */
export function buildMaterialPanelUi(options: {
  readonly state: EditorMaterialState;
  readonly rect: LayoutRect;
  readonly onChange: () => void;
  readonly theme?: Optional<UiTheme>;
}): readonly UiNode[] {
  const theme = options.theme ?? darkEditorTheme;
  const { state, rect } = options;
  const models: readonly { readonly id: EditorShadingModel; readonly label: string }[] = [
    { id: "icicle.pbr@1", label: "PBR" },
    { id: "icicle.unlit@1", label: "Unlit" },
    { id: "icicle.toon@1", label: "Toon" },
  ];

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
        // Preview header card
        {
          id: "mat-preview-card",
          kind: "box",
          style: {
            width: "100%",
            padding: 8,
            gap: 10,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: theme.radiusMd,
            backgroundColor: theme.bgHeader,
            borderColor: theme.borderSubtle,
            borderWidth: 1,
          },
          children: [
            {
              id: "mat-swatch",
              kind: "box",
              style: {
                width: 48,
                height: 48,
                borderRadius: 24,
                backgroundColor: [state.baseColor[0], state.baseColor[1], state.baseColor[2], 1],
                borderColor: theme.border,
                borderWidth: 2,
                topHighlight: 0.25,
                flexShrink: 0,
              },
            },
            {
              id: "mat-meta-col",
              kind: "box",
              style: { flexDirection: "column", gap: 3, flexGrow: 1 },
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
            borderRadius: theme.radiusSm,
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
              height: 22,
              borderRadius: theme.radiusSm - 1,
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
        // PBR parameters
        buildVec3Field({
          id: "mat-albedo",
          label: "基础色",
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
          style: { width: "100%", flexDirection: "row", justifyContent: "space-between", gap: 8 },
          children: [
            buildDragNumber({
              id: "mat-metallic",
              label: "金属",
              value: state.metallic,
              min: 0,
              max: 1,
              step: 0.02,
              onChange: (v) => {
                state.metallic = v;
                options.onChange();
              },
              theme,
            }),
            buildDragNumber({
              id: "mat-roughness",
              label: "粗糙",
              value: state.roughness,
              min: 0.04,
              max: 1,
              step: 0.02,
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
