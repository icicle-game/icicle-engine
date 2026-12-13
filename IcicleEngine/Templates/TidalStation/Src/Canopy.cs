using System;
using System.Numerics;
using Icicle.Gpu;
using static System.MathF;

internal static class Canopy
{
    // Four original tree silhouettes. Each bough splits into progressively finer drooping twigs.
    private const int Size = 1024;
    internal static void Upload(IGpuDevice device, IGpuTexture texture)
    {
        var pixels = new byte[Size*Size*4];
        var random = new Random(9943);
        float R(float a, float b) => float.Lerp(a,b,random.NextSingle());

        void Stroke(Vector2 a, Vector2 b, float width, int index, float tone)
        {
            int steps = (int)Vector2.Distance(a,b)+1;
            for (int i = 0; i <= steps; i++)
            {
                var p = Vector2.Lerp(a,b,i/(float)steps);
                int x0 = (int)Floor(p.X-width), y0 = (int)Floor(p.Y-width);
                int x1 = (int)Ceiling(p.X+width), y1 = (int)Ceiling(p.Y+width);
                for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                {
                    if ((uint)x >= Size || (uint)y >= Size) continue;
                    float d = new Vector2(x-p.X,y-p.Y).Length();
                    int k = (y*Size+x)*4+index;
                    byte value = (byte)Math.Clamp((int)((width+1-d)*tone*255),0,(int)(tone*255));
                    pixels[k] = Math.Max(value,pixels[k]);
                }
            }
        }
        for (int index = 0; index < 4; index++)
        {
            float lean = R(-30,30);
            Stroke(new(512+lean,1020),new(512,850),6,index,.64f);
            Stroke(new(512,850),new(512,24),3,index,.57f);
            for (int tier = 0; tier < 34; tier++)
            {
                float t = (tier+1)/34f;
                float height = 11+830*t+R(-11,11);
                float extent = (36+360*Pow(t,.84f))*R(.52f,1.12f);
                for (int j = 0; j < 8; j++)
                {
                    float side = j%2==0 ? -1 : 1;
                    float scale = R(.32f,1);
                    var start = new Vector2(512,height+R(-11,11));
                    var end = start + new Vector2(side * extent * scale, R(-12,96)*(.4f+t*.58f));
                    var m = Vector2.Lerp(start,end,.54f) + new Vector2(0, R(0,25));
                    float tone = R(.45f,.91f);
                    Stroke(start,m,2.2f,index,tone);
                    Stroke(m,end,1,index,tone+.05f);
                    for (int k = 0; k < 27; k++)
                    {
                        float f = k/27f;
                        var p = f < .5f ? Vector2.Lerp(start,m,2*f) : Vector2.Lerp(m,end,2*f-1);
                        float length = (1.17f-f)*R(21,83)*(.44f+.65f*t);
                        var q = p + new Vector2(side * R(.14f,.82f)*length, R(-.65f,1.16f)*length);
                        Stroke(p,q,2,index,tone);
                        for (int s = 0; s < 7; s++)
                        {
                            var a = Vector2.Lerp(p,q,s*.16f);
                            var b = a+new Vector2(side * R(-3,18),R(-10,15));
                            Stroke(a,b,1.22f,index,tone+R(-.14f,.08f));
                        }
                    }
                }
            }
        }
        Weathering.Mips(device,texture,pixels);
    }
}
