using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private void Generator(float x, float z, int id)
    {
        var center = new Vector3(x,0,z);
        uint body = id is 3 or 6 ? 0x047C4330u : 0x04234C50u;
        Drum(x,z,0,.29f,3.8f,Stone,72);
        Drum(x,z,.29f,.45f,3.68f,Navy,72);
        Drum(x,z,.45f,.53f,3.7f,Zinc,72);
        Drum(x,z,.53f,.93f,3.33f,body,72);
        Drum(x,z,.79f,1.02f,3.39f,Iron,72);
        Drum(x,z,.94f,2.93f,3.16f,body,72);
        Drum(x,z,1.07f,1.18f,3.23f,Zinc,72);
        Drum(x,z,2.79f,2.94f,3.28f,Nickel,72);
        Drum(x,z,2.94f,3.31f,3.37f,body,72);
        Drum(x,z,3.29f,3.42f,3.54f,Iron,72);
        Drum(x,z,3.42f,3.58f,3.53f,Yellow,72);
        Drum(x,z,3.58f,3.63f,3.42f,Iron,72);
        Drum(x,z,3.63f,4.13f,2.63f,body,64);
        Drum(x,z,4.13f,4.23f,2.67f,Zinc,64);
        Drum(x,z,4.23f,4.6f,1.48f,Iron);
        Drum(x,z,4.6f,4.89f,1.22f,body);
        Drum(x,z,4.89f,4.97f,1.27f,Nickel);
        Drum(x,z,4.97f,5.34f,.72f,Navy);
        Drum(x,z,5.34f,5.49f,.76f,Red);
        Ring(center+.98f*Y,Y,3.46f,.051f,Red,64);
        Ring(center+3.09f*Y,Y,3.43f,.062f,Copper,64);
        Ring(center+4.63f*Y,Y,3.39f,.04f,Yellow,64);
        Ring(center+4.12f*Y,Y,3.39f,.032f,Yellow,64);
        for (int i = 0; i < 64; i++)
        {
            float t = i*Tau/64;
            var n = new Vector3(Sin(t),0,Cos(t));
            var right = new Vector3(n.Z,0,-n.X);
            var p = center+3.2f*n;
            Block(p+Y*1.976f,.032f*right,.79f*Y,.09f*n,Iron);
            Block(p+.108f*n+Y*1.976f,.023f*right,.777f*Y,.028f*n,body);
            Block(center+2.62f*n+Y*3.885f,.039f*right,.18f*Y,.066f*n,Iron);
            var bolt = center+3.51f*n;
            Pipe(bolt+.53f*Y,bolt+.626f*Y,.053f,Zinc,6);
            if (i%4==0)
            {
                var rail = center+3.39f*n;
                Pipe(rail+Y*3.58f,rail+Y*4.63f,.032f,Yellow,8,false);
                Pipe(rail+Y*3.58f,rail+Y*3.71f,.075f,Iron,8);
                Block(p+.17f*n+.7f*Y,.13f*right,.15f*Y,.17f*n,body);
                Pipe(p+.18f*n+1.25f*Y,p+.18f*n+2.71f*Y,.049f,Zinc,8);
            }
        }
        Vector3 outside = x < 0 ? -X : X;
        foreach (int side in new[] {-1,1})
        {
            var inlet = center + side * Z * .7f + 1.7f*Y;
            Pipe(inlet+outside*2.94f,inlet+outside*7.52f,.49f,body,24);
            Flange(inlet+outside*3.77f,X,.49f,Zinc,12);
            Flange(inlet+outside*6.03f,X,.49f,Zinc,12);
        }
        for (int j = 0; j < 2; j++)
        {
            Vector3 n = j == 0 ? -outside : Z;
            Vector3 u = Vector3.Cross(Y,n);
            var p = center + n*3.41f + Y*2.03f;
            Block(p, .91f*u, .63f*Y, .078f*n,Coal);
            Block(p+.083f*n,.863f*u,.58f*Y,.016f*n,body);
            Text(p+.104f*n+.134f*Y,u,Y,.591f,"0"+id,White,.159f);
            Text(p+.103f*n-.364f*Y,u,Y,.147f,"HYDRO / 7",Yellow);
            for (int sign = -1; sign <= 1; sign+=2)
            {
                for (int i = -1; i <= 1; i+=2)
                {
                    var t = p+.77f*sign*u+.49f*i*Y;
                    Pipe(t+.093f*n,t+.135f*n,.03f,Zinc,6);
                }
                var spine = center+3.18f*n+sign*1.21f*u;
                Pipe(spine+.75f*Y,spine+Y*3.24f,.099f,Copper);
                Flange(spine+1.49f*Y,Y,.099f,Zinc,6);
                if (sign < 0)
                    Valve(spine+Y*1.81f+.26f*n,n,.24f,Red);
                else
                    Gauge(spine+Y*2.14f+.23f*n,n,.23f);
            }
            var lamp = center+3.54f*n+3.09f*Y;
            Block(lamp,.42f*u,.105f*Y,.084f*n,Coal);
            Block(lamp+.091f*n,.35f*u,.039f*Y,.014f*n,0x0C34E7BEu);
        }
        var line = center+Y*4.17f-outside*1.76f;
        Pipe(line,line+Y*.83f,.17f,Iron);
        Pipe(line+Y*.83f,line+Y*1.23f,.126f,0x0CFE992Eu);
        Pipe(line+Y*1.23f,line+Y*1.31f,.166f,Iron);
    }

    private void Gauge(Vector3 p, Vector3 n, float r)
    {
        var u = Vector3.Cross(Y,n);
        Pipe(p-n*r,p,r,Iron,24);
        Pipe(p,p+n*.013f,r*.84f,White,24);
        Ring(p+.014f*n,n,r*.92f,r*.088f,Zinc,24,6);
        for (int i = 0; i <= 24; i++)
        {
            float angle = (-.72f + i*.06f)*PI;
            var d = Sin(angle)*u + Cos(angle)*Y;
            Beam(p+.016f*n+d*r*(i%4==0 ? .56f : .68f),p+.016f*n+d*r*.78f,.009f,.009f,i>20?Red:Coal);
        }
        float t = Rand(-1.6f,1.3f);
        Beam(p+.024f*n,p+.024f*n+(Sin(t)*u+Cos(t)*Y)*r*.69f,.014f,.012f,Red);
        Pipe(p+n*.017f,p+n*.036f,r*.115f,Iron,10);
    }
}
