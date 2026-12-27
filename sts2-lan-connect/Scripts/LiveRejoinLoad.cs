namespace Sts2LanConnect.Scripts;

// One deadline for the whole snapshot. Pump on the calling game thread.
// Native tasks have no cancellation API, so put the boundary around each
// await, before mod code can mount a scene or advance the shared run cursor.
internal sealed class LiveRejoinLoad(long until, Func<bool> active, Action pump)
{
    internal const int MenuTimeoutMs = 5_000;
    internal bool Unfinished { get; private set; }

    internal void Check()
    {
        if (Environment.TickCount64 >= until) throw new TimeoutException("Live rejoin snapshot expired.");
        if (!active()) throw new OperationCanceledException("Live rejoin attempt ended.");
    }

    internal async Task WaitAsync(Task operation)
    {
        try
        {
            while (!operation.IsCompleted)
            {
                Check();
                pump();
                Check();
                await Task.WhenAny(operation, Task.Delay(16));
            }
            await operation;
            Check();
        }
        catch
        {
            if (!operation.IsCompleted) Unfinished = true;
            ObserveFailure(operation);
            throw;
        }
    }

    internal static async Task ReturnToMenuAsync(Task transition)
    {
        try { await transition.WaitAsync(TimeSpan.FromMilliseconds(MenuTimeoutMs)); }
        catch
        {
            ObserveFailure(transition);
            throw;
        }
    }

    // Only observe faults. A late completion must never touch Godot or retry.
    private static void ObserveFailure(Task operation) =>
        _ = operation.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
