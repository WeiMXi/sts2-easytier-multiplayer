using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace Sts2LanConnect.Scripts;

// The host can publish its rules while the guest is still loading a scene.
// Keep only host configuration for the lifetime of this connection. Never
// replay transactions, takeovers or player choices across a run transition.
internal sealed class LanClientPolicies(NetClientGameService client)
{
    private static LanClientPolicies? current;
    private readonly NetClientGameService service = client;
    private LanProxyPolicy? proxy;
    private LanLoanPolicy? loan;
    private LanRelicRpsPolicy? relicRps;

    internal static void Attach(NetClientGameService? next)
    {
        if (ReferenceEquals(current?.service, next)) return;
        if (current is { } old)
        {
            current = null;
            old.service.UnregisterMessageHandler<LanProxyMessage>(old.OnProxy);
            old.service.UnregisterMessageHandler<LanLoanMessage>(old.OnLoan);
            old.service.UnregisterMessageHandler<LanRelicRpsMessage>(old.OnRelicRps);
        }
        if (next is null) return;
        current = new(next);
        next.RegisterMessageHandler<LanProxyMessage>(current.OnProxy);
        next.RegisterMessageHandler<LanLoanMessage>(current.OnLoan);
        next.RegisterMessageHandler<LanRelicRpsMessage>(current.OnRelicRps);
    }

    private void OnProxy(LanProxyMessage msg, ulong sender)
    {
        if (msg.Valid && msg.Op == LanProxyOp.Policy && sender == service.HostNetId)
            proxy = new((msg.Flags & LanProxyMessage.FlagPrimary) != 0);
    }

    private void OnLoan(LanLoanMessage msg, ulong sender)
    {
        if (!msg.Valid || msg.Op != LanLoanOp.Policy || sender != service.HostNetId) return;
        bool enabled = (msg.Flags & LanLoanMessage.FlagPrimary) != 0;
        loan = new(enabled, enabled && (msg.Flags & LanLoanMessage.FlagSecondary) != 0);
    }

    private void OnRelicRps(LanRelicRpsMessage msg, ulong sender)
    {
        if (msg.Valid && msg.Op == LanRelicRpsOp.Policy && sender == service.HostNetId)
            relicRps = new((msg.Flags & LanRelicRpsMessage.FlagPrimary) != 0);
    }

    internal static LanProxyPolicy? ProxyFor(INetGameService source) =>
        current is { } c && ReferenceEquals(source, c.service) ? c.proxy : null;

    internal static LanLoanPolicy? LoanFor(INetGameService source) =>
        current is { } c && ReferenceEquals(source, c.service) ? c.loan : null;

    internal static LanRelicRpsPolicy? RelicRpsFor(INetGameService source) =>
        current is { } c && ReferenceEquals(source, c.service) ? c.relicRps : null;
}
