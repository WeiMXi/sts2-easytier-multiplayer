namespace Sts2LanConnect.Scripts;

// Replies are deferred/coalesced until Tick. Receiving a profile never sends from inside
// its handler; bounded new identities/tokens cannot start an unbounded broadcast loop.
internal sealed class LanProfileCadence
{
    internal const int MaxSenders = 64;
    internal const int MaxTokenGenerationsPerSender = 8;
    internal const double HeartbeatSeconds = 60d;
    internal const double MinimumReplyGapSeconds = .75d;
    private readonly Dictionary<ulong, HashSet<string>> _seen = new();
    private double _heartbeat;
    private double _untilReply;
    private bool _dirty = true, _reply;
    private bool _hostAdvertisementSeen;
    private double _nativeReadyAge = -1;
    internal const double GuestReadyFallbackSeconds = 2.5d;
    internal bool GuestMayPublish => _hostAdvertisementSeen || _nativeReadyAge >= GuestReadyFallbackSeconds;

    internal bool Due => _dirty || _heartbeat <= 0 || (_reply && _untilReply <= 0);

    internal void Advance(double seconds)
    {
        _heartbeat -= seconds;
        _untilReply -= seconds;
        if (_nativeReadyAge >= 0) _nativeReadyAge += seconds;
    }

    internal void MarkDirty() => _dirty = true;
    internal void ConfirmHostAdvertisement() => _hostAdvertisementSeen = true;
    internal void ObserveNativeReady()
    {
        if (_nativeReadyAge < 0) _nativeReadyAge = 0;
    }

    // The caller scopes this to a connected guest's actual LAN/EasyTier service
    // and supplies only a validated, non-local token (or null for plain LAN).
    internal void ObserveGuest(ulong sender, string? validToken)
    {
        if (sender == 0) return;
        if (!_seen.TryGetValue(sender, out var tokens))
        {
            if (_seen.Count >= MaxSenders) return;
            _seen.Add(sender, tokens = new(StringComparer.Ordinal));
            _reply = true;
        }
        if (!string.IsNullOrEmpty(validToken) && tokens.Count < MaxTokenGenerationsPerSender
            && tokens.Add(validToken))
            _reply = true;
    }

    internal void CompleteTick(bool lan = true)
    {
        _heartbeat = lan ? HeartbeatSeconds : 5d;
        _untilReply = MinimumReplyGapSeconds;
        _dirty = _reply = false;
    }

    internal void Clear()
    {
        _seen.Clear();
        _heartbeat = _untilReply = 0;
        _dirty = true;
        _reply = false;
        _hostAdvertisementSeen = false;
        _nativeReadyAge = -1;
    }
}
