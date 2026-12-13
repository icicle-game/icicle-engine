using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private void Entrance()
    {
        Box(0,7.11f,.64f,15,.98f,.73f,Navy);
        Box(0,7.08f,1.052f,14.5f,1.31f,.11f,Coal);
        Text(new(.29f,7.1f,1.12f),X,Y,.83f,"TIDAL  STATION",White,.144f);
        for (int i = 0; i < 3; i++)
        {
            float x = -6.2f+i*.27f;
            Beam(new(x,6.72f,1.15f),new(x+.34f,7.5f,1.15f),.135f,.15f,Yellow);
        }
        Box(0,4.61f,1.13f,7.7f,.34f,2.5f,Ocean);
        Box(0,5.61f,.315f,15.85f,1.53f,.17f,Navy);
        for (int i=-12;i<=12;i++)
            Box(.284f*i,5.56f,.47f,.12f,1.37f,.17f,Zinc);
        for (int i=-1;i<=1;i++)
        {
            float x = i * 5;
            Beam(new(x,7.91f,.28f),new(x,8.13f,1.79f),.088f,.082f,Iron);
            Box(x,8.08f,1.79f,.72f,.2f,.27f,Navy);
            Box(x,8,1.68f,.64f,.091f,.17f,Bulb);
        }
        Box(0,4.66f,2.4f,7.85f,.18f,.16f,Zinc);
        Stripe(new(-3.74f,4.52f,2.49f),new(3.74f,4.52f,2.49f),Y,.17f);
        Box(0,4.36f,1.65f,2.4f,.14f,.26f,Navy);
        Box(0,4.28f,1.65f,2.27f,.05f,.21f,Bulb);
        Box(0,4.18f,.29f,5.12f,.47f,.46f,Iron);
        for (int i = 0; i < 6; i++)
            Box(0,4.02f+i*.079f,.525f,5.09f,.049f,.06f,Zinc);
        foreach (int side in new[] {-1,1})
        {
            Box(2.6f*side,2.23f,.41f,.33f,4.46f,.52f,Iron);
            Box(2.63f*side,2.23f,.72f,.19f,4.42f,.11f,Yellow);
            Box(3.16f*side,2.25f,.52f,.62f,4.5f,.53f,Navy);
            Box(3.16f*side,2.73f,.79f,.39f,.28f,.16f,Coal);
            Box(3.16f*side,2.73f,.9f,.24f,.16f,.08f,Green);
            Beam(new(side*3.4f,4.63f,2.3f),new(side*3.4f,6.5f,.35f),.074f,.074f,Iron);
            Box(side*3.19f,1.45f,.82f,.45f,.74f,.12f,Zinc);
            Box(side*3.19f,1.52f,.89f,.37f,.25f,.02f,Coal);
            Text(new(side*3.19f,1.52f,.91f),X,Y,.108f,"07",Ice);
            Box(side*10.91f,2.13f,.344f,3.1f,2.54f,.18f,Iron);
            for (int i = 0; i < 18; i++)
                Box(side*10.91f,1+i*.133f,.51f,2.93f,.063f,.23f,Zinc);
            Box(side*10.91f,2.21f,.64f,.17f,2.53f,.14f,Navy);
            Box(side*8.48f,2.32f,.41f,.31f,4.64f,.26f,Ocean);
            for (int j = 0; j < 3; j++)
            {
                float x = side*(13.03f+j*.28f);
                Pipe(new(x,0,.62f),new(x,14.82f,.62f),.117f,j == 0 ? Red : Iron);
                for (int i = 0; i < 6; i++)
                    Pipe(new(x,.5f+i*2.65f,.62f),new(x,.57f+i*2.65f,.62f),.137f,Zinc,12,false);
            }
            for (int i = 0; i < 5; i++)
                Box(side*13.29f,.6f+i*3.12f,.43f,1.23f,.1f,.39f,Zinc);
            Box(side*11f,5.87f,.39f,5.65f,1.15f,.32f,Ocean);
            Text(new(side*11f,5.88f,.57f),X,Y,.46f,side < 0 ? "WEST  04" : "INTAKE  B",White);
            for (int i = 0; i <= 7; i++)
            {
                float x = side*i*2;
                Box(x,10,.29f,.12f,6.48f,.23f,Iron);
                Box(x,10,.41f,.04f,6.52f,.04f,Zinc);
            }
            Box(side*11,10.11f,.31f,2.8f,6.63f,.44f,Ocean);
            Text(new(side*11,10.26f,.55f),X,Y,2.27f,side < 0 ? "0" : "7",White,.19f);
            for (int j = 0; j < 6; j++)
                Box(11*side,7.07f+.146f*j,.56f,2.7f,.06f,.04f,Coal);
        }
        for (int i = 0; i <= 6; i++)
            Box(0,6.76f+i*1.083f,.12f,27.9f,.096f,.26f,Navy);
        Railing(new(-13.6f,15.34f,-.25f),new(13.6f,15.34f,-.25f),Zinc);
        for (int i = -1; i <= 1; i++)
        {
            float x = i*8;
            Box(x,16.18f,-5,5,1.68f,6,Zinc);
            Box(x,16.24f,-1.93f,4.52f,1.33f,.22f,Iron);
            for (int j = 0; j < 9; j++)
                Box(x,15.68f+.14f*j,-1.73f,4.56f,.046f,.23f,Zinc);
        }
        for (int i = 0; i < 2; i++)
        {
            float x = i == 0 ? 9.5f : -7.9f;
            float h = i == 0 ? 24.6f : 21;
            Pipe(new(x,15,-9),new(x,h,-9),.082f,Nickel);
            Pipe(new(x,h,-9),new(x,h+.24f,-9),.118f,Alarm);
            for (int j = 0; j < 5; j++)
            {
                Pipe(new(x-.79f,h-1-j*.44f,-9),new(x+.79f,h-1-j*.44f,-9),.026f,Iron,8);
            }
            for (int s = -1; s <= 1; s+=2)
                Cable(new(x,h-1.83f,-9),new(x+4*s,15.4f,-9),.05f,.016f);
        }
        Text(new(-5.94f,2.57f,.35f),X,Y,1.63f,"G07",0x043A4848,.17f);
        Box(-5.86f,1.33f,.36f,4.4f,.31f,.05f,Yellow);
        Text(new(-5.86f,1.33f,.39f),X,Y,.18f,"GENERATION HALL",Coal);
        Box(5.86f,2.2f,.35f,3.6f,1.14f,.14f,Ocean);
        Text(new(5.86f,2.4f,.44f),X,Y,.31f,"ACCESS",White);
        Text(new(5.86f,1.97f,.44f),X,Y,.27f,"< 02  /  03",White);
        Cable(new(-13,6.26f,.82f),new(-6,6.28f,.82f),1.85f,.032f);
        Cable(new(-13,6.26f,.82f),new(-6,6.28f,.82f),1.67f,.026f);
    }

    private void Bridge()
    {
        for (int j = 0; j < 6; j++)
        {
            float z = 9.4f + 5.67f*j;
            Box(0,-2.45f,z,8.67f,3.74f,.83f,Stone);
            Box(0,-.89f,z,10.74f,.58f,1.22f,Iron);
            Box(0,.009f,z,6.89f,.014f,.18f,Iron);
            Box(0,.017f,z,6.87f,.009f,.064f,Rubber);
            for (int k = 0; k < 20; k++)
            {
                Box(-3.29f+k*.34f,.022f,z+.063f,.043f,.012f,.033f,Zinc);
                Box(-3.29f+k*.34f,.022f,z-.063f,.043f,.012f,.033f,Zinc);
            }
        }
        Stripe(new(-2.97f,.019f,9.95f),new(2.97f,.019f,9.95f),-Z,.42f);
        Text(new(0,.022f,12.55f),X,-Z,1.01f,"SLOW",White,.175f);
        Text(new(0,.022f,24.2f),X,-Z,.79f,"T - 07",White,.175f);
        foreach (int side in new[] {-1,1})
        {
            float x = side*3.53f;
            for (int i = 0; i <= 15; i++)
            {
                float z = 9+i*29f/15;
                Box(x,.29f,z,.17f,.26f,.18f,Iron);
                Box(x,.89f,z,.15f,.16f,.12f,i%3==0?White:Navy);
                Box(x,1.175f,z,.11f,.17f,.11f,Yellow);
                if (i%3==0) Box(x,.89f,z+.072f,.114f,.096f,.03f,Bulb);
            }
            float xPipe = 4.58f*side;
            Pipe(new(xPipe,.03f,5),new(xPipe,.03f,43),.62f,side < 0 ? Ocean : Red,32);
            for (int j = 0; j < 6; j++)
            {
                float z = 9.4f + 5.67f*j;
                Flange(new(xPipe,.03f,z),Z,.62f,Zinc,12);
                Box(xPipe,-.35f,z+.41f,.86f,.65f,.22f,Iron);
            }
            for (int j = 0; j < 4; j++)
            {
                float z = 9.4f + 9.45f*j;
                float px = side*3.56f;
                if (j==0) continue;
                Box(px,.39f,z,.45f,.78f,.45f,Navy);
                Box(px,.61f,z,.48f,.14f,.48f,Yellow);
                Pipe(new(px,0,z),new(px,5.45f,z),.085f,Zinc);
                Pipe(new(px,5.45f,z),new(px-side*(j==0?.36f:.9f),5.72f,z),.073f,Iron);
                Box(px-side*(j==0?.43f:1.15f),5.7f,z,.85f,.186f,.35f,Navy);
                Box(px-side*(j==0?.43f:1.15f),5.598f,z,.74f,.044f,.285f,Bulb);
                Box(px,4.83f,z,.75f,.098f,.128f,Iron);
                for (int wi = -1; wi<=1; wi+=2)
                {
                    float lx = px+wi*.32f;
                    Pipe(new(lx,4.83f,z),new(lx,5.07f,z),.063f,Rubber);
                    if (j < 3)
                        Cable(new(lx,5,z),new(lx,5,z+9.45f),wi > 0 ? .62f : .8f,.022f);
                    else Cable(new(lx,5,z),new(lx,0,z+3.2f),1.13f,.022f);
                }
            }
            Railing(new(side*5.54f,0,8.72f),new(side*17.72f,0,8.72f));
            Railing(new(side*5.54f,0,38.27f),new(side*14.73f,0,38.27f));
            Railing(new(side*14.73f,0,38.27f),new(side*14.73f,0,45.62f));
            Railing(new(side*14.73f,0,45.62f),new(0,0,45.62f));
            var elbow = new Vector3(xPipe,1.36f,5);
            Bend(elbow,-Y,-Z,1.33f,.62f,side < 0 ? Ocean : Red,24);
            Pipe(elbow-1.33f*Z,elbow-1.33f*Z+3*Y,.62f,side < 0 ? Ocean : Red,28);
            Bend(elbow+3*Y-2.55f*Z,Z,Y,1.22f,.62f,side < 0 ? Ocean : Red,24);
            Pipe(new(xPipe,5.58f,2.45f),new(xPipe,5.58f,.72f),.62f,side < 0 ? Ocean : Red,28);
            Flange(new(xPipe,2.07f,3.67f),Y,.62f,Zinc,12);
            Valve(new(xPipe,1.76f,4.54f),Z,.345f,Red);
        }
    }
}
