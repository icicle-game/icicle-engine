using System;
using System.Numerics;
using static System.Numerics.Vector3;
using static Finish;

internal sealed partial class Station
{
    internal Station()
    {
        Valley();
        Causeway();
        Entrance();
        Bridge();
        Hall();
        Mill();
        Gallery();
        Passage();
        ControlRoom();
        Operations();
        Spillway();
        Reservoir();
    }

    private void Causeway()
    {
        Box(0, -.8f, 4.5f, 36, 1.6f, 9, Stone);
        Box(0, -.47f, 23.5f, 7.6f, .94f, 29, Asphalt);
        Box(0, -.95f, 42, 30, 1.9f, 8, Stone);
        Box(-19.5f, -.8f, -31.5f, 11, 1.6f, 63, Stone);
        foreach (int side in new[] { -1, 1 })
        {
            Box(side * 3.66f, .08f, 23.5f, .32f, .3f, 28.98f, Cement);
            Box(side * 2.47f, .005f, 23.5f, .095f, .012f, 28.986f, Yellow);
            for (int j = 0; j <= 15; j++)
                Box(side * 3.6f, .64f, 9 + j * (29f / 15), .085f, 1.22f, .085f, Zinc);
            for (int j = 0; j < 3; j++)
                Pipe(new(side * 3.6f, .49f + j * .38f, 9), new(side * 3.6f, .49f + j * .38f, 38), .043f, j == 2 ? Yellow : Iron);
        }
    }

    private void Hall()
    {
        Box(0, -3, -27, 28, 6, 54, Tile);
        Box(0, 15, -27, 29, .68f, 55, Iron);
        foreach (int side in new[] { -1, 1 })
        {
            if (side > 0) Box(13.82f, 1.9f, -27, .36f, 3.8f, 54, Stone);
            else
            {
                Box(-13.82f, 1.9f, -20.5f, .36f, 3.8f, 41, Stone);
                Box(-13.82f, 1.9f, -49.5f, .36f, 3.8f, 9, Stone);
            }
            for (int i = 0; i <= 9; i++)
                Box(13.62f * side, 7.35f, -6 * i, .99f, 14.74f, .76f, Cement);
            Box(13.85f * side, 13.4f, -27, .48f, 2.54f, 54, Navy);
            for (int j = 0; j < Layout.Units.Length; j++)
                Generator(6.4f*side,Layout.Units[j], j*2+(side < 0 ? 1 : 2));
        }
        foreach (int z in new[] { 0, -54 })
        {
            foreach (int side in new[] { -1, 1 })
                Box(side * 8.23f, 2.39f, z, 11.46f, 4.84f, .565f, Cement);
            Box(0, 5.8f, z, 27.94f, 2, .58f, Iron);
            for (int i = -6; i <= 6; i++)
                Box(2 * i, 10, z, .13f, 6.4f, .2f, Navy);
            Box(0, 14, z, 27.92f, 1.6f, .62f, Navy);
        }
        for (int i = 0; i <= 9; i++)
        {
            float z = -i * 6;
            Box(0, 12.6f, z, 27, .29f, .3f, Iron);
            for (int j = 0; j < 14; j++)
            {
                float x = -13.3f + j * 1.9f;
                Beam(new(x, j % 2 == 0 ? 12.6f : 14.6f, z), new(x + 1.9f, j % 2 == 0 ? 14.6f : 12.6f, z), .12f, .13f, Zinc);
            }
        }
    }

    private void Gallery()
    {
        Box(0, -.6f, -61, 5.6f, 1.2f, 14, Asphalt);
        Box(0, 5, -61, 5.6f, .4f, 14, Iron);
        Box(0, -1.5f, -76, 20, 3, 16, Tile);
        Box(0, 6, -76, 20.52f, .5f, 16.5f, Navy);
        Box(0, 1, -84, 20, 2, .38f, Stone);
        foreach (int side in new[] { -1, 1 })
        {
            Box(side * 2.65f, 2.4f, -61.15f, .3f, 4.8f, 13.7f, Stone);
            Box(side * 6.1f, 3, -68, 7.2f, 6, .32f, Stone);
            Box(side * 9.84f, 3, -76, .32f, 6, 16, Stone);
        }
        Box(0, .48f, -78, 11.86f, .94f, 1.87f, Navy);
    }
}
