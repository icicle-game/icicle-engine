using System;
using System.Numerics;
using static System.MathF;
using static System.Numerics.Vector3;
using static Finish;

internal sealed partial class Station
{
    // Sweep a closed profile. Derivatives on the deformed surface keep the highlights
    // continuous across both the crown of a cushion and the bend of a casting.
    private void Loft(int rows, int sides, uint finish, Func<int, float, Vector3> section, bool close = false)
    {
        var first = (uint)Vertices.Count;
        for (int j = 0; j < rows; j++)
        for (int i = 0; i < sides; i++)
            Add(section(j, MathF.Tau * i / sides), Zero, finish);

        uint Index(int j, int i) => first + (uint)(j * sides + (i + sides) % sides);
        Vector3 At(int j, int i) => Vertices[(int)Index(j, i)].Position;
        for (int j = 0; j < rows; j++)
        {
            int next = close ? (j + 1) % rows : Math.Min(rows - 1, j + 1);
            int prev = close ? (j + rows - 1) % rows : Math.Max(0, j - 1);
            for (int i = 0; i < sides; i++)
            {
                var n = Normalize(Cross(At(j, i+1) - At(j, i-1), At(next, i) - At(prev, i)));
                int k = (int)Index(j, i);
                Vertices[k] = Vertices[k] with { Normal = n };
                if (j != next) Join(Index(j,i), Index(j,i+1), Index(next,i+1), Index(next,i));
            }
        }
        if (close) return;
        for (int i = 2; i < sides; i++)
        {
            Indices.Add(first); Indices.Add(Index(0,i)); Indices.Add(Index(0,i-1));
            Indices.Add(Index(rows-1,0)); Indices.Add(Index(rows-1,i-1)); Indices.Add(Index(rows-1,i));
        }
    }

    private static float RoundProfile(float t, float power) => CopySign(Pow(Abs(t), power), t);

    // A contoured pad with its local depth along the outward normal of the face.
    private void Pad(Vector3 origin, Vector3 right, Vector3 up, float depth, uint paint,
        Func<float,float,Vector3> contour, bool welt = false)
    {
        Vector3 normal = Cross(right,up);
        const int sides = 40;
        Vector3 Profile(float a, float r) =>
            origin + contour(RoundProfile(Cos(a),.54f)*r, RoundProfile(Sin(a),.54f)*r);
        Loft(17, sides, paint, (j,t) =>
        {
            float a = (PI*.5f) * (.995f * (j-8) / 8);
            return Profile(t, Pow(Cos(a),.48f)) + normal*(depth*RoundProfile(Sin(a),.76f));
        });
        if (!welt) return;
        Loft(sides, 6, 0x05798885, (j,t) =>
        {
            float a = MathF.Tau*j/sides;
            var tangent = Normalize(Profile(a+.005f,1)-Profile(a-.005f,1));
            return Profile(a,1) + .0033f*(normal*Cos(t) + Cross(tangent,normal)*Sin(t));
        }, true);
    }

    private void Seat(Vector3 p, float turn)
    {
        const uint textile = 0x0E405052, polymer = 0x05222B2D, casting = 0x03575E60;
        Vector3 u = X*Cos(turn)+Z*Sin(turn);
        Vector3 v = Z*Cos(turn)-X*Sin(turn);
        Vector3 Local(float x, float h, float z) => p + u*x + Y*h + v*z;

        for (int j = 0; j < 5; j++)
        {
            var r = u*Cos(j*MathF.Tau/5)+v*Sin(j*MathF.Tau/5);
            var side = Cross(r,Y);
            Loft(9, 12, casting, (k,t) =>
            {
                float f = k/8f;
                return p + r*(.043f+.318f*f) + Y*(.186f-.056f*f*f)
                    + side*((.047f-.022f*f)*RoundProfile(Sin(t),.65f))
                    + Y*((.023f-.007f*f)*RoundProfile(Cos(t),.65f));
            });
            var swivel = p+r*.354f;
            Pipe(swivel+Y*.078f,swivel+Y*.143f,.027f,polymer,16);
            var hub = swivel+Y*.038f-r*.021f;
            Pipe(hub-side*.012f,hub+side*.012f,.04f,Iron,16);
            for (int sign = -1; sign <= 1; sign += 2)
            {
                var wheel = hub+side*(sign*.021f);
                Pipe(wheel-side*.01f,wheel+side*.01f,.037f,Rubber,20);
                Pipe(wheel,wheel+side*(sign*.011f),.024f,casting,16);
                Pipe(wheel,wheel+side*(sign*.013f),.009f,Iron,12);
            }
        }
        Pipe(p+Y*.113f,p+Y*.211f,.066f,Iron,28);
        Pipe(p+Y*.19f,p+Y*.298f,.049f,polymer,24);
        Pipe(p+Y*.286f,p+Y*.431f,.028f,Nickel,24);
        Ring(p+Y*.292f,Y,.046f,.004f,Zinc,24);
        Pipe(p+Y*.36f,p+Y*.443f,.101f,Iron,32);
        Pipe(Local(.01f,.395f,0),Local(.275f,.374f,-.064f),.011f,Zinc);
        Pipe(Local(.225f,.378f,-.052f),Local(.312f,.37f,-.073f),.022f,polymer);
        Pipe(Local(-.113f,.377f,-.13f),Local(.113f,.377f,-.13f),.034f,Iron,20);
        Pipe(Local(0,.4f,-.086f),Local(0,.324f,-.186f),.039f,Rubber,20);

        Vector3 SeatShape(float a,float b) => u*(a*(.263f+.021f*b)) - v*(.269f*b)
            + Y*(.044f*a*a+.012f*b-.032f*Pow(Max(0,b),6));
        Pad(Local(0,.437f,0),u,-v,.032f,polymer,SeatShape);
        Pad(Local(0,.491f,0),u,-v,.057f,textile,SeatShape,true);
        Vector3 Back(float a,float b) => u*((.238f+.019f*b-.025f*Cos(4*b))*a)
            + Y*(b*.315f) + v*(.044f*b-.061f*a*a-.053f*Exp(-9*(b+.47f)*(b+.47f)));
        Pad(Local(0,.916f,.329f),-u,Y,.032f,polymer,(a,b)=>Back(-a,b));
        Pad(Local(0,.916f,.279f),-u,Y,.054f,textile,(a,b)=>Back(-a,b),true);

        for (int j = -1; j <= 1; j += 2)
        {
            // The two forks wrap under the seat and spread out to the shoulder blades.
            Loft(19, 12, casting, (k,t) =>
            {
                float f = k / 18f;
                float bend = Min(1, f * 2.7f) * (PI*.5f);
                var at = Local(j*(.058f+.094f*f*f), .397f+.665f*f*f, .104f+.273f*Sin(bend)+.012f*f);
                return at + u*(.028f*RoundProfile(Cos(t),.58f))
                    + (Y*Cos(bend)-v*Sin(bend))*(.023f*RoundProfile(Sin(t),.58f));
            });
            var cap = Local(j*.151f,1.056f,.382f);
            Pipe(cap-v*.055f,cap+v*.027f,.038f,Iron,20);
            Pipe(cap,cap+v*.03f,.012f,Nickel,6);
            var joint = Local(.312f*j,.591f,.051f);
            Pipe(Local(.16f*j,.439f,.051f),joint-Y*.102f,.026f,casting);
            Pipe(joint-Y*.113f,joint+Y*.071f,.029f,polymer,20);
            Pipe(joint+Y*.048f,joint+Y*.157f,.019f,Zinc,16);
            Pipe(joint-u*.033f,joint+u*.033f,.014f,Iron);
            Pad(joint+Y*.149f-v*.053f,u,-v,.029f,Rubber,
                (a,b)=>u*(a*.046f)-v*(b*.178f)+Y*(.015f*b*b+.006f*a*a));
            Pipe(Local(j*.068f,1.16f,.371f),Local(j*.068f,1.344f,.394f),.012f,Zinc);
        }
        Vector3 Neck(float a,float b) => u*(.181f*a)+Y*(.084f*b)-v*(.044f*a*a-.016f*b);
        Pad(Local(0,1.357f,.381f),-u,Y,.031f,polymer,(a,b)=>Neck(-a,b));
        Pad(Local(0,1.357f,.337f),-u,Y,.046f,textile,(a,b)=>Neck(-a,b),true);
    }
}
