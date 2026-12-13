using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private void Seat(Vector3 p, float turn)
    {
        Vector3 u = X*Cos(turn)+Z*Sin(turn);
        Vector3 v = Z*Cos(turn)-X*Sin(turn);
        for (int j=0; j<5; j++)
        {
            var r = u*Cos(j*Tau/5)+v*Sin(j*Tau/5);
            Beam(p+Y*.19f,p+r*.38f+Y*.124f,.054f,.048f,Zinc);
            var point = p+Y*.063f+r*.392f;
            var axis = Vector3.Cross(r,Y);
            Pipe(point-axis*.044f,point+axis*.044f,.064f,Rubber);
            Pipe(point-axis*.049f,point+axis*.049f,.022f,Zinc);
        }
        Pipe(p+Y*.134f,p+Y*.326f,.073f,Iron);
        Pipe(p+Y*.166f,p+Y*.536f,.047f,Nickel);
        Block(p+Y*.517f,u*.291f,Y*.059f,v*.28f,Navy);
        Block(p+Y*.589f,u*.287f,Y*.038f,v*.272f,0x05333533);
        for (int i=0; i<5; i++)
            Block(p+Y*(.76f+.101f*i)+v*(.271f+.014f*i),u*(.254f-.007f*Abs(i-2)),Y*.049f,v*.048f,0x05242B2D);
        var back = p+v*.346f+Y*.892f;
        Block(back,u*.279f,(Y+.14f*v)*.337f,v*.027f,Navy);
        Block(back+v*.049f,u*.096f,Y*.366f,v*.036f,Iron);
        for (int j=-1;j<=1;j+=2)
        {
            var joint = p+u*(.309f*j)+v*.109f;
            Pipe(joint+Y*.507f,joint+Y*.81f,.026f,Zinc);
            Block(joint+Y*.81f-v*.096f,u*.038f,Y*.029f,v*.212f,Rubber);
        }
    }

    private void Operations()
    {
        Seat(Layout.Seats[0],.18f);
        Seat(Layout.Seats[1],-.24f);
        Seat(Layout.Seats[2],.52f);
        foreach (var p in Layout.Carts) Cart(p);
        for (int i=0; i<Layout.Cabinets.Length; i++)
            Cabinet(Layout.Cabinets[i],i<3?Ocean:Navy,i+1);
        for (int i = 0; i < 4; i++)
        {
            float x = -5.76f+3.1f*i;
            float z = -77.91f;
            Drum(x,z,1.134f,1.313f,.078f,White,18);
            Drum(x,z,1.311f,1.319f,.068f,0x0524110C,18);
            Ring(new(x+.092f,1.225f,z),Z,.059f,.012f,White,14,5);
        }
        for (int i=0; i<4; i++)
        {
            float x = -2.94f+i*1.94f;
            var p = new Vector3(x,1.111f,-78.91f);
            for (int j=0; j<3; j++)
            {
                Cable(p+X*(j*.06f),p+X*(.68f+.057f*j)+Y*.602f,1.69f,.02f);
            }
        }
        for (int i=0; i<7; i++)
        {
            float x = -8.14f+2.7f*i;
            Box(x,.005f,-71.3f,2.68f,.012f,1.88f,Navy);
            for (int j=0; j<16; j++)
                Box(x,.014f,-72.1f+j*.108f,2.64f,.008f,.033f,Iron);
        }
    }

    private void Cabinet(Vector3 p, uint color, int number)
    {
        var x=p.X; var z=p.Z;
        Box(x,.11f,z,1.32f,.22f,.79f,Iron);
        Box(x,1.25f,z,1.23f,2.11f,.72f,color);
        Box(x,2.33f,z,1.294f,.091f,.78f,Zinc);
        foreach (int j in new[] { -1,1 })
        {
            float dx=x+.31f*j;
            Box(dx,1.25f,z+.37f,.598f,2.04f,.051f,Navy);
            Box(dx,1.25f,z+.41f,.563f,1.997f,.041f,color);
            for (int k=0;k<5;k++)
            {
                Box(dx,1.99f+.048f*k,z+.441f,.391f,.021f,.04f,Iron);
                Box(dx,.46f+.048f*k,z+.441f,.391f,.021f,.04f,Iron);
            }
            Box(x+.113f*j,1.28f,z+.449f,.067f,.193f,.04f,Iron);
            Pipe(new(x+.113f*j,1.19f,z+.49f),new(x+.113f*j,1.36f,z+.49f),.021f,Nickel,8);
        }
        Box(x-.32f,1.77f,z+.448f,.357f,.167f,.033f,Yellow);
        Text(new(x-.32f,1.77f,z+.47f),X,Y,.095f,"E"+number,Coal);
    }

    private void Cart(Vector3 p)
    {
        foreach (int x in new[] {-1,1})
        foreach (int z in new[] {-1,1})
        {
            var hub = p+X*(.424f*x)+Z*(.276f*z)+Y*.093f;
            Pipe(hub-Z*.045f,hub+Z*.045f,.089f,Rubber,16);
            Pipe(hub-Z*.05f,hub+Z*.05f,.051f,Zinc);
            Box(hub.X,.19f,hub.Z,.126f,.069f,.119f,Iron);
        }
        Box(p.X,.602f,p.Z,1.12f,.781f,.735f,Red);
        Box(p.X,1,p.Z,1.16f,.071f,.755f,Iron);
        for (int j=0; j<5; j++)
        {
            float y=.325f+j*.133f;
            Box(p.X,y,p.Z+.368f,1.036f,.12f,.054f,Navy);
            Box(p.X,y,p.Z+.398f,.989f,.105f,.044f,Red);
            Box(p.X,y+.024f,p.Z+.439f,.685f,.036f,.058f,Zinc);
        }
        for (int j=0;j<3;j++)
        {
            var a = p+new Vector3(.22f+j*.079f,1.064f,-.13f);
            Pipe(a,a+Z*.3f,.021f,Zinc,9);
            Pipe(a,a+Z*.12f,.028f,Rubber,10);
        }
        Box(p.X-.26f,1.06f,p.Z-.12f,.392f,.041f,.277f,White);
        Box(p.X-.26f,1.084f,p.Z-.12f,.3f,.009f,.027f,Navy);
    }
}
