using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Render;

namespace Icicle.Cutscenes;

/// <summary>
/// A place that a Cutscene shows the World from, looking along -Z. It draws nothing by itself. As a child of what it films it moves
/// along, and keys on its <see cref="Transform"/> make it travel.
/// </summary>
[IcicleComponent("icicle.Shot", Icon = "look-at", IconRank = 80, Requires = [typeof(Transform)])]
public partial struct Shot
{
    /// <summary>Angle seen from bottom to top; 0 takes that of the Camera of the game.</summary>
    [IcicleField(Animatable = true, Min = 0, Max = 3.1, Unit = "rad")]
    public float FovY;
    /// <summary>Whom it turns to, wherever that goes; without one it looks as its Transform is turned.</summary>
    public Entity LookAt;
    /// <summary>The point that <see cref="LookAt"/> means, seen from the place of that Entity along the axes of the world: 1.6 upwards is the face of a standing person.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 LookOffset;
    /// <summary>How far it sways to each side at most; 0 for a still picture.</summary>
    [IcicleField(Animatable = true, Min = 0, Unit = "rad")]
    public float Shake;
    /// <summary>About how often it sways in a second: 1 for a camera held in the hand, 10 for an explosion.</summary>
    [IcicleField(Min = 0)]
    public float ShakeSpeed = 1f;
}

/// <summary>Has the Cameras of the game show the shots of Cutscenes: by what a Camera shows, never by where it is.</summary>
internal sealed class ShotCameras
{
    /// <summary>Seconds in which the bars come in at the beginning and go at the end.</summary>
    private const float BarSeconds = 0.5f;

    private readonly record struct Pose(Vector3 Place, Quaternion Turn, float FovY);

    /// <summary>What a Camera showed last.</summary>
    /// <param name="Shot">The number of the shot, or -1 before the first.</param>
    /// <param name="IsGame">Whether that was just what the game shows.</param>
    private readonly record struct Last(Entity Cutscene, int Shot, bool IsGame);

    private Dictionary<Entity, Last> _last = [];
    private Dictionary<Entity, Last> _now = [];
    private readonly HashSet<Entity> _cameras = [];
    private readonly HashSet<uint> _players = [];

    /// <summary>What each Camera showed in the last Step: a game that goes back would not know without it which of them to give back.</summary>
    public object Capture() => new Dictionary<Entity, Last>(_last);

    public void GoBack(object image) => _last = new((Dictionary<Entity, Last>)image);

    /// <summary>The Cameras of a Cutscene that has yet to start are told that they may be covered, for that takes a moment to prepare.</summary>
    public void Prepare(World world, in Cutscene cutscene, CutsceneData data)
    {
        if (data is { Fade: null, Bars: null }) return;
        FindCameras(world, cutscene);
        foreach (var camera in _cameras)
        {
            if (!world.Has<CameraShown>(camera)) world.Set(camera, new CameraShown());
        }
    }

    /// <summary>Finds the one that it names, or else the main Camera of every player: also of those at other machines, whose World is the same as this one.</summary>
    private void FindCameras(World world, in Cutscene cutscene)
    {
        _cameras.Clear();
        if (!cutscene.Camera.IsNone)
        {
            if (world.Has<Camera>(cutscene.Camera)) _cameras.Add(cutscene.Camera);
            return;
        }
        _players.Clear();
        foreach (var (_, camera) in Query<Camera>.In(world))
        {
            if (camera is { Target: CameraTarget.Window, Player: not 0 }) _players.Add(camera.Player);
        }
        foreach (var player in _players)
        {
            if (WindowCamera.TryFind(world, player, out var main)) _cameras.Add(main);
        }
        // Whoever has no Camera of their own looks through the one for all. Beside those of the players, one in a part of the window is a map or a mirror.
        if (WindowCamera.TryFind(world, 0, out var shared) && (_cameras.Count == 0 || world.Get<Camera>(shared).Viewport == new Vector4(0f, 0f, 1f, 1f))) _cameras.Add(shared);
    }

    /// <summary>Shows the picture of <paramref name="cutscene"/> at its second, on those of its Cameras that show no other one already. <paramref name="find"/> gives the Entity of a name of its file.</summary>
    public void Show(World world, Entity entity, in Cutscene cutscene, CutscenePlan plan, Func<int, Entity> find)
    {
        if (plan.Data is { Shots.Count: 0, Fade: null, Bars: null }) return;
        FindCameras(world, cutscene);
        foreach (var camera in _cameras)
        {
            if (!_now.ContainsKey(camera) && world.TryGet(camera, out GlobalTransform own)) Show(world, camera, own, entity, cutscene.Time, plan, find);
        }
    }

    private void Show(World world, Entity camera, in GlobalTransform own, Entity entity, float time, CutscenePlan plan, Func<int, Entity> find)
    {
        var data = plan.Data;

        var at = -1;
        while (at + 1 < data.Shots.Count && data.Shots[at + 1].At <= time) at++;
        var shot = at < 0 ? null : data.Shots[at];
        var part = shot is null || shot.Blend == 0f ? 1f : Math.Clamp((time - shot.At) / shot.Blend, 0f, 1f);
        var game = new Pose(own.Translation, TurnOf(own), world.TryGet(camera, out Projection lens) ? lens.FovY : 0f);
        var to = at < 0 ? null : Of(plan.Views[at]);
        var from = part < 1f && at > 0 ? Of(plan.Views[at - 1]) : null;
        var isGame = to is null && (part >= 1f || from is null);

        var shown = new CameraShown { Cut = world.TryGet(camera, out CameraShown before) ? before.Cut : 0u };
        if (Jumped(_last.TryGetValue(camera, out var last) ? last : new Last(entity, -1, true), entity, at, isGame, data)) shown.Cut++;
        _now[camera] = new Last(entity, at, isGame);

        if (!isGame)
        {
            var pose = to ?? game;
            if (part < 1f)
            {
                var start = from ?? game;
                var s = shot!.Linear ? part : part * part * (3f - 2f * part);
                pose = new Pose(SimMath.Lerp(start.Place, pose.Place, s), SimMath.Slerp(start.Turn, pose.Turn, s), SimMath.Lerp(start.FovY, pose.FovY, s));
            }
            (shown.Place, shown.Turn, shown.FovY) = (pose.Place, pose.Turn, pose.FovY);
        }
        if (data.Fade is { } fade) shown.Cover = new Vector4(fade.Color, ValueAt(fade.Times, fade.Values, time));
        if (data.Bars is { } bars) (shown.Bars, shown.BarsIn) = (bars, Math.Clamp(MathF.Min(time, data.Duration - time) / BarSeconds, 0f, 1f));
        if (!shown.Equals(before)) world.Set(camera, shown);

        // An Entity that is gone takes its shot along: then the game's own picture is there.
        Pose? Of(int view) => view < 0 || find(view) is var eye && (eye.IsNone || !world.TryGet(eye, out Shot of) || !world.TryGet(eye, out GlobalTransform place))
            ? null : PoseOf(world, of, place, time, game.FovY);
    }

    /// <summary>After all of them were shown: what no Cutscene shows any more is the game's again.</summary>
    public void End(World world)
    {
        foreach (var (camera, last) in _last)
        {
            if (_now.ContainsKey(camera) || !world.TryGet(camera, out CameraShown shown)) continue;
            world.Set(camera, new CameraShown { Cut = last.IsGame ? shown.Cut : shown.Cut + 1 });
        }
        (_last, _now) = (_now, _last);
        _now.Clear();
    }

    /// <summary>Whether the picture does not go on from the one before: a shot without a blend began, or there was a jump in time.</summary>
    private static bool Jumped(Last last, Entity cutscene, int shot, bool isGame, CutsceneData data)
    {
        if (last.IsGame && isGame) return false;
        if (last.Cutscene != cutscene) return !last.IsGame || Cuts(0);
        return shot < last.Shot || Cuts(last.Shot + 1);

        bool Cuts(int first)
        {
            for (var i = first; i <= shot; i++)
            {
                if (data.Shots[i].Blend == 0f) return true;
            }
            return false;
        }
    }

    private static Pose PoseOf(World world, in Shot shot, in GlobalTransform place, float time, float fovY)
    {
        var (eye, turn) = (place.Translation, TurnOf(place));
        if (!shot.LookAt.IsNone && world.TryGet(shot.LookAt, out GlobalTransform target))
        {
            var back = eye - (target.Translation + shot.LookOffset);
            if (back.Length() is > 1e-4f and var far)
                turn = SimMath.YawPitchRoll(SimMath.Atan2(back.X, back.Z), -SimMath.Asin(Math.Clamp(back.Y / far, -1f, 1f)), 0f);
        }
        if (shot.Shake > 0f)
        {
            var phase = MathF.Tau * shot.ShakeSpeed * time;
            // Rates without a common measure, so that it does not repeat; each sum stays between -1 and 1.
            float Sway(float a, float b) => 0.6f * SimMath.Sin(phase * 0.83f + a) + 0.4f * SimMath.Sin(phase * 1.71f + b);
            turn *= SimMath.YawPitchRoll(shot.Shake * Sway(0f, 1.3f), shot.Shake * Sway(2.1f, 4.4f), 0.5f * shot.Shake * Sway(3.7f, 0.6f));
        }
        return new Pose(eye, Quaternion.Normalize(turn), shot.FovY > 0f ? shot.FovY : fovY);
    }

    private static Quaternion TurnOf(in GlobalTransform global) =>
        TransformMath.TransformUnder(
            [global.X.X, global.X.Y, global.X.Z, global.X.W, global.Y.X, global.Y.Y, global.Y.Z, global.Y.W, global.Z.X, global.Z.Y, global.Z.Z, global.Z.W]) is { HasValue: true } own
            ? own.Value.Rotation : Quaternion.Identity;

    private static float ValueAt(float[] times, float[] values, float time)
    {
        var next = Array.FindIndex(times, t => t > time);
        if (next < 0) return values[^1];
        return next == 0 ? values[0] : SimMath.Lerp(values[next - 1], values[next], (time - times[next - 1]) / (times[next] - times[next - 1]));
    }
}
