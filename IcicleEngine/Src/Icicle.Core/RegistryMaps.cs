using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>A Registry's Components, Resources and Messages by id, built again once the Registry holds more entries.</summary>
internal sealed class RegistryMaps
{
    private static readonly ConditionalWeakTable<IRegistry, RegistryMaps> Cached = new();

    private readonly int _compCount;
    private readonly int _resCount;
    private readonly int _msgCount;

    private RegistryMaps(
        IReadOnlyList<RegistryEntry<ComponentDefinition>> comps,
        IReadOnlyList<RegistryEntry<ResourceDefinition>> ress,
        IReadOnlyList<RegistryEntry<MessageDefinition>> msgs)
    {
        _compCount = comps.Count;
        _resCount = ress.Count;
        _msgCount = msgs.Count;
        Components = comps.ToFrozenDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal);
        Resources = ress.ToFrozenDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal);
        Messages = msgs.ToFrozenDictionary(static e => e.Id, static e => e.Value, StringComparer.Ordinal);
    }

    public FrozenDictionary<string, ComponentDefinition> Components { get; }
    public FrozenDictionary<string, ResourceDefinition> Resources { get; }
    public FrozenDictionary<string, MessageDefinition> Messages { get; }

    public static RegistryMaps Of(IRegistry registry)
    {
        var comps = registry.GetEntries(ComponentDefinition.Kind);
        var ress = registry.GetEntries(ResourceDefinition.Kind);
        var msgs = registry.GetEntries(MessageDefinition.Kind);
        if (Cached.TryGetValue(registry, out var cached) &&
            cached._compCount == comps.Count &&
            cached._resCount == ress.Count &&
            cached._msgCount == msgs.Count)
        {
            return cached;
        }
        var built = new RegistryMaps(comps, ress, msgs);
        Cached.AddOrUpdate(registry, built);
        return built;
    }
}
