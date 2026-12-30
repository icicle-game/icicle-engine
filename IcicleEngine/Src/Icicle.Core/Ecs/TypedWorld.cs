namespace Icicle.Core;

public sealed partial class World
{
    /// <summary>The <typeparamref name="T"/> of <paramref name="entity"/>, which has to have one.</summary>
    public T Get<T>(Entity entity) where T : unmanaged, IComponent<T> =>
        TryGet(entity, T.Definition, out var value) ? value : throw new InvalidOperationException($"Entity {entity} has no Component \"{T.Definition.Id}\".");

    /// <summary>Reads the <typeparamref name="T"/> of <paramref name="entity"/>; false when the Entity is gone or has none, and then the value is zeros and not to be used.</summary>
    public bool TryGet<T>(Entity entity, out T value) where T : unmanaged, IComponent<T> => TryGet(entity, T.Definition, out value);

    /// <summary>Writes the <typeparamref name="T"/> of <paramref name="entity"/>, which gains one when it has none.</summary>
    public void Set<T>(Entity entity, in T value) where T : unmanaged, IComponent<T> => Set(entity, T.Definition, in value);

    public bool Has<T>(Entity entity) where T : unmanaged, IComponent<T> => Has(entity, T.Definition);

    public void Remove<T>(Entity entity) where T : unmanaged, IComponent<T> => Remove(entity, T.Definition);

    /// <summary>The Resource of type <typeparamref name="T"/>, which has to have been inserted.</summary>
    public T Resource<T>() where T : IResource<T> =>
        T.Definition.Of(this) ?? throw new InvalidOperationException($"Resource \"{T.Definition.Id}\" has not been inserted.");

    /// <summary>Replaces the Resource of type <typeparamref name="T"/>, or inserts it.</summary>
    public void SetResource<T>(in T value) where T : IResource<T> => T.Definition.Put(this, value);

    /// <summary>Sends a Message, as a System with a <see cref="MessageWriter{T}"/> does.</summary>
    public void Send<T>(in T message) where T : unmanaged, IMessage<T> => Messages.Write(T.Definition, in message);

    static SystemParam? ISystemParam<World>.Declare() => SystemParam.World();
    static World ISystemParam<World>.Bind(SystemContext context, string name) => context.World;
}
