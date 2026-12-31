using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class RagdollOnTheWebTests
{
    private const int Steps = 600;

    // Makes the same bodies and joints in the WebAssembly module that browsers get, and hashes where they are after every step.
    // With back it takes a body away every 16 steps, which takes its joints with it, goes 7 steps back and plays them again.
    private const string Replay = """
        const [, wasm, steps, back] = process.argv;
        const { readFileSync } = await import("node:fs");
        const { createHash } = await import("node:crypto");
        const { instance } = await WebAssembly.instantiate(readFileSync(wasm), {
          env: { emscripten_notify_memory_growth() {} }, wasi_snapshot_preview1: { clock_time_get: () => 0 },
        });
        const x = instance.exports;
        x._initialize?.();
        const put = (bytes) => { const at = x.ij_alloc(bytes.length); new Uint8Array(x.memory.buffer, at, bytes.length).set(bytes); return at; };
        const world = x.ij_world_create(1024, 4096, 1024, 0, 8, 2);
        for (const [call, given] of JSON.parse(readFileSync(0, "utf8"))) {
          const bytes = Buffer.from(given, "base64");
          if (call === "body") x.ij_body_create(world, put(bytes), 0, 0);
          else if (call === "joint") x.ij_joint_create(world, put(bytes));
          else x.ij_body_set_velocity(world, bytes.readUInt32LE(0), ...[4, 8, 12, 16, 20, 24].map((at) => bytes.readFloatLE(at)), 1);
        }
        const hash = createHash("sha256"), states = x.ij_alloc(80 * 64), images = [];
        const step = (i) => {
          if (back === "True") images[i % 8] = x.ij_world_capture(world, images[i % 8] ?? 0);
          x.ij_world_step(world, Math.fround(1 / 60), 1);
        };
        for (let i = 0; i < Number(steps); i++) {
          step(i);
          if (back === "True" && i % 16 === 15) {
            x.ij_body_destroy(world, 2 + Math.floor(i / 16) % 11);
            x.ij_world_step(world, Math.fround(1 / 60), 1);
            if (!x.ij_world_go_back(world, images[(i - 7) % 8])) throw new Error("it did not go back");
            for (let again = i - 7; again <= i; again++) step(again);
          }
          const count = x.ij_world_copy_all_states(world, states, 64);
          if (count < 12) throw new Error(`only ${count} bodies`);
          hash.update(new Uint8Array(x.memory.buffer, states, count * 80));
        }
        console.log(hash.digest("hex"));
        """;

    private static string InWasm(List<(string Call, byte[] Given)> made, bool back)
    {
        var wasm = Path.Combine(TestBytes.FindRepoRoot(), "Native", "Wasm", "icicle-jolt.wasm");
        using var node = Process.Start(new ProcessStartInfo("node", ["--input-type=module", "-e", Replay, wasm, $"{Steps}", $"{back}"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        node.StandardInput.Write(new JsonArray([.. made.Select(m => new JsonArray(m.Call, Convert.ToBase64String(m.Given)))]).ToJsonString());
        node.StandardInput.Close();
        var hash = node.StandardOutput.ReadToEnd().Trim();
        Assert.True(hash.Length == 64, node.StandardError.ReadToEnd());
        return hash;
    }

    private static string InNative(List<(string Call, byte[] Given)> made)
    {
        var jolt = NativeJoltBridge.Shared;
        var world = jolt.WorldCreate(1024, 4096, 1024, 0, 8, 2);
        foreach (var (call, given) in made)
        {
            if (call == "body") jolt.BodyCreate(world, MemoryMarshal.Read<IjBodyDesc>(given), default, 0);
            else if (call == "joint") jolt.JointCreate(world, MemoryMarshal.Read<IjJointDesc>(given));
            else
            {
                var v = MemoryMarshal.Cast<byte, float>(given.AsSpan(4));
                jolt.BodySetVelocity(world, MemoryMarshal.Read<uint>(given), v[0], v[1], v[2], v[3], v[4], v[5], 1);
            }
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var states = new IjBodyState[64];
        for (var i = 0; i < Steps; i++)
        {
            jolt.WorldStep(world, 1f / 60f, 1);
            var count = (int)jolt.WorldCopyAllStates(world, states);
            hash.AppendData(MemoryMarshal.AsBytes(states.AsSpan(0, count)));
        }
        jolt.WorldDestroy(world);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    [Theory]
    [InlineData("fall", false)]
    [InlineData("trip", false)]
    [InlineData("drop", false)]
    [InlineData("trip", true)]
    public async Task ALimpFigureFallsTheSameInABrowserAlsoWhenItGoesBack(string how, bool back)
    {
        await using var app = await RagdollFigure.StartAppAsync();
        var bridge = new JoltAbiAndBridgeTests.RecordingJoltBridge();
        using var physics = new JoltPhysicsWorld(bridge: bridge);
        app.World.GetObjectResource<PhysicsWorld>(PhysicsResources.World)!.Dispose();
        app.World.InsertObjectResource<PhysicsWorld>(PhysicsResources.World, physics);
        app.World.InsertObjectResource<PhysicsQueries>(PhysicsResources.Queries, physics);
        if (how == "trip")
            app.World.Spawn(new Transform(new Vector3(0f, 0.25f, -1f)), new RigidBody(), new Collider { HalfExtents = new(2f, 0.25f, 0.25f), Friction = 0.6f });
        var person = how == "drop"
            ? RagdollFigure.Stand(app.World, new Vector3(0f, 2.5f, 0f), turned: Quaternion.CreateFromYawPitchRoll(0.4f, 1.1f, 2f))
            : RagdollFigure.Stand(app.World);
        app.Step(1.0 / 60.0);
        person.GoLimp(new Vector3(0.5f, 0f, -3f));
        app.Step(1.0 / 60.0);

        Assert.Equal((how == "trip" ? 13 : 12, 10), (bridge.Made.Count(m => m.Call == "body"), bridge.Made.Count(m => m.Call == "joint")));
        Assert.Equal(InNative(bridge.Made), InWasm(bridge.Made, back));
    }
}
