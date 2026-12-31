using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Icicle.Cli;
using Icicle.Core;
using Icicle.Host.Native;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>Players at the relay that <c>icicle relay</c> runs, over the sockets of this computer.</summary>
public sealed class SocketTests : IAsyncLifetime
{
    private const string Asks = "GET / HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";

    private readonly CancellationTokenSource _stop = new();
    private readonly StringWriter _written = new();
    private TextWriter _errors = null!;
    private Task<int> _relay = null!;
    private Uri _address = null!;

    public async Task InitializeAsync()
    {
        _errors = TextWriter.Synchronized(_written);
        _relay = Task.Run(() => CliApp.RunAsync(["relay", "--port", "0"], new CliIo(TextWriter.Null, _errors), cancellationToken: _stop.Token));
        while (!Said.Contains("ws://")) await Task.Delay(5);
        _address = new(Regex.Match(Said, "ws://127.0.0.1:[0-9]+").Value);
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        Assert.Equal(0, await _relay);
        Assert.DoesNotContain("fault", Said);
    }

    private string Said
    {
        get { lock (_errors) return _written.ToString(); }
    }

    private static Table NewTable(Func<Uri, IHostConnection>? connect = null) => new() { Connect = connect ?? (static address => new WebSocketConnection(address)) };

    /// <summary>What both have after every tick that both have played.</summary>
    private static void AssertSame(Machine a, Machine b, int atLeast)
    {
        var both = Math.Min(a.History.Count, b.History.Count);
        Assert.InRange(both, atLeast, int.MaxValue);
        Assert.Equal(a.History.Take(both).Select(static tick => tick.Hash), b.History.Take(both).Select(static tick => tick.Hash));
    }

    [Fact]
    public async Task TwoPlayOneGameAndSeeWhenTheOtherLeaves()
    {
        await using var table = NewTable();
        var players = table.SitTogether(2, _address.ToString());
        var random = new Random(5);
        for (var i = 0; i < 120; i++)
        {
            foreach (var player in players) player.Play(random);
            table.Frames(1);
        }
        Assert.All(players, static player => Assert.Equal(2, player.Runners.Length));
        Assert.Contains(players[0].Runners, static runner => runner.Place != 0);
        AssertSame(players[0], players[1], atLeast: 100);

        players[1].Session.Leave();
        var left = table.Seconds;
        table.Until(() => players[0].Runners.Length == 1);
        // The word that one leaves gets there before the connection ends; without it, that takes ten seconds.
        Assert.InRange(table.Seconds - left, 0, 5);
    }

    [Fact]
    public async Task OneWhoComesLateHasTheSameGame()
    {
        await using var table = NewTable();
        var first = table.SitTogether(1, _address.ToString())[0];
        // The room of one is full.
        var late = table.Sit();
        late.Session.Join(_address.ToString(), "sea");
        table.Until(() => late.Session.Problem != NetProblem.None);
        Assert.Equal(NetProblem.RoomFull, late.Session.Problem);

        first.Session.Leave();
        table.Until(() => first.Session.State == NetState.Alone);
        first.Session.Create(_address.ToString(), "lake", 2);
        table.Until(() => first.Session.State == NetState.Playing);
        first.Press("KeyD");
        table.Frames(200);
        late.Session.Join(_address.ToString(), "Lake");
        table.Until(() => late.Session.State == NetState.Playing);
        table.Frames(30);
        AssertSame(first, late, atLeast: 200);
    }

    [Fact]
    public async Task ALineThatBreaksIsMadeAgainAndThePlayerKeepsThePlace()
    {
        using var way = new Way(_address);
        await using var table = NewTable(address => new WebSocketConnection(address));
        var players = table.SitTogether(1, _address.ToString());
        var other = table.Sit();
        players[0].Session.Leave();
        table.Until(() => players[0].Session.State == NetState.Alone);
        players[0].Session.Create(_address.ToString(), "bay", 2);
        table.Until(() => players[0].Session.State == NetState.Playing);
        other.Session.Join(way.Address, "bay");
        table.Until(() => other.Session.State == NetState.Playing);
        var app = other.App;

        way.Cut();
        table.Until(() => other.Session.State == NetState.Returning);
        table.Until(() => other.Session.State == NetState.Playing);
        table.Frames(30);

        Assert.Same(app, other.App);
        Assert.Equal(2, players[0].Runners.Length);
        AssertSame(players[0], other, atLeast: 60);
    }

    [Fact]
    public async Task WorldsThatDifferEndTheGameForBothWithTheReason()
    {
        await using var table = NewTable();
        var players = table.SitTogether(2, _address.ToString());
        foreach (Mut<Runner> runner in Query<Mut<Runner>>.In(players[1].World)) runner.Value = runner.Value with { Place = 7 };
        table.Until(() => players.All(static player => player.Session.Problem != NetProblem.None));
        Assert.All(players, static player => Assert.Equal(NetProblem.WorldsDiffer, player.Session.Problem));
    }

    [Fact]
    public async Task BytesThatAreNoGameEndOnlyTheirOwnConnection()
    {
        await using var table = NewTable();
        var players = table.SitTogether(2, _address.ToString());
        var random = new Random(11);
        List<TcpClient> open = [];
        for (var i = 0; i < 300; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", _address.Port);
            open.Add(client);
            var noise = new byte[random.Next(3000)];
            random.NextBytes(noise);
            byte[] sent = (i % 6) switch
            {
                0 => noise,
                1 => Encoding.ASCII.GetBytes(Asks[..random.Next(Asks.Length)]),
                2 => Encoding.ASCII.GetBytes("GET /../../etc/passwd HTTP/1.1\r\nX: " + new string('x', 20_000)),
                3 => [.. Encoding.ASCII.GetBytes(Asks), .. noise],
                // A message that says it is long, in parts that never end.
                4 => [.. Encoding.ASCII.GetBytes(Asks), 0x02, 0xFF, 0, 0, 0, 0, 0x7F, 0xFF, 0xFF, 0xFF, 1, 2, 3, 4, .. noise],
                _ => Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: x\r\n\r\n"),
            };
            try { await client.GetStream().WriteAsync(sent); }
            catch (IOException) { /* The relay has closed it already. */ }
            if (i % 3 == 0) client.Dispose();
            if (i % 10 == 0) table.Frames(1);
        }
        table.Frames(60);
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        AssertSame(players[0], players[1], atLeast: 60);
        foreach (var client in open) client.Dispose();
        // Nothing that was sent is said.
        Assert.DoesNotContain("passwd", Said);
        Assert.InRange(Said.Split('\n').Length, 0, 20);
    }

    [Theory]
    [InlineData("pings", 0x89)]
    [InlineData("parts of a message that has no end", 0x00)]
    public async Task OneWhoSendsWithoutEndIsCutOff(string _, byte kind)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", _address.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(Asks));
        await stream.WriteAsync(new byte[] { 0x02, 0x80, 0, 0, 0, 0 });
        // Its answers are taken, so that it is not that which holds the relay up.
        var answers = Task.Run(async () =>
        {
            try { await stream.CopyToAsync(Stream.Null); }
            catch (IOException) { /* It was cut off. */ }
        });
        var many = Enumerable.Repeat(new byte[] { kind, 0x80, 0, 0, 0, 0 }, 10_000).SelectMany(static frame => frame).ToArray();
        var sent = 0;
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            for (; sent < 100; sent++) await stream.WriteAsync(many);
        });
        // What does not fit into the buffers of the system has not gone anywhere.
        Assert.InRange(sent, 0, 99);
        await answers;
    }

    /// <summary>A few thousand of these would else be all that the relay can have open.</summary>
    [Theory]
    [InlineData("stops in the middle of what it asks", 20, 4, 9)]
    [InlineData("asks without end", 9000, 0, 3)]
    public async Task OneWhoDoesNotFinishAskingIsCutOff(string _, int length, int least, int most)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", _address.Port);
        var began = System.Diagnostics.Stopwatch.StartNew();
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nX: ".PadRight(length, 'x')));
        try { Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(20))); }
        catch (IOException) { /* It was cut off with bytes still unread. */ }
        Assert.InRange(began.Elapsed.TotalSeconds, least, most);
    }

    [Fact]
    public async Task ABrowserThatOpensTheAddressIsToldWhatItIs()
    {
        using var http = new HttpClient();
        var answer = await http.GetAsync(new UriBuilder(_address) { Scheme = "http" }.Uri);
        Assert.Equal(HttpStatusCode.UpgradeRequired, answer.StatusCode);
        Assert.Equal("This is the relay of a game for several players.\n", await answer.Content.ReadAsStringAsync());
    }

    /// <summary>The engine's own WebSocket and that of .NET understand each other: long messages, many at once, an end that loses none.</summary>
    [Fact]
    public async Task AConnectionBringsAllMessagesAndThenEnds()
    {
        using var server = new HttpListener();
        var port = FreePort();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        using var line = new WebSocketConnection(new($"ws://127.0.0.1:{port}/some/path?a=b"));
        var context = await server.GetContextAsync();
        Assert.Equal("/some/path?a=b", context.Request.RawUrl);
        using var other = (await context.AcceptWebSocketAsync(null)).WebSocket;
        while (line.State == ConnectionState.Opening) await Task.Delay(1);
        line.Send([1, 2, 3]);
        var got = new byte[10];
        Assert.Equal(3, (await other.ReceiveAsync(got.AsMemory(), default)).Count);
        var sending = Task.Run(async () =>
        {
            for (var i = 1; i <= 400; i++) await other.SendAsync(Enumerable.Repeat((byte)i, i * 200).ToArray(), WebSocketMessageType.Binary, true, default);
            await other.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, default);
        });
        // The game takes nothing for a while, and the other has to wait.
        await Task.Delay(300);
        Assert.False(sending.IsCompleted);

        List<int> lengths = [];
        var until = DateTime.UtcNow.AddSeconds(20);
        while (line.State != ConnectionState.Closed && DateTime.UtcNow < until)
        {
            if (!line.TryReceive(out var message)) await Task.Delay(1);
            else
            {
                Assert.Equal((byte)(lengths.Count + 1), message.Span[^1]);
                lengths.Add(message.Length);
            }
        }
        await sending;
        Assert.Equal(Enumerable.Range(1, 400).Select(static i => i * 200), lengths);
        Assert.Equal((ConnectionState.Closed, null), (line.State, line.Problem));
    }

    /// <summary>The half of a browser runs in Node, whose WebSocket is the same.</summary>
    [Fact]
    public async Task ABrowserSpeaksWithTheRelay()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IcicleEngine.slnx"))) root = Path.GetDirectoryName(root)!;
        var hello = new Writer(ToRelay.Hello).Byte(1).Byte(1).Text("SEA", 32).Text("build 1", 64).Byte(8).ULong(0).UInt(0).Byte(2).UInt(77).Bytes([9, 8]).Message;
        var script = $$"""
            const net = await import("{{new Uri(Path.Combine(root, "Src", "Icicle.Host.Browser", "wwwroot", "icicle-net.js")).AbsoluteUri}}");
            const until = async (done) => { for (let i = 0; i < 500 && !done(); i++) await new Promise((r) => setTimeout(r, 10)); };
            const said = [];
            const id = net.connectionOpen("{{_address}}");
            said.push(net.connectionState(id), net.connectionTake(id));
            await until(() => net.connectionState(id) === 1);
            net.connectionSend(id, Uint8Array.from(Buffer.from("{{Convert.ToHexString(hello)}}", "hex")));
            let got;
            await until(() => got = net.connectionTake(id));
            said.push(Buffer.from(got).toString("hex"));
            // What is no message ends it, after the last word of the relay has come.
            net.connectionSend(id, Uint8Array.of(99));
            await new Promise((r) => setTimeout(r, 300));
            said.push(net.connectionState(id), Buffer.from(net.connectionTake(id)).toString("hex"), net.connectionState(id), net.connectionProblem(id));
            net.connectionClose(id);
            const nobody = net.connectionOpen("ws://127.0.0.1:{{FreePort()}}");
            await until(() => net.connectionState(nobody) === 2);
            said.push(net.connectionState(nobody), net.connectionProblem(nobody));
            net.connectionClose(nobody);
            const wrong = net.connectionOpen("ftp://nowhere");
            said.push(net.connectionState(wrong), typeof net.connectionProblem(wrong));
            console.log(said.join("|"));
            """;
        using var node = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("node", ["--input-type=module", "-e", script]) { RedirectStandardOutput = true })!;
        var said = (await node.StandardOutput.ReadToEndAsync()).Trim().Split('|');
        Assert.Equal(11, said.Length);
        Assert.Equal(("0", ""), (said[0], said[1]));
        // Welcome: player 1, a key of eight bytes, the seed 77, no tick yet, and the data.
        Assert.Matches("^0101[0-9a-f]{16}4d000000000000000908$", said[2]);
        Assert.Equal(("1", $"03{(byte)NetProblem.Garbled:x2}00", "2", ""), (said[3], said[4], said[5], said[6]));
        Assert.Equal(("2", "the browser could not connect"), (said[7], said[8]));
        Assert.Equal(("2", "string"), (said[9], said[10]));
    }

    [Theory]
    [InlineData("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n", "The relay did not answer: it answered with the HTTP status 404, and a relay answers with 101.")]
    [InlineData("SSH-2.0-OpenSSH_10.0\r\n\r\n", "The relay did not answer: it does not speak HTTP.")]
    [InlineData("HTTP/1.1 101 Switching Protocols\r\nSec-WebSocket-Accept: wrong\r\n\r\n", "The relay did not answer: it answered with the HTTP status 101, and a relay answers with 101.")]
    [InlineData(null, "The relay did not answer: Connection refused")]
    public async Task WhatIsNoRelayIsSaidToBeNone(string? answers, string text)
    {
        var port = FreePort();
        using var other = new TcpListener(IPAddress.Loopback, port);
        if (answers is not null)
        {
            other.Start();
            _ = Task.Run(async () =>
            {
                using var client = await other.AcceptTcpClientAsync();
                await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(answers));
                await Task.Delay(300);
            });
        }
        await using var table = NewTable();
        var player = table.Sit();
        player.Session.Join($"ws://127.0.0.1:{port}", "sea");
        table.Until(() => player.Session.Problem != NetProblem.None);
        Assert.Equal(NetProblem.NoRelay, player.Session.Problem);
        Assert.StartsWith(text, player.Session.ProblemText);
    }

    /// <summary>A web server in front of a relay refuses a Host whose address of version 6 has no brackets.</summary>
    [Theory]
    [InlineData("::1", "[::1]")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    public async Task TheRelayIsAskedForByItsAddress(string address, string host)
    {
        using var other = new TcpListener(IPAddress.Parse(address), 0);
        other.Start();
        host += $":{((IPEndPoint)other.LocalEndpoint).Port}";
        using var line = new WebSocketConnection(new($"ws://{host}/relay"));
        using var client = await other.AcceptTcpClientAsync();
        using var reader = new StreamReader(client.GetStream());
        Assert.Equal("GET /relay HTTP/1.1", await reader.ReadLineAsync());
        Assert.Equal($"Host: {host}", await reader.ReadLineAsync());
    }

    [Fact]
    public async Task ARelayBehindACertificateThatNobodyKnowsIsRefused()
    {
        using var key = ECDsa.Create();
        var now = DateTimeOffset.UtcNow;
        using var made = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256).CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        _ = Task.Run(async () =>
        {
            using var client = await other.AcceptTcpClientAsync();
            using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(certificate);
        });
        await using var table = NewTable();
        var player = table.Sit();
        player.Session.Join($"wss://localhost:{((IPEndPoint)other.LocalEndpoint).Port}", "sea");
        table.Until(() => player.Session.Problem != NetProblem.None);
        Assert.Contains("The remote certificate is invalid", player.Session.ProblemText);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Stands between a player and the relay, and can cut the line without a word.</summary>
    private sealed class Way : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _ends = [];
        private readonly Uri _to;

        public Way(Uri to)
        {
            _to = to;
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Address => $"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        private async Task AcceptAsync()
        {
            while (true)
            {
                var near = await _listener.AcceptTcpClientAsync();
                var far = new TcpClient { NoDelay = true };
                near.NoDelay = true;
                await far.ConnectAsync(_to.Host, _to.Port);
                lock (_ends) _ends.AddRange([near, far]);
                _ = near.GetStream().CopyToAsync(far.GetStream());
                _ = far.GetStream().CopyToAsync(near.GetStream());
            }
        }

        public void Cut()
        {
            lock (_ends)
            {
                foreach (var end in _ends)
                {
                    end.LingerState = new(true, 0);
                    end.Dispose();
                }
                _ends.Clear();
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            Cut();
        }
    }
}
