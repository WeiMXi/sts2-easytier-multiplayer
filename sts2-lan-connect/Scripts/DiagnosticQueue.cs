using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Sts2LanConnect.Scripts;

// Only the consumer reports loss. Never enqueue a warning into a full queue.
internal sealed class DiagnosticQueue<T>
{
    private readonly Channel<T> _channel = Channel.CreateBounded<T>(
        new BoundedChannelOptions(512) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private long _dropped;
    internal ChannelReader<T> Reader => _channel.Reader;

    internal void Note(T entry, bool bulk = false)
    {
        // Shed repetitive route snapshots before bursts crowd out disconnect and stop events.
        if ((bulk && _channel.Reader.Count >= 448) || !_channel.Writer.TryWrite(entry))
            Interlocked.Increment(ref _dropped);
    }

    internal ValueTask BarrierAsync(T entry, CancellationToken token) =>
        _channel.Writer.WriteAsync(entry, token);

    internal long TakeDropped() => Interlocked.Exchange(ref _dropped, 0);
    internal void RestoreDropped(long count) => Interlocked.Add(ref _dropped, count);
    internal static string Summary(long count) =>
        $"{System.DateTime.UtcNow:O} diagnostic.queue_overflow dropped={count}";
}
