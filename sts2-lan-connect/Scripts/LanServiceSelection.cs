using System;

namespace Sts2LanConnect.Scripts;

// A hidden scene is not a disconnect. A connected game service should stay in charge
// until a live EasyTier session, active run, or its own teardown supersedes it.
internal static class LanServiceSelection
{
    internal static T? Choose<T>(T? existing, T? room, T? run, T? visibleLobby, Func<T, bool> connected)
        where T : class
    {
        // A pending EasyTier service reserves this slot; do not revive an old lobby's service.
        if (room is not null) return connected(room) ? room : null;
        if (run is not null && connected(run)) return run;
        if (existing is not null && connected(existing)) return existing;
        return visibleLobby is not null && connected(visibleLobby) ? visibleLobby : null;
    }
}
