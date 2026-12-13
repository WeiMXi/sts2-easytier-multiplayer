using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;

namespace Sts2LanConnect.Scripts;

internal static class LanHostSendGuard
{
    private static readonly ConditionalWeakTable<ENetHost, object> Hosts = new();
    internal static bool Installed;
    internal static int Skipped;

    internal static void Track(NetHostGameService service)
    {
        if (Installed && service.NetHost is ENetHost host)
            Hosts.GetOrCreateValue(host);
    }

    internal static void Install()
    {
        if (Installed) return;
        try
        {
            var send = AccessTools.DeclaredMethod(typeof(ENetHost), "SendMessageToClient",
                [typeof(ulong), typeof(byte[]), typeof(int), typeof(NetTransferMode), typeof(int)]);
            if (send is null || send.IsStatic || send.ReturnType != typeof(void))
                throw new NotSupportedException();
            new Harmony("sts2_lan_connect.enet_departure").Patch(send,
                transpiler: new HarmonyMethod(typeof(LanHostSendGuard), nameof(ReplaceSend)));
            Installed = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"LAN Connect: keeping native ENet send path ({ex.GetType().Name})");
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceSend(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var send = typeof(ENetPacketPeer).GetMethod(nameof(ENetPacketPeer.Send),
            [typeof(int), typeof(byte[]), typeof(int)])!;
        int index = code.FindIndex(i => i.Calls(send));
        if (index < 0 || code.Count(i => i.Calls(send)) != 1 || index + 1 >= code.Count ||
            code[index + 1].opcode != OpCodes.Pop || code[index].blocks.Count != 0)
            throw new NotSupportedException("Unknown native ENet send sequence");
        // Keep labels on the first instruction and preserve the native stack/result.
        code[index].opcode = OpCodes.Ldarg_0;
        code[index].operand = null;
        code.Insert(index + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.DeclaredMethod(typeof(LanHostSendGuard), nameof(Send))));
        return code;
    }

    private static Error Send(ENetPacketPeer peer, int channel, byte[] data, int flags, ENetHost host)
    {
        // Another departure can already have released its ENet channels while the
        // first disconnect callback still sees that player in the native roster.
        if (Hosts.TryGetValue(host, out _) &&
            (!GodotObject.IsInstanceValid(peer) || !peer.IsActive() || peer.GetChannels() == 0))
        {
            Interlocked.Increment(ref Skipped);
            return Error.Unavailable;
        }
        return peer.Send(channel, data, flags);
    }
}
