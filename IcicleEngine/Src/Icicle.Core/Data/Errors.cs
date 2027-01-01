using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Standard engine and inspection protocol error codes.</summary>
public static class IcicleErrorCodes
{
    public const string BadState = "icicle.bad_state";
    public const string InvalidInput = "icicle.invalid_input";
    public const string UnknownName = "icicle.unknown_name";
    public const string Forbidden = "icicle.forbidden";
    public const string Disconnected = "icicle.disconnected";
    public const string Gpu = "icicle.gpu";
    public const string MethodNotFound = "icicle.method_not_found";
    public const string InvalidParams = "icicle.invalid_params";
    public const string MethodFailed = "icicle.method_failed";
    public const string Timeout = "icicle.timeout";
    public const string InvalidScene = "icicle.invalid_scene";
    public const string InvalidScript = "icicle.invalid_script";
    public const string NotFound = "icicle.not_found";
    public const string ParseError = "icicle.parse_error";
    public const string InvalidRequest = "icicle.invalid_request";
    public const string Busy = "icicle.busy";
    public const string NoEntity = "icicle.no_entity";
    public const string Conflict = "icicle.conflict";
    /// <summary>The same Steps played twice came out different.</summary>
    public const string NotTheSame = "icicle.not_the_same";
    /// <summary>What was asked for was stopped before it was done.</summary>
    public const string Interrupted = "icicle.interrupted";

    public static int GetJsonRpcCode(string code) => code switch
    {
        ParseError => -32700,
        InvalidRequest => -32600,
        MethodNotFound => -32601,
        InvalidParams => -32602,
        Busy => -32000,
        UnknownName => -32001,
        NoEntity => -32002,
        Forbidden => -32003,
        BadState => -32004,
        Gpu => -32005,
        Conflict => -32006,
        _ => -32010,
    };
}

/// <summary>Structured engine error carrying a stable <see cref="Code"/> and optional JSON metadata.</summary>
public sealed class IcicleError : Exception
{
    public string Code { get; }
    public int JsonRpcCode { get; }
    public new JsonObject? Data { get; }
    public string? Hint { get; }
    public string? Path { get; }
    public IReadOnlyList<string>? Candidates { get; }

    /// <summary>What <see cref="InvalidParams"/> was told is wrong at <see cref="Path"/>, for a caller that knows where the params are.</summary>
    internal string? Reason { get; private init; }

    public IcicleError(
        string code,
        string message,
        JsonObject? data = null,
        string? hint = null,
        string? path = null,
        IReadOnlyList<string>? candidates = null,
        int? jsonRpcCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        JsonRpcCode = jsonRpcCode ?? IcicleErrorCodes.GetJsonRpcCode(code);
        Data = data;
        if (AppBuildError.CodesOf(innerException) is { } codes) (Data = (JsonObject?)data?.DeepClone() ?? [])["issues"] = codes;
        Hint = hint;
        Path = path;
        Candidates = candidates;
    }

    public static IcicleError InvalidParams(string path, string why, string? hint = null)
    {
        var label = string.IsNullOrEmpty(path) ? "params" : $"\"{path}\"";
        var trimmed = why.EndsWith('.') ? why[..^1] : why;
        return new IcicleError(
            IcicleErrorCodes.InvalidParams,
            $"Invalid params: {label} {trimmed}.",
            new JsonObject { ["path"] = path },
            hint: hint,
            path: path) { Reason = trimmed };
    }

    /// <summary>
    /// An edit that failed and whose undo (<paramref name="undo"/>, after "could not") failed too: the World keeps part of the
    /// edit. A Scene Instance the undo also left unspawned is named in <c>data.entity</c>.
    /// </summary>
    internal static IcicleError NotUndone(string edit, string undo, Exception failure, Exception undoFailure, SceneOverrides.Unspawned? unspawned) =>
        new(
            IcicleErrorCodes.BadState,
            $"{edit} failed ({failure.Message}) and could not {undo} ({undoFailure.Message}); the World keeps part of it."
                + (unspawned is { } left ? $" Scene Instance {left.Instance} is left unspawned ({left.Why})." : ""),
            unspawned is { } named ? new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(named.Instance) } : null,
            innerException: undoFailure);

    /// <summary>
    /// An edit that failed and whose undo (<paramref name="undo"/>, after "could not") could not respawn a Scene Instance: it
    /// is left unspawned with its previous Scene Overrides, as an instance that cannot spawn at load is, and named in <c>data.entity</c>.
    /// </summary>
    internal static IcicleError LeftUnspawned(string edit, string undo, Exception failure, SceneOverrides.Unspawned unspawned) =>
        new(
            IcicleErrorCodes.BadState,
            $"{edit} failed ({failure.Message}) and could not {undo} ({unspawned.Why}); Scene Instance {unspawned.Instance} is left unspawned with its previous Scene Overrides.",
            new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(unspawned.Instance) },
            innerException: unspawned.Error);

    public static IcicleError Conflict(string path, string why) =>
        new(
            IcicleErrorCodes.Conflict,
            $"\"{path}\" {why}.",
            new JsonObject { ["path"] = path },
            path: path);

    public static IcicleError UnknownName(
        string what,
        string name,
        IEnumerable<string> known,
        string path,
        string? hint = null)
    {
        var candidates = RegistryRules.Closest(name, known);
        var arr = JsonUtil.StringArray(candidates);
        return new IcicleError(
            IcicleErrorCodes.UnknownName,
            $"There is no {what} \"{name}\".",
            new JsonObject { ["path"] = path, ["candidates"] = arr },
            hint: hint,
            path: path,
            candidates: candidates);
    }

    public static IcicleError UnknownMethod(string method, IEnumerable<string> known)
    {
        var candidates = RegistryRules.Closest(method, known);
        var arr = JsonUtil.StringArray(candidates);
        return new IcicleError(
            IcicleErrorCodes.MethodNotFound,
            $"Method \"{method}\" is not registered.",
            new JsonObject { ["candidates"] = arr },
            hint: "Call rpc.discover to list every method.",
            candidates: candidates);
    }
}

/// <summary>Thrown when a requested asset, file, or resource does not exist.</summary>
public sealed class NotFoundError : Exception
{
    public NotFoundError(string message) : base(message) { }

    public NotFoundError(string message, Exception innerException) : base(message, innerException) { }
}
