using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using System.Text.Json;

namespace Sts2LanConnect.Scripts;

internal static partial class EasyTierSteamInvites
{
    private static readonly Lazy<EasyTierResumeSeats> OriginalBindings = new(() => EasyTierResumeSeats.Local(originals:true));
    private static readonly LiveRejoinVerifiedSeats OriginalEvidence = new();
    private static EasyTierRoom? originalRoom;
    private static NetHostGameService? originalHost;
    private static string? originalScope;
    private static long nextOriginalWrite;
    private static bool originalStoreWarned;

    // Only fresh host creation binds an origin. A loaded run occupant, even
    // one accepted through a room code, cannot become the original owner.
    private static void NoteOriginalLobby(EasyTierRoom room,NetHostGameService? host)
    {
        ClearOriginalLobby();
        originalRoom=room;
        originalHost=host;
    }

    private static void ClearOriginalLobby()
    {
        OriginalEvidence.Clear();
        originalRoom=null;
        originalHost=null;
        originalScope=null;
        nextOriginalWrite=0;
        originalStoreWarned=false;
    }

    private static void TickOriginalLobby(long now)
    {
        if(originalRoom is { } room && originalHost is null && HostLobby() is { } starting &&
            ReferenceEquals(EasyTierSession.GetRoomForService(starting,true),room))
            originalHost=starting;
        if(originalHost is not { IsConnected:true } h || !SteamAvailable ||
            !ReferenceEquals(EasyTierSession.GetRoomForService(h,true),originalRoom))
            return;

        if(!RunManager.Instance.IsInProgress)
        {
            // Do not gather from a stale preparation node or unrelated lobby.
            if(!ReferenceEquals(HostLobby(),h))return;
        }
        else
        {
            string? scope=ActiveSeatScope(h);
            if(scope is null)return;
            if(originalScope is { } recorded && recorded!=scope)
            { ClearOriginalLobby(); return; }
            originalScope=scope;
        }

        foreach(var proof in SteamBackupSession.VerifiedHostSeats(h,now))
            OriginalEvidence.Observe(proof.Steam,proof.Game);
        if(originalScope is null || now<nextOriginalWrite ||
            RunManager.Instance.DebugOnlyGetState() is not { } run)return;
        nextOriginalWrite=now+2_000;
        var roster=run.Players.Select(p=>p.NetId).ToHashSet();
        foreach(var proof in OriginalEvidence.Snapshot(roster))
        {
            try
            {
                // Persist a separate proof, not a seat transfer. Do not
                // replace an already recorded owner if evidence conflicts.
                OriginalBindings.Value.TryBind(originalScope,proof.Account,proof.Seat);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
            {
                if(!originalStoreWarned)
                    Log.Warn("SpireLink could not store verified original seats: "+ex.GetType().Name);
                originalStoreWarned=true;
                return;
            }
        }
    }

    private static ulong? ReadOriginalSeat(string scope,ulong account)
    {
        try { return OriginalBindings.Value.Find(scope,account); }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if(!originalStoreWarned)
                Log.Warn("SpireLink could not read verified original seats: "+ex.GetType().Name);
            originalStoreWarned=true;
            return null;
        }
    }
}
