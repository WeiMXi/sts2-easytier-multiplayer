using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Flavor;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// The vanilla packet has no payload. Route only customized pings through the existing
// reliable chat channel. Leave the button, shared cooldown and native VFX intact.
internal static class EndTurnPing
{
    private static Action<FlavorSynchronizer, EndTurnPingMessage, ulong>? receive;
    [ThreadStatic] private static (ulong Sender, string Text)? incoming;

    private static readonly TurnPingLimiter limiter = new();
    internal static void Reset() => limiter.Clear();

    internal static bool Install()
    {
        if (receive != null) return true;
        var harmony = new Harmony("sts2_lan_connect.end_turn_ping");
        try
        {
            var type = typeof(FlavorSynchronizer);
            var handler = AccessTools.DeclaredMethod(type, "HandleEndTurnPingMessage",
                [typeof(EndTurnPingMessage), typeof(ulong)])
                .CreateDelegate<Action<FlavorSynchronizer, EndTurnPingMessage, ulong>>();
            harmony.Patch(AccessTools.DeclaredMethod(type, "CreateEndTurnPingDialogueIfNecessary", [typeof(Player)]),
                transpiler: new HarmonyMethod(typeof(EndTurnPing), nameof(ReplaceText)));
            harmony.Patch(AccessTools.DeclaredMethod(type, "SendEndTurnPing", Type.EmptyTypes),
                transpiler: new HarmonyMethod(typeof(EndTurnPing), nameof(ReplaceSend)));
            receive = handler;
            return true;
        }
        catch (Exception ex)
        {
            EasyTierDiagnostics.Trace($"game.end_turn_ping_unavailable error={ex.GetType().Name}");
            return false;
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceSend(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var send = code.Single(i => i.opcode == OpCodes.Callvirt && i.operand is MethodInfo m &&
            m.DeclaringType == typeof(INetGameService) && m.Name == nameof(INetGameService.SendMessage) &&
            m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(EndTurnPingMessage));
        send.opcode = OpCodes.Call;
        send.operand = AccessTools.DeclaredMethod(typeof(EndTurnPing), nameof(Send));
        return code;
    }

    private static void Send(INetGameService service, EndTurnPingMessage vanilla)
    {
        if (SpectatorSession.IsBusy) return;
        string phrase = LanConnectConfig.PingOptions.EndTurn;
        if (receive == null || phrase.Length == 0 || !ReferenceEquals(service, LanChatSync.CurrentService))
            service.SendMessage(vanilla);
        else
            service.SendMessage(new LanChatMessage { text = EndTurnText.Prefix + phrase });
    }

    private static IEnumerable<CodeInstruction> ReplaceText(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var format = code.Single(i => i.operand is MethodInfo m && m.Name == "GetFormattedText"
            && m.ReturnType == typeof(string));
        code.InsertRange(code.IndexOf(format) + 1, [new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(EndTurnPing), nameof(Text)))]);
        return code;
    }

    private static string Text(string original, Player player)
    {
        if (receive == null) return original;
        string phrase = incoming is { } ping && ping.Sender == player.NetId ? ping.Text :
            LanChatSync.CurrentService?.NetId == player.NetId ? LanConnectConfig.PingOptions.EndTurn : "";
        return phrase.Length == 0 ? original : LanChatBubble.FormatBubbleText(phrase);
    }

    internal static void Receive(string message, ulong sender)
    {
        if (receive == null || !EndTurnText.TryRead(message, out string text)) return;
        if (LanChatSync.CurrentService is not { IsConnected: true } service || sender == service.NetId ||
            SpectatorSession.IsHostSpectator(sender) || CombatManager.Instance is not { IsInProgress: true } ||
            RunManager.Instance is not { IsInProgress: true, IsCleaningUp: false } run ||
            !ReferenceEquals(run.NetService, service) || run.FlavorSynchronizer is not { } sync ||
            run.DebugOnlyGetState()?.Players.Any(p => p.NetId == sender) != true ||
            !limiter.Allow(sender, Environment.TickCount64)) return;

        var previous = incoming;
        try
        {
            incoming = (sender, text);
            receive(sync, default, sender);
        }
        catch (Exception ex) { EasyTierDiagnostics.Trace($"game.end_turn_ping_failed error={ex.GetType().Name}"); }
        finally { incoming = previous; }
    }
}
