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

        for (int i = 0; i < 61700; i++)
        {
            float x = Rand(-325,325), z = Rand(-370,298);
            float y = Coast(x,z);
            if (y < -2 || y > 91 || Field(x * .033f, z * .033f) < .18f || Abs(Coast(x+1,z)-y)>1.4f) continue;
            float scale = Rand(3.7f,13.8f) * (1 - y * .0056f);
            Spruce(new(x,y-1,z), scale, Abs(x) < 97 && z is > -146 and < 89);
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
        float turn = Rand(0,Tau);
        float radius = h*Rand(.113f,.21f);
        uint color = _random.Next(5) switch
        {
            0 => 0x496149, 1 => 0x698052, 2 => 0x586842, 3 => 0x486254, _ => 0x354B37,
        };
        Vector3 rise = Y*(h*.93f);
        if (!near)
        {
            int m = _random.Next(3);
            for (int j = 0; j < 2; j++)
            {
                float a = turn + PI*j*.5f;
                var dx = new Vector3(Cos(a),0,Sin(a))*(radius*1.81f);
                QuadTree(p-dx,p+dx,p+dx+rise,p-dx+rise,color,m);
            }
            return;
        }

        var tip = p + rise + new Vector3(Rand(-.035f,.035f)*h,0,Rand(-.035f,.035f)*h);
        Pipe(p,Vector3.Lerp(p,tip,.985f),h*.009f,0x05423428,6,false);
        int branches = (int)(35+3.1f*h);
        float baseHeight = Rand(.11f,.32f);
        for (int j = 0; j < branches; j++)
        {
            float f = (j+Rand(.1f,.9f))/branches;
            float a = turn + j*2.39996f + Rand(-.32f,.32f);
            var r = new Vector3(Cos(a),0,Sin(a));
            float length = radius*(.028f+Pow(1-f,.74f))*Rand(.57f,1.18f);
            var center = Vector3.Lerp(p,tip,float.Lerp(baseHeight,1,f));
            var end = center + r*length - Y*(length*Rand(.04f,.42f));
            var width = (Vector3.Cross(Y,r)*.49f + Y*Rand(-.27f,.27f))*length;
            var slope = Y*(length*.51f);
            QuadTree(center-width,center+width,end+width,end-width,color,3);
            QuadTree(center-slope,center+slope,end+slope,end-slope,color,3);
        }
    }

    private void QuadTree(Vector3 a, Vector3 b, Vector3 c, Vector3 d, uint color, int mask)
    {
        uint k = (uint)Vertices.Count;
        uint kind = mask == 3 ? 15u : 10u;
        Vertices.Add(new(a,new(0,1,mask),color,kind));
        Vertices.Add(new(b,new(1,1,mask),color,kind));
        Vertices.Add(new(c,new(1,0,mask),color,kind));
        Vertices.Add(new(d,new(0,0,mask),color,kind));
        Join(k,k+1,k+2,k+3);
    }

    private void Rock(Vector3 p, Vector3 size)
    {
        const int sides = 10;
        uint start = (uint)Vertices.Count;
        float turn = Rand(0,Tau);
        float pitch = Rand(-.58f,.48f);
        for (int i = 0; i <= 4; i++)
        {
            float y = i switch { 0 => -1, 1 => -.8f, 2 => -.05f, 3 => .8f, _ => 1 };
            for (int j = 0; j < sides; j++)
            {
                float a = turn + j*Tau/sides;
                float r = (i is 0 or 4 ? .06f : i == 2 ? 1 : .84f) * Rand(.68f,1.14f);
                var v = new Vector3(r*RoundProfile(Cos(a),.62f)+.23f*y, y+pitch*r*Cos(a)+Rand(-.18f,.18f), r*RoundProfile(Sin(a),.67f));
                Add(p+v*size,Vector3.Normalize(v/size),Cliff);
                if (i == 4) continue;
                uint k = start + (uint)(i*sides+j), l = start + (uint)(i*sides+(j+1)%sides);
                Join(k, k+sides, l+sides, l);
            }
        }
    }
}
