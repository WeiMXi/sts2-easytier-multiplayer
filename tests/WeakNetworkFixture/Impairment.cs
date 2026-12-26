using System.Net;
using System.Net.Sockets;

// UDP proxy for seat 6 only. Bind to loopback and pin the guest to its first
// source port. During handshakes and after the test window, forward unchanged.
internal sealed class Impairment : IDisposable
{
    private readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly IPEndPoint host;
    private IPEndPoint? guest;
    private readonly Random random = new(239);
    private readonly PriorityQueue<(byte[] Bytes, IPEndPoint Target), long> delayed = new();
    private readonly string mode;
    private long? started;

    internal int DurationMs { get; }
    internal int Dropped { get; private set; }
    internal int Total { get; private set; }
    internal ushort Port => (ushort)((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    internal Impairment(ushort hostPort, string mode)
    {
        host = new(IPAddress.Loopback, hostPort);
        this.mode = mode;
        DurationMs = mode switch
        {
            "loss" => 8_000,
            "burst" => 9_000,
            "long" => 32_000,
            "blackout" or "up" or "down" => 23_500,
            _ => throw new ArgumentException($"Unknown NET_CASES entry: {mode}")
        };
    }

    internal long Start()
    {
        started = Environment.TickCount64;
        return started.Value;
    }

    private bool Drop(long elapsed, bool fromHost) => mode switch
    {
        "loss" => random.NextDouble() < 0.25,
        "burst" => elapsed % 1_500 < 500,
        "up" => !fromHost,
        "down" => fromHost,
        "blackout" or "long" => true,
        _ => throw new InvalidOperationException(mode)
    };

    internal void Tick()
    {
        long now = Environment.TickCount64;
        while (socket.Available > 0)
        {
            IPEndPoint? source = null;
            var bytes = socket.Receive(ref source);
            if (source is null || !source.Address.Equals(IPAddress.Loopback)) continue;
            bool fromHost = source.Equals(host);
            if (!fromHost) guest ??= source;
            if (guest is null || !fromHost && !source.Equals(guest)) continue;

            int delay = 0;
            if (started is long start && now - start < DurationMs)
            {
                Total++;
                if (Drop(now - start, fromHost))
                {
                    Dropped++;
                    continue;
                }
                delay = random.Next(35, 151);
            }
            delayed.Enqueue((bytes, fromHost ? guest : host), now + delay);
        }
        while (delayed.TryPeek(out _, out long due) && due <= now)
        {
            var message = delayed.Dequeue();
            socket.Send(message.Bytes, message.Bytes.Length, message.Target);
        }
    }

    public void Dispose() => socket.Dispose();
}
