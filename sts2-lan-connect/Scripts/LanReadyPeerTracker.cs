using System.Collections.Generic;

namespace Sts2LanConnect.Scripts;

// Ready membership can change while the headcount stays constant. Reuse the
// two sets rather than allocating on every UI tick.
internal sealed class LanReadyPeerTracker
{
    private HashSet<ulong> _previous = new();
    private HashSet<ulong> _current = new();

    internal int Count => _previous.Count;

    internal void Add(ulong peerId) => _current.Add(peerId);

    internal bool Finish()
    {
        bool added = !_current.IsSubsetOf(_previous);
        (_previous, _current) = (_current, _previous);
        _current.Clear();
        return added;
    }

    internal void Clear()
    {
        _previous.Clear();
        _current.Clear();
    }
}
