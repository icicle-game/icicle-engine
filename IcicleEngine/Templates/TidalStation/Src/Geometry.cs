using System;
using System.Collections.Generic;
using System.Numerics;
using static System.MathF;
using static System.Numerics.Vector3;

internal readonly record struct Vertex(Vector3 Position, Vector3 Normal, uint Color, uint Finish);

// The high byte selects a surface treatment. The remaining bytes hold the paint swatch in sRGB.
internal static class Finish
{
    public const uint Stone = 0x018C8F89, Cement = 0x019EA197, Tile = 0x02B0ADA2, Asphalt = 0x02535E60;
    public const uint Iron = 0x033E474A, Zinc = 0x03909C9B, Nickel = 0x03C4C5BB, Copper = 0x03B47041;
    public const uint Red = 0x04A53822, Yellow = 0x04E6A22A, Ocean = 0x04235C62, White = 0x04E5DDC6;
    public const uint Coal = 0x0422282A, Navy = 0x04374651, Rubber = 0x051E2121;
    public const uint Bulb = 0x06FFBD77, Ice = 0x06BCF3FF, Green = 0x064AF3AD, Alarm = 0x06FF4824;
    public const uint Glass = 0x074F676E, Water = 0x081D4346, Cliff = 0x097E7A71, Pine = 0x0A405B40;
}

internal sealed partial class Station
{
    internal readonly List<Vertex> Vertices = new(131072);
    internal readonly List<uint> Indices = new(200000);
    private readonly Random _random = new(73021);
    private float Rand(float low = 0, float high = 1) => low + _random.NextSingle() * (high - low);

    private void Add(Vector3 p, Vector3 n, uint color) =>
        Vertices.Add(new(p, n, color & 0xFFFFFF, color >> 24));

    private void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal, uint paint)
    {
        uint i = (uint)Vertices.Count;
        Add(a, normal, paint);
        Add(b, normal, paint);
        Add(c, normal, paint);
        Add(d, normal, paint);
        Join(i, i + 1, i + 2, i + 3);
    }

    private void Join(uint a, uint b, uint c, uint d)
    {
        Indices.Add(a); Indices.Add(b); Indices.Add(c);
        Indices.Add(a); Indices.Add(c); Indices.Add(d);
    }

    private void Face(Vector3 p, Vector3 u, Vector3 v, uint paint) =>
        Quad(p - u - v, p + u - v, p + u + v, p - u + v, Normalize(Cross(u, v)), paint);

    private void Block(Vector3 p, Vector3 u, Vector3 v, Vector3 w, uint paint)
    {
        Face(p + w, u, v, paint); Face(p - w, -u, v, paint);
        Face(p + u, v, w, paint); Face(p - u, -v, w, paint);
        Face(p + v, w, u, paint); Face(p - v, -w, u, paint);
    }

    private void Box(float x, float y, float z, float w, float h, float d, uint paint) =>
        Block(new(x, y, z), UnitX * (.5f * w), UnitY * (.5f * h), UnitZ * (.5f * d), paint);

    private static Vector3 Across(Vector3 axis) => Normalize(Cross(Abs(axis.Y) > .98f ? UnitZ : UnitY, axis));

    private void Beam(Vector3 a, Vector3 b, float width, float height, uint paint)
    {
        var axis = Normalize(b - a);
        var u = Across(axis);
        Block((a + b) * .5f, u * (width * .5f), Cross(axis, u) * (height * .5f), (b - a) * .5f, paint);
    }

    private void Pipe(Vector3 a, Vector3 b, float radius, uint paint, int sides = 12, bool caps = true)
    {
        var axis = Normalize(b - a);
        var u = Across(axis);
        var v = Cross(axis, u);
        uint first = (uint)Vertices.Count;
        for (int i = 0; i < sides; i++)
        {
            float t = i * MathF.Tau / sides;
            var n = u * Cos(t) + v * Sin(t);
            var delta = radius * n;
            Add(a + delta, n, paint); Add(b + delta, n, paint);
            uint j = first + (uint)i * 2, k = i + 1 == sides ? first : j + 2;
            Join(j, k, k + 1, j + 1);
        }
        if (!caps) return;
        uint top = (uint)Vertices.Count;
        for (int i = 0; i < sides; i++)
        {
            int j = (int)first + 2 * i;
            Add(Vertices[j].Position, -axis, paint);
            Add(Vertices[j + 1].Position, axis, paint);
            if (i < 2) continue;
            uint k = top + (uint)i * 2;
            Indices.Add(top); Indices.Add(k); Indices.Add(k - 2);
            Indices.Add(top + 1); Indices.Add(k - 1); Indices.Add(k + 1);
        }
    }

    private void Drum(float x, float z, float bottom, float top, float radius, uint paint, int sides = 48) =>
        Pipe(new(x, bottom, z), new(x, top, z), radius, paint, sides);

    private void Ring(Vector3 center, Vector3 axis, float radius, float tube, uint paint, int segments = 48, int sides = 8)
    {
        var u = Across(axis);
        var v = Cross(axis, u);
        uint start = (uint)Vertices.Count;
        for (int i = 0; i < segments; i++)
        {
            float angle = i * MathF.Tau / segments;
            Vector3 r = u * Cos(angle) + v * Sin(angle);
            for (int j = 0; j < sides; j++)
            {
                float a = j * MathF.Tau / sides;
                Vector3 n = r * Cos(a) + axis * Sin(a);
                Add(center + r * radius + n * tube, n, paint);
                uint p = start + (uint)(i * sides), q = i + 1 == segments ? start : p + (uint)sides;
                uint k = (uint)((j + 1) % sides);
                Join(p + (uint)j, q + (uint)j, q + k, p + k);
            }
        }
    }
}
