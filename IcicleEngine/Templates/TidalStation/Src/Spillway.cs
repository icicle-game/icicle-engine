using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private void Reservoir()
    {
        // Concentrate tessellation at the docks, with an unbroken perimeter to the horizon.
        const int radius = 176, side = radius*2+1;
        static float Extent(int i)
        {
            float f = i/(float)radius;
            return f*(42+f*f*(93+970*Pow(f,12)));
        }
        uint start = (uint)Vertices.Count;
        for (int i = -radius; i <= radius; i++)
        for (int j = -radius; j <= radius; j++)
        {
            float x = Extent(i)-9, z = Extent(j)*1.29f-16;
            float bottom = Coast(x,z);
            float depth = Math.Clamp(-3.8f-bottom,0,14);
            Add(new(x,-3.8f,z),new(0,1,depth),Water);
            if (i == radius || j == radius) continue;
            uint k = start + (uint)((i+radius)*side+j+radius);
            Join(k,k+1,k+side+1,k+side);
        }
    }

    private void Jet(float x, int id)
    {
        const int segments = 64, across = 48;
        uint start = (uint)Vertices.Count;
        float reach = 12.86f + Sin(id*53.2f)*.58f;
        for (int k = 0; k <= segments; k++)
        for (int j = 0; j <= across; j++)
        {
            float t = k/(float)segments;
            float u = j*2f/across - 1;
            // Four crests per gate share vertices at their borders. Curl both banks
            // under the chute so a side view never looks through a paper-thin edge.
            float roll = Pow(Abs(u),16);
            float rib = Cos(4*PI*u+.14f*id);
            float z = -58.66f + t*(reach+1.45f+.42f*rib+.31f*Sin(id*91+u*3)-roll*.67f);
            float y = 3.21f-8.27f*t*t - 1.43f*roll + .075f*rib + .032f*Sin(17*u+id);
            var n = Vector3.Normalize(new(5.2f*Pow(u,15)+.2f*Sin(4*PI*u),1,16.54f*t/reach));
            var p = new Vector3(x + u*(3.65f+.16f*t*t-.41f*roll),y,z);
            Add(p,n,0x0DBFDDE2u);
            if (k == segments || j == across) continue;
            uint index = start+(uint)(k*(across+1)+j);
            Join(index,index+across+1,index+across+2,index+1);
        }
    }

    private void Spillway()
    {
        Railing(new(-24.76f,0,-62.78f),new(-24.76f,0,-.21f),Zinc);
        Railing(new(-24.76f,0,-.21f),new(-18.21f,0,-.21f));
        Railing(new(-18.21f,0,-.21f),new(-18.21f,0,.5f));
        Railing(new(-17.76f,0,.5f),new(-17.76f,0,8.71f));
        Railing(new(-24.76f,0,-62.78f),new(-14.31f,0,-62.78f));
        Railing(new(-14.31f,0,-62.78f),new(-14.31f,0,-54.31f));
        Railing(new(17.76f,0,.3f),new(17.76f,0,8.71f));
        Railing(new(17.76f,0,.3f),new(14.3f,0,.3f));
        Box(-24.71f,-3.21f,-31.5f,1.06f,4.5f,63,Stone);
        Box(-23.83f,.008f,-31.4f,.093f,.018f,62.2f,Yellow);
        Box(-16.52f,.008f,-31.4f,.094f,.018f,62.2f,Yellow);
        Box(-19.55f,.008f,-58.88f,7.19f,.014f,.107f,White);
        Text(new(-20.03f,.02f,-30.62f),X,-Z,.71f,"DOCK  4",White);
        Box(-13.77f,3.94f,-43.59f,.77f,.71f,3.38f,Navy);
        Box(-13.21f,3.74f,-43.59f,.44f,.29f,3.34f,Iron);
        Box(-13.2f,3.55f,-43.59f,.36f,.094f,1.74f,Bulb);
        Box(-13.77f,1.84f,-44.99f,.63f,3.69f,.19f,Yellow);
        Box(-13.77f,1.84f,-42.24f,.95f,3.69f,.19f,Yellow);
        Stripe(new(-13.44f,3.26f,-42.36f),new(-13.44f,3.26f,-44.94f),Y,.29f);
        Box(-13.38f,4.28f,-43.51f,.38f,.66f,3.71f,Ocean);
        Text(new(-13.17f,4.28f,-43.51f),-Z,Y,.3f,"DAM  /  04",White);
        Box(-14.04f,4.41f,-43,.24f,1.22f,6.74f,Navy);
        Text(new(-14.19f,4.36f,-43),Z,Y,.56f,"< FLOW",Yellow);
        for (int j = 0; j < 8; j++)
        {
            float z = -4-j*7.81f;
            Box(-24.31f,.58f,z,.55f,1.16f,.54f,Navy);
            Pipe(new(-24.31f,0,z),new(-24.31f,4.5f,z),.077f,Iron);
            Pipe(new(-24.31f,4.39f,z),new(-23.46f,4.39f,z),.061f,Iron);
            Box(-23.43f,4.37f,z,.56f,.21f,.33f,Yellow);
            Box(-23.43f,4.23f,z,.49f,.086f,.27f,Bulb);
            if (j<7)
                Cable(new(-24.31f,4.16f,z),new(-24.31f,4.16f,z-7.81f),.75f,.037f);
        }
        for (int i = 0; i < 3; i++)
        {
            float x = -15.1f, y = .75f+i*.86f;
            uint pipe = i==0 ? Red:Ocean;
            Pipe(new(x,y,-39.86f),new(x,y,-1.56f),.34f,pipe,24);
            foreach (int sign in new[] { -1, 1 })
            {
                float end = sign<0 ? -39.86f : -1.56f;
                Bend(new(x+.75f,y,end),-X,Z*sign,.75f,.34f,pipe);
                Pipe(new(x+.75f,y,end+sign*.75f),new(-13.79f,y,end+sign*.75f),.34f,pipe);
            }
            for (int j = 0; j < 6; j++)
                Flange(new(x,y,-2-j*6.55f),Z,.34f,Zinc,8);
        }
        for (int j = 0; j < 7; j++)
        {
            float z = -1.2f-j*6.29f;
            Box(-15.1f,1.63f,z,1.14f,2.86f,.22f,Iron);
            Box(-15.1f,.16f,z,1.48f,.32f,.67f,Stone);
        }
        for (int i=0; i<7; i++)
        {
            float x = -85+i*10;
            Box(x,3.2f,-58,2.48f,19.7f,12.67f,Stone);
            Box(x,2.45f,-51.71f,1.96f,16.33f,2.96f,Cement);
            Box(x,9.8f,-51.49f,2.67f,.76f,3.32f,Yellow);
            Box(x,13.67f,-57,3.44f,2.09f,6.14f,Ocean);
            Box(x,14.91f,-57,3.86f,.36f,6.49f,Zinc);
            Box(x,13.76f,-53.88f,2.98f,1.14f,.26f,Coal);
            Text(new(x,13.76f,-53.73f),X,Y,.62f,"0"+(i+1),White);
            if (i==6) break;
            x += 5;
            Box(x,7.46f,-59,8.4f,8.64f,1.32f,Navy);
            for (int j=0; j<5; j++)
                Box(x,3.85f+j*1.69f,-58.03f,8.29f,.24f,.64f,Zinc);
            for (int sign = -1; sign <=1; sign+=2)
            {
                Box(x+sign*3.61f,6.82f,-57.67f,.5f,12.14f,.81f,Red);
                Pipe(new(x+sign*1.91f,6.88f,-57.45f),new(x+sign*1.91f,13.66f,-57.45f),.18f,Zinc);
            }
            Jet(x,i);
        }
        Box(-55,12.29f,-56,64,.63f,7,Zinc);
        Railing(new(-85,12.61f,-52.58f),new(-25,12.61f,-52.58f));
        Box(-54,4.17f,-67,61,18.14f,4,Stone);
        Box(-55,12.6f,-60.03f,62.5f,.45f,1.37f,Yellow);
        Box(-57,2.6f,-61,65,3.73f,5,Stone);
        Pipe(new(-75,7.41f,-17),new(-13.84f,7.41f,-17),.75f,Ocean,28);
        Box(-45,6.47f,-17,63,.34f,3.41f,Navy);
        Railing(new(-75,6.63f,-15.4f),new(-14,6.63f,-15.4f));
        Railing(new(-75,6.63f,-18.61f),new(-14,6.63f,-18.61f));
        for (int i=0; i<=6; i++)
        {
            float x = -15-9.84f*i;
            if (i%2==1 || i==0)
            {
                Box(x,1.03f,-17,1.38f,10.51f,2.74f,Stone);
                Box(x,5.33f,-17,1.71f,.64f,3.37f,Iron);
            }
            Flange(new(x,7.41f,-17),X,.75f,Zinc,12);
            Box(x,6.67f,-17,1.76f,.51f,1.37f,Iron);
        }
        for (int i = 0; i < 30; i++)
        {
            float x = -14-2*i;
            foreach (int sign in new[] {-1,1})
            {
                float z=-17+sign*1.55f;
                Box(x-1,5.11f,z,2.05f,.15f,.21f,Red);
                Beam(new(x,5.11f,z),new(x-2,6.44f,z),.16f,.14f,Iron);
                Beam(new(x,6.44f,z),new(x-2,5.11f,z),.14f,.12f,Iron);
            }
        }
    }
}
