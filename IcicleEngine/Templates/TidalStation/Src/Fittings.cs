using System;
using System.Numerics;
using static System.MathF;
using static Finish;

internal sealed partial class Station
{
    private static readonly Vector3 X = Vector3.UnitX, Y = Vector3.UnitY, Z = Vector3.UnitZ;

    // Strokes on a six-by-ten drafting grid, in the plane of the sign.
    private static string Glyph(char c) => c switch
    {
        'A' => "003A60 1454", 'B' => "000A5A696655056460511000", 'C' => "68695A1A090110506162",
        'D' => "000A4A68624000", 'E' => "6A0A000060 0555", 'F' => "6A0A00 0555",
        'G' => "68695A1A09011050616434", 'H' => "000A 606A 0565", 'I' => "1A5A 3A30 1050",
        'J' => "1A6A6250100102", 'K' => "000A 6A03 2560", 'L' => "0A0060",
        'M' => "000A346A60", 'N' => "000A606A", 'O' or '0' => "105061695A1A090110",
        'P' => "000A5A69655404", 'Q' => "105061695A1A090110 3360", 'R' => "000A5A69655404 3460",
        'S' => "68695A1A09061555646150100102", 'T' => "0A6A 3A30", 'U' => "0A011050616A",
        'V' => "0A306A", 'W' => "0A1036506A", 'X' => "0A60 006A", 'Y' => "0A356A 3530",
        'Z' => "0A6A0060", '1' => "083A30 1050", '2' => "08091A5A69670060", '3' => "0A6A35556461501001",
        '4' => "504A0363", '5' => "6A0A05556461501001", '6' => "5A1A090110506164551506",
        '7' => "0A6A20", '8' => "155564615010010415 1506091A5A696655", '9' => "1061695A1A0906155566",
        '/' => "006A", '-' => "0565", '+' => "0565 3238", '>' => "0A6500", '<' => "6A0560",
        _ => "",
    };

    private void Text(Vector3 center, Vector3 right, Vector3 up, float height, string text, uint paint, float weight = .12f)
    {
        float s = height / 10;
        var pos = center - right * (s*(text.Length*9-3)*.5f) - up * (height * .5f);
        static int Digit(char c) => c == 'A' ? 10 : c-'0';
        float w = height * weight * .5f;
        foreach (char c in text)
        {
            foreach (string stroke in Glyph(c).Split(' '))
            {
                Vector3 prev = default;
                for (int i = 0; i+1 < stroke.Length; i += 2)
                {
                    var pt = pos + s * (Digit(stroke[i])*right + Digit(stroke[i+1])*up);
                    if (i != 0 && pt!=prev)
                    {
                        Vector3 d = Vector3.Normalize(pt-prev);
                        var n = Vector3.Cross(right,up);
                        var u = Vector3.Cross(n,d) * w;
                        var extra = d * (w*.68f);
                        Quad(prev-u-extra,pt-u+extra,pt+u+extra,prev+u-extra,n,paint);
                    }
                    prev = pt;
                }
            }
            pos += right*9*s;
        }
    }

    private void Railing(Vector3 a, Vector3 b, uint color = Yellow, float h = 1.16f)
    {
        int bays = (int)Ceiling(Vector3.Distance(a,b)/1.8f);
        for (int i = 0; i <= bays; i++)
        {
            Vector3 p = Vector3.Lerp(a,b,(float)i/bays);
            Box(p.X,p.Y+.055f,p.Z,.155f,.11f,.155f,Iron);
            Pipe(p,p+Y*h,.036f,color,8,false);
        }
        Pipe(a+Y*h,b+Y*h,.042f,color);
        Pipe(a+Y*h*.52f,b+Y*h*.52f,.029f,Zinc,8);
        Beam(a+Y*.09f,b+Y*.09f,.05f,.18f,Iron);
    }

    private void Cable(Vector3 a, Vector3 b, float sag, float r, uint paint = Rubber, int steps = 14)
    {
        Vector3 prev = a;
        for (int i = 1; i <= steps; i++)
        {
            float t = (float)i/steps;
            var p = Vector3.Lerp(a,b,t)-Y*(4*sag*t*(1-t));
            Pipe(prev,p,r,paint,6,false);
            prev = p;
        }
    }

    private void Flange(Vector3 p, Vector3 axis, float r, uint color, int bolts = 8)
    {
        var u = Across(axis);
        var v = Vector3.Cross(axis,u);
        Pipe(p-axis*(.18f*r),p+axis*(.18f*r),1.27f*r,color,20);
        Pipe(p-axis*(.034f*r),p+axis*(.034f*r),1.285f*r,Rubber,20,false);
        for (int i = 0; i < bolts; i++)
        {
            float t = Tau*i/bolts;
            var q = p + 1.115f*r*(u*Cos(t) + v*Sin(t));
            Pipe(q-axis*(.265f*r),q+axis*(.265f*r),.08f*r,Zinc,6);
        }
    }

    private void Valve(Vector3 p, Vector3 axis, float r, uint color)
    {
        Pipe(p-axis*r*1.3f,p+axis*r*.14f,r*.136f,Zinc);
        Pipe(p-axis*r*.88f,p-axis*r*.39f,r*.33f,Iron);
        Ring(p,axis,r,r*.085f,color,26,6);
        var u = Across(axis);
        var v = Vector3.Cross(axis,u);
        for (int i = 0; i < 3; i++)
        {
            float t = i*PI/3;
            Vector3 offset = r*(u*Cos(t)+v*Sin(t));
            Pipe(p-offset,p+offset,r*.046f,color,6,false);
        }
        Pipe(p,p+axis*r*.17f,r*.18f,Nickel,6);
    }

    private void Bend(Vector3 center, Vector3 from, Vector3 to, float curve, float radius, uint color, int sides = 16)
    {
        var axis = Vector3.Cross(from,to);
        uint start = (uint)Vertices.Count;
        int steps = sides/2;
        for (int i = 0; i <= steps; i++)
        {
            float t = i*PI*.5f/steps;
            var d = from * Cos(t) + to * Sin(t);
            for (int j = 0; j < sides; j++)
            {
                float f = j*Tau/sides;
                Vector3 n = d*Cos(f) + axis*Sin(f);
                Add(center + d * curve + n * radius,n,color);
                if (i == steps) continue;
                uint k = start + (uint)(i*sides+j), l = start + (uint)(i*sides+(j+1)%sides);
                Join(k,k+(uint)sides,l+(uint)sides,l);
            }
        }
    }

    private void Stripe(Vector3 a, Vector3 b, Vector3 up, float height)
    {
        var right = Vector3.Normalize(b-a);
        var normal = Vector3.Cross(right,up);
        float length = Vector3.Distance(a,b);
        Face((a+b)*.5f,right*length*.5f,up*height*.5f,Yellow);
        float pitch = height*1.17f;
        var shift = up*height + right*.52f*height;
        for (float f=.03f; f+height<length; f+=pitch)
        {
            var p = a+right*f-up*height*.5f+normal*.004f;
            var end = p+right*pitch*.45f;
            Quad(p,end,end+shift,p+shift,normal,Coal);
        }
    }
}
