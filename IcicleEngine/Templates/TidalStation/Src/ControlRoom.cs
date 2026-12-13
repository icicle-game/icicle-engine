using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private void Passage()
    {
        Box(0,4.99f,-68,5.2f,1.96f,.51f,Stone);
        for (int i=0;i<=7;i++)
        {
            float z = -54-2*i;
            Box(0,4.24f,z,4.91f,.21f,.23f,Iron);
            Box(0,4.12f,z,4.74f,.074f,.27f,Zinc);
            if (i%2==0)
            {
                Box(0,3.91f,z,1.93f,.24f,.5f,Coal);
                Box(0,3.78f,z,1.78f,.05f,.39f,Bulb);
                for (int j = -4; j<=4; j++) Box(.17f*j,3.75f,z,.018f,.028f,.42f,Iron);
                Box(0,.009f,z,4.52f,.014f,.29f,Iron);
                for (int j=-20;j<=20;j++) Box(j*.108f,.019f,z,.056f,.014f,.2f,Coal);
            }
            foreach (int sign in new[] {-1,1})
            {
                float x = sign*2.37f;
                Box(x,2.02f,z,.21f,4.14f,.24f,Navy);
                Box(x-sign*.39f,3.32f,z,.91f,.125f,.16f,Zinc);
                Beam(new(x,2.56f,z),new(x-.92f*sign,3.33f,z),.084f,.084f,Navy);
                if (i%2==0)
                {
                    Box(x-sign*.13f,1.51f,z,.19f,1.16f,.29f,Iron);
                    Box(x-sign*.24f,1.51f,z,.052f,1.09f,.16f,Ice);
                    for (int j = 0; j < 3; j++)
                        Box(x-sign*.19f,1.03f+j*.49f,z,.17f,.039f,.19f,Navy);
                }
                Box(x-sign*.07f,.27f,z,.34f,.52f,.42f,Yellow);
            }
        }
        foreach (int side in new[] {-1,1})
        {
            for (int i = 0; i < 3; i++)
            {
                float x = side * (2.18f-i*.34f);
                Pipe(new(x,3.61f,-68),new(x,3.61f,-54),.143f,i==1 ? Red : Zinc,16);
                for (int k = 0; k < 5; k++) Flange(new(x,3.61f,-54.72f-k*3.01f),Z,.143f,Iron,6);
            }
            float axis = side*2.29f;
            Box(axis,.34f,-61,.34f,.44f,13.87f,Iron);
            Box(axis,.61f,-61,.39f,.074f,13.87f,Yellow);
            Box(side*1.56f,.007f,-61,.048f,.014f,13.89f,White);
            for (int j=0;j<4;j++)
                Pipe(new(axis,.79f+j*.136f,-68),new(axis,.79f+j*.136f,-54),.056f,j==0 ? Red : Copper);
            for (int j = 0; j < 3; j++)
            {
                var p = new Vector3(side*2.306f,2,-57-j*4);
                Block(p,.15f*X,.72f*Y,.78f*Z,Ocean);
                Block(p-X*side*.15f,.03f*X,.63f*Y,.68f*Z,Navy);
                for (int k = 0; k < 10; k++) Box(side*2.102f,1.57f+.07f*k,p.Z,.044f,.03f,1.06f,Iron);
                Text(p-X*side*.201f+Y*.427f,Z*side,Y,.165f,"H-0"+(j+1),White);
            }
        }
        Box(0,3.28f,-66.7f,2.45f,.54f,.22f,Ocean);
        Text(new(0,3.28f,-66.57f),X,Y,.22f,"CONTROL  07",White);
        Pipe(new(-1,3.44f,-66.7f),new(-1,4.35f,-66.7f),.026f,Iron);
        Pipe(new(1,3.44f,-66.7f),new(1,4.35f,-66.7f),.026f,Iron);
    }

    private void ControlRoom()
    {
        for (int i = -5; i<=5; i++)
        {
            float x = 1.91f*i;
            Box(x,3.61f,-83.77f,.141f,4.21f,.24f,Zinc);
            Box(x,4.96f,-83.71f,1.88f,.108f,.21f,Navy);
            Box(x,5.46f,-83.7f,1.8f,.75f,.112f,0x04334042);
            for (int j = 0; j < 4; j++)
                Box(x,4.87f-.093f*j,-83.52f,1.83f,.026f,.22f,Zinc);
            Box(x,2.05f,-83.64f,1.89f,.12f,.56f,Nickel);
            Box(x,1.24f,-83.68f,1.81f,1.08f,.31f,Navy);
        }
        for (int side = -1; side<=1; side+=2)
        {
            for (int i=0; i<10; i++)
            {
                float z=-69.37f-i*1.39f, x=side*9.07f;
                Box(x,1.74f,z,1.24f,3.47f,1.37f,Navy);
                Box(x-side*.62f,1.72f,z,.07f,3.26f,1.19f,Iron);
                for (int j=0; j<13; j++)
                {
                    float y = .46f+.217f*j;
                    Box(x-side*.67f,y,z,.07f,.184f,1.067f,Coal);
                    Box(x-side*.72f,y,z+side*.29f,.04f,.052f,.32f,Zinc);
                    if (j==10 || j==6)
                        Box(x-side*.719f,y,z-side*.31f,.024f,.036f,.144f,(i+j)%3==0?Green:Bulb);
                }
                Pipe(new(x,3.53f,z),new(x,5.86f,z),.133f,Iron);
            }
            Box(8.07f*side,4.74f,-76,.45f,.64f,15.61f,Navy);
            Box(8.07f*side,4.39f,-76,.091f,.05f,15.61f,Ice);
            Box(5.47f*side,3.32f,-68.29f,5.48f,2.7f,.42f,Coal);
            Box(5.47f*side,3.32f,-68.54f,5.14f,2.43f,.12f,0x04112A2D);
            Text(new(5.47f*side,4.03f,-68.62f),-X,Y,.29f,side<0?"GRID / 007":"PUMP / 003",Ice);
            for (int k=0;k<22;k++)
            {
                float h=Rand(.23f,1.35f);
                Box(5.47f*side-2.2f+.208f*k,2.32f+.5f*h,-68.619f,.137f,h,.024f,k%5==0?Bulb:Green);
            }
        }
        for (int i = 0; i < 6; i++)
        {
            float x = -5+i*2;
            Box(x,.52f,-78,1.965f,1.04f,2.13f,Ocean);
            Box(x,1.06f,-78.027f,1.98f,.095f,2.27f,Nickel);
            Pipe(new(x-.99f,1.06f,-76.893f),new(x+.99f,1.06f,-76.893f),.0475f,Nickel,24);
            Box(x,.18f,-76.878f,1.81f,.093f,.035f,Iron);
            for (int j = 0; j < 24; j++)
                Box(x-.754f+j*.0655f,.31f,-76.888f,.039f,.085f,.012f,Rubber);
            Box(x+.675f,.596f,-76.884f,.309f,.118f,.023f,Iron);
            Text(new(x+.675f,.596f,-76.87f),X,Y,.061f,"CS  0"+(i+1),Nickel);
            foreach (int side in new[] {-1,1})
            {
                for (int j=0; j<3; j++)
                {
                    var screw = new Vector3(x+side*.887f,.188f+j*.378f,-76.894f);
                    Pipe(screw,screw+Z*.011f,.012f,Zinc,6);
                }
                Pipe(new(x+side*.918f,1.17f,-78.123f),new(x+side*.918f,2.197f,-78.123f),.019f,Zinc);
            }
            Box(x,.56f,-76.93f,1.87f,.86f,.074f,Navy);
            Box(x,.83f,-76.88f,1.46f,.131f,.08f,Iron);
            Box(x,.83f,-76.835f,1.09f,.028f,.016f,Ice);
            Box(x,1.64f,-78.44f,1.97f,1.28f,.57f,Navy);
            Box(x,2.29f,-78.44f,1.98f,.085f,.64f,Iron);
            Box(x-.21f,1.72f,-78.128f,1.38f,.86f,.095f,Rubber);
            Box(x-.21f,1.72f,-78.073f,1.29f,.782f,.016f,0x0B29525B);
            Text(new(x-.23f,2.2f,-78.106f),X,Y,.085f,"CHANNEL  0"+(i+1),White);
            for (int j=0; j < 2; j++)
                Gauge(new(x+.733f,1.516f+j*.423f,-78.071f),Z,.162f);
            Box(x-.21f,1.146f,-77.39f,1.16f,.068f,.52f,Rubber);
            for (int j=0;j<12;j++)
            for (int k=0;k<5;k++)
            {
                float a = x-.727f+j*.093f, z = -77.208f-.092f*k;
                Box(a,1.189f,z,.077f,.035f,.069f,j==11 ? (k==3 ? Yellow:Navy) : Iron);
            }
            for (int j=0;j<4;j++)
            {
                float a=x+.492f+j*.114f;
                Box(a,1.136f,-77.487f,.086f,.059f,.17f,j==1?Bulb:Red);
                Drum(a,-77.754f,1.105f,1.124f,.054f,Zinc,24);
                Drum(a,-77.754f,1.12f,1.226f,.04f,Coal,24);
                Ring(new(a,1.213f,-77.754f),Y,.04f,.004f,Nickel,24,6);
                for (int k=0; k<16; k++)
                {
                    float angle = k*Tau/16;
                    var knob = new Vector3(a+.041f*Cos(angle),1.141f,-77.754f+.041f*Sin(angle));
                    Pipe(knob,knob+Y*.062f,.004f,Iron,5,false);
                }
                Box(a,1.232f,-77.754f,.014f,.016f,.054f,White);
                Box(a,1.145f,-77.1f,.083f,.072f,.094f,j%3==0?Green:Navy);
            }
            for (int j=0;j<8;j++)
                Box(x-.77f+j*.21f,1.14f,-77.937f,.146f,.078f,.051f,Rand()<.31f?Green:Iron);
        }
        for (int i = 0; i <= 6; i++)
        {
            float x = i*3-9;
            Box(x,5.68f,-76,.144f,.24f,16,Iron);
            for (int j = 0; j < 3; j++)
            {
                float z=-70-j*5;
                Box(x,5.52f,z,.61f,.22f,2.6f,Navy);
                Box(x,5.39f,z,.44f,.068f,2.46f,Ice);
            }
        }
    }
}
