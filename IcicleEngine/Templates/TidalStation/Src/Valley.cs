using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private static float Hash(int x, int y)
    {
        uint h = unchecked((uint)x * 0x91689A57u + (uint)y * 0x17B9CD31u);
        h = (h ^ (h >> 16)) * 0x45D9F3B;
        h = (h ^ (h >> 16)) * 0x45D9F3B;
        return (h ^ (h >> 16)) * (1f / uint.MaxValue);
    }

    private static float Field(float x, float z)
    {
        int ix = (int)Floor(x), iz = (int)Floor(z);
        x -= ix; z -= iz;
        x *= x * (3 - 2 * x); z *= z * (3 - 2 * z);
        return float.Lerp(float.Lerp(Hash(ix, iz), Hash(ix + 1, iz), x),
            float.Lerp(Hash(ix, iz + 1), Hash(ix + 1, iz + 1), x), z);
    }

    private static float Coast(float x, float z)
    {
        float rough = Field(x * .027f, z * .027f) - .5f;
        float a = x + 8 * rough;
        float openness = Abs(x) + 8 * Sin(z * .052f + 1) + 6 * rough;
        float slope = Math.Clamp((openness - 43) / 35, 0, 1);
        float ridge = Max(openness - 47, Abs(z + 20) - 152);
        float interior = Math.Clamp((ridge-45)/120, 0, 1);
        float amp = Math.Clamp(ridge / 48, 0, 1);
        float d = Sqrt(x*x + z*z);
        float height = Min(158, Max(0, ridge) * .29f);
        height *= 1.05f + .42f * Cos(a * .017f + z * .011f);
        height += (Field(a * .007f, z * .009f) - .39f) * Min(d*.3f,190)*amp;
        height += slope * (5 + 14 * rough + 8 * Field(x * .091f, z * .065f));
        height += interior*(Field(x*.042f+rough,z*.049f)*25+Field(x*.097f,z*.119f)*8);
        float w = .0043f;
        for (int i = 0; i < 8; i++)
        {
            height += amp * (.48f - Abs(.5f - Field(a * w, (z + 41.8f) * w * .91f)) * 1.64f) * Min(.45f/w, d*.13f);
            w *= 2.11f;
        }
        float inlet = Math.Clamp((x + 95) / 64, 0, 1);
        if (z > -54 && x < 0) height *= 1 - .56f * Math.Clamp((z+54) / 65,0,1)*(1-inlet);
        return -10 + height;
    }

    private void Valley()
    {
        const int steps = 532;
        var grid = new Vector3[steps + 1, steps + 1];
        static float Coordinate(float t) => t * (84 + t * t * (151 + 908 * t * t));
        for (int i = 0; i <= steps; i++)
        for (int j = 0; j <= steps; j++)
        {
            float x = Coordinate(i / (steps * .5f) - 1);
            float z = Coordinate(j / (steps * .5f) - 1) * 1.4f - 20;
            grid[i,j] = new(x, Coast(x,z), z);
        }
        uint first = (uint)Vertices.Count;
        for (int i = 0; i <= steps; i++)
        for (int j = 0; j <= steps; j++)
        {
            Vector3 p = grid[i,j];
            Vector3 dx = grid[Math.Min(i+1,steps),j] - grid[Math.Max(i-1,0),j];
            Vector3 dz = grid[i,Math.Min(j+1,steps)] - grid[i,Math.Max(j-1,0)];
            Vector3 n = Vector3.Normalize(Vector3.Cross(dz, dx));
            Add(p, n, Cliff);
            if (i == steps || j == steps) continue;
            uint k = first + (uint)(i*(steps+1) + j);
            if (p.Y > -6 || Abs(p.X) > 40 || Abs(p.Z)>105)
                Join(k, k+1, k+steps+2, k+steps+1);
        }

        for (int i = 0; i < 37000; i++)
        {
            float x = Rand(-325,325), z = Rand(-370,298);
            float y = Coast(x,z);
            if (y < -2 || y > 83 || Field(x * .033f, z * .033f) < .24f || Abs(Coast(x+1,z)-y)>1.4f) continue;
            float scale = Rand(2.85f,12.5f) * (1 - y * .004f);
            Spruce(new(x,y-1,z), scale, Abs(x)+Abs(z) < 162);
        }
        for (int i = 0; i < 940; i++)
        {
            float x = Rand(45,88)*(i % 2 == 0 ? -1 : 1), z = Rand(-145,122);
            float y = Coast(x,z);
            if (y < -8.5f || y > 26) continue;
            Rock(new(x,y-1.2f,z),new(Rand(2,6),Rand(1.5f,5),Rand(2,6)));
        }
    }

    private void Spruce(Vector3 p, float h, bool near)
    {
        uint m = (uint)_random.Next(4);
        float turn = Rand(0,Tau);
        int sides = near ? 3 : 2;
        float r = h * Rand(.215f,.35f);
        for (int j = 0; j < sides; j++)
        {
            float a = turn + PI*j/sides;
            var dx = new Vector3(Cos(a),0,Sin(a))*r;
            var dy = Vector3.UnitY*h;
            uint k = (uint)Vertices.Count;
            uint color = Rand() < .5f ? 0x293E2Au : 0x3B5136u;
            Vertices.Add(new(p-dx, new(0,1,m), color,10));
            Vertices.Add(new(p+dx, new(1,1,m), color,10));
            Vertices.Add(new(p+dx+dy, new(1,0,m), color,10));
            Vertices.Add(new(p-dx+dy, new(0,0,m), color,10));
            Join(k,k+1,k+2,k+3);
        }
    }

    private void Rock(Vector3 p, Vector3 size)
    {
        const int sides = 8;
        uint start = (uint)Vertices.Count;
        float turn = Rand(0,Tau);
        for (int i = 0; i <= 4; i++)
        {
            float y = i switch { 0 => -1, 1 => -.8f, 2 => -.05f, 3 => .8f, _ => 1 };
            for (int j = 0; j < sides; j++)
            {
                float a = turn + j*Tau/sides;
                float r = (i is 0 or 4 ? .02f : i == 2 ? 1 : .88f) * Rand(.72f,1.12f);
                var v = new Vector3(r*Cos(a)+.19f*y, y+Rand(-.13f,.13f),r*Sin(a));
                Add(p+v*size,Vector3.Normalize(v/size),Cliff);
                if (i == 4) continue;
                uint k = start + (uint)(i*sides+j), l = start + (uint)(i*sides+(j+1)%sides);
                Join(k, k+sides, l+sides, l);
            }
        }
    }
}
