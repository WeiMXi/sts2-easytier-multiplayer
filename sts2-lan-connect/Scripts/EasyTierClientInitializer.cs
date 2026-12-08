using System;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierClientInitializer(ulong netId, EasyTierSession.Lease lease) : IClientConnectionInitializer
{
    private readonly ENetClientConnectionInitializer _original = new(netId, "127.0.0.1", lease.Port);

    public PlatformType Platform => _original.Platform;
    public ulong? GetHostId() => _original.GetHostId();

    public async Task<NetErrorInfo?> Connect(INetClientGameService netService, CancellationToken cancelToken)
    {
        EasyTierSession.AttachGameService(lease, netService);
        try
        {
            EasyTierDiagnostics.Note(lease.Diagnostic, "game.connect.begin");
            NetErrorInfo? error = await _original.Connect(netService, cancelToken);
            EasyTierDiagnostics.Note(lease.Diagnostic, error.HasValue ? $"game.connect.failed reason={error.Value.GetReason()}" : "game.connect.ok");
            if (error.HasValue)
            {
                lease.Progress?.NoteNativeFailure(error.Value.GetReason().ToString());
                EasyTierSession.Stop(lease);
            }
            else
            {
                // The ENet initializer returns after the transport ACK. The native
                // service is not IsConnected until its separate version handshake wins.
                EasyTierSession.EnsureCurrent(lease);
                lease.Progress?.AdvanceGuest(EasyTierConnectProgress.Stage.GuestVersion);
                EasyTierDiagnostics.Note(lease.Diagnostic, "game.transport.ready");
            }
            return error;
        }
        catch (System.Exception ex)
        {
            if (ex is OperationCanceledException) lease.Progress?.FinishCancelled();
            EasyTierDiagnostics.Note(lease.Diagnostic, ex is OperationCanceledException ? "game.connect.cancelled" : "game.connect.exception");
            EasyTierSession.DisconnectAndStop(lease);
            throw;
        }
    }
}
