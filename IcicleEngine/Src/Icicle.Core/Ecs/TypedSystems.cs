namespace Icicle.Core;

public sealed partial class SystemDefinition
{
    private static readonly string[] ParamNames = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];

    /// <summary>The Web cannot call what an interface says of itself, so an interface is refused where it would still work.</summary>
    private static SystemParam? Declared<T>() where T : ISystemParam<T> => typeof(T).IsInterface
        ? throw new ArgumentException($"{typeof(T).Name} is an interface, and a System can only ask for a class or a struct.")
        : T.Declare();

    private static SystemDefinition Typed(
        string id,
        ReadOnlySpan<SystemParam?> declared,
        Action<SystemContext> run,
        string? on,
        IReadOnlyList<string>? @in,
        IReadOnlyList<string>? before,
        IReadOnlyList<string>? after,
        EditPolicy? edit,
        bool pinned,
        bool parallel,
        int? slicePartitions)
    {
        ArgumentNullException.ThrowIfNull(run);
        var map = new Dictionary<string, SystemParam>(StringComparer.Ordinal);
        for (var i = 0; i < declared.Length; i++)
        {
            if (declared[i] is not { } param) continue;
            if (parallel && param.QuerySpec is { } spec)
            {
                param = SystemParam.Query(spec with { IsParallel = true, SlicePartitions = slicePartitions });
                parallel = false;
            }
            map[ParamNames[i]] = param;
        }
        if (parallel) throw new ArgumentException($"System \"{id}\" is parallel, but takes no Query to split.", nameof(parallel));
        if (map.Values.FirstOrDefault(static param => param.QuerySpec is { IsParallel: true })?.QuerySpec is { } split)
        {
            var written = split.Terms.Where(static term => term.Access == QueryAccess.Write).Select(static term => term.Component).ToArray();
            foreach (var other in map.Values)
            {
                if (other.QuerySpec is not { IsParallel: false } spec) continue;
                if (spec.Terms.Select(static term => term.Component).Concat(spec.Filter?.Changed ?? []).FirstOrDefault(written.Contains) is { } torn)
                    throw new ArgumentException($"System \"{id}\" is parallel and writes \"{torn.Id}\" in the rows it splits, so another Query of it cannot use that Component: a worker may be writing the row.", nameof(parallel));
            }
        }
        return Define(id, run, map, null, pinned, edit, on, @in, before, after);
    }

    /// <summary>
    /// A System whose body names what it reads and writes by the types of its parameters: a Resource by its own type, or
    /// <see cref="ResMut{T}"/>, <see cref="ResOpt{T}"/>, a <see cref="Query{T1}"/>, <see cref="Commands"/>, <see cref="MessageReader{T}"/>,
    /// <see cref="MessageWriter{T}"/>, <see cref="Added{T}"/>, <see cref="Removed{T}"/>, <see cref="Hierarchy"/>, <see cref="SystemLogger"/>,
    /// <see cref="ScreenPrinter"/>, or the whole <see cref="Core.World"/>, which keeps every other System from running beside it.
    /// </summary>
    /// <param name="id">The name others order themselves by.</param>
    /// <param name="run">The body.</param>
    /// <param name="on">The Schedule it runs in.</param>
    /// <param name="in">The Sets it belongs to.</param>
    /// <param name="before">Systems and Sets that run after it.</param>
    /// <param name="after">Systems and Sets that run before it.</param>
    /// <param name="edit">Whether it runs in an App in Edit Mode.</param>
    /// <param name="pinned">Whether it only runs on the App's thread.</param>
    /// <param name="parallel">Whether several workers run the body at once, each with a part of the rows of its first Query. What that
    /// Query writes no other Query of the System can use, and one that writes something else writes single rows with <c>TryGet</c>,
    /// each of which only one worker may reach. An App is not built with a parallel System that something keeps on the main thread.</param>
    /// <param name="slicePartitions">Into how many parts a parallel System splits a Chunk.</param>
    public static SystemDefinition Define<T1>(string id, Action<T1> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> =>
        Typed(id, [Declared<T1>()], context => run(T1.Bind(context, "0")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2>(string id, Action<T1, T2> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> =>
        Typed(id, [Declared<T1>(), Declared<T2>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3>(string id, Action<T1, T2, T3> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3, T4>(string id, Action<T1, T2, T3, T4> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>(), Declared<T4>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2"), T4.Bind(context, "3")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3, T4, T5>(string id, Action<T1, T2, T3, T4, T5> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> where T5 : ISystemParam<T5> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>(), Declared<T4>(), Declared<T5>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2"), T4.Bind(context, "3"), T5.Bind(context, "4")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3, T4, T5, T6>(string id, Action<T1, T2, T3, T4, T5, T6> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> where T5 : ISystemParam<T5> where T6 : ISystemParam<T6> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>(), Declared<T4>(), Declared<T5>(), Declared<T6>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2"), T4.Bind(context, "3"), T5.Bind(context, "4"), T6.Bind(context, "5")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3, T4, T5, T6, T7>(string id, Action<T1, T2, T3, T4, T5, T6, T7> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> where T5 : ISystemParam<T5> where T6 : ISystemParam<T6> where T7 : ISystemParam<T7> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>(), Declared<T4>(), Declared<T5>(), Declared<T6>(), Declared<T7>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2"), T4.Bind(context, "3"), T5.Bind(context, "4"), T6.Bind(context, "5"), T7.Bind(context, "6")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3, T4, T5, T6, T7, T8>(string id, Action<T1, T2, T3, T4, T5, T6, T7, T8> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> where T5 : ISystemParam<T5> where T6 : ISystemParam<T6> where T7 : ISystemParam<T7> where T8 : ISystemParam<T8> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>(), Declared<T4>(), Declared<T5>(), Declared<T6>(), Declared<T7>(), Declared<T8>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2"), T4.Bind(context, "3"), T5.Bind(context, "4"), T6.Bind(context, "5"), T7.Bind(context, "6"), T8.Bind(context, "7")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3, T4, T5, T6, T7, T8, T9>(string id, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> where T5 : ISystemParam<T5> where T6 : ISystemParam<T6> where T7 : ISystemParam<T7> where T8 : ISystemParam<T8> where T9 : ISystemParam<T9> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>(), Declared<T4>(), Declared<T5>(), Declared<T6>(), Declared<T7>(), Declared<T8>(), Declared<T9>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2"), T4.Bind(context, "3"), T5.Bind(context, "4"), T6.Bind(context, "5"), T7.Bind(context, "6"), T8.Bind(context, "7"), T9.Bind(context, "8")), on, @in, before, after, edit, pinned, parallel, slicePartitions);

    /// <inheritdoc cref="Define{T1}"/>
    public static SystemDefinition Define<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10>(string id, Action<T1, T2, T3, T4, T5, T6, T7, T8, T9, T10> run, string? on = null, IReadOnlyList<string>? @in = null, IReadOnlyList<string>? before = null, IReadOnlyList<string>? after = null, EditPolicy? edit = null, bool pinned = false, bool parallel = false, int? slicePartitions = null)
        where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> where T5 : ISystemParam<T5> where T6 : ISystemParam<T6> where T7 : ISystemParam<T7> where T8 : ISystemParam<T8> where T9 : ISystemParam<T9> where T10 : ISystemParam<T10> =>
        Typed(id, [Declared<T1>(), Declared<T2>(), Declared<T3>(), Declared<T4>(), Declared<T5>(), Declared<T6>(), Declared<T7>(), Declared<T8>(), Declared<T9>(), Declared<T10>()], context => run(T1.Bind(context, "0"), T2.Bind(context, "1"), T3.Bind(context, "2"), T4.Bind(context, "3"), T5.Bind(context, "4"), T6.Bind(context, "5"), T7.Bind(context, "6"), T8.Bind(context, "7"), T9.Bind(context, "8"), T10.Bind(context, "9")), on, @in, before, after, edit, pinned, parallel, slicePartitions);
}
