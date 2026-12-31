using Icicle.Core;

namespace Icicle.Net;

/// <summary>A relay in this process and the lines to it, as slow and as uneven as one likes. It is not thread-safe.</summary>
/// <param name="now">The time in seconds.</param>
/// <param name="delay">Milliseconds of the way in one direction.</param>
/// <param name="jitter">Up to how many milliseconds longer it takes.</param>
/// <param name="loss">How many of a hundred packets are lost. What follows a lost one waits until that has come again, as with TCP.</param>
internal sealed class MemoryRelay(Func<double> now, double delay = 0, double jitter = 0, double loss = 0)
{
    private readonly List<Line> _lines = [];
    private readonly Random _random = new(1);

    public Relay Relay { get; } = new(now);

    /// <summary>Whether nobody can connect.</summary>
    public bool IsDown { get; set; }

    public Line Connect()
    {
        var line = new Line(this);
        _lines.Add(line);
        return line;
    }

    /// <summary>Brings to the relay what has arrived there, of every line: one that is closed has nobody left who asks.</summary>
    private void Pump()
    {
        foreach (var line in _lines.ToArray()) line.Arrive();
        Relay.Advance();
        _lines.RemoveAll(static line => line.IsDone);
    }

    private double Now() => now();

    private double ArrivesAt(double last)
    {
        var way = delay + jitter * _random.NextDouble();
        if (_random.NextDouble() * 100 < loss) way += 2 * delay + 50;
        return Math.Max(last, now() + way / 1000);
    }

    /// <summary>Both ends of a connection. A message that is null is the end of it.</summary>
    internal sealed class Line : IHostConnection, IRelayLine
    {
        private readonly MemoryRelay _relay;
        private readonly Queue<(double At, byte[]? Message)> _up = [];
        private readonly Queue<(double At, byte[]? Message)> _down = [];
        private double _upLast;
        private double _downLast;
        private Relay.Guest? _guest;

        internal Line(MemoryRelay relay)
        {
            _relay = relay;
            if (relay.IsDown) State = ConnectionState.Closed;
            else _guest = relay.Relay.Enter(this);
        }

        /// <summary>Whether everything arrives at once.</summary>
        public bool IsAtOnce { get; set; }

        public bool IsDone => _guest is null && _up.Count == 0;
        public ConnectionState State { get; private set; } = ConnectionState.Open;
        public string? Problem => _relay.IsDown ? "the relay is down" : null;
        public int Waiting { get; private set; }

        /// <summary>Breaks the connection; what is on its way is lost.</summary>
        public void Cut()
        {
            _up.Clear();
            _down.Clear();
            State = ConnectionState.Closed;
            if (_guest is { } guest) _relay.Relay.Leave(guest);
            _guest = null;
        }

        void IHostConnection.Send(ReadOnlySpan<byte> message)
        {
            if (State == ConnectionState.Open) _up.Enqueue((_upLast = IsAtOnce ? _upLast : _relay.ArrivesAt(_upLast), message.ToArray()));
        }

        void IDisposable.Dispose()
        {
            if (State == ConnectionState.Open) _up.Enqueue((_upLast, null));
            State = ConnectionState.Closed;
        }

        void IRelayLine.Send(ReadOnlySpan<byte> message)
        {
            _down.Enqueue((_downLast = IsAtOnce ? _downLast : _relay.ArrivesAt(_downLast), message.ToArray()));
            Waiting += message.Length;
        }

        void IRelayLine.Close()
        {
            _down.Enqueue((_downLast, null));
            _guest = null;
        }

        public void Arrive()
        {
            while (_up.TryPeek(out var first) && first.At <= _relay.Now())
            {
                _up.Dequeue();
                if (_guest is not { } guest) continue;
                if (first.Message is { } message)
                {
                    _relay.Relay.Receive(guest, message);
                    continue;
                }
                _relay.Relay.Leave(guest);
                _guest = null;
            }
        }

        public bool TryReceive(out ReadOnlyMemory<byte> message)
        {
            _relay.Pump();
            message = default;
            if (!_down.TryPeek(out var first) || first.At > _relay.Now()) return false;
            _down.Dequeue();
            if (first.Message is not { } bytes)
            {
                State = ConnectionState.Closed;
                return false;
            }
            Waiting -= bytes.Length;
            message = bytes;
            return true;
        }
    }
}
