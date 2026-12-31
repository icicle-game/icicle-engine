using System;
using System.Numerics;
using Icicle.Core;

internal static class Layout
{
    public static readonly Vector3[] Seats = [new(-4.79f,0,-75.81f), new(3.18f,0,-75.74f), new(5.58f,0,-74.16f)];
    public static readonly Vector3[] Carts = [new(-8.62f,0,-47.69f), new(5.22f,0,-16.95f), new(-17.51f,0,-32.43f)];
    public static readonly Vector3[] Cabinets = [new(4.39f,0,-53.21f),new(5.73f,0,-53.21f),new(7.07f,0,-53.21f),
        new(-6.97f,0,-53.21f),new(-5.63f,0,-53.21f),new(-4.29f,0,-53.21f)];
    public static ReadOnlySpan<int> Units => [-10, -24, -38];

    public static readonly (Vector3 Eye, float Yaw, float Pitch)[] Views =
    [
        (new(0, 1.68f, 32), 0, .11f),
        (new(-12, 1.68f, 6.5f), -.98f, .18f),
        (new(1.05f, 1.68f, -2.4f), .16f, .14f),
        (new(-.85f, 1.68f, -56), -.05f, .04f),
        (new(-2.5f, 1.68f, -73), -.34f, .01f),
        (new(-21.8f, 1.68f, -24), .49f, .12f),
        (new(1.4f, 1.68f, -21.4f), -.92f, .09f),
        (new(-2.75f, 1.68f, 22), 1.39f, .06f),
        (new(2.17f, 1.68f, -75.08f), -.99f, -.62f),
        (new(-1.21f, 1.68f, -76.5f), 0, .027f),
    ];

    public static string Zone(Vector3 eye) => eye switch
    {
        { Z: > 0 } => "causeway",
        { X: < -14 } => "spillway",
        { Z: > -54 } => "hall",
        { Z: > -68 } => "gallery",
        _ => "control",
    };

    public static bool Walkable(Vector3 p)
    {
        float x = MathF.Abs(p.X), z = p.Z;
        foreach (var c in Carts)
            if (MathF.Abs(p.X-c.X)<.86f && MathF.Abs(z-c.Z)<.76f) return false;
        foreach (var c in Cabinets)
            if (MathF.Abs(p.X-c.X)<.97f && MathF.Abs(z-c.Z)<.79f) return false;
        foreach (var c in Seats)
            if (MathF.Abs(p.X-c.X)<.68f && MathF.Abs(z-c.Z)<.71f) return false;
        if (z >= .65f)
        {
            if (x is > 3.51f and < 5.65f && z is > 2.62f and < 44) return false;
            if (z < 1.12f && x is > 2.21f and < 14.3f) return false;
            return z < 8.4f && x < 17.4f || z < 39 && x < 3.19f || z >= 38.5f && z < 45.3f && x < 14.3f;
        }
        if (p.X is > -15.98f and < -12.53f && z is > -44.58f and < -42.73f) return true;
        if (p.X < -13.2f && p.X > -15.98f && z > -40.5f) return false;
        if (p.X < -13.2f)
            return p.X > -23.65f && z > -62 && (p.X < -14.8f || z is > -44.58f and < -42.73f);
        if (z > -.65f) return x < 2.2f;
        if (z >= -53.35f)
        {
            if (x > 12.7f) return false;
            foreach (int row in Units)
            {
                if (x > 6 && MathF.Abs(z-row)<1.58f) return false;
                if ((x - 6.4f) * (x - 6.4f) + (z - row) * (z - row) < 4.15f * 4.15f) return false;
            }
            return true;
        }
        if (z > -68.65f) return x < 1.78f;
        if (z < -83.2f || x > 7.94f) return false;
        return !(z is < -76.6f and > -79.4f && x < 6.5f);
    }
}

internal static class Tour
{
    private readonly record struct Mark(float Time, float X, float Z, float Yaw, float Pitch);
    private static readonly Mark[] Route =
    [
        new(0, -2.54f, 29, 1.13f, .056f),
        new(3, -2.32f, 25, .71f, .098f),
        new(6, -1.47f, 19.6f, -.024f, .158f),
        new(10, .21f, 10.3f, -.083f, .27f),
        new(13, .51f, 4.5f, .02f, .052f),
        new(16, .21f, -1.7f, .193f, .087f),
        new(19, -.38f, -6.5f, .55f, .286f),
        new(23, -.92f, -14.2f, -.058f, .072f),
        new(26, .62f, -19.9f, -.57f, .058f),
        new(29, 1.84f, -22.79f, -1.27f, .142f),
        new(31, 1.76f, -24.5f, -1.56f, .242f),
        new(34, .56f, -29.89f, -.35f, .31f),
        new(37, -.95f, -37, .022f, .115f),
        new(40, -1.91f, -42.71f, .96f, .02f),
        new(43, -8.3f, -43.47f, 1.57f, -.028f),
        new(46, -15.72f, -43.23f, 1.42f, .065f),
        new(49, -21.72f, -43.96f, .94f, .24f),
        new(52, -22.74f, -45.11f, 1.73f, .145f),
        new(55, -21.41f, -44.29f, 2.46f, .015f),
        new(58, -18.69f, -43.13f, 4.04f, .192f),
        new(60, -14.91f, -43.06f, 4.68f, .079f),
        new(64, -5.06f, -43.54f, 4.95f, .159f),
        new(67, -.75f, -48.04f, 6.082f, .138f),
        new(71, .48f, -55.47f, 6.305f, -.032f),
        new(75, .16f, -63.57f, 6.46f, .11f),
        new(78, -.22f, -69.84f, 6.267f, .018f),
        new(81, -1.35f, -74.72f, 6.12f, -.066f),
        new(84, -1.24f, -76.37f, 6.22f, .024f),
        new(86, -.08f, -76.13f, 5.67f, -.14f),
        new(88, 1.26f, -75.97f, 5.04f, -.32f),
        new(90, 2.13f, -75.14f, 5.24f, -.58f),
        new(91.5f, 2.47f, -74.38f, 5.41f, -.34f),
        new(95, 1.46f, -73.11f, 3.29f, .054f),
        new(96, 1.47f, -73.09f, 3.22f, .044f),
    ];

    public static float Duration => Route[^1].Time;

    public static bool Clear()
    {
        for (int f=0;f<Duration*60;f++)
            if (!Layout.Walkable(Sample(f/60f).Eye)) return false;
        return true;
    }

    public static (Vector3 Eye, float Yaw, float Pitch) Sample(float time)
    {
        int i = 0;
        while (i < Route.Length - 2 && time > Route[i+1].Time) i++;
        var a = Route[Math.Max(0,i-1)];
        var b = Route[i];
        var c = Route[i+1];
        var d = Route[Math.Min(Route.Length-1,i+2)];
        float span = c.Time-b.Time;
        float t = Math.Clamp((time-b.Time)/span,0,1);
        float Curve(float v0,float v1,float v2,float v3)
        {
            float m = (v2-v0)*span/(c.Time-a.Time);
            float n = (v3-v1)*span/(d.Time-b.Time);
            return SimMath.Lerp(v1,v2,t*t*(3-2*t)) + t*(1-t)*((1-t)*m-t*n);
        }
        float x = Curve(a.X,b.X,c.X,d.X);
        float z = Curve(a.Z,b.Z,c.Z,d.Z);
        var p = new Vector3(x,1.68f+.018f*SimMath.Sin(6.2f*time)+.033f*SimMath.Sin(.7f*time),z);
        return (p,Curve(a.Yaw,b.Yaw,c.Yaw,d.Yaw),Curve(a.Pitch,b.Pitch,c.Pitch,d.Pitch));
    }
}
