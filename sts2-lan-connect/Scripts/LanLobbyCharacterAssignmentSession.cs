using System.Reflection;
using System.Security.Cryptography;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal sealed class LanLobbyCharacterAssignmentSession : IDisposable
{
    private static readonly FieldInfo? Beginning = typeof(StartRunLobby).GetField("_isBeginningRun",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly string[] Entries = ["IRONCLAD", "SILENT", "REGENT", "NECROBINDER", "DEFECT", "FOOL"];
    internal static readonly string[] CharacterLabels = ["铁甲战士", "静默猎手", "储君", "死灵契约师", "故障机器人", "愚者"];
    internal static byte CharacterBit(string? entry)
    {
        int index = Array.IndexOf(Entries, entry);
        return index < 0 ? (byte)0 : (byte)(1 << index);
    }

    private readonly StartRunLobby _lobby;
    private readonly INetGameService _service;
    private readonly Func<bool> _stillHere;
    private readonly Func<byte> _localOptions;
    private readonly Func<byte, bool> _applyLocally;
    private readonly Dictionary<ulong, (byte Options, long ReceivedAt)> _offers = [];
    private readonly MessageHandlerDelegate<LanLobbyCharacterAssignmentMessage> _handler;
    private (ulong Player, ulong Nonce, byte Choice, long Expires)? _pending;
    private long _nextOptions, _lastRequestAt = -10_000;
    private bool _disposed;
    internal string Status { get; private set; } = "";
    private const long OfferLifetime = 26_000;

    internal LanLobbyCharacterAssignmentSession(StartRunLobby lobby, Func<bool> stillHere,
        Func<byte> localOptions, Func<byte, bool> applyLocally)
    {
        _lobby = lobby;
        _service = lobby.NetService;
        _stillHere = stillHere;
        _localOptions = localOptions;
        _applyLocally = applyLocally;
        _handler = Receive;
        _service.RegisterMessageHandler(_handler);
    }

    internal static bool IsStaging(StartRunLobby lobby) => lobby.GameMode == GameMode.Standard && !lobby.IsCustom &&
        Beginning?.GetValue(lobby) is false;

    internal bool IsHost => _service is NetHostGameService;

    private bool IsCurrent() => !_disposed && _service.IsConnected && _stillHere() && IsStaging(_lobby);

    internal void Tick(long now)
    {
        if (!IsCurrent()) return;
        if (_service is NetHostGameService host)
            foreach (ulong id in _offers.Keys.Where(id => !host.ConnectedPeers.Any(peer => peer.peerId == id)).ToArray())
                _offers.Remove(id);
        if (_pending is { } pending && now >= pending.Expires)
        {
            _pending = null;
            Status = "队友未确认；未强制修改。";
        }
        if (_service is NetClientGameService guest && now >= _nextOptions)
        {
            _nextOptions = now + 8_000;
            byte options = _localOptions();
            guest.SendMessage(New(LobbyCharacterAssignmentKind.Options, guest.HostNetId, 0, options));
        }
    }

    internal byte GetOptions(ulong player, long now)
    {
        if (!IsCurrent() || _service is not NetHostGameService host || !CanTarget(host, player)) return 0;
        return _offers.TryGetValue(player, out var option) && now - option.ReceivedAt < OfferLifetime ? option.Options : (byte)0;
    }

    private bool IsUnready(ulong player) => _lobby.Players.Any(seat => seat.id == player && !seat.isReady);
    private bool CanTarget(NetHostGameService host, ulong player) =>
        player != 0 && player != host.NetId && IsUnready(host.NetId) && IsUnready(player) &&
        host.ConnectedPeers.Any(peer => peer.peerId == player && peer.readyForBroadcasting);

    internal bool Request(ulong player, byte choice, long now)
    {
        if (_service is not NetHostGameService host || _pending is not null ||
            !LanLobbyCharacterAssignmentMessage.IsSingleChoice(choice) || (GetOptions(player, now) & choice) == 0)
            return false;

        Span<byte> nonceBytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(nonceBytes);
        ulong nonce = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(nonceBytes);
        if (nonce == 0) nonce = 1;
        _pending = (player, nonce, choice, now + 6_000);
        Status = "等待队友确认…";
        try { host.SendMessage(New(LobbyCharacterAssignmentKind.Request, player, nonce, choice), player); }
        catch
        {
            _pending = null;
            Status = "未能发送分配请求。";
            return false;
        }
        return true;
    }

    private void Receive(LanLobbyCharacterAssignmentMessage message, ulong sender)
    {
        try
        {
            if (!IsCurrent() || !message.ValidFor(_service.NetId)) return;
            long now = System.Environment.TickCount64;
            if (_service is NetHostGameService host)
            {
                if (sender == host.NetId || !host.ConnectedPeers.Any(p => p.peerId == sender && p.readyForBroadcasting))
                    return;
                if (message.Kind == LobbyCharacterAssignmentKind.Options)
                    _offers[sender] = (message.Choices, now);
                else if (_pending is { } pending && now < pending.Expires && sender == pending.Player &&
                    pending.Nonce == message.Nonce && pending.Choice == message.Choices &&
                    message.Kind is LobbyCharacterAssignmentKind.Applied or LobbyCharacterAssignmentKind.Declined)
                {
                    _pending = null;
                    Status = message.Kind == LobbyCharacterAssignmentKind.Applied ? "已分配角色。" : "队友不可更换角色。";
                }
                // No client ever requests an assignment on the host.
                return;
            }
            if (_service is not NetClientGameService guest || sender != guest.HostNetId ||
                message.Kind != LobbyCharacterAssignmentKind.Request) return;
            bool applied = false;
            if (now - _lastRequestAt >= 700 && IsUnready(guest.NetId) &&
                (_localOptions() & message.Choices) != 0)
            {
                _lastRequestAt = now;
                // Native local selection is emitted as this guest. No client
                // impersonates another player and no readiness is changed.
                applied = _applyLocally(message.Choices);
            }
            guest.SendMessage(New(applied ? LobbyCharacterAssignmentKind.Applied : LobbyCharacterAssignmentKind.Declined,
                guest.HostNetId, message.Nonce, message.Choices));
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect character assignment unavailable: {ex.GetType().Name}");
        }
    }

    private static LanLobbyCharacterAssignmentMessage New(LobbyCharacterAssignmentKind kind, ulong recipient,
        ulong nonce, byte choices) => new() { Kind = kind, Recipient = recipient, Nonce = nonce, Choices = choices };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _service.UnregisterMessageHandler(_handler);
    }
}
