using Sts2LanConnect.Scripts;

internal static class SessionChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var state = new SessionLifecycle<object>();
        var first = new object();
        var next = new object();
        check(state.Begin(first) && !state.Begin(next), "duplicate startup rejected");
        check(!state.Move(first, SessionPhase.Active), "cannot skip transport startup");
        check(state.Stop(first) && !state.Stop(first), "cancel during resolution is idempotent");
        check(!state.Move(first, SessionPhase.Starting), "cancelled discovery cannot publish transport");
        state.Clear();
        check(state.Begin(next) && !state.Stop(first), "late cancellation cannot end new session");
        check(state.Move(next, SessionPhase.Starting) && state.Move(next, SessionPhase.Ready) &&
            state.Move(next, SessionPhase.Handshake) && state.Move(next, SessionPhase.Active), "guest handshake activates session");
        var fresh = new object();
        check(!state.Adopt(next, fresh), "only detached transports can be adopted");
        check(state.Move(next, SessionPhase.Held) && !state.Move(next, SessionPhase.Active) &&
            !state.Adopt(first, fresh) && state.Adopt(next, fresh), "quick reload requires matching detached lease");
        check(!state.Stop(next) && !state.Move(next,SessionPhase.Active) &&
            state.Move(fresh, SessionPhase.Active), "old callback cannot mutate replacement lease");
        check(state.Move(fresh, SessionPhase.Draining) && !state.Move(fresh, SessionPhase.Active) &&
            !state.Begin(first), "draining guest cannot be reattached");
        check(state.Stop(fresh) && !state.Move(fresh, SessionPhase.Ready), "stop overrides drain and blocks reactivation");
        state.Clear();
        check(state.Phase == SessionPhase.Idle && state.Owner is null, "stop releases ownership");
    }
}
