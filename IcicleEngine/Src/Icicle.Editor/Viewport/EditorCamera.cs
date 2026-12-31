using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Editor.Dnd;
using Icicle.Editor.Protocol;

namespace Icicle.Editor.Viewport;

/// <summary>Double-precision 3D vector used by viewport camera and gizmo math.</summary>
public readonly record struct Vec3D(double X, double Y, double Z)
{
    public static readonly Vec3D Zero = new(0.0, 0.0, 0.0);
    public static readonly Vec3D UnitX = new(1.0, 0.0, 0.0);
    public static readonly Vec3D UnitY = new(0.0, 1.0, 0.0);
    public static readonly Vec3D UnitZ = new(0.0, 0.0, 1.0);

    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public double this[int i] => i switch { 0 => X, 1 => Y, 2 => Z, _ => throw new ArgumentOutOfRangeException(nameof(i)) };

    public static Vec3D operator +(Vec3D a, Vec3D b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3D operator -(Vec3D a, Vec3D b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3D operator -(Vec3D a) => new(-a.X, -a.Y, -a.Z);
    public static Vec3D operator *(Vec3D a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    public static double Dot(Vec3D a, Vec3D b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static Vec3D Cross(Vec3D a, Vec3D b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);
    public static Vec3D Normalize(Vec3D v)
    {
        var len = v.Length;
        return len > 0.0 ? v * (1.0 / len) : Zero;
    }

    public (double X, double Y, double Z) ToTuple() => (X, Y, Z);
    public JsonArray ToJson() => new((JsonNode?)JsonValue.Create(X), (JsonNode?)JsonValue.Create(Y), (JsonNode?)JsonValue.Create(Z));
    public ImmutableArray<double> ToImmutable() => [X, Y, Z];
}

public enum CameraProjection
{
    Perspective,
    Orthographic,
}

public enum PresetView
{
    Top,
    Bottom,
    Front,
    Back,
    Right,
    Left,
}

/// <summary>Axis-aligned world-space bounding box as returned by <c>render.bounds</c>.</summary>
public readonly record struct WorldBox(Vec3D Min, Vec3D Max)
{
    public Vec3D Center => new((Min.X + Max.X) * 0.5, (Min.Y + Max.Y) * 0.5, (Min.Z + Max.Z) * 0.5);
    public Vec3D HalfSize => new((Max.X - Min.X) * 0.5, (Max.Y - Min.Y) * 0.5, (Max.Z - Min.Z) * 0.5);
}

/// <summary>Editor camera state for one Viewport cell (looks down -Z with +Y up).</summary>
public sealed record EditorCamera(
    Vec3D Position,
    double Yaw,
    double Pitch,
    double Distance,
    CameraProjection Projection,
    double FovY,
    double Near,
    double Far,
    double Speed);

/// <summary>The part of an <see cref="EditorCamera"/> a View Override carries: everything except navigation speed.</summary>
internal readonly record struct CameraKey(
    Vec3D Position,
    double Yaw,
    double Pitch,
    double Distance,
    CameraProjection Projection,
    double FovY,
    double Near,
    double Far)
{
    public static CameraKey From(EditorCamera c) =>
        new(c.Position, c.Yaw, c.Pitch, c.Distance, c.Projection, c.FovY, c.Near, c.Far);

    public EditorCamera ToCamera() =>
        new(Position, Yaw, Pitch, Distance, Projection, FovY, Near, Far, CameraMath.DefaultSpeed);
}

/// <summary>Pure math operations for <see cref="EditorCamera"/>.</summary>
public static class CameraMath
{
    public const double DefaultPivotDistance = 10.0;
    public const double DefaultSpeed = 4.0;
    private const double PitchLimit = Math.PI * 0.5 - 1e-3;
    private const double MinDistance = 0.01;

    public static readonly ImmutableArray<(PresetView View, string Id, double Yaw, double Pitch, string TitleKey, string CommandKey)> Presets =
    [
        (PresetView.Top, "top", 0.0, -Math.PI * 0.5, "top", "viewTop"),
        (PresetView.Bottom, "bottom", 0.0, Math.PI * 0.5, "bottom", "viewBottom"),
        (PresetView.Front, "front", 0.0, 0.0, "front", "viewFront"),
        (PresetView.Back, "back", Math.PI, 0.0, "back", "viewBack"),
        (PresetView.Right, "right", Math.PI * 0.5, 0.0, "right", "viewRight"),
        (PresetView.Left, "left", -Math.PI * 0.5, 0.0, "left", "viewLeft"),
    ];

    public static string ToId(this PresetView view) => view switch
    {
        PresetView.Top => "top",
        PresetView.Bottom => "bottom",
        PresetView.Front => "front",
        PresetView.Back => "back",
        PresetView.Right => "right",
        PresetView.Left => "left",
        _ => throw new ArgumentOutOfRangeException(nameof(view), view, null),
    };

    public static bool TryParsePreset(string id, out PresetView view)
    {
        switch (id)
        {
            case "top": view = PresetView.Top; return true;
            case "bottom": view = PresetView.Bottom; return true;
            case "front": view = PresetView.Front; return true;
            case "back": view = PresetView.Back; return true;
            case "right": view = PresetView.Right; return true;
            case "left": view = PresetView.Left; return true;
            default: view = default; return false;
        }
    }

    public static Vec3D ForwardOf(EditorCamera camera)
    {
        var c = Math.Cos(camera.Pitch);
        return new(-Math.Sin(camera.Yaw) * c, Math.Sin(camera.Pitch), -Math.Cos(camera.Yaw) * c);
    }

    public static Vec3D RightOf(EditorCamera camera) =>
        new(Math.Cos(camera.Yaw), 0.0, -Math.Sin(camera.Yaw));

    public static Vec3D UpOf(EditorCamera camera) =>
        Vec3D.Cross(RightOf(camera), ForwardOf(camera));

    public static Vec3D PivotOf(EditorCamera camera) =>
        camera.Position + ForwardOf(camera) * camera.Distance;

    public static ImmutableArray<double> RotationOf(EditorCamera camera)
    {
        var y = camera.Yaw * 0.5;
        var p = camera.Pitch * 0.5;
        return
        [
            Math.Cos(y) * Math.Sin(p),
            Math.Sin(y) * Math.Cos(p),
            -Math.Sin(y) * Math.Sin(p),
            Math.Cos(y) * Math.Cos(p),
        ];
    }

    public static EditorCameraProjectionState ProjectionStateOf(EditorCamera camera)
    {
        // It begins with what the camera of the Scene sees, and what it is moved away from stays in sight.
        var far = Math.Max(camera.Far, 4.0 * camera.Distance);
        return camera.Projection == CameraProjection.Perspective
            ? new("perspective", camera.Near, far, FovY: camera.FovY)
            : new("orthographic", camera.Near, far, Height: 2.0 * camera.Distance * Math.Tan(camera.FovY * 0.5));
    }

    public static JsonObject ViewOverrideJson(EditorCamera camera) => new()
    {
        ["transform"] = TransformJson(camera),
        ["projection"] = ProjectionStateOf(camera).ToJson(),
    };

    /// <summary>The translation and rotation of an Entity that looks as <paramref name="camera"/> does.</summary>
    public static JsonObject TransformJson(EditorCamera camera)
    {
        var rot = RotationOf(camera);
        return new JsonObject
        {
            ["translation"] = camera.Position.ToJson(),
            ["rotation"] = new JsonArray(rot[0], rot[1], rot[2], rot[3]),
        };
    }

    public static EditorCameraState ToProtocolState(EditorCamera camera) => new(
        Translation: camera.Position.ToImmutable(),
        Rotation: RotationOf(camera),
        Projection: ProjectionStateOf(camera),
        View: camera.Projection == CameraProjection.Orthographic && PresetOf(camera) is { } p ? p.ToId() : null,
        Distance: camera.Distance,
        Speed: camera.Speed);

    /// <summary>Reconstructs an <see cref="EditorCamera"/> from column-major <c>view</c> and reversed-depth <c>projection</c> matrices.</summary>
    public static EditorCamera FromView(IReadOnlyList<double> view, IReadOnlyList<double> projection)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(projection);
        if (view.Count < 16) throw new ArgumentException("View matrix must contain at least 16 elements.", nameof(view));
        var px = -(view[0] * view[12] + view[1] * view[13] + view[2] * view[14]);
        var py = -(view[4] * view[12] + view[5] * view[13] + view[6] * view[14]);
        var pz = -(view[8] * view[12] + view[9] * view[13] + view[10] * view[14]);
        var (kind, fovY, near, far) = ParseProjection(projection);
        var forward = SafeForward(-view[2], -view[6], -view[10]);
        var (yaw, pitch) = Aim(forward);
        return new EditorCamera(
            Position: new Vec3D(double.IsFinite(px) ? px : 0.0, double.IsFinite(py) ? py : 0.0, double.IsFinite(pz) ? pz : 0.0),
            Yaw: yaw,
            Pitch: pitch,
            Distance: DefaultPivotDistance,
            Projection: kind,
            FovY: fovY,
            Near: near,
            Far: far,
            Speed: DefaultSpeed);
    }

    /// <summary>Reconstructs an <see cref="EditorCamera"/> from a row-major 3×4 world-from-view <c>transform</c> and column-major reversed-depth <c>projection</c> matrix.</summary>
    public static EditorCamera FromTransform(IReadOnlyList<double> transform, IReadOnlyList<double> projection)
    {
        ArgumentNullException.ThrowIfNull(transform);
        ArgumentNullException.ThrowIfNull(projection);
        if (transform.Count < 12) throw new ArgumentException("Transform matrix must contain at least 12 elements.", nameof(transform));
        var px = double.IsFinite(transform[3]) ? transform[3] : 0.0;
        var py = double.IsFinite(transform[7]) ? transform[7] : 0.0;
        var pz = double.IsFinite(transform[11]) ? transform[11] : 0.0;
        var (kind, fovY, near, far) = ParseProjection(projection);
        var forward = SafeForward(-transform[2], -transform[6], -transform[10]);
        var (yaw, pitch) = Aim(forward);
        return new EditorCamera(
            Position: new Vec3D(px, py, pz),
            Yaw: yaw,
            Pitch: pitch,
            Distance: DefaultPivotDistance,
            Projection: kind,
            FovY: fovY,
            Near: near,
            Far: far,
            Speed: DefaultSpeed);
    }

    private static Vec3D SafeForward(double fx, double fy, double fz)
    {
        var normalized = Vec3D.Normalize(new Vec3D(fx, fy, fz));
        return normalized != Vec3D.Zero &&
               double.IsFinite(normalized.X) &&
               double.IsFinite(normalized.Y) &&
               double.IsFinite(normalized.Z)
            ? normalized
            : new Vec3D(0.0, 0.0, -1.0);
    }

    private static (CameraProjection Kind, double FovY, double Near, double Far) ParseProjection(IReadOnlyList<double> projection)
    {
        if (projection.Count < 16) throw new ArgumentException("Projection matrix must contain at least 16 elements.", nameof(projection));
        const double defaultFovY = Math.PI * 0.25;
        const double defaultNear = 0.1;
        const double defaultFar = 1000.0;
        var perspective = projection[15] == 0.0;
        var p5 = projection[5];
        var p10 = projection[10];
        var p14 = projection[14];
        double near, far, fovY;
        if (perspective)
        {
            far = p10 != 0.0 ? p14 / p10 : defaultFar;
            near = (1.0 + p10) != 0.0 ? p14 / (1.0 + p10) : defaultNear;
            fovY = p5 > 0.0 ? 2.0 * Math.Atan(1.0 / p5) : defaultFovY;
        }
        else
        {
            far = p10 != 0.0 ? p14 / p10 : defaultFar;
            near = p10 != 0.0 ? far - 1.0 / p10 : defaultNear;
            fovY = p5 > 0.0 ? 2.0 * Math.Atan(1.0 / p5 / DefaultPivotDistance) : defaultFovY;
        }
        if (!double.IsFinite(fovY) || fovY <= 0.0 || fovY >= Math.PI) fovY = defaultFovY;
        if (!double.IsFinite(near) || !double.IsFinite(far) || far <= near || (perspective && near <= 0.0))
        {
            near = defaultNear;
            far = defaultFar;
        }
        return (perspective ? CameraProjection.Perspective : CameraProjection.Orthographic, fovY, near, far);
    }

    public static EditorCamera FromPose(EditorCamera camera, Vec3D translation, IReadOnlyList<double> rotation)
    {
        double x = rotation[0], y = rotation[1], z = rotation[2], w = rotation[3];
        var forward = new Vec3D(
            -2.0 * (x * z + w * y),
            -2.0 * (y * z - w * x),
            -(1.0 - 2.0 * (x * x + y * y)));
        var (yaw, pitch) = Aim(forward);
        return camera with { Position = translation, Yaw = yaw, Pitch = pitch };
    }

    public static EditorCamera Look(EditorCamera camera, double deltaYaw, double deltaPitch) =>
        camera with
        {
            Yaw = camera.Yaw + deltaYaw,
            Pitch = Math.Clamp(camera.Pitch + deltaPitch, -PitchLimit, PitchLimit),
        };

    public static EditorCamera Orbit(EditorCamera camera, double deltaYaw, double deltaPitch, Vec3D? pivot = null)
    {
        var p = pivot ?? PivotOf(camera);
        var dist = (p - camera.Position).Length;
        var turned = Look(camera, deltaYaw, deltaPitch);
        return turned with { Distance = dist, Position = p - ForwardOf(turned) * dist };
    }

    public static EditorCamera Pan(EditorCamera camera, double right, double up) =>
        camera with { Position = camera.Position + RightOf(camera) * right + UpOf(camera) * up };

    public static EditorCamera Dolly(EditorCamera camera, double meters)
    {
        var step = Math.Min(meters, camera.Distance - MinDistance);
        return camera with
        {
            Position = camera.Position + ForwardOf(camera) * step,
            Distance = camera.Distance - step,
        };
    }

    /// <summary>View ray through normalized image coordinates <c>(u, v)</c> in <c>[-1, 1]</c> (+v up).</summary>
    public static DropRay RayOf(EditorCamera camera, double u, double v, double aspect)
    {
        var forward = ForwardOf(camera);
        var right = RightOf(camera);
        var up = UpOf(camera);
        var half = Math.Tan(camera.FovY * 0.5);
        if (camera.Projection == CameraProjection.Orthographic)
        {
            var h = half * camera.Distance;
            var origin = camera.Position + right * (u * h * aspect) + up * (v * h);
            return new DropRay(origin.ToTuple(), forward.ToTuple());
        }
        var dir = Vec3D.Normalize(forward + right * (u * half * aspect) + up * (v * half));
        return new DropRay(camera.Position.ToTuple(), dir.ToTuple());
    }

    public static EditorCamera DollyToward(EditorCamera camera, double u, double v, double aspect, double meters)
    {
        var step = Math.Min(meters, camera.Distance - MinDistance);
        if (camera.Projection == CameraProjection.Orthographic)
        {
            var slide = step * Math.Tan(camera.FovY * 0.5);
            var moved = Dolly(camera, step);
            return moved with
            {
                Position = moved.Position + RightOf(camera) * (u * slide * aspect) + UpOf(camera) * (v * slide),
            };
        }
        var ray = RayOf(camera, u, v, aspect);
        var dir = new Vec3D(ray.Dir.X, ray.Dir.Y, ray.Dir.Z);
        var ahead = Vec3D.Dot(dir, ForwardOf(camera));
        return camera with
        {
            Position = camera.Position + dir * step,
            Distance = Math.Max(MinDistance, camera.Distance - step * ahead),
        };
    }

    public static EditorCamera Fly(EditorCamera camera, double right, double up, double forward) =>
        camera with
        {
            Position = camera.Position + RightOf(camera) * right + ForwardOf(camera) * forward + Vec3D.UnitY * up,
        };

    public static EditorCamera Frame(EditorCamera camera, WorldBox box)
    {
        var radius = Math.Max(box.HalfSize.Length, 0.25);
        var distance = radius / Math.Sin(camera.FovY * 0.5);
        return camera with
        {
            Distance = distance,
            Position = box.Center - ForwardOf(camera) * distance,
        };
    }

    public static EditorCamera Preset(EditorCamera camera, PresetView preset)
    {
        var (_, _, yaw, pitch, _, _) = Presets.First(p => p.View == preset);
        var pivot = PivotOf(camera);
        var turned = camera with { Yaw = yaw, Pitch = pitch, Projection = CameraProjection.Orthographic };
        return turned with { Position = pivot - ForwardOf(turned) * camera.Distance };
    }

    public static PresetView? PresetOf(EditorCamera camera)
    {
        static bool Near(double a, double b) => Math.Abs(Math.Atan2(Math.Sin(a - b), Math.Cos(a - b))) < 1e-6;
        foreach (var (view, _, yaw, pitch, _, _) in Presets)
        {
            if (Near(camera.Pitch, pitch) && (Math.Abs(pitch) > 1.0 || Near(camera.Yaw, yaw)))
                return view;
        }
        return null;
    }

    /// <summary>The plane the Ground Grid lies in: the one a preset view faces, else the ground, which a flat World has in <c>xy</c>.</summary>
    public static string GridPlane(EditorCamera? camera, bool flat) =>
        (camera is { Projection: CameraProjection.Orthographic } ? PresetOf(camera) : null) switch
        {
            PresetView.Front or PresetView.Back => "xy",
            PresetView.Right or PresetView.Left => "yz",
            PresetView.Top or PresetView.Bottom => "xz",
            _ => flat ? "xy" : "xz",
        };

    private static (double Yaw, double Pitch) Aim(Vec3D forward) =>
        (Math.Atan2(-forward.X, -forward.Z), Math.Asin(Math.Clamp(forward.Y, -1.0, 1.0)));
}
