using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Types;

namespace Icicle.Core.Tests;

public sealed class FoundationTests
{
    [Fact]
    public void OptionalDistinguishesNoneFromSomeIncludingNull()
    {
        Optional<string?> none = Optional<string?>.None;
        Optional<string?> someNull = Optional<string?>.Some(null);
        Optional<string?> implicitVal = "hello";

        Assert.True(none.IsNone);
        Assert.False(none.HasValue);
        Assert.Throws<InvalidOperationException>(() => _ = none.Value);
        Assert.False(none.TryGetValue(out _));
        Assert.Equal("fallback", none.GetValueOrDefault("fallback"));

        Assert.True(someNull.HasValue);
        Assert.False(someNull.IsNone);
        Assert.Null(someNull.Value);
        Assert.True(someNull.TryGetValue(out var vNull));
        Assert.Null(vNull);
        Assert.Null(someNull.GetValueOrDefault("fallback"));
        Assert.NotEqual(none, someNull);

        Assert.True(implicitVal.HasValue);
        Assert.Equal("hello", implicitVal.Value);
        Assert.Equal(5, implicitVal.Map(s => s!.Length).Value);
        Assert.True(none.Map(s => s?.Length ?? 0).IsNone);
    }

    [Fact]
    public void NullableValueInteroperatesWithNullableAnnotations()
    {
        NullableValue<int> nullVal = NullableValue<int>.Null;
        NullableValue<int> present = 42;
        Assert.False(nullVal.HasValue);
        Assert.True(present.HasValue);
        Assert.Equal(42, present.Value);
        Assert.Equal(7, nullVal.GetValueOrDefault(7));
        Assert.Equal(42, present.GetValueOrDefault(7));
        Assert.NotEqual(nullVal, present);
    }

    [Fact]
    public void Fnv1aMatchesReferenceVectorsBitForBit()
    {
        Assert.Equal("cbf29ce484222325", Fnv1a.Hash64(""));
        Assert.Equal("af63dc4c8601ec8c", Fnv1a.Hash64("a"));
        Assert.Equal("85944171f73967e8", Fnv1a.Hash64("foobar"));
        Assert.Equal("cb957e13d3e4873e", Fnv1a.Hash64("icicle-engine 🚀"));

        var hasher = Fnv1a.CreateHasher64();
        hasher.Update(Encoding.UTF8.GetBytes("foo"));
        hasher.Update(Encoding.UTF8.GetBytes("bar"));
        Assert.Equal("85944171f73967e8", hasher.Digest());

        Assert.Equal("811c9dc5", Fnv1a.Hash32(""));
        Assert.Equal("bf9cf968", Fnv1a.Hash32("foobar"));
        Assert.Equal(8, Fnv1a.Hash32("icicle").Length);
    }

    [Fact]
    public void IcicleErrorCarriesCodeMessageDataAndRpcCode()
    {
        var data = new JsonObject { ["field"] = "hp" };
        var err = new IcicleError(IcicleErrorCodes.InvalidParams, "bad hp", data);
        Assert.Equal("icicle.invalid_params", err.Code);
        Assert.Equal("bad hp", err.Message);
        Assert.Equal("hp", err.Data?["field"]?.GetValue<string>());
        Assert.Equal(-32602, err.JsonRpcCode);

        var notFound = new NotFoundError("missing.scene");
        Assert.Equal("missing.scene", notFound.Message);

        Assert.Equal("icicle.bad_state", IcicleErrorCodes.BadState);
        Assert.Equal("icicle.invalid_input", IcicleErrorCodes.InvalidInput);
        Assert.Equal("icicle.unknown_name", IcicleErrorCodes.UnknownName);
        Assert.Equal("icicle.forbidden", IcicleErrorCodes.Forbidden);
        Assert.Equal("icicle.disconnected", IcicleErrorCodes.Disconnected);
        Assert.Equal("icicle.gpu", IcicleErrorCodes.Gpu);
        Assert.Equal("icicle.method_not_found", IcicleErrorCodes.MethodNotFound);
        Assert.Equal("icicle.method_failed", IcicleErrorCodes.MethodFailed);
        Assert.Equal("icicle.timeout", IcicleErrorCodes.Timeout);
        Assert.Equal("icicle.invalid_scene", IcicleErrorCodes.InvalidScene);
        Assert.Equal("icicle.invalid_script", IcicleErrorCodes.InvalidScript);
        Assert.Equal("icicle.not_found", IcicleErrorCodes.NotFound);
    }

    [Fact]
    public void RingFeedTracksCursorsEvictionGapsAndFutureCursorReset()
    {
        var feed = new RingFeed<string>(3);
        Assert.Equal(0, feed.Start);
        Assert.Equal(0, feed.End);
        Assert.True(feed.Latest.IsNone);

        feed.Push("a");
        feed.Push("b");
        feed.PushGap();
        feed.Push("d");

        Assert.Equal(1, feed.Start);
        Assert.Equal(4, feed.End);
        Assert.Equal("d", feed.Latest.Value);

        var fromOld = feed.ReadSince(0);
        Assert.Equal(["b", "d"], fromOld.Records);
        Assert.Equal(4, fromOld.Cursor);

        var limited = feed.ReadSince(1, limit: 1);
        Assert.Equal(["b"], limited.Records);
        Assert.Equal(2, limited.Cursor);

        var fromFuture = feed.ReadSince(99);
        Assert.Equal(["b", "d"], fromFuture.Records);
        Assert.Equal(4, fromFuture.Cursor);

        feed.Clear();
        Assert.Equal(0, feed.Start);
        Assert.Equal(0, feed.End);
        Assert.True(feed.Latest.IsNone);
    }

    [Fact]
    public void JsonUtilRejectsNonFiniteNumbersAndShallowMerges()
    {
        Assert.Null(JsonUtil.ValidatePureJson(new JsonObject { ["a"] = 1.5, ["b"] = "ok", ["c"] = null }));
        Assert.NotNull(JsonUtil.ValidatePureJson(new JsonObject { ["x"] = double.NaN }));
        Assert.NotNull(JsonUtil.ValidatePureJson(new JsonArray(1.0, double.PositiveInfinity)));
        Assert.NotNull(JsonUtil.ValidatePureJson(new JsonObject { ["f"] = float.NegativeInfinity }));

        var merged = JsonUtil.ShallowMerge(
            new JsonObject { ["a"] = 1, ["b"] = 2 },
            new JsonObject { ["b"] = 20, ["c"] = 3 });
        Assert.Equal(1, merged["a"]!.GetValue<int>());
        Assert.Equal(20, merged["b"]!.GetValue<int>());
        Assert.Equal(3, merged["c"]!.GetValue<int>());
    }
}
