namespace Sts2LanConnect.Scripts;

internal enum SessionPhase { Idle, Resolving, Starting, Ready, Handshake, Active, Held, Draining, Stopping }

// Serialized by EasyTierSession.Gate. Each lease is a unique generation,
// including when Quick SL transfers a surviving transport to a new lease.
internal sealed class SessionLifecycle<T> where T : class
{
    internal T? Owner { get; private set; }
    internal SessionPhase Phase { get; private set; }
    internal bool Stopping => Phase == SessionPhase.Stopping;

    internal bool Begin(T lease)
    {
        if (Phase != SessionPhase.Idle) return false;
        Owner = lease;
        Phase = SessionPhase.Resolving;
        return true;
    }

    internal bool Move(T lease, SessionPhase next)
    {
        if (!ReferenceEquals(lease, Owner)) return false;
        bool allowed = (Phase, next) switch
        {
            (SessionPhase.Resolving, SessionPhase.Starting) => true,
            (SessionPhase.Starting, SessionPhase.Ready) => true,
            (SessionPhase.Ready, SessionPhase.Handshake or SessionPhase.Active) => true,
            (SessionPhase.Handshake, SessionPhase.Active) => true,
            (SessionPhase.Active, SessionPhase.Held) => true,
            (SessionPhase.Handshake or SessionPhase.Active, SessionPhase.Draining) => true,
            _ => false
        };
        if (allowed) Phase = next;
        return allowed;
    }

    internal bool Adopt(T previous, T fresh)
    {
        if (Phase != SessionPhase.Held || !ReferenceEquals(previous, Owner) || ReferenceEquals(previous, fresh))
            return false;
        Owner = fresh;
        Phase = SessionPhase.Ready;
        return true;
    }

    internal bool Stop(T lease)
    {
        if (Stopping || !ReferenceEquals(lease, Owner)) return false;
        Phase = SessionPhase.Stopping;
        return true;
    }

    internal void Clear()
    {
        if (!Stopping) throw new InvalidOperationException("Session must stop before cleanup.");
        Owner = null;
        Phase = SessionPhase.Idle;
    }
}
