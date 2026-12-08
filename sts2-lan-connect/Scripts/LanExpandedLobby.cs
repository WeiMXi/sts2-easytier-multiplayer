using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Daily;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class LanExpandedLobby
{
    private const int WireBits = 4; // 0–15, enough for a count of 9 and a seat index of 8.
    private const string PatchId = "sts2_lan_connect.expanded_lobby";
    private static readonly ConditionalWeakTable<INetGameService, object> Hosts = new();
    private static readonly FieldInfo RestSlots =
        AccessTools.Field(typeof(NRestSiteRoom), "_characterContainers");
    private static readonly FieldInfo RestState =
        AccessTools.Field(typeof(NRestSiteRoom), "_runState");
    private static readonly FieldInfo ChestLayouts =
        AccessTools.Field(typeof(NTreasureRoomRelicCollection), "_holderLayouts");

    private static bool Enabled { get; set; }

    internal static bool CheckAvailable()
    {
        if (Enabled) return true;
        LanConnectPopupUtil.ShowInfo("当前游戏版本未能载入 9 人联机补丁，请确认全员使用受支持的游戏版本和同版 Mod。");
        return false;
    }

    internal static void Install()
    {
        try
        {
            Apply();
            Log.Info("LAN Connect: 9-player lobby patches installed.");
        }
        catch (Exception ex)
        {
            // Do not create rooms with a partially installed or vanilla wire format.
            Log.Error($"LAN Connect: expanded lobby unavailable: {ex}");
        }
    }

    internal static void Apply()
    {
        if (Enabled) return;
        var harmony = new Harmony(PatchId);
        try
        {
            foreach (var type in new[] { typeof(ClientLobbyJoinResponseMessage), typeof(LobbyBeginRunMessage), typeof(StartRunLobbyPlayer) })
            {
                PatchSerializer(harmony, type, "Serialize", typeof(PacketWriter));
                PatchSerializer(harmony, type, "Deserialize", typeof(PacketReader));
            }

            var dailyCtor = AccessTools.Constructor(typeof(StartRunLobby),
                new[] { typeof(GameMode), typeof(bool), typeof(INetGameService), typeof(IStartRunLobbyListener),
                    typeof(TimeServerResult), typeof(int) });
            harmony.Patch(dailyCtor, prefix: Hook(nameof(ExpandDailyHost)));
            if (RestSlots?.FieldType != typeof(List<Control>) || RestState?.FieldType != typeof(IRunState)
                || ChestLayouts?.FieldType != typeof(List<Control>))
                throw new MissingFieldException("The rest site or treasure room layout changed.");
            harmony.Patch(AccessTools.Method(typeof(NRestSiteRoom), nameof(NRestSiteRoom._Ready)),
                transpiler: Hook(nameof(ExpandRestSite)));
            harmony.Patch(AccessTools.Method(typeof(NTreasureRoomRelicCollection), "InitializeRelics"),
                prefix: Hook(nameof(ExpandTreasureRoom)));
            Enabled = true;
        }
        catch
        {
            harmony.UnpatchAll(PatchId);
            throw;
        }
    }

    private static HarmonyMethod Hook(string name) => new(AccessTools.Method(typeof(LanExpandedLobby), name));

    private static void PatchSerializer(Harmony harmony, Type type, string method, Type packet)
    {
        harmony.Patch(AccessTools.Method(type, method, new[] { packet }), transpiler: Hook(nameof(ExpandWire)));
    }

    private static IEnumerable<CodeInstruction> ExpandWire(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var code = instructions.ToList();
        var writer = __originalMethod.Name == "Serialize";
        var seat = __originalMethod.DeclaringType == typeof(StartRunLobbyPlayer);
        int count = 0;
        for (int i = 1; i < code.Count; i++)
        {
            if (code[i].operand is not MethodInfo call || call.DeclaringType != (writer ? typeof(PacketWriter) : typeof(PacketReader))) continue;
            if (seat)
            {
                if (call.Name != (writer ? nameof(PacketWriter.WriteInt) : nameof(PacketReader.ReadInt))
                    || code[i - 1].opcode != OpCodes.Ldc_I4_2) continue;
                // Only the lobby seat field, not other integers on this player record.
                int fieldIndex = writer ? i - 2 : i + 1;
                if (fieldIndex >= code.Count || code[fieldIndex].operand is not FieldInfo field
                    || field.DeclaringType != typeof(StartRunLobbyPlayer) || field.Name != "slotId") continue;
            }
            else
            {
                if (call.Name != (writer ? nameof(PacketWriter.WriteList) : nameof(PacketReader.ReadList))
                    || code[i - 1].opcode != OpCodes.Ldc_I4_3 || !call.IsGenericMethod
                    || call.GetGenericArguments()[0] != typeof(StartRunLobbyPlayer)) continue;
            }
            code[i - 1].opcode = OpCodes.Ldc_I4;
            code[i - 1].operand = WireBits;
            count++;
        }
        if (count != 1) throw new InvalidOperationException($"Unexpected wire format in {__originalMethod} ({count} matches).");
        return code;
    }

    internal static bool IsRegisteredHost(INetGameService? service) => service is not null && Hosts.TryGetValue(service, out _);

    internal static void RegisterHost(NetHostGameService host) => Hosts.Add(host, new object());

    private static void ExpandDailyHost(INetGameService __2, ref int __5)
    {
        if (Hosts.TryGetValue(__2, out _)) __5 = LanConnectConstants.DefaultMaxPlayers;
    }

    private static IEnumerable<CodeInstruction> ExpandRestSite(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var getSlot = AccessTools.Method(typeof(List<Control>), "get_Item");
        int count = 0;
        for (int i = 2; i < code.Count; i++)
        {
            if (!Equals(code[i - 2].operand, RestSlots) || !code[i].Calls(getSlot)) continue;
            // The two existing arguments (slots, index) are kept; add the current room.
            var thisArg = new CodeInstruction(OpCodes.Ldarg_0);
            thisArg.labels.AddRange(code[i].labels);
            code[i].labels.Clear();
            code.Insert(i, thisArg);
            code[++i].opcode = OpCodes.Call;
            code[i].operand = AccessTools.Method(typeof(LanExpandedLobby), nameof(GetRestSlot));
            count++;
        }
        if (count != 1) throw new InvalidOperationException("Rest site seat lookup changed.");
        return code;
    }

    private static Control GetRestSlot(List<Control> slots, int index, NRestSiteRoom room)
    {
        // Look up the total once, before the vanilla code adds any characters.
        if (index == 0 && RestState.GetValue(room) is IRunState state && state.Players.Count > slots.Count)
        {
            int total = state.Players.Count;
            var template = slots[^1];
            var parent = template.GetParent();
            var min = slots.Min(x => x.Position.X);
            var max = slots.Max(x => x.Position.X);
            var y = template.Position.Y;
            var size = template.Size;
            while (slots.Count < total)
            {
                var slot = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
                parent.AddChild(slot);
                slots.Add(slot);
            }
            for (int i = 0; i < total; ++i)
            {
                var slot = slots[i];
                slot.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
                slot.Size = size;
                slot.Position = new Vector2(Mathf.Lerp(min, max, (float)i / (total - 1)), y + (i % 2) * 70f);
                slot.Scale = Vector2.One * 0.76f;
            }
        }
        return slots[index];
    }

    private static void ExpandTreasureRoom(NTreasureRoomRelicCollection __instance)
    {
        if (RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics?.Count is not int count || count == 0) return;
        var layouts = (List<Control>)ChestLayouts.GetValue(__instance)!;
        if (count <= layouts.Count) return;

        var template = layouts[^1];
        var parent = (Control)template.GetParent();
        var holderTemplate = template.GetChildren().OfType<NTreasureRoomRelicHolder>().First();
        // Native code indexes layouts by relic count - 1; build each missing size.
        while (layouts.Count < count)
            layouts.Add(BuildRelicLayout(parent, holderTemplate, layouts.Count + 1));
    }

    private static Control BuildRelicLayout(Control parent, NTreasureRoomRelicHolder template, int count)
    {
        var layout = new Control { Name = $"LanConnectRelics{count}", MouseFilter = Control.MouseFilterEnum.Ignore };
        parent.AddChild(layout);
        layout.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        for (int i = 0; i < count; i++)
        {
            // Keep the scripted scene, but let vanilla InitializeRelics own all signal hookups.
            var holder = (NTreasureRoomRelicHolder)template.Duplicate(14);
            layout.AddChild(holder);
            holder.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
            holder.PivotOffset = template.Size / 2f;
            holder.Scale = Vector2.One * 0.78f;
            var anchor = new Vector2(0.14f + i % 5 * 0.18f, i < 5 ? 0.36f : 0.68f);
            holder.SetAnchor(Side.Left, anchor.X);
            holder.SetAnchor(Side.Right, anchor.X);
            holder.SetAnchor(Side.Top, anchor.Y);
            holder.SetAnchor(Side.Bottom, anchor.Y);
            holder.OffsetLeft = -holder.PivotOffset.X;
            holder.OffsetRight = holder.PivotOffset.X;
            holder.OffsetTop = -holder.PivotOffset.Y;
            holder.OffsetBottom = holder.PivotOffset.Y;
        }

        return layout;
    }
}
