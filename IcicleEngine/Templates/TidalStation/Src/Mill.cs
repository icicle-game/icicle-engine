using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private void Mill()
    {
        foreach (int side in new[] { -1,1 })
        {
            float x = 13.64f * side;
            for (int j = 0; j < 54; j++)
            {
                Box(x,7.94f,-.5f-j,.096f,8.72f,.051f,Iron);
                if (j%6==0)
                {
                    Box(x,7.94f,-j,.42f,9,.24f,Iron);
                    Box(x-.35f*side,5.27f,-j,.91f,.42f,.81f,Navy);
                    Box(x-.35f*side,4.9f,-j,.68f,.3f,.49f,Iron);
                    Beam(new(side*10.68f,4.79f,-j),new(side*13.43f,2.8f,-j),.135f,.15f,Zinc);
                    Box(x-.2f*side,8.4f,-j,1.24f,1.49f,.25f,Navy);
                    Box(x-1.15f*side,5.06f,-j,3.4f,.25f,.32f,Iron);
                }
            }
            for (int j = 0; j < 7; j++)
                Box(x,3.88f+1.36f*j,-27,.136f,.065f,54,Zinc);
            for (int j = 0; j < 5; j++)
            {
                float y = 5.49f + .177f*j;
                Pipe(new(x-side*.49f,y,-.31f),new(x-side*.49f,y,-53.83f),.07f,j%2==0 ? Copper : Iron,10);
            }
            Box(11.86f*side,5.24f,-27,2.93f,.24f,53.5f,Navy);
            Box(10.46f*side,5.27f,-27,.08f,.26f,53.46f,Yellow);
            Railing(new(10.47f*side,5.36f,-.3f),new(10.47f*side,5.36f,-53.72f));
            Box(11.81f*side,9.24f,-27,.31f,.88f,53.46f,Iron);
            Box(11.81f*side,9.65f,-27,.84f,.106f,53.41f,Zinc);
            Box(11.81f*side,8.82f,-27,.84f,.106f,53.41f,Zinc);
            Box(11.81f*side,9.78f,-27,.093f,.164f,53.46f,Nickel);
            for (int j = 0; j < 9; j++)
            {
                float z = -3-j*6;
                Box(side*12.3f,4.91f,z,.27f,.2f,2.4f,Iron);
                Box(side*12.3f,4.77f,z,.18f,.091f,2.26f,Ice);
                if (side > 0 || z != -45)
                {
                    Box(side*13.47f,2.41f,z,.36f,1.21f,3.7f,Navy);
                    for (int i = 0; i < 10; i++)
                        Box(side*13.2f,1.91f+i*.108f,z,.15f,.042f,3.21f,Zinc);
                }
                Cable(new(side*10.36f,5.23f,z+3),new(side*10.36f,5.23f,z-3),Rand(.22f,.81f),.035f);
                Cable(new(side*10.28f,5.23f,z+3),new(side*10.28f,5.23f,z-3),Rand(.18f,.71f),.031f);
            }
            Box(side*2.17f,.005f,-27,.072f,.012f,52,Yellow);
            Box(side*2.02f,.006f,-27,.05f,.012f,52,White);
            for (int i = 0; i < 9; i++)
            {
                float z = -3.8f-i*5.76f;
                Box(side*1.86f,.005f,z,.11f,.012f,1.06f,Yellow);
            }
            Box(side*7.52f,13.9f,-27,.13f,1.5f,53.84f,Iron);
            for (int k = 0; k < 3; k++)
                Pipe(new(side*(3.21f+k*.52f),11.8f,0),new(side*(3.21f+k*.52f),11.8f,-54),.19f,k == 0 ? Red : Zinc,16);
            for (int k = 0; k < 9; k++)
            {
                float z = -6*k;
                Box(side*3.72f,11.53f,z,1.97f,.096f,.16f,Zinc);
                Box(side*3,12.18f,z,.074f,1.33f,.081f,Iron);
                Box(side*4.4f,12.18f,z,.074f,1.33f,.081f,Iron);
            }
        }
        for (int i = 0; i < 6; i++)
        {
            float z = -4 - i*9;
            if (i == 1) continue;
            Pipe(new(0,8.49f,z),new(0,14.6f,z),.041f,Iron,8);
            Box(0,8.47f,z,.64f,.31f,.64f,Coal);
            Drum(0,z,8.21f,8.36f,.51f,Zinc,18);
            Drum(0,z,8.141f,8.215f,.425f,Ice,18);
        }
        for (int i = 0; i < 2; i++)
        {
            float z = -14.5f-i*24;
            var c = i==0?Yellow:Red;
            foreach (int sign in new[] {-1,1})
            {
                Box(0,10.46f,z+sign,24.7f,1.23f,.66f,c);
                Box(0,9.9f,z+sign,24.9f,.15f,.94f,Iron);
                Box(0,11.06f,z+sign,24.9f,.15f,.94f,Iron);
                for (int k = -9; k<=9; k++)
                {
                    if (Abs(k) < 3) continue;
                    Box(k*1.21f,10.46f,z+sign*1.33f,.13f,1.04f,.188f,c);
                }
                Box(sign*11.81f,10.04f,z,1.21f,.52f,4.61f,Iron);
                Railing(new(-11.82f,11.13f,z+sign*1.34f),new(11.82f,11.13f,z+sign*1.34f),c,.83f);
            }
            Text(new(0,10.5f,z+1.35f),X,Y,.51f,"BRIDGE   40 T",Coal,.156f);
            var trolley = i == 0 ? -3.3f : 7.1f;
            Box(trolley,10.1f,z,2.81f,1.03f,1.82f,Navy);
            Box(trolley,9.74f,z,3.04f,.42f,2.69f,Coal);
            Box(trolley,9.51f,z,2.86f,.13f,2.58f,Yellow);
            var p = new Vector3(trolley,9.31f,z);
            Pipe(p-X*1.13f,p+X*1.13f,.32f,Iron,24);
            for (int j = 0; j < 21; j++)
                Ring(p+X*(j-10)*.091f,X,.325f,.033f,Zinc,16,5);
            float y = i==0 ? 5.75f : 6.4f;
            for (int k = 0; k < 6; k++)
            {
                var off = X*(k-2.5f)*.29f;
                Pipe(p+off,new Vector3(trolley,y,z)+off*.49f,.021f,Iron,6,false);
            }
            Box(trolley,y,z,1.23f,.65f,.64f,Yellow);
            Stripe(new(trolley-.61f,y,z+.33f),new(trolley+.61f,y,z+.33f),Y,.54f);
            Pipe(new(trolley,y,z),new(trolley,y-.69f,z),.12f,Iron);
            Ring(new(trolley,y-.85f,z),Z,.32f,.092f,Iron);
            Cable(new(-11.78f,9.85f,z),new(trolley,9.85f,z),1.39f,.04f);
        }
        for (int i = 0; i < 3; i++)
        {
            float z = -17-14*i;
            Box(0,.011f,z,25,.013f,.46f,Coal);
            Box(0,.023f,z+.19f,24.98f,.015f,.058f,Zinc);
            Box(0,.023f,z-.19f,24.98f,.015f,.058f,Zinc);
            for (int j = -92; j<=92; j++)
                Box(j*.134f,.02f,z,.066f,.012f,.318f,Iron);
        }
        Box(0,5.67f,-53.65f,9.18f,1.33f,.33f,Ocean);
        Text(new(0,5.64f,-53.46f),X,Y,.62f,"CONTROL ROOM",White);
        Stripe(new(-2.7f,4.66f,-53.57f),new(2.7f,4.66f,-53.57f),Y,.27f);
    }
}
