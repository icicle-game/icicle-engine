import type { LayoutRect } from "./layout.ts";
import { type DesignTokens, stateColor } from "./tokens/tokens.ts";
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
  readonly t: DesignTokens;
}): readonly UiNode[] {
  const { t } = options;
  const { state, rect } = options;
  const models: readonly {
    readonly id: EditorShadingModel;
    readonly label: string;
    readonly desc: string;
    readonly code: 0 | 1 | 2;
  }[] = [
    {
      id: "icicle.pbr@1",
      label: "PBR",
      desc: "基于物理的金属/粗糙度标准着色模型，支持实时高光与菲涅尔反射。",
      code: 0,
    },
    {
      id: "icicle.unlit@1",
      label: "Unlit",
      desc: "无光照纯色着色模型，忽略场景光源直接输出基础颜色，适合 UI 与特效。",
      code: 1,
    },
    {
      id: "icicle.toon@1",
      label: "Toon",
      desc: "卡通色阶渲染模型，将漫反射量化为明暗色带并保留边缘高光。",
      code: 2,
    },
  ];
  const modelCode = models.find((m) => m.id === state.shadingModel)?.code ?? 0;

  return [
    {
      id: "mat-panel-root",
      kind: "box",
      style: {
        width: rect.width,
        height: rect.height,
        padding: 8,
        gap: 8,
        flexDirection: "column",
        alignItems: "stretch",
      },
      children: [
        // Live 3D lit sphere preview stage (Unity Material Inspector style)
        {
          id: "mat-preview-card",
          kind: "box",
          tooltip: {
            title: "实时材质球预览",
            description:
              "GPU 解析着色的 3D 球体预览，实时反映着色模型、反照率、金属度与粗糙度变化。",
            doc: state.shadingModel,
          },
          style: {
            width: "100%",
            padding: 10,
            gap: 12,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: t.radius.sm,
            backgroundColor: t.color.surface.input,
            borderColor: t.color.border.default,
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
                    fontSize: t.type.body.fontSize,
                    fontWeight: "semibold",
                    color: t.color.text.primary,
                  },
                },
                {
                  id: "mat-model-sub",
                  kind: "text",
                  text: state.shadingModel,
                  style: {
                    fontSize: t.type.caption.fontSize,
                    fontFamily: "mono",
                    color: t.color.accent.text,
                  },
                },
                {
                  id: "mat-summary",
                  kind: "text",
                  text: `M ${state.metallic.toFixed(2)} · R ${state.roughness.toFixed(2)}`,
                  style: {
                    fontSize: t.type.caption.fontSize,
                    fontFamily: "mono",
                    color: t.color.text.tertiary,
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
            padding: 2,
            gap: 2,
            flexDirection: "row",
            borderRadius: t.radius.sm,
            backgroundColor: t.color.surface.input,
          },
          children: models.map((m) => ({
            id: `mat-model-${m.id}`,
            kind: "button",
            text: m.label,
            tooltip: { title: `着色模型 · ${m.label}`, description: m.desc, doc: m.id },
            style: {
              flexGrow: 1,
              height: 22,
              borderRadius: t.radius.sm,
              backgroundColor:
                state.shadingModel === m.id ? t.color.selection.focused : [0, 0, 0, 0],
              hoverBackgroundColor:
                state.shadingModel === m.id
                  ? stateColor(t.color.selection.focused, "hover", t)
                  : t.color.state.hover,
              color: state.shadingModel === m.id ? t.color.text.primary : t.color.text.secondary,
              fontSize: t.type.body.fontSize,
              fontWeight: state.shadingModel === m.id ? "semibold" : "normal",
              textAlign: "center",
            },
            onClick: () => {
              state.shadingModel = m.id;
              options.onChange();
            },
          })),
        },
        // PBR parameters block
        {
          id: "mat-params-card",
          kind: "box",
          style: {
            width: "100%",
            padding: 8,
            gap: 6,
            flexDirection: "column",
            borderRadius: t.radius.sm,
            backgroundColor: t.color.surface.input,
          },
          children: [
            buildVec3Field({
              id: "mat-albedo",
              label: "Albedo",
              tooltip: {
                title: "反照率 (Albedo)",
                description: "表面基础反射颜色 RGB（0–1），左右拖拽可调节，按住 Shift 微调。",
                doc: "params.baseColorFactor",
              },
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
              t,
            }),
            buildDragNumber({
              id: "mat-metallic",
              label: "Metallic",
              tooltip: {
                title: "金属度 (Metallic)",
                description: "控制表面导电属性：0 为非金属（塑料/石材），1 为纯金属镜面反射。",
                doc: "params.metallicFactor",
              },
              value: state.metallic,
              min: 0,
              max: 1,
              step: 0.01,
              width: "100%",
              onChange: (v) => {
                state.metallic = v;
                options.onChange();
              },
              t,
            }),
            buildDragNumber({
              id: "mat-roughness",
              label: "Roughness",
              tooltip: {
                title: "粗糙度 (Roughness)",
                description: "控制表面微平面散射程度：数值越小越像镜面，越大越呈哑光漫反射。",
                doc: "params.roughnessFactor",
              },
              value: state.roughness,
              min: 0.04,
              max: 1,
              step: 0.01,
              width: "100%",
              onChange: (v) => {
                state.roughness = v;
                options.onChange();
              },
              t,
            }),
          ],
        },
      ],
    },
  ];
}
