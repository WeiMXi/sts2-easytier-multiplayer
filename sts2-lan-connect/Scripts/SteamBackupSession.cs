using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HarmonyLib;
using ManagedProof;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;

namespace Sts2LanConnect.Scripts;

internal static class SteamBackupSession
{
    private const int Channel = 13272, MaxPeers = 15;
    private static readonly SteamPollCadence cadence=new();
    private static readonly Dictionary<ulong, Binding> Peers = new();
    private static readonly MessageHandlerDelegate<SteamBackupHello> Handler = OnHello;
    private static INetGameService? service;
    private static BondTransport? bond;
    private static ulong me;
    private static ulong verifiedHost;
    private static long nextRoster, drainUntil;
    private static int roundRobin;
    private static bool notified;
    private static bool shutdownGuardInstalled;
    private static volatile bool shuttingDown;

    internal static void InstallShutdownGuard()
    {
        if (shutdownGuardInstalled) return;
        var uninit = AccessTools.DeclaredMethod(typeof(SteamInitializer), nameof(SteamInitializer.Uninitialize), Type.EmptyTypes);
        if (uninit is null) return;
        var harmony = new Harmony("sts2_lan_connect.steam_shutdown_guard");
        try
        {
            harmony.Patch(uninit, prefix: new HarmonyMethod(typeof(SteamBackupSession), nameof(BeforeSteamUninitialize))
            {
                priority = Priority.First
            });
            shutdownGuardInstalled = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll("sts2_lan_connect.steam_shutdown_guard");
            MegaCrit.Sts2.Core.Logging.Log.Warn("SpireLink Steam shutdown guard unavailable: " + ex.GetType().Name);
        }
    }

    private static void BeforeSteamUninitialize()
    {
        try { Shutdown(); } catch (Exception) { }
        try { EasyTierSession.Stop(); } catch (Exception) { }
    }

    internal static void Shutdown()
    {
        shuttingDown = true;
        Attach(null, null);
        if (SteamInitializer.Initialized)
        {
            try { SteamAPI.RunCallbacks(); } catch (Exception) { }
        }
    }

    private sealed class Binding(ulong game)
    {
        internal readonly ulong Game = game;
        internal Guid Local = Guid.NewGuid(), Remote;
        internal ulong Steam;
        internal long NextHello;
        internal BondTransport.SteamBinding? Lane;
    }

    // Called only on the game thread. The Steam ID in ENet's Hello is not
    // proof: Ready is set by a fresh challenge ACK authenticated by Valve
    // and tied to both nonces for this exact, currently live game binding.
    internal static (ulong Steam, ulong Game)[] VerifiedHostSeats(NetHostGameService host, long now)
    {
        if (!ReferenceEquals(service, host) || bond is not { } transport || !host.IsConnected ||
            !SteamInitializer.Initialized || me == 0 || SteamUser.GetSteamID().m_SteamID != me)
            return [];
        return Peers.Values.Where(p => p.Steam != 0 && IsLive(host, p.Game) &&
                p.Lane is { } lane && transport.SteamBindingCurrent(lane) && lane.Pipe.Ready(now))
            .Select(p => (p.Steam, p.Game)).ToArray();
    }

    // Remember only a Valve-authenticated round trip for the current service.
    // The last probe itself will usually be stale by the time ENet times out.
    internal static ulong VerifiedGuestHost(NetClientGameService client) =>
        ReferenceEquals(service, client) && SteamInitializer.Initialized && me != 0 &&
        me == SteamUser.GetSteamID().m_SteamID ? verifiedHost : 0;

    internal static void DrainGuestQuit()
    {
        if (service is not NetClientGameService) { Attach(null,null); return; }
        service.UnregisterMessageHandler(Handler);
        service=null;
        drainUntil=Environment.TickCount64+750;
    }

    internal static void Attach(INetGameService? candidate, BondTransport? transport)
    {
        if (shuttingDown) { candidate = null; transport = null; }
        if (ReferenceEquals(service,candidate) && ReferenceEquals(bond,transport)) return;
        if (service is { } old) old.UnregisterMessageHandler(Handler);
        foreach (var p in Peers.Values) Remove(p);
        Peers.Clear();
        service = transport is null ? null : candidate;
        bond = service is null ? null : transport;
        cadence.Reset();
        me = verifiedHost = 0; nextRoster = 0; drainUntil = 0; roundRobin = 0; notified = false;
        service?.RegisterMessageHandler(Handler);
    }

    private static void Remove(Binding entry)
    {
        if (entry.Lane is { } lane) bond?.RemoveSteamBackup(lane);
        entry.Lane = null;
        if (entry.Steam != 0 && SteamInitializer.Initialized)
        {
            try
            {
                var identity = new SteamNetworkingIdentity();
                identity.SetSteamID64(entry.Steam);
                SteamNetworkingMessages.CloseChannelWithUser(ref identity, Channel);
                SteamNetworkingMessages.CloseSessionWithUser(ref identity);
            }
            catch (Exception) { }
        }
    }

    private static bool IsLive(INetGameService s, ulong game) => game != 0 && s switch
    {
        NetClientGameService client => client.HostNetId == game,
        NetHostGameService host => !SpectatorSession.IsHostSpectator(game) &&
            host.ConnectedPeers.Any(p=>p.peerId==game && p.readyForBroadcasting),
        _ => false,
    };

    private static Binding? Get(ulong game)
    {
        if (Peers.TryGetValue(game,out var entry)) return entry;
        if (Peers.Count >= MaxPeers) return null;
        return Peers[game] = new(game);
    }

    private static void OnHello(SteamBackupHello hello,ulong sender)
    {
        if (service is not { IsConnected:true } s || !IsLive(s,sender) || !SteamInitializer.Initialized ||
            hello.Steam is <76561197960265728UL or >76561202255233023UL ||
            hello.Steam == SteamUser.GetSteamID().m_SteamID || (hello.A | hello.B) == 0 ||
            Peers.Values.Any(p=>p.Game!=sender && p.Steam==hello.Steam) || Get(sender) is not { } entry) return;
        Span<byte> bytes=stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes,hello.A);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..],hello.B);
        Guid remote=new(bytes);
        if (entry.Remote == remote && entry.Steam == hello.Steam) return;
        if (entry.Remote != Guid.Empty)
        {
            // A still-connected ENet peer cannot silently replace a verified Steam identity.
            if (entry.Steam != hello.Steam) return;
            Remove(entry);
        }
        entry.Remote=remote; entry.Steam=hello.Steam; entry.NextHello=0;
    }

    private static bool Send(ulong steam,byte[] bytes)
    {
        var identity=new SteamNetworkingIdentity();
        identity.SetSteamID64(steam);
        var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
        try
        {
            return SteamNetworkingMessages.SendMessageToUser(ref identity,pin.AddrOfPinnedObject(),
                (uint)bytes.Length, Constants.k_nSteamNetworkingSend_UnreliableNoNagle |
                Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession,Channel) == EResult.k_EResultOK;
        }
        finally { pin.Free(); }
    }

    internal static string? FormatHudStatus(bool connected, bool steamInitialized, bool hasBond, int ready, int total)
    {
        if (!connected) return null;
        if (!steamInitialized) return "Steam 备用未登录";
        if (!hasBond) return "Steam 备用未启用";
        if (total <= 0) return "Steam 备用待命";
        return ready <= 0 ? $"Steam 备用 0/{total} · 探测中" : $"Steam 备用 {ready}/{total} · 1.2 倍";
    }

    internal static (string Text, bool Ready) FormatPeerStatus(bool steamInitialized, bool hasBond, bool knownPeer, bool ready)
    {
        if (!steamInitialized) return ("Steam 未登录", false);
        if (!hasBond) return ("未启用（单线模式）", false);
        if (!knownPeer) return ("等待握手", false);
        return ready ? ("就绪 · 1.2 倍", true) : ("探测中", false);
    }

    internal static string? FormatCrossPlatformHudStatus(bool connected, bool steamInitialized, bool hasBond,
        int ready, int total, int nonSteamPeers)
    {
        if (connected && steamInitialized && hasBond && total <= 0 && nonSteamPeers > 0)
            return "Steam 备用不适用 · 对端无 Steam";
        return FormatHudStatus(connected, steamInitialized, hasBond, ready, total);
    }

    internal static (string Text, bool Ready) FormatCrossPlatformPeerStatus(bool steamInitialized, bool hasBond,
        bool peerNoSteam, bool knownPeer, bool ready)
    {
        if (steamInitialized && hasBond && peerNoSteam && !knownPeer)
            return ("对端无 Steam", false);
        return FormatPeerStatus(steamInitialized, hasBond, knownPeer, ready);
    }

    // A delayed HUD snapshot may still report SteamId=0 after the backup handshake.
    internal static bool SkipSteamProbe(bool observedNoSteam, ulong helloSteamId) =>
        observedNoSteam && helloSteamId == 0;

    private static int CountLiveNonSteamPeers(INetGameService? active)
    {
        if (active is not { IsConnected: true } s || EasyTierSession.GetHudEndpointForService(s) is not { } hud)
            return 0;
        var ids = s is NetHostGameService host
            ? host.ConnectedPeers.Where(p => p.readyForBroadcasting && !SpectatorSession.IsHostSpectator(p.peerId))
                .Select(p => p.peerId).Distinct().Take(MaxPeers)
            : s is NetClientGameService { HostNetId: not 0 } guest ? [guest.HostNetId] : Enumerable.Empty<ulong>();
        int count = 0;
        foreach (ulong id in ids)
        {
            if (Peers.TryGetValue(id, out var existing) && existing.Steam != 0) continue;
            if (EasyTierHudRoster.HasObservedNoSteam(hud, id)) count++;
        }
        return count;
    }

    internal static string? HudStatus()
    {
        var current = service ?? EasyTierSession.GetHudGameService();
        bool connected = current is { IsConnected: true };
        if (!connected) return null;
        bool steamReady = SteamInitializer.Initialized;
        bool hasBond = service is { IsConnected: true } && bond is not null;
        int total = hasBond ? Peers.Count : 0;
        int ready = 0;
        if (steamReady && hasBond && total > 0)
        {
            long now = Environment.TickCount64;
            ready = Peers.Values.Count(p => p.Lane is { } lane && bond!.SteamBindingCurrent(lane) && lane.Pipe.Ready(now));
        }
        int nonSteamPeers = steamReady && hasBond ? CountLiveNonSteamPeers(service) : 0;
        return FormatCrossPlatformHudStatus(connected, steamReady, hasBond, ready, total, nonSteamPeers);
    }

    internal static (string Text, bool Ready)? PeerStatus(ulong gameId)
    {
        var current = service ?? EasyTierSession.GetHudGameService();
        if (gameId == 0 || current is not { IsConnected: true }) return null;
        bool steamReady = SteamInitializer.Initialized;
        bool hasBond = service is { IsConnected: true } && bond is not null;
        if (!steamReady || !hasBond) return FormatPeerStatus(steamReady, hasBond, false, false);
        bool hasBinding = Peers.TryGetValue(gameId, out var entry);
        bool peerNoSteam = (!hasBinding || entry!.Steam == 0) &&
            EasyTierHudRoster.HasObservedNoSteam(EasyTierSession.GetHudEndpointForService(service), gameId);
        if (peerNoSteam) return FormatCrossPlatformPeerStatus(true, true, true, false, false);
        if (!hasBinding) return FormatPeerStatus(true, true, false, false);
        long now = Environment.TickCount64;
        bool ready = entry!.Lane is { } lane && bond!.SteamBindingCurrent(lane) && lane.Pipe.Ready(now);
        return FormatPeerStatus(true, true, true, ready);
    }

    internal static void Tick()
    {
        // Charge the complete frame once, but identify the slow Steam operation.
        long mark=System.Diagnostics.Stopwatch.GetTimestamp();
        string phase="steam_state";
        try { Pump(ref mark,ref phase); }
        finally { RuntimeTimings.Mark(phase,mark); }
    }

    private static void Pump(ref long mark,ref string phase)
    {
        if (shuttingDown || bond is not { } transport) return;
        if (!SteamInitializer.Initialized)
        {
            if (me != 0)
            {
                foreach (var p in Peers.Values) Remove(p);
                Peers.Clear();
                me=verifiedHost=0;
            }
            return;
        }
        try
        {
            long now=Environment.TickCount64;
            if (service is not { IsConnected:true } s)
            {
                if (drainUntil == 0) return;
                if (now >= drainUntil) { Attach(null,null); return; }
                // Flush only the existing outbound queue (including native Quit).
                // Do not accept packets, pair with anyone or probe during teardown.
                foreach (var p in Peers.Values)
                    if (p.Lane is { } closing && transport.SteamBindingCurrent(closing))
                        closing.Pipe.Pump(now,24,pkt=>Send(p.Steam,pkt));
                return;
            }
            mark=RuntimeTimings.Mark(phase,mark);
            phase="steam_identity";
            ulong local=cadence.RefreshIdentity(now,me) ? SteamUser.GetSteamID().m_SteamID : me;
            if (local==0) { cadence.Reset(); return; }
            mark=RuntimeTimings.Mark(phase,mark);
            phase="steam_roster";
            if (me!=0 && me!=local)
            {
                verifiedHost=0;
                foreach (var p in Peers.Values) Remove(p);
                Peers.Clear();
                nextRoster=0;
            }
            me=local;
            if (now>=nextRoster)
            {
                nextRoster=now+250;
                foreach (ulong id in Peers.Keys.Where(id=>!IsLive(s,id)).ToArray())
                { Remove(Peers[id]); Peers.Remove(id); }
                var ids=s is NetHostGameService host ? host.ConnectedPeers.Where(p=>p.readyForBroadcasting && !SpectatorSession.IsHostSpectator(p.peerId))
                    .Select(p=>p.peerId).Distinct().Take(MaxPeers).ToArray()
                    : s is NetClientGameService { HostNetId:not 0 } guest ? [guest.HostNetId] : [];
                var hud=EasyTierSession.GetHudEndpointForService(s);
                Span<byte> random=stackalloc byte[16];
                foreach (ulong id in ids)
                {
                    Peers.TryGetValue(id, out var existing);
                    if (SkipSteamProbe(EasyTierHudRoster.HasObservedNoSteam(hud, id), existing?.Steam ?? 0))
                    {
                        if (existing is { } nonSteam)
                        {
                            Remove(nonSteam);
                            Peers.Remove(id);
                        }
                        continue;
                    }
                    if (Get(id) is not { } entry) continue;
                    if (entry.Lane is { } old && !transport.SteamBindingCurrent(old)) Remove(entry);
                    if (entry.Lane is null && entry.Steam!=0 && hud is not null)
                    {
                        string? token=EasyTierHudRoster.DirectToken(hud,id);
                        uint target=transport.ResolveDirectTarget(token);
                        if (target!=0) entry.Lane=transport.AddSteamBackup(target,new(entry.Steam,entry.Local,entry.Remote));
                    }
                    if (now<entry.NextHello || entry.Lane?.Pipe.Ready(now)==true) continue;
                    entry.NextHello=now+1_200;
                    entry.Local.TryWriteBytes(random);
                    s.SendMessage(new SteamBackupHello { Steam=me,
                        A=BinaryPrimitives.ReadUInt64LittleEndian(random), B=BinaryPrimitives.ReadUInt64LittleEndian(random[8..]) },id);
                }
            }
            if (Peers.Count==0) return;
            mark=RuntimeTimings.Mark(phase,mark);
            phase="steam_receive";
            var received=cadence.ReadBuffer(now);
            int count=received.Length==0 ? 0 : SteamNetworkingMessages.ReceiveMessagesOnChannel(Channel,received,received.Length);
            if(received.Length>0)cadence.Read(now,count,received.Length);
            mark=RuntimeTimings.Mark(phase,mark);
            phase="steam_dispatch";
            for (int i=0;i<count;i++)
            {
                IntPtr pointer=received[i];
                try
                {
                    var msg=Marshal.PtrToStructure<SteamNetworkingMessage_t>(pointer);
                    if (msg.m_cbSize is <SteamBackupPipe.Header or >SteamBackupPipe.MaxWire || msg.m_pData==IntPtr.Zero) continue;
                    ulong sender=msg.m_identityPeer.GetSteamID64();
                    var entry=Peers.Values.FirstOrDefault(p=>p.Steam==sender);
                    if (entry?.Lane is not { } lane || !IsLive(s,entry.Game) || !transport.SteamBindingCurrent(lane)) continue;
                    byte[] bytes=new byte[msg.m_cbSize];
                    Marshal.Copy(msg.m_pData,bytes,0,bytes.Length);
                    var (reply,frame)=lane.Pipe.Receive(sender,bytes,now);
                    if (s is NetClientGameService && lane.Pipe.Ready(now)) verifiedHost = sender;
                    if (reply is not null) Send(sender,reply);
                    if (frame is not null) transport.ReceiveSteamBackup(lane,frame);
                }
                catch (Exception) { /* Never interrupt native gameplay on an optional lane. */ }
                finally { SteamNetworkingMessage_t.Release(pointer); received[i]=IntPtr.Zero; }
            }
            mark=RuntimeTimings.Mark(phase,mark);
            phase="steam_send";
            long sendStarted=mark;
            var all=Peers.Values.ToArray();
            SteamBackupSendBudget.Pump(all.Length, ref roundRobin, (index, allowed) =>
            {
                var entry=all[index];
                if (entry.Lane is not { } lane || !transport.SteamBindingCurrent(lane)) return 0;
                if (lane.Pipe.Probe(now) is { } probe) Send(entry.Steam,probe);
                return lane.Pipe.Pump(now,allowed,pkt=>Send(entry.Steam,pkt));
            },()=>System.Diagnostics.Stopwatch.GetElapsedTime(sendStarted).TotalMilliseconds>=3);
        }
        catch (Exception ex)
        {
            if (notified) return;
            notified=true;
            MegaCrit.Sts2.Core.Logging.Log.Warn("SpireLink Steam backup unavailable: "+ex.GetType().Name);
        }
    }
}
