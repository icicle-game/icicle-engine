using System.Collections.Immutable;
using Icicle.UI.Icons;

namespace Icicle.Editor;

/// <summary>Maps Components, sets of them, and Plugins to Editor <see cref="IconName"/> values.</summary>
public static class Icons
{
    private static readonly ImmutableArray<(string Component, IconName Icon)> EntityIconOrder =
    [
        ("icicle.Camera", IconName.Camera),
        ("icicle.Cutscene", IconName.Keyframe),
        ("icicle.Shot", IconName.LookAt),
        ("icicle.DirectionalLight", IconName.LightDirectional),
        ("icicle.PointLight", IconName.LightPoint),
        ("icicle.SpotLight", IconName.LightSpot),
        ("icicle.SkyEnvironment", IconName.LightDirectional),
        ("icicle.ReflectionProbe", IconName.LightPoint),
        ("icicle.PostProcess", IconName.Vfx),
        ("icicle.AudioSource", IconName.Audio),
        ("icicle.AudioListener", IconName.Audio),
        ("icicle.AudioVolume", IconName.Audio),
        ("icicle.TriggerVolume", IconName.Collider),
        ("icicle.KillVolume", IconName.Warning),
        ("icicle.PhysicsVolume", IconName.ForceField),
        ("icicle.BlockingVolume", IconName.Collider),
        ("icicle.NavBoundsVolume", IconName.Grid),
        ("icicle.NavModifierVolume", IconName.Grid),
        ("icicle.LightmapImportanceVolume", IconName.LightPoint),
        ("icicle.Water", IconName.ForceField),
        ("icicle.Terrain", IconName.Grid),
        ("icicle.TileMapInstance", IconName.Grid),
        ("icicle.Plants", IconName.Mesh),
        ("icicle.Wind", IconName.ForceField),
        ("icicle.FogVolume", IconName.Vfx),
        ("icicle.Decal", IconName.Material),
        ("icicle.SubScene", IconName.Scene),
        ("icicle.StreamingSource", IconName.Pin),
        ("icicle.Volume", IconName.Collider),
        ("icicle.ParticleSystem", IconName.Vfx),
        ("icicle.vrm.Model", IconName.Avatar),
        ("icicle.Skeleton", IconName.Skeleton),
        ("icicle.MeshRenderer", IconName.Mesh),
        ("icicle.SkinnedMesh", IconName.Mesh),
        ("icicle.Sprite", IconName.Sprite),
        ("icicle.SceneInstance", IconName.Scene),
    ];

    /// <summary>The most descriptive icon for an entity carrying <paramref name="components"/>, or <see cref="IconName.Entity"/>.</summary>
    public static IconName EntityIcon(IReadOnlyCollection<string> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        foreach (var (comp, icon) in EntityIconOrder)
        {
            if (components.Contains(comp, StringComparer.Ordinal))
                return icon;
        }
        return IconName.Entity;
    }

    /// <summary>The icon representing a single component type.</summary>
    public static IconName ComponentIcon(string component)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (string.Equals(component, "icicle.Transform", StringComparison.Ordinal))
            return IconName.Transform;
        foreach (var (comp, icon) in EntityIconOrder)
        {
            if (string.Equals(comp, component, StringComparison.Ordinal))
                return icon;
        }
        return IconName.Component;
    }

    /// <summary>The icon of a Plugin in the Project Settings; those of a Game share one.</summary>
    public static IconName PluginIcon(string plugin) => plugin switch
    {
        "icicle.app" => IconName.Game,
        "icicle.render" => IconName.Camera,
        "icicle.animation" => IconName.Animation,
        "icicle.particles" => IconName.Vfx,
        "icicle.vrm.materials" => IconName.Avatar,
        "icicle.audio" => IconName.Audio,
        "icicle.cutscene" => IconName.Keyframe,
        "icicle.logic" => IconName.Link,
        "icicle.stateTree" => IconName.Hierarchy,
        "icicle.nav" => IconName.Agent,
        "icicle.water" => IconName.ForceField,
        "icicle.terrain" => IconName.Grid,
        "icicle.plants" => IconName.Mesh,
        "icicle.physics.jolt" => IconName.RigidBody,
        "icicle.footIk" => IconName.Skeleton,
        "icicle.rootMotion" => IconName.Translate,
        "icicle.ragdoll" => IconName.Joint,
        "icicle.soundOcclusion" => IconName.Collider,
        "icicle.net" => IconName.Avatar,
        "icicle.ui" => IconName.Layout,
        _ => IconName.Component,
    };
}
