using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Render.Extract;

/// <summary><c>render.bounds</c>: world-space axis-aligned bounding box of Entities' resident Meshes and Sprites.</summary>
public static class BoundsMethod
{
    public static InspectionMethodDefinition Definition { get; } = InspectionMethodDefinition.DefineSync(
        "render.bounds",
        "The world-space axis-aligned box around the resident Meshes and Sprites the given Entities draw; null when none draws one.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("entities"),
            ["properties"] = new JsonObject
            {
                ["entities"] = new JsonObject { ["type"] = "array", ["items"] = RenderJson.EntityRefSchema() },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject
        {
            ["oneOf"] = RenderJson.Array(
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["min"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                        ["max"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                    },
                },
                new JsonObject { ["type"] = "null" }),
        },
        static (args, ctx) =>
        {
            var world = ctx.App.World;
            var meshes = world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract);
            var sprites = world.GetObjectResource<SpritePool>(SpritePool.Resource);
            var entArr = args?["entities"] as JsonArray
                ?? throw IcicleError.InvalidParams("entities", "must be an array");

            float[]? min = null;
            float[]? max = null;
            var spriteBox = new float[6];

            for (var i = 0; i < entArr.Count; i++)
            {
                var entity = RenderJson.ResolveEntity(world, entArr[i], $"entities[{i}]");
                var gRec = world.Get(entity, CoreComponents.GlobalTransform);
                if (gRec is null) continue;

                float[]? aabb = null;
                if (meshes is not null && world.Get(entity, MeshRendererComponents.MeshRenderer) is { } mRec)
                {
                    aabb = meshes.Resolve((uint)mRec["mesh"]!, (uint)mRec["material"]!)?.Mesh.Aabb;
                }
                else if (sprites is not null && world.Get(entity, SpriteComponents.Sprite) is { } sRec)
                {
                    var sz = (float[])sRec["size"]!;
                    var rect = (float[])sRec["rect"]!;
                    var anchor = (float[])sRec["anchor"]!;
                    var (w, h) = SpritePool.ResolveSpriteSize(sz[0], sz[1], (uint)sRec["texture"]!, rect, sprites.TextureSize);
                    spriteBox[0] = -anchor[0] * w;
                    spriteBox[1] = -anchor[1] * h;
                    spriteBox[2] = 0f;
                    spriteBox[3] = (1f - anchor[0]) * w;
                    spriteBox[4] = (1f - anchor[1]) * h;
                    spriteBox[5] = 0f;
                    aabb = spriteBox;
                }

                if (aabb is null) continue;
                var m = (float[])gRec["matrix"]!;
                float hx = (aabb[3] - aabb[0]) * 0.5f;
                float hy = (aabb[4] - aabb[1]) * 0.5f;
                float hz = (aabb[5] - aabb[2]) * 0.5f;
                float cx = aabb[0] + hx;
                float cy = aabb[1] + hy;
                float cz = aabb[2] + hz;

                min ??= [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity];
                max ??= [float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
                for (var r = 0; r < 3; r++)
                {
                    var r0 = m[4 * r];
                    var r1 = m[4 * r + 1];
                    var r2 = m[4 * r + 2];
                    var c = r0 * cx + r1 * cy + r2 * cz + m[4 * r + 3];
                    var e = MathF.Abs(r0) * hx + MathF.Abs(r1) * hy + MathF.Abs(r2) * hz;
                    if (c - e < min[r]) min[r] = c - e;
                    if (c + e > max[r]) max[r] = c + e;
                }
            }

            return min is null
                ? null
                : new JsonObject
                {
                    ["min"] = RenderJson.Floats(min),
                    ["max"] = RenderJson.Floats(max!),
                };
        });
}
