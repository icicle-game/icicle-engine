using System.Collections.Concurrent;
using Icicle.UI.Tokens;

namespace Icicle.UI;

/// <summary>Mount status and eased visibility fraction <c>[0, 1]</c> of an animated presence.</summary>
public readonly record struct UiPresence(bool Mounted, double Value);

/// <summary>
/// Per-node animation channels backed by a <see cref="UiStateStore"/>.
/// Each frame starts with <see cref="BeginFrame"/> and each channel advances at most once per frame.
/// </summary>
public sealed class UiAnimationStore
{
    private const double MaxDt = 1.0 / 15.0;
    private const double ColorEpsilon = 0.5 / 255.0;
    private const string PresenceSlot = "motion:presence";
    private static readonly ConcurrentDictionary<string, string> CustomSlots = new(StringComparer.Ordinal);

    private static string SlotOf(string prop) => prop switch
    {
        "outline" => "motion:outline",
        "background" => "motion:background",
        "border" => "motion:border",
        "opacity" => "motion:opacity",
        "color" => "motion:color",
        "x" => "motion:x",
        "y" => "motion:y",
        "width" => "motion:width",
        "height" => "motion:height",
        "presence" => PresenceSlot,
        _ => CustomSlots.GetOrAdd(prop, static p => $"motion:{p}"),
    };

    private sealed class DampedChannel
    {
        public int Frame;
        public double Value;
    }

    private sealed class DampedColorChannel
    {
        public int Frame;
        public Oklab? Lab;
        public UiColor? Color;
    }

    private sealed class PresenceChannel
    {
        public int Frame;
        public double Value;
        public bool Open;
    }

    private sealed class SpringChannel
    {
        public int Frame;
        public double Value;
        public double Velocity;
    }

    private readonly UiStateStore _state;
    private readonly Action<string>? _onExited;
    private int _frame;
    private double? _time;
    private double _dt;
    private bool _unsettled;
    private bool _snap;

    public MotionTokens Tokens { get; set; } = ScaleTokens.Motion(false);

    public bool Active => _unsettled;

    public UiAnimationStore(UiStateStore state, Action<string>? onExited = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state;
        _onExited = onExited;
    }

    /// <summary>
    /// Starts a frame at <paramref name="time"/> seconds. Without a time (or after <see cref="SnapAll"/>),
    /// every channel jumps straight to its target; the first frame after rest advances by 0.
    /// </summary>
    public void BeginFrame(double? time = null)
    {
        var last = _time;
        _dt = !time.HasValue || _snap
            ? double.PositiveInfinity
            : !last.HasValue || !_unsettled
                ? 0.0
                : Math.Min(MaxDt, Math.Max(0.0, time.Value - last.Value));
        _time = time;
        _frame++;
        _unsettled = false;
        _snap = false;
    }

    /// <summary>Lands every channel on its target on the next frame.</summary>
    public void SnapAll() => _snap = true;

    /// <summary>Exponentially damps <paramref name="prop"/> toward <paramref name="target"/> at rate <paramref name="lambda"/>/s.</summary>
    public double Damp(string id, string prop, double target, double lambda, double epsilon = ColorEpsilon)
    {
        var slot = SlotOf(prop);
        var ch = _state.Get<DampedChannel>(id, slot);
        if (ch is null)
        {
            _state.Set(id, slot, new DampedChannel { Frame = _frame, Value = target });
            return target;
        }
        if (ch.Frame == _frame)
        {
            return ch.Value;
        }
        ch.Frame = _frame;
        ch.Value += (target - ch.Value) * DampFactor(lambda, _dt);
        if (Math.Abs(target - ch.Value) < epsilon)
        {
            ch.Value = target;
        }
        else
        {
            _unsettled = true;
        }
        return ch.Value;
    }

    /// <summary>Exponentially damps a color through Oklab; appearing or disappearing colors fade alpha keeping hue.</summary>
    public UiColor? DampColor(string id, string prop, UiColor? target, double lambda)
    {
        var slot = SlotOf(prop);
        var ch = _state.Get<DampedColorChannel>(id, slot);
        if (ch is null)
        {
            _state.Set(id, slot, new DampedColorChannel
            {
                Frame = _frame,
                Lab = target.HasValue ? ColorMath.ToOklab(target.Value) : null,
                Color = target,
            });
            return target;
        }
        if (ch.Frame == _frame)
        {
            return ch.Color;
        }
        ch.Frame = _frame;

        var from = ch.Color;
        if (from is { } fc && target is { } tc &&
            fc.R == tc.R && fc.G == tc.G && fc.B == tc.B && fc.A == tc.A)
        {
            return from;
        }
        if (!from.HasValue)
        {
            if (!target.HasValue)
            {
                return null;
            }
            var appearing = new UiColor(target.Value.R, target.Value.G, target.Value.B, 0.0);
            from = appearing;
            ch.Lab = ColorMath.ToOklab(appearing);
        }

        var fromVal = from.Value;
        var to = target ?? new UiColor(fromVal.R, fromVal.G, fromVal.B, 0.0);
        var goal = ColorMath.ToOklab(to);
        var lab = ch.Lab!.Value;
        var k = DampFactor(lambda, _dt);
        var color = k == 0.0
            ? fromVal
            : ColorMath.FromOklab(
                lab.L + (goal.L - lab.L) * k,
                lab.A + (goal.A - lab.A) * k,
                lab.B + (goal.B - lab.B) * k,
                lab.Alpha + (goal.Alpha - lab.Alpha) * k);

        if (Math.Abs(color.R - to.R) < ColorEpsilon &&
            Math.Abs(color.G - to.G) < ColorEpsilon &&
            Math.Abs(color.B - to.B) < ColorEpsilon &&
            Math.Abs(color.A - to.A) < ColorEpsilon)
        {
            ch.Lab = target.HasValue ? goal : null;
            ch.Color = target;
        }
        else
        {
            ch.Lab = ColorMath.ToOklab(color);
            ch.Color = color;
            _unsettled = true;
        }
        return ch.Color;
    }

    /// <summary>Tracks enter/exit eased visibility for <paramref name="id"/>, keeping it mounted until exit finishes.</summary>
    public UiPresence Presence(string id, bool? open = null)
    {
        var ch = _state.Get<PresenceChannel>(id, PresenceSlot);
        if (ch is null)
        {
            if (open == false)
            {
                return new UiPresence(false, 0.0);
            }
            ch = new PresenceChannel { Frame = -1, Value = 0.0, Open = true };
            _state.Set(id, PresenceSlot, ch);
        }
        if (open.HasValue)
        {
            ch.Open = open.Value;
        }
        if (ch.Frame != _frame)
        {
            ch.Frame = _frame;
            var was = ch.Value;
            if (!ch.Open && was == 0.0)
            {
                _state.Delete(id, PresenceSlot);
                return new UiPresence(false, 0.0);
            }
            var timed = ch.Open ? Tokens.Enter : Tokens.Exit;
            var step = timed.DurationMs <= 0.0 ? 1.0 : _dt * 1000.0 / timed.DurationMs;
            ch.Value = ch.Open
                ? Ease(timed.Ease, Unease(timed.Ease, was) + step)
                : 1.0 - Ease(timed.Ease, Unease(timed.Ease, 1.0 - was) + step);
            var end = ch.Open ? 1.0 : 0.0;
            if (ch.Value != end)
            {
                _unsettled = true;
            }
            else if (!ch.Open && was > 0.0)
            {
                // Keep one extra frame active for the rebuild that unmounts the exited element.
                _unsettled = true;
                _onExited?.Invoke(id);
            }
        }
        return new UiPresence(true, ch.Value);
    }

    /// <summary>Marks <paramref name="id"/> as already fully entered.</summary>
    public void Show(string id) =>
        _state.Set(id, PresenceSlot, new PresenceChannel { Frame = _frame, Value = 1.0, Open = true });

    /// <summary>Whether <paramref name="id"/> is closed and still mounted while exiting.</summary>
    public bool Leaving(string id) =>
        _state.Get<PresenceChannel>(id, PresenceSlot)?.Open == false;

    /// <summary>Analytically steps a unit-mass spring toward <paramref name="target"/>, preserving velocity on retarget.</summary>
    public double Spring(string id, string prop, double target, UiSpring spring, double epsilon = 0.01)
    {
        var slot = SlotOf(prop);
        var ch = _state.Get<SpringChannel>(id, slot);
        if (ch is null)
        {
            _state.Set(id, slot, new SpringChannel { Frame = _frame, Value = target, Velocity = 0.0 });
            return target;
        }
        if (ch.Frame == _frame)
        {
            return ch.Value;
        }
        ch.Frame = _frame;
        var (x, v) = StepSpring(spring, ch.Value - target, ch.Velocity, _dt);
        if (Math.Abs(x) < epsilon && Math.Abs(v) < epsilon * 60.0)
        {
            ch.Value = target;
            ch.Velocity = 0.0;
        }
        else
        {
            ch.Value = target + x;
            ch.Velocity = v;
            _unsettled = true;
        }
        return ch.Value;
    }

    private static double DampFactor(double lambda, double dt) =>
        double.IsPositiveInfinity(lambda) || double.IsPositiveInfinity(dt)
            ? 1.0
            : 1.0 - Math.Exp(-lambda * dt);

    private static (double X, double V) StepSpring(UiSpring spring, double x, double v, double dt)
    {
        if (spring.DurationMs <= 0.0 || double.IsPositiveInfinity(dt))
        {
            return (0.0, 0.0);
        }
        var omega = 2.0 * Math.PI / (spring.DurationMs / 1000.0);
        var zeta = 1.0 - Math.Clamp(spring.Bounce, 0.0, 0.99);
        if (zeta == 1.0)
        {
            var e = Math.Exp(-omega * dt);
            var b = v + omega * x;
            return ((x + b * dt) * e, (v - omega * b * dt) * e);
        }
        var wd = omega * Math.Sqrt(1.0 - zeta * zeta);
        var decay = Math.Exp(-zeta * omega * dt);
        var cos = Math.Cos(wd * dt);
        var sin = Math.Sin(wd * dt);
        return (
            decay * (x * cos + (v + zeta * omega * x) / wd * sin),
            decay * (v * cos - (omega * omega * x + zeta * omega * v) / wd * sin));
    }

    private static double Ease(CubicBezier curve, double x) => SolveBezier(curve, solveForY: false, x);

    private static double Unease(CubicBezier curve, double y) => SolveBezier(curve, solveForY: true, y);

    private static double SolveBezier(CubicBezier curve, bool solveForY, double at)
    {
        static double Poly(double u, double a, double b)
        {
            var inv = 1.0 - u;
            return 3.0 * inv * inv * u * a + 3.0 * inv * u * u * b + u * u * u;
        }

        if (at <= 0.0)
        {
            return 0.0;
        }
        if (at >= 1.0)
        {
            return 1.0;
        }
        var c1 = solveForY ? curve.Y1 : curve.X1;
        var c2 = solveForY ? curve.Y2 : curve.X2;
        var o1 = solveForY ? curve.X1 : curve.Y1;
        var o2 = solveForY ? curve.X2 : curve.Y2;

        var lo = 0.0;
        var hi = 1.0;
        for (var i = 0; i < 32; i++)
        {
            var mid = (lo + hi) * 0.5;
            if (Poly(mid, c1, c2) < at)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }
        return Poly((lo + hi) * 0.5, o1, o2);
    }
}
