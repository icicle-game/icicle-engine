using System.Numerics;
using Icicle.Core;

namespace Icicle.Core.Tests;

/// <summary>Checked against <see cref="Math"/> in double, which is right to about 1e-16, and against numbers from a table.</summary>
public sealed class SimMathTests
{
    /// <summary>Numbers from <paramref name="from"/> to <paramref name="to"/>, the same in every run, and the two ends.</summary>
    private static IEnumerable<double> Between(double from, double to, int count = 100_000)
    {
        yield return from;
        yield return to;
        uint state = 2463534242;
        for (var i = 0; i < count; i++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            yield return from + (to - from) * (state / 4294967296.0);
        }
    }

    private static void Near(Func<double, double> expected, Func<double, double> actual, IEnumerable<double> inputs, double absolute, double relative = 0)
    {
        foreach (var x in inputs)
        {
            var (want, got) = (expected(x), actual(x));
            Assert.True(Math.Abs(got - want) <= absolute + relative * Math.Abs(want), $"at {x:R}: {got:R} instead of {want:R}");
        }
    }

    private static void SameToTheLastDigit(Func<double, double> expected, Func<float, float> actual, IEnumerable<double> inputs)
    {
        foreach (var x in inputs.Select(static x => (float)x))
        {
            var (want, got) = ((float)expected(x), actual(x));
            Assert.True(got == want || got == MathF.BitIncrement(want) || got == MathF.BitDecrement(want), $"at {x:R}: {got:R} instead of {want:R}");
        }
    }

    [Fact]
    public void KnownValues()
    {
        Assert.Equal(0.0, SimMath.Sin(0.0));
        Assert.Equal(1.0, SimMath.Cos(0.0));
        Assert.Equal(1.0, SimMath.Sin(Math.PI / 2));
        Assert.Equal(-1.0, SimMath.Cos(Math.PI));
        Assert.Equal(Quaternion.Identity, SimMath.AxisAngle(Vector3.UnitY, 0f));
        Assert.Equal(0.5f, SimMath.Sin(MathF.PI / 6f), 1e-7f);
        Assert.Equal(0.479425538604203, SimMath.Sin(0.5), 1e-15);
        Assert.Equal(-0.4161468365471424, SimMath.Cos(2.0), 1e-15);
        Assert.Equal(-0.5063656411097588, SimMath.Sin(100.0), 1e-15);
        Assert.Equal(1.2246467991473532e-16, SimMath.Sin(Math.PI), 1e-25);
        Assert.Equal(1.557407724654902, SimMath.Tan(1.0), 1e-15);
        Assert.Equal(0.7853981633974483, SimMath.Atan(1.0), 1e-15);
        Assert.Equal(2.356194490192345, SimMath.Atan2(1.0, -1.0), 1e-15);
        Assert.Equal(-0.4636476090008061, SimMath.Atan2(-1.0, 2.0), 1e-15);
        Assert.Equal(0.5235987755982989, SimMath.Asin(0.5), 1e-15);
        Assert.Equal(1.0471975511965979, SimMath.Acos(0.5), 1e-15);
        Assert.Equal(1.0, SimMath.Exp(0.0));
        Assert.Equal(2.718281828459045, SimMath.Exp(1.0), 1e-15);
        Assert.Equal(2.302585092994046, SimMath.Log(10.0), 1e-15);
        Assert.Equal(1.4142135623730951, SimMath.Pow(2.0, 0.5), 1e-15);
        Assert.Equal(2f, SimMath.Pow(8f, 1f / 3f), 1e-6f);
    }

    [Fact]
    public void AWholePowerIsAsExactAsMultiplying()
    {
        Assert.Equal(1024.0, SimMath.Pow(2.0, 10.0));
        Assert.Equal(-27.0, SimMath.Pow(-3.0, 3.0));
        Assert.Equal(0.125, SimMath.Pow(2.0, -3.0));
        Assert.Equal(1000f, SimMath.Pow(10f, 3f));
        Assert.Equal(1.0, SimMath.Pow(0.0, 0.0));
        Assert.Equal(-1.0, SimMath.Pow(-1.0, 1001.0));
        Assert.Equal(1.0, SimMath.Pow(-1.0, 1002.0));
    }

    /// <summary>What fades by a share of 1 stays, however long or short the Step is.</summary>
    [Fact]
    public void EveryPowerOfOneIsOne()
    {
        foreach (var y in new[] { 0.3, -1e300, double.PositiveInfinity, double.NegativeInfinity, double.NaN })
        {
            Assert.Equal(1.0, SimMath.Pow(1.0, y));
            Assert.Equal(1f, SimMath.Pow(1f, (float)y));
        }
        Assert.Equal(1.0, SimMath.Pow(-1.0, double.PositiveInfinity));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0.0)]
    [InlineData(2.0)]
    [InlineData(-2.0)]
    [InlineData(1e-310)]
    [InlineData(-1e30)]
    [InlineData(1000.0)]
    [InlineData(-1000.0)]
    public void TheEdgesAreThoseOfMath(double x)
    {
        static void Same(double want, double got, string what) => Assert.True(
            double.IsFinite(want) ? Math.Abs(got - want) <= 1e-15 * Math.Max(1.0, Math.Abs(want)) : want.Equals(got), $"{what}: {got:R} instead of {want:R}");
        Same(Math.Exp(x), SimMath.Exp(x), "exp");
        Same(Math.Log(x), SimMath.Log(x), "log");
        Same(Math.Asin(x), SimMath.Asin(x), "asin");
        Same(Math.Acos(x), SimMath.Acos(x), "acos");
        Same(Math.Atan(x), SimMath.Atan(x), "atan");
        foreach (var other in new[] { 0.0, -0.0, 3.0, -3.0, double.PositiveInfinity, double.NegativeInfinity, double.NaN })
        {
            Same(Math.Atan2(x, other), SimMath.Atan2(x, other), $"atan2(x, {other})");
            Same(Math.Atan2(other, x), SimMath.Atan2(other, x), $"atan2({other}, x)");
        }
        if (!double.IsNegativeInfinity(x))
        {
            Assert.Equal(double.IsNaN(Math.Pow(x, 0.5)), double.IsNaN(SimMath.Pow(x, 0.5)));
            Assert.Equal(double.IsInfinity(Math.Pow(x, -0.5)), double.IsInfinity(SimMath.Pow(x, -0.5)));
        }
        if (!double.IsFinite(x))
        {
            Assert.True(double.IsNaN(SimMath.Sin(x)));
            Assert.True(double.IsNaN(SimMath.Cos(x)));
        }
    }

    [Fact]
    public void DoublesAreRightToTheErrorThatIsStated()
    {
        Near(Math.Sin, SimMath.Sin, Between(-1e5, 1e5), 3e-16);
        Near(Math.Cos, SimMath.Cos, Between(-1e5, 1e5), 3e-16);
        Near(Math.Sin, static x => SimMath.SinCos(x).Sin, Between(-7, 7), 3e-16);
        Near(Math.Cos, static x => SimMath.SinCos(x).Cos, Between(-7, 7), 3e-16);
        Near(Math.Tan, SimMath.Tan, Between(-1.5, 1.5), 0, 8e-16);
        Near(Math.Atan, SimMath.Atan, Between(-20, 20), 0, 6e-16);
        Near(Math.Asin, SimMath.Asin, Between(-1, 1), 0, 8e-16);
        Near(Math.Acos, SimMath.Acos, Between(-1, 1), 6e-16);
        Near(Math.Exp, SimMath.Exp, Between(-700, 700), 0, 5e-16);
        Near(Math.Log, SimMath.Log, Between(1e-3, 10), 4e-16, 2e-16);
        Near(Math.Log, SimMath.Log, Between(1e-300, 1e300), 0, 4e-16);
        Near(static x => Math.Pow(x, -1.3), static x => SimMath.Pow(x, -1.3), Between(1e-3, 1e3), 0, 4e-15);
        Near(static x => Math.Pow(0.5, x), static x => SimMath.Pow(0.5, x), Between(0, 30), 0, 1e-14);
        Near(static x => Math.Pow(x, 0.5), static x => SimMath.Pow(x, 0.5), Between(1e-300, 1e300), 0, 1e-13);
        // Far from zero the input itself is this coarse.
        Near(Math.Sin, SimMath.Sin, Between(1e6, 1e12), 2e-4);
        foreach (var x in new[] { 1e17, float.MaxValue, 1e200, double.MaxValue })
        {
            var (sin, cos) = SimMath.SinCos(-x);
            Assert.InRange(sin * sin + cos * cos, 1 - 1e-15, 1 + 1e-15);
        }
    }

    [Fact]
    public void FloatsAreRightToTheLastDigit()
    {
        SameToTheLastDigit(Math.Sin, SimMath.Sin, Between(-100, 100));
        SameToTheLastDigit(Math.Cos, SimMath.Cos, Between(-100, 100));
        SameToTheLastDigit(Math.Tan, SimMath.Tan, Between(-100, 100));
        SameToTheLastDigit(Math.Atan, SimMath.Atan, Between(-100, 100));
        SameToTheLastDigit(Math.Asin, SimMath.Asin, Between(-1, 1));
        SameToTheLastDigit(Math.Acos, SimMath.Acos, Between(-1, 1));
        SameToTheLastDigit(Math.Exp, SimMath.Exp, Between(-80, 80));
        SameToTheLastDigit(Math.Log, SimMath.Log, Between(1e-3, 1e6));
        SameToTheLastDigit(static x => Math.Pow(x, 2.2f), static x => SimMath.Pow(x, 2.2f), Between(0, 100));
        SameToTheLastDigit(static x => Math.Atan2(x, 0.7f), static x => SimMath.Atan2(x, 0.7f), Between(-3, 3));
    }

    /// <summary>The number is that of this code on Linux and x64. Any other number is a machine on which a World Hash differs too.</summary>
    [Fact]
    public void EveryMachineComputesTheSameBits()
    {
        var hash = 14695981039346656037UL;
        void Add(double value) => hash = (hash ^ BitConverter.DoubleToUInt64Bits(value)) * 1099511628211UL;
        void AddTurn(Quaternion q) { Add(q.X); Add(q.Y); Add(q.Z); Add(q.W); }
        foreach (var x in Between(-20, 20, 20_000))
        {
            var (f, near) = ((float)x, x / 20.0);
            Add(SimMath.Sin(x)); Add(SimMath.Cos(x)); Add(SimMath.Tan(x)); Add(SimMath.Atan(x)); Add(SimMath.Atan2(near, x)); Add(SimMath.Asin(near)); Add(SimMath.Acos(near));
            Add(SimMath.Exp(x)); Add(SimMath.Log(x * x)); Add(SimMath.Pow(x * x, near)); Add(SimMath.Sin(x * 1e9));
            Add(SimMath.Sin(f)); Add(SimMath.Exp(f)); Add(SimMath.Lerp(f, 3.3f, 0.7f)); Add(SimMath.Lerp(x, 3.3, 0.7));
            var (a, b) = (SimMath.YawPitchRoll(f, f * 0.3f, f * 0.7f), SimMath.AxisAngle(Vector3.UnitY, f));
            AddTurn(a); AddTurn(b); AddTurn(SimMath.Slerp(a, b, 0.3f)); AddTurn(SimMath.LookAt(new(f, 1f, 2f), new(2f, f, 0.5f), Vector3.UnitY));
            var v = SimMath.Lerp(new Vector4(f, 1f, 2f, 3f), new Vector4(0.1f, f, 0.3f, f), 0.37f);
            Add(v.X); Add(v.Y); Add(v.Z); Add(v.W);
        }
        Assert.Equal("0c5929f0786b7192", hash.ToString("x16"));
    }

    [Fact]
    public void InterpolationStartsAndEndsExactly()
    {
        Vector3 a = new(1.1f, -2.7f, 3e5f), b = new(0.3f, 9.9f, -7e-3f);
        Assert.Equal(a, SimMath.Lerp(a, b, 0f));
        Assert.Equal(b, SimMath.Lerp(a, b, 1f));
        Assert.Equal(new Vector3(2f, 3f, 4f), SimMath.Lerp(new Vector3(1f, 2f, 3f), new Vector3(3f, 4f, 5f), 0.5f));
        Assert.Equal(new Vector2(2f, 3f), SimMath.Lerp(new Vector2(1f, 2f), new Vector2(3f, 4f), 0.5f));
        Assert.Equal(new Vector4(2f), SimMath.Lerp(new Vector4(1f), new Vector4(3f), 0.5f));
        Assert.Equal(2.5f, SimMath.Lerp(2f, 4f, 0.25f));
        Assert.Equal(2.5, SimMath.Lerp(2.0, 4.0, 0.25));
    }

    [Fact]
    public void RotationsAreThoseOfSystemNumerics()
    {
        static void Same(Quaternion want, Quaternion got) =>
            Assert.True((want - got).Length() < 1e-6f, $"{got} instead of {want}");
        var turns = Between(-6, 6, 300).Chunk(3).Where(static c => c.Length == 3).Select(static c => new Vector3((float)c[0], (float)c[1], (float)c[2])).ToArray();
        foreach (var (first, second) in turns.Zip(turns.Skip(1)))
        {
            var axis = Vector3.Normalize(first);
            Same(Quaternion.CreateFromAxisAngle(axis, second.X), SimMath.AxisAngle(axis, second.X));
            Same(Quaternion.CreateFromYawPitchRoll(first.X, first.Y, first.Z), SimMath.YawPitchRoll(first.X, first.Y, first.Z));
            var (a, b) = (SimMath.YawPitchRoll(first.X, first.Y, first.Z), SimMath.YawPitchRoll(second.X, second.Y, second.Z));
            foreach (var t in new[] { 0f, 0.3f, 1f }) Same(Quaternion.Slerp(a, b, t), SimMath.Slerp(a, b, t));
            Same(Quaternion.Slerp(a, a, 0.3f), SimMath.Slerp(a, a, 0.3f));
        }
    }

    [Fact]
    public void LookAtTurnsTheFrontToThePointAndTheTopUp()
    {
        Vector3 from = new(1f, 2f, 3f);
        foreach (var to in new Vector3[] { new(4f, 0f, -1f), new(1f, 2f, 9f), new(-5f, 2.5f, 3f), new(1.5f, 40f, 3f) })
        {
            var turn = SimMath.LookAt(from, to, Vector3.UnitY);
            Assert.True(Vector3.Distance(Vector3.Normalize(to - from), Vector3.Transform(-Vector3.UnitZ, turn)) < 1e-6f);
            Assert.Equal(0f, Vector3.Transform(Vector3.UnitX, turn).Y, 1e-6f);
            Assert.True(Vector3.Transform(Vector3.UnitY, turn).Y > 0f);
        }
    }

    [Fact]
    public void LookAtLooksStraightDownAndUpToo()
    {
        foreach (var up in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new(1f, 2f, -3f)) })
        {
            foreach (var front in new[] { up, -up })
            {
                var turn = SimMath.LookAt(new(4f, 5f, 6f), new Vector3(4f, 5f, 6f) + front * 8f, up);
                Assert.Equal(1f, turn.Length(), 1e-6f);
                Assert.True(Vector3.Distance(front, Vector3.Transform(-Vector3.UnitZ, turn)) < 1e-6f);
            }
        }
        // As one that looks along -Z does when it bows or looks up.
        Assert.True(Vector3.Distance(-Vector3.UnitZ, Vector3.Transform(Vector3.UnitY, SimMath.LookAt(new(0f, 9f, 0f), default, Vector3.UnitY))) < 1e-6f);
        Assert.True(Vector3.Distance(Vector3.UnitZ, Vector3.Transform(Vector3.UnitY, SimMath.LookAt(default, new(0f, 9f, 0f), Vector3.UnitY))) < 1e-6f);
    }
}
