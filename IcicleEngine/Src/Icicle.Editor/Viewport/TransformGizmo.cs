using System.Text.Json.Nodes;
using Icicle.UI;

namespace Icicle.Editor.Viewport;

public enum GizmoTool
{
    Move,
    Rotate,
    Scale,
}

public enum GizmoHandle
{
    X,
    Y,
    Z,
    Xy,
    Xz,
    Yz,
    Center,
    View,
}

public enum GizmoSpace
{
    World,
    Local,
}

public enum GizmoPivot
{
    Center,
    Active,
}

/// <summary>Unit quaternion <c>(X, Y, Z, W)</c>.</summary>
public readonly record struct QuatD(double X, double Y, double Z, double W)
{
    public static readonly QuatD Identity = new(0.0, 0.0, 0.0, 1.0);
    public JsonArray ToJson() => new(X, Y, Z, W);
}

/// <summary>Local TRS transform manipulated by <see cref="TransformGizmo"/>.</summary>
public sealed record GizmoPose(Vec3D Translation, QuatD Rotation, Vec3D Scale);

/// <summary>Entity participating in a gizmo transform: row-major 3x4 parent world matrix and local pose.</summary>
public sealed record GizmoTarget(double[] ParentMatrix, GizmoPose Local);

/// <summary>Viewport cell camera and picture dimensions in device pixels.</summary>
public readonly record struct GizmoLens(EditorCamera Camera, double Width, double Height);

/// <summary>World origin and orthogonal unit axis triplet for a placed gizmo.</summary>
public sealed record GizmoPlacement(GizmoTool Tool, Vec3D Origin, Vec3D AxisX, Vec3D AxisY, Vec3D AxisZ)
{
    public Vec3D Axis(int i) => i switch { 0 => AxisX, 1 => AxisY, 2 => AxisZ, _ => throw new ArgumentOutOfRangeException(nameof(i)) };
}

/// <summary>World-space delta produced by dragging a gizmo handle.</summary>
public abstract record GizmoChange(Vec3D Pivot);
public sealed record MoveGizmoChange(Vec3D Delta, Vec3D Pivot) : GizmoChange(Pivot);
public sealed record RotateGizmoChange(Vec3D Axis, double Angle, Vec3D Pivot) : GizmoChange(Pivot);
public sealed record ScaleGizmoChange(Vec3D AxisX, Vec3D AxisY, Vec3D AxisZ, Vec3D Factors, Vec3D Pivot) : GizmoChange(Pivot);

/// <summary>Axis and highlight colors supplied when generating <c>render.debug_draw</c> shapes.</summary>
public sealed record GizmoPalette(UiColor X, UiColor Y, UiColor Z, UiColor Hover, UiColor Center);

/// <summary>Active handle drag session state updated across pointer moves.</summary>
public sealed class GizmoDrag
{
    public GizmoPlacement Gizmo { get; }
    public GizmoHandle Handle { get; }
    public double Size { get; }
    public (double X, double Y) Press { get; }
    public double GrabbedAxis { get; }
    public Vec3D GrabbedPoint { get; }
    public Vec3D? From { get; }
    public bool OnScreen { get; }
    public Vec3D? Last { get; set; }
    public double Swept { get; set; }
    public GizmoChange Change { get; set; }

    internal GizmoDrag(
        GizmoPlacement gizmo,
        GizmoHandle handle,
        double size,
        (double X, double Y) press,
        double grabbedAxis,
        Vec3D grabbedPoint,
        Vec3D? from,
        bool onScreen,
        Vec3D? last,
        GizmoChange change)
    {
        Gizmo = gizmo;
        Handle = handle;
        Size = size;
        Press = press;
        GrabbedAxis = grabbedAxis;
        GrabbedPoint = grabbedPoint;
        From = from;
        OnScreen = onScreen;
        Last = last;
        Change = change;
    }
}

/// <summary>
/// Pure 3D Transform Gizmo math (Translate/Rotate/Scale, World/Local space, Center/Active pivot,
/// screen-constant sizing, hit testing, snapping, and JSON <c>render.debug_draw</c> geometry).
/// </summary>
public static class TransformGizmo
{
    public static readonly double[] IdentityAffine = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];

    private const double SizePx = 96.0;
    private const double ReachPx = 8.0;
    private const double LinePx = 2.0;
    private const double OutlinePx = 1.5;
    private const double MoveShaftFrom = 0.15;
    private const double MoveShaftTo = 0.80;
    private const double ConeRadius = 0.065;
    private const double PlaneNear = 0.18;
    private const double PlaneFar = 0.38;
    private const double ScaleShaftFrom = 0.15;
    private const double ScaleShaftTo = 0.85;
    private const double CubeAt = 0.92;
    private const double CubeHalf = 0.07;
    private const double CenterCubeHalf = 0.09;
    private const double CenterSquareHalfPx = 5.0;
    private const double PlaneAlpha = 0.35;
    private const double SweepAlpha = 0.30;
    private const double BackShade = 0.50;
    private const double ViewRingFactor = 1.2;
    private const double EdgeOnThreshold = 0.2;

    private readonly record struct CameraFrame(
        Vec3D Position, Vec3D Forward, Vec3D Right, Vec3D Up,
        bool Perspective, double Tan, double Aspect);

    private readonly record struct Ray(Vec3D Origin, Vec3D Dir);

    private sealed record Part(
        GizmoHandle Handle,
        Vec3D[]? Line,
        Vec3D[]? Area,
        Vec3D Anchor,
        Func<UiColor, List<JsonObject>> Draw,
        Func<UiColor, List<JsonObject>>? Behind = null);

    public static (double X, double Y, double Depth)? Project(GizmoLens lens, Vec3D p)
    {
        var f = FrameOf(lens);
        var v = p - f.Position;
        var depth = Vec3D.Dot(v, f.Forward);
        if (f.Perspective && depth <= 1e-6) return null;
        var k = (f.Perspective ? depth : lens.Camera.Distance) * f.Tan;
        var nx = Vec3D.Dot(v, f.Right) / (k * f.Aspect);
        var ny = Vec3D.Dot(v, f.Up) / k;
        return ((nx * 0.5 + 0.5) * lens.Width, (0.5 - ny * 0.5) * lens.Height, depth);
    }

    public static (Vec3D Origin, Vec3D Dir) RayAt(GizmoLens lens, double x, double y)
    {
        var r = InternalRayAt(lens, x, y);
        return (r.Origin, r.Dir);
    }

    public static GizmoPlacement? Place(
        GizmoTool tool,
        GizmoSpace space,
        GizmoPivot pivot,
        IReadOnlyList<GizmoTarget> targets,
        Vec3D? boxCenter = null)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0) return null;
        var active = targets[^1];
        var world = WorldOf(active);
        Vec3D origin;
        if (pivot == GizmoPivot.Center)
        {
            if (boxCenter.HasValue)
            {
                origin = boxCenter.Value;
            }
            else
            {
                var sum = Vec3D.Zero;
                foreach (var t in targets) sum += TranslationOf(WorldOf(t));
                origin = sum * (1.0 / targets.Count);
            }
        }
        else
        {
            origin = TranslationOf(world);
        }

        var rot = tool == GizmoTool.Scale || space == GizmoSpace.Local ? RotationOf(world) : QuatD.Identity;
        return new GizmoPlacement(
            tool,
            origin,
            Rotate(rot, Vec3D.UnitX),
            Rotate(rot, Vec3D.UnitY),
            Rotate(rot, Vec3D.UnitZ));
    }

    public static GizmoHandle? Hit(GizmoPlacement gizmo, GizmoLens lens, double x, double y, double scale)
    {
        ArgumentNullException.ThrowIfNull(gizmo);
        GizmoHandle? best = null;
        var nearest = ReachPx * scale;
        foreach (var part in PartsOf(gizmo, lens, scale))
        {
            var pts = part.Area ?? part.Line;
            if (pts is null || pts.Length == 0) continue;
            var projected = new (double X, double Y)[pts.Length];
            var allOk = true;
            for (var i = 0; i < pts.Length; i++)
            {
                var p = Project(lens, pts[i]);
                if (!p.HasValue) { allOk = false; break; }
                projected[i] = (p.Value.X, p.Value.Y);
            }
            if (!allOk) continue;

            if (part.Area is not null)
            {
                if (InsideConvex(x, y, projected)) return part.Handle;
                continue;
            }
            for (var i = 1; i < projected.Length; i++)
            {
                var d = DistanceToSegment(x, y, projected[i - 1], projected[i]);
                if (d <= nearest)
                {
                    nearest = d;
                    best = part.Handle;
                }
            }
        }
        return best;
    }

    /// <summary>Builds <c>render.debug_draw</c> JSON shape descriptors sorted back-to-front.</summary>
    public static JsonArray ShapesJson(
        GizmoPlacement gizmo,
        GizmoLens lens,
        double scale,
        GizmoPalette palette,
        GizmoHandle? hot = null,
        GizmoDrag? drag = null)
    {
        ArgumentNullException.ThrowIfNull(gizmo);
        ArgumentNullException.ThrowIfNull(palette);
        var f = FrameOf(lens);
        double Depth(Vec3D p) => Vec3D.Dot(p - f.Position, f.Forward);
        UiColor ColorOf(GizmoHandle h) => hot.HasValue && hot.Value == h
            ? palette.Hover
            : h switch
            {
                GizmoHandle.X or GizmoHandle.Yz => palette.X,
                GizmoHandle.Y or GizmoHandle.Xz => palette.Y,
                GizmoHandle.Z or GizmoHandle.Xy => palette.Z,
                _ => palette.Center,
            };

        var parts = PartsOf(gizmo, lens, scale);
        parts.Sort((a, b) => Depth(b.Anchor).CompareTo(Depth(a.Anchor)));

        var shapes = new List<JsonObject>();
        if (drag?.Change is RotateGizmoChange rotChange && drag.From is { } fromVec)
        {
            var s = SizePx * scale * MetersPerPixel(lens, gizmo.Origin);
            var u = Vec3D.Normalize(fromVec);
            var w = Vec3D.Cross(rotChange.Axis, u);
            var sweep = Math.Clamp(rotChange.Angle, -2.0 * Math.PI, 2.0 * Math.PI);
            var steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweep) / (2.0 * Math.PI) * 64.0));
            var rim = new Vec3D[steps + 1];
            for (var k = 0; k <= steps; k++)
            {
                var ang = sweep * k / steps;
                rim[k] = gizmo.Origin + u * (Math.Cos(ang) * s) + w * (Math.Sin(ang) * s);
            }
            var fill = new JsonArray();
            for (var k = 1; k <= steps; k++)
            {
                fill.Add((JsonNode)gizmo.Origin.ToJson());
                fill.Add((JsonNode)rim[k - 1].ToJson());
                fill.Add((JsonNode)rim[k].ToJson());
            }
            shapes.Add(MeshShape(fill, palette.Hover with { A = SweepAlpha }));
        }

        foreach (var p in parts)
        {
            if (p.Behind is not null)
                shapes.AddRange(p.Behind(ColorOf(p.Handle)));
        }
        foreach (var p in parts)
            shapes.AddRange(p.Draw(ColorOf(p.Handle)));

        if (drag?.Change is RotateGizmoChange rc2 && drag.From is { } fv2)
        {
            var s = SizePx * scale * MetersPerPixel(lens, gizmo.Origin);
            var u = Vec3D.Normalize(fv2);
            var w = Vec3D.Cross(rc2.Axis, u);
            var sweep = Math.Clamp(rc2.Angle, -2.0 * Math.PI, 2.0 * Math.PI);
            var endPt = gizmo.Origin + u * (Math.Cos(sweep) * s) + w * (Math.Sin(sweep) * s);
            shapes.Add(PolylineShape([gizmo.Origin + u * s, gizmo.Origin, endPt], closed: false, OutlinePx * scale, palette.Hover));
        }

        var result = new JsonArray();
        foreach (var s in shapes) result.Add((JsonNode)s);
        return result;
    }

    public static GizmoDrag? StartDrag(
        GizmoPlacement gizmo,
        GizmoHandle handle,
        GizmoLens lens,
        double x,
        double y,
        double scale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(gizmo);
        var ray = InternalRayAt(lens, x, y);
        var size = SizePx * scale * MetersPerPixel(lens, gizmo.Origin);

        if (gizmo.Tool == GizmoTool.Rotate)
        {
            var axis = RingAxis(gizmo, handle, lens);
            var view = TowardCamera(lens, gizmo.Origin);
            var center = Project(lens, gizmo.Origin);
            var init = new RotateGizmoChange(axis, 0.0, gizmo.Origin);
            if (Math.Abs(Vec3D.Dot(axis, view)) < EdgeOnThreshold && center.HasValue)
            {
                var last = new Vec3D(x - center.Value.X, y - center.Value.Y, 0.0);
                return new GizmoDrag(gizmo, handle, size, (x, y), 0.0, Vec3D.Zero, Vec3D.Normalize(Vec3D.Cross(axis, view)), true, last, init);
            }
            var hit = OnPlane(gizmo.Origin, axis, ray);
            if (!hit.HasValue) return null;
            var from = hit.Value - gizmo.Origin;
            return new GizmoDrag(gizmo, handle, size, (x, y), 0.0, hit.Value, from, false, from, init);
        }

        var initial = gizmo.Tool == GizmoTool.Move
            ? (GizmoChange)new MoveGizmoChange(Vec3D.Zero, gizmo.Origin)
            : new ScaleGizmoChange(gizmo.AxisX, gizmo.AxisY, gizmo.AxisZ, new Vec3D(1.0, 1.0, 1.0), gizmo.Origin);

        if (handle == GizmoHandle.Center && gizmo.Tool == GizmoTool.Scale)
            return new GizmoDrag(gizmo, handle, size, (x, y), 0.0, Vec3D.Zero, null, false, null, initial);

        var axisIdx = AxisIndexOf(handle);
        if (axisIdx >= 0)
        {
            var t = AlongAxis(lens, gizmo.Origin, gizmo.Axis(axisIdx), x, y);
            return t.HasValue ? new GizmoDrag(gizmo, handle, size, (x, y), t.Value, Vec3D.Zero, null, false, null, initial) : null;
        }

        var planeHit = OnPlane(gizmo.Origin, SlidePlane(gizmo, handle, lens), ray);
        return planeHit.HasValue ? new GizmoDrag(gizmo, handle, size, (x, y), 0.0, planeHit.Value, null, false, null, initial) : null;
    }

    public static GizmoChange DragChange(
        GizmoDrag drag,
        GizmoLens lens,
        double x,
        double y,
        double? moveSnap = null,
        double? angleSnapDeg = null,
        double scale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(drag);
        var gizmo = drag.Gizmo;
        var handle = drag.Handle;
        var pivot = gizmo.Origin;
        var ray = InternalRayAt(lens, x, y);
        var axisIdx = AxisIndexOf(handle);

        if (gizmo.Tool == GizmoTool.Rotate)
        {
            var axis = RingAxis(gizmo, handle, lens);
            if (drag.OnScreen)
            {
                var center = Project(lens, pivot);
                if (center.HasValue && drag.Last is { } prev)
                {
                    var v = new Vec3D(x - center.Value.X, y - center.Value.Y, 0.0);
                    var turn = -Math.Atan2(Vec3D.Cross(prev, v).Z, Vec3D.Dot(prev, v));
                    drag.Swept += Vec3D.Dot(axis, TowardCamera(lens, pivot)) < 0.0 ? -turn : turn;
                    drag.Last = v;
                }
            }
            else if (OnPlane(pivot, axis, ray) is { } hit && drag.Last is { } prev)
            {
                var v = hit - pivot;
                drag.Swept += Math.Atan2(Vec3D.Dot(Vec3D.Cross(prev, v), axis), Vec3D.Dot(prev, v));
                drag.Last = v;
            }
            var deg = SnapTo(drag.Swept * (180.0 / Math.PI), angleSnapDeg);
            drag.Change = new RotateGizmoChange(axis, deg * (Math.PI / 180.0), pivot);
            return drag.Change;
        }

        if (gizmo.Tool == GizmoTool.Scale)
        {
            double factor;
            if (handle == GizmoHandle.Center)
            {
                factor = 1.0 + (x - drag.Press.X - (y - drag.Press.Y)) / (SizePx * scale);
            }
            else
            {
                var t = AlongAxis(lens, pivot, gizmo.Axis(axisIdx), x, y);
                if (!t.HasValue) return drag.Change;
                factor = Math.Abs(drag.GrabbedAxis) > 1e-9 ? t.Value / drag.GrabbedAxis : 1.0;
            }
            factor = Math.Max(0.01, factor);
            var factors = new Vec3D(
                handle == GizmoHandle.Center || axisIdx == 0 ? factor : 1.0,
                handle == GizmoHandle.Center || axisIdx == 1 ? factor : 1.0,
                handle == GizmoHandle.Center || axisIdx == 2 ? factor : 1.0);
            drag.Change = new ScaleGizmoChange(gizmo.AxisX, gizmo.AxisY, gizmo.AxisZ, factors, pivot);
            return drag.Change;
        }

        Vec3D moved;
        if (axisIdx >= 0)
        {
            var t = AlongAxis(lens, pivot, gizmo.Axis(axisIdx), x, y);
            if (!t.HasValue) return drag.Change;
            moved = gizmo.Axis(axisIdx) * (t.Value - drag.GrabbedAxis);
        }
        else
        {
            var hit = OnPlane(pivot, SlidePlane(gizmo, handle, lens), ray);
            if (!hit.HasValue) return drag.Change;
            moved = hit.Value - drag.GrabbedPoint;
        }

        var delta = gizmo.AxisX * SnapTo(Vec3D.Dot(moved, gizmo.AxisX), moveSnap) +
                    gizmo.AxisY * SnapTo(Vec3D.Dot(moved, gizmo.AxisY), moveSnap) +
                    gizmo.AxisZ * SnapTo(Vec3D.Dot(moved, gizmo.AxisZ), moveSnap);
        drag.Change = new MoveGizmoChange(delta, pivot);
        return drag.Change;
    }

    public static GizmoPose ApplyChange(GizmoChange change, GizmoTarget target)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(target);
        var toParent = InvertAffine(target.ParentMatrix);
        if (toParent is null) return target.Local;
        var pos = TranslationOf(WorldOf(target));
        Vec3D InParent(Vec3D p) => TransformPoint(toParent, p);

        switch (change)
        {
            case MoveGizmoChange m:
                return target.Local with { Translation = InParent(pos + m.Delta) };
            case RotateGizmoChange r:
            {
                var turn = AboutAxis(r.Axis, r.Angle);
                var to = r.Pivot + Rotate(turn, pos - r.Pivot);
                var p = RotationOf(target.ParentMatrix);
                var rot = NormalizeQuat(Compose(Compose(Compose(Conjugate(p), turn), p), target.Local.Rotation));
                return target.Local with { Translation = InParent(to), Rotation = rot };
            }
            case ScaleGizmoChange s:
            {
                var offset = pos - s.Pivot;
                var to = s.Pivot +
                         s.AxisX * (Vec3D.Dot(offset, s.AxisX) * s.Factors.X) +
                         s.AxisY * (Vec3D.Dot(offset, s.AxisY) * s.Factors.Y) +
                         s.AxisZ * (Vec3D.Dot(offset, s.AxisZ) * s.Factors.Z);
                var sc = new Vec3D(
                    target.Local.Scale.X * s.Factors.X,
                    target.Local.Scale.Y * s.Factors.Y,
                    target.Local.Scale.Z * s.Factors.Z);
                return target.Local with { Translation = InParent(to), Scale = sc };
            }
            default:
                return target.Local;
        }
    }

    private static List<Part> PartsOf(GizmoPlacement gizmo, GizmoLens lens, double scale)
    {
        var origin = gizmo.Origin;
        var mpp = MetersPerPixel(lens, origin);
        var s = SizePx * scale * mpp;
        var view = TowardCamera(lens, origin);
        var f = FrameOf(lens);
        var width = LinePx * scale;
        GizmoHandle[] axisHandles = [GizmoHandle.X, GizmoHandle.Y, GizmoHandle.Z];

        Vec3D[] Square(double half) =>
        [
            origin - f.Right * half - f.Up * half,
            origin + f.Right * half - f.Up * half,
            origin + f.Right * half + f.Up * half,
            origin - f.Right * half + f.Up * half,
        ];

        var parts = new List<Part>(8);
        if (gizmo.Tool == GizmoTool.Rotate)
        {
            for (var i = 0; i < 3; i++)
            {
                var u = gizmo.Axis((i + 1) % 3) * s;
                var v = gizmo.Axis((i + 2) % 3) * s;
                var (start, end) = RingSpan(lens, gizmo, i);
                var line = new Vec3D[33];
                for (var k = 0; k <= 32; k++)
                {
                    var ang = start + (end - start) * k / 32.0;
                    line[k] = origin + u * Math.Cos(ang) + v * Math.Sin(ang);
                }
                parts.Add(new Part(
                    axisHandles[i],
                    line,
                    null,
                    line[16],
                    color => [ArcShape(origin, u, v, start, end, width, color)],
                    color => end - start < 2.0 * Math.PI
                        ? [ArcShape(origin, u, v, end, start + 2.0 * Math.PI, 1.0, new UiColor(color.R * BackShade, color.G * BackShade, color.B * BackShade, 1.0))]
                        : []));
            }
            var (vu, vv) = FaceOn(view, s * ViewRingFactor);
            var vline = new Vec3D[65];
            for (var k = 0; k <= 64; k++)
            {
                var ang = 2.0 * Math.PI * k / 64.0;
                vline[k] = origin + vu * Math.Cos(ang) + vv * Math.Sin(ang);
            }
            parts.Add(new Part(
                GizmoHandle.View,
                vline,
                null,
                origin,
                color => [ArcShape(origin, vu, vv, 0.0, 2.0 * Math.PI, width, color)]));
            return parts;
        }

        var center = gizmo.Tool == GizmoTool.Move ? CenterSquareHalfPx * scale * mpp : CenterCubeHalf * s;
        var grab = Math.Max(center, ReachPx * scale * mpp);
        parts.Add(new Part(
            GizmoHandle.Center,
            null,
            Square(grab),
            origin,
            color => gizmo.Tool == GizmoTool.Move
                ? [PolylineShape(Square(center), closed: true, OutlinePx * scale, color)]
                : CubeShapes(lens, origin, gizmo, center, color)));

        if (gizmo.Tool == GizmoTool.Move)
        {
            (GizmoHandle Handle, int I, int J, int K)[] planes =
            [
                (GizmoHandle.Xy, 0, 1, 2),
                (GizmoHandle.Xz, 0, 2, 1),
                (GizmoHandle.Yz, 1, 2, 0),
            ];
            foreach (var (h, i, j, k) in planes)
            {
                if (Math.Abs(Vec3D.Dot(gizmo.Axis(k), view)) < 0.2) continue;
                var u = gizmo.Axis(i);
                var v = gizmo.Axis(j);
                var near = PlaneNear * s;
                var far = PlaneFar * s;
                Vec3D[] corners =
                [
                    origin + u * near + v * near,
                    origin + u * far + v * near,
                    origin + u * far + v * far,
                    origin + u * near + v * far,
                ];
                var anchor = origin + u * ((near + far) * 0.5) + v * ((near + far) * 0.5);
                parts.Add(new Part(
                    h,
                    null,
                    corners,
                    anchor,
                    color =>
                    [
                        MeshShape(PointsArray([corners[0], corners[1], corners[2], corners[0], corners[2], corners[3]]), color with { A = PlaneAlpha }),
                        PolylineShape(corners, closed: true, OutlinePx * scale, color),
                    ]));
            }
        }

        var fromFrac = gizmo.Tool == GizmoTool.Move ? MoveShaftFrom : ScaleShaftFrom;
        var toFrac = gizmo.Tool == GizmoTool.Move ? MoveShaftTo : ScaleShaftTo;
        for (var i = 0; i < 3; i++)
        {
            var a = gizmo.Axis(i);
            if (Math.Abs(Vec3D.Dot(a, view)) > 0.97) continue;
            var shaftStart = origin + a * (fromFrac * s);
            var shaftEnd = origin + a * (toFrac * s);
            var tip = origin + a * (gizmo.Tool == GizmoTool.Move ? s : (CubeAt + CubeHalf) * s);
            var capCenter = origin + a * (CubeAt * s);
            parts.Add(new Part(
                axisHandles[i],
                [shaftStart, tip],
                null,
                origin + a * (s * 0.5),
                color =>
                {
                    var list = new List<JsonObject> { PolylineShape([shaftStart, shaftEnd], closed: false, width, color) };
                    if (gizmo.Tool == GizmoTool.Move)
                        list.Add(ConeShape(shaftEnd, tip, ConeRadius * s, color));
                    else
                        list.AddRange(CubeShapes(lens, capCenter, gizmo, CubeHalf * s, color));
                    return list;
                }));
        }
        return parts;
    }

    private static (double Start, double End) RingSpan(GizmoLens lens, GizmoPlacement gizmo, int i)
    {
        var u = gizmo.Axis((i + 1) % 3);
        var v = gizmo.Axis((i + 2) % 3);
        var view = TowardCamera(lens, gizmo.Origin);
        var cu = Vec3D.Dot(view, u);
        var cv = Vec3D.Dot(view, v);
        if (double.Hypot(cu, cv) < 0.05) return (0.0, 2.0 * Math.PI);
        var mid = Math.Atan2(cv, cu);
        return (mid - Math.PI * 0.5, mid + Math.PI * 0.5);
    }

    private static (Vec3D U, Vec3D V) FaceOn(Vec3D normal, double len)
    {
        var u = Vec3D.Normalize(Vec3D.Cross(Math.Abs(normal.Y) < 0.9 ? Vec3D.UnitY : Vec3D.UnitX, normal));
        return (u * len, Vec3D.Cross(normal, u) * len);
    }

    private static JsonObject ConeShape(Vec3D basePt, Vec3D tip, double radius, UiColor color)
    {
        var axis = Vec3D.Normalize(tip - basePt);
        var side = Vec3D.Normalize(Vec3D.Cross(axis, Math.Abs(axis.Y) < 0.9 ? Vec3D.UnitY : Vec3D.UnitX));
        var other = Vec3D.Cross(axis, side);
        const int n = 16;
        var rim = new Vec3D[n];
        for (var i = 0; i < n; i++)
        {
            var t = i * (2.0 * Math.PI / n);
            rim[i] = basePt + side * (Math.Cos(t) * radius) + other * (Math.Sin(t) * radius);
        }
        var positions = new JsonArray();
        for (var i = 0; i < n; i++)
        {
            var p = rim[i];
            var q = rim[(i + 1) % n];
            positions.Add((JsonNode)tip.ToJson());
            positions.Add((JsonNode)p.ToJson());
            positions.Add((JsonNode)q.ToJson());
            positions.Add((JsonNode)basePt.ToJson());
            positions.Add((JsonNode)q.ToJson());
            positions.Add((JsonNode)p.ToJson());
        }
        return MeshShape(positions, color);
    }

    private static List<JsonObject> CubeShapes(GizmoLens lens, Vec3D center, GizmoPlacement gizmo, double half, UiColor color)
    {
        var view = TowardCamera(lens, center);
        var shapes = new List<JsonObject>(3);
        for (var i = 0; i < 3; i++)
        {
            foreach (var sign in new[] { 1.0, -1.0 })
            {
                var normal = gizmo.Axis(i) * sign;
                var facing = Vec3D.Dot(normal, view);
                if (facing <= 0.0) continue;
                var u = gizmo.Axis((i + 1) % 3) * half;
                var v = gizmo.Axis((i + 2) % 3) * half;
                var c = center + normal * half;
                Vec3D[] corners = [c - u - v, c + u - v, c + u + v, c - u + v];
                var shade = 0.7 + 0.3 * facing;
                var shaded = new UiColor(color.R * shade, color.G * shade, color.B * shade, color.A);
                shapes.Add(MeshShape(PointsArray([corners[0], corners[1], corners[2], corners[0], corners[2], corners[3]]), shaded));
            }
        }
        return shapes;
    }

    private static CameraFrame FrameOf(GizmoLens lens) => new(
        lens.Camera.Position,
        CameraMath.ForwardOf(lens.Camera),
        CameraMath.RightOf(lens.Camera),
        CameraMath.UpOf(lens.Camera),
        lens.Camera.Projection == CameraProjection.Perspective,
        Math.Tan(lens.Camera.FovY * 0.5),
        lens.Width / Math.Max(lens.Height, 1.0));

    private static Ray InternalRayAt(GizmoLens lens, double x, double y)
    {
        var f = FrameOf(lens);
        var nx = (x / Math.Max(lens.Width, 1.0)) * 2.0 - 1.0;
        var ny = 1.0 - (y / Math.Max(lens.Height, 1.0)) * 2.0;
        if (f.Perspective)
            return new Ray(f.Position, Vec3D.Normalize(f.Forward + f.Right * (nx * f.Tan * f.Aspect) + f.Up * (ny * f.Tan)));
        var half = lens.Camera.Distance * f.Tan;
        return new Ray(f.Position + f.Right * (nx * half * f.Aspect) + f.Up * (ny * half), f.Forward);
    }

    private static double MetersPerPixel(GizmoLens lens, Vec3D p)
    {
        var f = FrameOf(lens);
        var depth = f.Perspective
            ? Math.Max(Vec3D.Dot(p - f.Position, f.Forward), lens.Camera.Near)
            : lens.Camera.Distance;
        return (2.0 * depth * f.Tan) / Math.Max(lens.Height, 1.0);
    }

    private static Vec3D TowardCamera(GizmoLens lens, Vec3D p)
    {
        var f = FrameOf(lens);
        return f.Perspective ? Vec3D.Normalize(f.Position - p) : -f.Forward;
    }

    private static double? AlongAxis(GizmoLens lens, Vec3D origin, Vec3D axis, double x, double y)
    {
        var from = Project(lens, origin);
        var to = Project(lens, origin + axis * (MetersPerPixel(lens, origin) * 100.0));
        if (!from.HasValue || !to.HasValue) return null;
        var dx = to.Value.X - from.Value.X;
        var dy = to.Value.Y - from.Value.Y;
        var denomLen = dx * dx + dy * dy;
        var k = ((x - from.Value.X) * dx + (y - from.Value.Y) * dy) / (denomLen > 0.0 ? denomLen : 1.0);
        var ray = InternalRayAt(lens, from.Value.X + k * dx, from.Value.Y + k * dy);
        var w = origin - ray.Origin;
        var b = Vec3D.Dot(axis, ray.Dir);
        var denom = 1.0 - b * b;
        return denom < 1e-6 ? null : (b * Vec3D.Dot(ray.Dir, w) - Vec3D.Dot(axis, w)) / denom;
    }

    private static Vec3D? OnPlane(Vec3D origin, Vec3D normal, Ray ray)
    {
        var facing = Vec3D.Dot(ray.Dir, normal);
        if (Math.Abs(facing) < 1e-6) return null;
        var s = Vec3D.Dot(origin - ray.Origin, normal) / facing;
        return s < 0.0 ? null : ray.Origin + ray.Dir * s;
    }

    private static int AxisIndexOf(GizmoHandle h) => h switch
    {
        GizmoHandle.X => 0,
        GizmoHandle.Y => 1,
        GizmoHandle.Z => 2,
        _ => -1,
    };

    private static Vec3D RingAxis(GizmoPlacement gizmo, GizmoHandle handle, GizmoLens lens) =>
        handle == GizmoHandle.View ? TowardCamera(lens, gizmo.Origin) : gizmo.Axis(AxisIndexOf(handle));

    private static Vec3D SlidePlane(GizmoPlacement gizmo, GizmoHandle handle, GizmoLens lens) => handle switch
    {
        GizmoHandle.Xy => gizmo.AxisZ,
        GizmoHandle.Xz => gizmo.AxisY,
        GizmoHandle.Yz => gizmo.AxisX,
        _ => TowardCamera(lens, gizmo.Origin),
    };

    private static double SnapTo(double value, double? step) =>
        step is { } s && s > 0.0 ? Math.Round(value / s, MidpointRounding.AwayFromZero) * s : value;

    private static double DistanceToSegment(double x, double y, (double X, double Y) a, (double X, double Y) b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        var t = Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / (lenSq > 0.0 ? lenSq : 1.0), 0.0, 1.0);
        return double.Hypot(x - a.X - t * dx, y - a.Y - t * dy);
    }

    private static bool InsideConvex(double x, double y, (double X, double Y)[] corners)
    {
        var sign = 0;
        for (var i = 0; i < corners.Length; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Length];
            var cross = (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);
            var s = Math.Sign(cross);
            if (s == 0) continue;
            if (sign != 0 && s != sign) return false;
            sign = s;
        }
        return true;
    }

    private static QuatD Compose(QuatD a, QuatD b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    private static QuatD Conjugate(QuatD q) => new(-q.X, -q.Y, -q.Z, q.W);

    private static QuatD NormalizeQuat(QuatD q)
    {
        var n = Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        return n > 0.0 ? new(q.X / n, q.Y / n, q.Z / n, q.W / n) : QuatD.Identity;
    }

    private static Vec3D Rotate(QuatD q, Vec3D v)
    {
        var qv = new Vec3D(q.X, q.Y, q.Z);
        var t = Vec3D.Cross(qv, v) * 2.0;
        return v + t * q.W + Vec3D.Cross(qv, t);
    }

    private static QuatD AboutAxis(Vec3D axis, double angle)
    {
        var u = Vec3D.Normalize(axis);
        var s = Math.Sin(angle * 0.5);
        return new(u.X * s, u.Y * s, u.Z * s, Math.Cos(angle * 0.5));
    }

    private static double[] MatrixOf(GizmoPose pose)
    {
        double x = pose.Rotation.X, y = pose.Rotation.Y, z = pose.Rotation.Z, w = pose.Rotation.W;
        double sx = pose.Scale.X, sy = pose.Scale.Y, sz = pose.Scale.Z;
        return
        [
            (1.0 - 2.0 * (y * y + z * z)) * sx, 2.0 * (x * y - w * z) * sy, 2.0 * (x * z + w * y) * sz, pose.Translation.X,
            2.0 * (x * y + w * z) * sx, (1.0 - 2.0 * (x * x + z * z)) * sy, 2.0 * (y * z - w * x) * sz, pose.Translation.Y,
            2.0 * (x * z - w * y) * sx, 2.0 * (y * z + w * x) * sy, (1.0 - 2.0 * (x * x + y * y)) * sz, pose.Translation.Z,
        ];
    }

    private static double[] Multiply(double[] a, double[] b)
    {
        var outArr = new double[12];
        for (var r = 0; r < 12; r += 4)
        {
            for (var c = 0; c < 4; c++)
            {
                outArr[r + c] = a[r] * b[c] + a[r + 1] * b[4 + c] + a[r + 2] * b[8 + c] + (c == 3 ? a[r + 3] : 0.0);
            }
        }
        return outArr;
    }

    internal static double[] WorldOf(GizmoTarget t) => Multiply(t.ParentMatrix, MatrixOf(t.Local));
    private static Vec3D TranslationOf(double[] m) => new(m[3], m[7], m[11]);

    private static Vec3D TransformPoint(double[] m, Vec3D p) => new(
        m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3],
        m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7],
        m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11]);

    private static double[]? InvertAffine(double[] m)
    {
        double a = m[0], b = m[1], c = m[2];
        double d = m[4], e = m[5], f = m[6];
        double g = m[8], h = m[9], i = m[10];
        var r0 = new Vec3D(e * i - f * h, c * h - b * i, b * f - c * e);
        var r1 = new Vec3D(f * g - d * i, a * i - c * g, c * d - a * f);
        var r2 = new Vec3D(d * h - e * g, b * g - a * h, a * e - b * d);
        var det = a * r0.X + b * r1.X + c * r2.X;
        if (Math.Abs(det) < 1e-12) return null;
        var inv = 1.0 / det;
        var t = TranslationOf(m);
        r0 *= inv; r1 *= inv; r2 *= inv;
        return
        [
            r0.X, r0.Y, r0.Z, -Vec3D.Dot(r0, t),
            r1.X, r1.Y, r1.Z, -Vec3D.Dot(r1, t),
            r2.X, r2.Y, r2.Z, -Vec3D.Dot(r2, t),
        ];
    }

    private static QuatD RotationOf(double[] m)
    {
        var col0 = new Vec3D(m[0], m[4], m[8]);
        var col1 = new Vec3D(m[1], m[5], m[9]);
        var c0 = Vec3D.Normalize(col0);
        var c1 = Vec3D.Normalize(col1 - c0 * Vec3D.Dot(col1, c0));
        var c2 = Vec3D.Cross(c0, c1);
        double r00 = c0.X, r10 = c0.Y, r20 = c0.Z;
        double r01 = c1.X, r11 = c1.Y, r21 = c1.Z;
        double r02 = c2.X, r12 = c2.Y, r22 = c2.Z;
        var trace = r00 + r11 + r22;
        QuatD q;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            q = new((r21 - r12) / s, (r02 - r20) / s, (r10 - r01) / s, s * 0.25);
        }
        else if (r00 > r11 && r00 > r22)
        {
            var s = Math.Sqrt(1.0 + r00 - r11 - r22) * 2.0;
            q = new(s * 0.25, (r01 + r10) / s, (r02 + r20) / s, (r21 - r12) / s);
        }
        else if (r11 > r22)
        {
            var s = Math.Sqrt(1.0 + r11 - r00 - r22) * 2.0;
            q = new((r01 + r10) / s, s * 0.25, (r12 + r21) / s, (r02 - r20) / s);
        }
        else
        {
            var s = Math.Sqrt(1.0 + r22 - r00 - r11) * 2.0;
            q = new((r02 + r20) / s, (r12 + r21) / s, s * 0.25, (r10 - r01) / s);
        }
        return NormalizeQuat(q);
    }

    private static JsonArray PointsArray(IReadOnlyList<Vec3D> pts)
    {
        var arr = new JsonArray();
        foreach (var p in pts) arr.Add((JsonNode)p.ToJson());
        return arr;
    }

    private static JsonArray ColorArray(UiColor c) => new(c.R, c.G, c.B, c.A);

    private static JsonObject PolylineShape(IReadOnlyList<Vec3D> pts, bool closed, double width, UiColor color) => new()
    {
        ["kind"] = "polyline",
        ["points"] = PointsArray(pts),
        ["closed"] = closed,
        ["width"] = width,
        ["color"] = ColorArray(color),
        ["depthTest"] = false,
    };

    private static JsonObject ArcShape(Vec3D center, Vec3D x, Vec3D y, double start, double end, double width, UiColor color) => new()
    {
        ["kind"] = "arc",
        ["center"] = center.ToJson(),
        ["x"] = x.ToJson(),
        ["y"] = y.ToJson(),
        ["start"] = start,
        ["end"] = end,
        ["width"] = width,
        ["color"] = ColorArray(color),
        ["depthTest"] = false,
    };

    private static JsonObject MeshShape(JsonArray positions, UiColor color) => new()
    {
        ["kind"] = "mesh",
        ["positions"] = positions,
        ["color"] = ColorArray(color),
        ["depthTest"] = false,
    };
}
