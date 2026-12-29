using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;

namespace Sts2LanConnect.Scripts;

internal sealed record LanChatEntry(ulong SenderNetId, string Text);

internal static class LanChatSync
{
    private static readonly MessageHandlerDelegate<LanChatMessage> ChatHandler = HandleChatMessage;
    private static readonly object Sync = new();
    private static readonly Queue<LanChatEntry> Entries = new(LanConnectConstants.MaxChatEntries);
    private static IReadOnlyList<LanChatEntry>? _snapshot;
    internal static int EntryCount { get { lock (Sync) return Entries.Count; } }

    private static INetGameService? _registeredService;
    internal static INetGameService? CurrentService => _registeredService;
    private static Action<NetErrorInfo>? _onDisconnected;
    private static int _version;

    public static int Version
    {
        get
        {
            lock (Sync)
            {
                return _version;
            }
        }
    }

    public static void Reset()
    {
        UnregisterFromCurrentService();
        _registeredService = null;
        ClearEntries();
        LanChatBubble.Clear();
        TeamPingUi.Clear();
        EndTurnPing.Reset();
    }

    public static void Tick() => ObserveService(LanActiveGameService.Resolve(_registeredService));

    public static void ObserveStartLobbyContainer(NRemoteLobbyPlayerContainer container)
    {
        ObserveService(LanActiveGameService.Resolve(_registeredService, LanActiveGameService.VisibleLobby(container)));
    }

    public static void ObserveLoadLobbyContainer(NRemoteLoadLobbyPlayerContainer container)
    {
        ObserveService(LanActiveGameService.Resolve(_registeredService, LanActiveGameService.VisibleLobby(container)));
    }

    public static void ObserveRunUi() => Tick();

    public static IReadOnlyList<LanChatEntry> GetEntriesSnapshot()
    {
        lock (Sync)
        {
            return _snapshot ??= Array.AsReadOnly(Entries.ToArray());
        }
    }

    public static bool TrySendLocalMessage(string rawText, out string error)
    {
        string normalized = NormalizeMessage(rawText);
        if (normalized.Length == 0)
        {
            error = string.Empty;
            return false;
        }

        INetGameService? service = _registeredService;
        if (service == null || !service.IsConnected)
        {
            error = "当前未连接联机，无法发送聊天消息。";
            return false;
        }

        try
        {
            SpectatorSession.RunAllowedOutbound(() => service.SendMessage(new LanChatMessage
            {
                text = normalized
            }));
        }
        catch (Exception ex)
        {
            MegaCrit.Sts2.Core.Logging.Log.Warn($"sts2_lan_connect chat send failed: {ex.GetType().Name}");
            error = "发送失败，请检查联机连接状态。";
            return false;
        }

        AddEntry(service.NetId, normalized);
        error = string.Empty;
        return true;
    }

    private static void ObserveService(INetGameService? service)
    {
        if (ReferenceEquals(_registeredService, service)) return;
        Reset();
        if (service is null) return;
        _registeredService = service;
        _onDisconnected = _ =>
        {
            if (ReferenceEquals(_registeredService, service)) Reset();
        };
        service.RegisterMessageHandler(ChatHandler);
        service.Disconnected += _onDisconnected;
        Log.Info($"sts2_lan_connect chat sync attached to {service.GetType().Name}");
    }

    private static void UnregisterFromCurrentService()
    {
        if (_registeredService == null)
        {
            return;
        }

        try
        {
            _registeredService.UnregisterMessageHandler(ChatHandler);
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect failed to unregister chat handler: {ex.Message}");
        }

        try
        {
            if (_onDisconnected is { } disconnected) _registeredService.Disconnected -= disconnected;
            _onDisconnected = null;
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect failed to unregister chat disconnect handler: {ex.Message}");
        }
    }

    private static void HandleChatMessage(LanChatMessage message, ulong senderId)
    {
        if (message.IsTurnPing)
        {
            EndTurnPing.Receive(message.text, senderId);
            return;
        }
        AddEntry(senderId, message.text);
    }

    private static void AddEntry(ulong senderId, string text)
    {
        string normalized = NormalizeMessage(text);
        if (normalized.Length == 0)
        {
            return;
        }

        LanPlayerProfileRegistry.Observe(senderId);

        lock (Sync)
        {
            if (Entries.Count == LanConnectConstants.MaxChatEntries) Entries.Dequeue();
            Entries.Enqueue(new LanChatEntry(senderId, normalized));
            _snapshot = null;

            _version++;
        }

        if (TeamPingText.TryRead(normalized, out var ping))
            TeamPingUi.Show(senderId, ping);
        else
            LanChatBubble.ShowForPlayer(senderId, normalized);
        SpectatorSession.MirrorChatToWaitingSpectators(senderId, normalized);
    }

    private static void ClearEntries()
    {
        lock (Sync)
        {
            if (Entries.Count == 0)
            {
                return;
            }

            Entries.Clear();
            _snapshot = null;
            _version++;
        }
    }

    private static string NormalizeMessage(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        StringBuilder builder = new(Math.Min(trimmed.Length, LanConnectConstants.MaxChatMessageLength));
        bool previousWasWhitespace = false;
        foreach (Rune rune in trimmed.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || Rune.IsWhiteSpace(rune))
            {
                if (previousWasWhitespace || builder.Length == 0)
                {
                    continue;
                }

                if (builder.Length + 1 > LanConnectConstants.MaxChatMessageLength)
                {
                    break;
                }

                builder.Append(' ');
                previousWasWhitespace = true;
                continue;
            }

            if (builder.Length + rune.Utf16SequenceLength > LanConnectConstants.MaxChatMessageLength)
            {
                break;
            }

            builder.Append(rune);
            previousWasWhitespace = false;
        }

        return builder.ToString().Trim();
    }
}
