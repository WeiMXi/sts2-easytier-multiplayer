using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace Sts2LanConnect.Scripts;

// A game-thread snapshot shared by the lobby, the in-run roster and F9.
// It reads the game's existing heartbeat statistics, not the EasyTier CLI.
internal sealed class EasyTierGameQuality(
    EasyTierHudEndpoint endpoint, INetGameService service,
    IReadOnlyDictionary<ulong, EasyTierNetworkHud.Quality> peers,
    double? worstRtt, double? worstLoss)
{
    internal static EasyTierGameQuality? Current { get; private set; }
    private static long _nextSampleAt;

    internal EasyTierHudEndpoint Endpoint { get; } = endpoint;
    internal INetGameService Service { get; } = service;
    internal IReadOnlyDictionary<ulong, EasyTierNetworkHud.Quality> Peers { get; } = peers;
    internal double? WorstRtt { get; } = worstRtt;
    internal double? WorstLoss { get; } = worstLoss;
    internal bool Host => Service is NetHostGameService;

    internal EasyTierNetworkHud.Quality For(ulong peer) =>
        Peers.TryGetValue(peer, out var quality) ? quality : new(null, null, true);

    internal static void Clear()
    {
        if (Current is { } previous)
            EasyTierDiagnostics.ObserveGameQuality(previous.Endpoint, 0, null, null);
        Current = null;
        _nextSampleAt = 0;
    }

    // Run before either roster is painted. The endpoint AND service matter:
    // a Quick SL can recreate the native room while retaining the EasyTier process.
    internal static void Refresh()
    {
        var service = EasyTierSession.GetHudGameService();
        var endpoint = EasyTierSession.GetHudEndpointForService(service);
        Refresh(endpoint, service, (long)Time.GetTicksMsec());
    }

    internal static void Refresh(EasyTierHudEndpoint? endpoint, INetGameService? service, long now)
    {
        if (endpoint is null || service is not { IsConnected: true } ||
            service is not (NetHostGameService or NetClientGameService))
        {
            Clear();
            return;
        }
        if (Current is { } current && ReferenceEquals(endpoint, current.Endpoint) &&
            ReferenceEquals(service, current.Service) && now < _nextSampleAt) return;

        var peers = new Dictionary<ulong, EasyTierNetworkHud.Quality>();
        long heartbeatAge = -1, packetAge = -1;
        int missing = 0;
        double? worstRtt = null, worstLoss = null;
        void Read(ulong id)
        {
            var quality = EasyTierNetworkHud.ReadGameStats(service, id, now, out long age);
            if (quality.Loss is null) missing++;
            peers[id] = quality;
            EasyTierSession.ObservePressure(service, id, EasyTierDiagnostics.UnderPressure(quality.Rtt, quality.Loss));
            if (quality.Rtt is double rtt && (worstRtt is null || rtt > worstRtt.Value)) worstRtt = rtt;
            if (quality.Loss is double loss && (worstLoss is null || loss > worstLoss.Value))
            {
                worstLoss = loss;
                heartbeatAge = age;
                packetAge = EasyTierRunRecovery.PacketAge(service,id,now);
            }
        }
        if (service is NetHostGameService host)
        {
            foreach (var peer in host.ConnectedPeers)
                if (peer.readyForBroadcasting) Read(peer.peerId);
        }
        else if (service is NetClientGameService { HostNetId: not 0 } client)
        {
            Read(client.HostNetId);
        }

        Current = new(endpoint, service, peers, worstRtt, worstLoss);
        _nextSampleAt = now + EasyTierHudPollCadence.RefreshMs;
        EasyTierDiagnostics.ObserveGameQuality(endpoint, peers.Count, worstRtt, worstLoss, heartbeatAge, packetAge, missing);
    }
}
