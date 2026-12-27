using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Daily;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class LanExpandedLobby
{
    // 16 players need five bits for a count, but only four for a zero-based seat.
    private const int RosterCountWireBits = 5;
    private const int SeatWireBits = 4;
    private const int CombatTargetWireBits = 32; // Match the game's actual uint combat ID.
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
        LanConnectPopupUtil.ShowInfo("当前游戏版本未能载入 16 人联机补丁，请确认全员使用受支持的游戏版本和同版 Mod。");
        return false;
    }

    internal static void Install()
    {
        try
        {
            Apply();
            Log.Info("LAN Connect: 16-player lobby patches installed.");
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
            var expandWire = new HarmonyMethod(typeof(LanExpandedLobby), nameof(ExpandWire));
            var expandCombatTarget = new HarmonyMethod(typeof(LanExpandedLobby), nameof(ExpandCombatTarget));
            var writerArgs = new[] { typeof(PacketWriter) };
            var readerArgs = new[] { typeof(PacketReader) };

            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(ClientLobbyJoinResponseMessage), "Serialize", writerArgs),
                typeof(ClientLobbyJoinResponseMessage), "Serialize", expandWire);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(ClientLobbyJoinResponseMessage), "Deserialize", readerArgs),
                typeof(ClientLobbyJoinResponseMessage), "Deserialize", expandWire);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(LobbyBeginRunMessage), "Serialize", writerArgs),
                typeof(LobbyBeginRunMessage), "Serialize", expandWire);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(LobbyBeginRunMessage), "Deserialize", readerArgs),
                typeof(LobbyBeginRunMessage), "Deserialize", expandWire);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(StartRunLobbyPlayer), "Serialize", writerArgs),
                typeof(StartRunLobbyPlayer), "Serialize", expandWire);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(StartRunLobbyPlayer), "Deserialize", readerArgs),
                typeof(StartRunLobbyPlayer), "Deserialize", expandWire);

            // The native, pre-lobby handshake already compares the gameplay mod's
            // manifest ID and version. A changed packet format requires a new Mod version.
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(NetPlayCardAction), "Serialize", writerArgs),
                typeof(NetPlayCardAction), "Serialize", expandCombatTarget);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(NetPlayCardAction), "Deserialize", readerArgs),
                typeof(NetPlayCardAction), "Deserialize", expandCombatTarget);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(NetUsePotionAction), "Serialize", writerArgs),
                typeof(NetUsePotionAction), "Serialize", expandCombatTarget);
            PatchRequired(harmony, AccessTools.DeclaredMethod(typeof(NetUsePotionAction), "Deserialize", readerArgs),
                typeof(NetUsePotionAction), "Deserialize", expandCombatTarget);

            var dailyCtor = AccessTools.Constructor(typeof(StartRunLobby),
                new[] { typeof(GameMode), typeof(bool), typeof(INetGameService), typeof(IStartRunLobbyListener),
                    typeof(TimeServerResult), typeof(int) });
            harmony.Patch(dailyCtor, prefix: new HarmonyMethod(typeof(LanExpandedLobby), nameof(ExpandDailyHost)));
            if (RestSlots?.FieldType != typeof(List<Control>) || RestState?.FieldType != typeof(IRunState)
                || ChestLayouts?.FieldType != typeof(List<Control>))
                throw new MissingFieldException("The rest site or treasure room layout changed.");
            harmony.Patch(AccessTools.Method(typeof(NRestSiteRoom), nameof(NRestSiteRoom._Ready)),
                transpiler: new HarmonyMethod(typeof(LanExpandedLobby), nameof(ExpandRestSite)),
                postfix: new HarmonyMethod(typeof(LanExpandedLobby), nameof(LayoutRestSite)));
            var restLookupGuard = new HarmonyMethod(typeof(LanExpandedLobby), nameof(GuardRestSiteCharacterLookup));
            if (AccessTools.Method(typeof(NRestSiteRoom), "OnPlayerChangedHoveredRestSiteOption") is { } restHover)
                harmony.Patch(restHover, prefix: restLookupGuard);
            if (AccessTools.Method(typeof(NRestSiteRoom), "OnBeforePlayerSelectedRestSiteOption") is { } restBeforeSelect)
                harmony.Patch(restBeforeSelect, prefix: restLookupGuard);
            if (AccessTools.Method(typeof(NRestSiteRoom), "OnAfterPlayerSelectedRestSiteOption") is { } restAfterSelect)
                harmony.Patch(restAfterSelect, prefix: restLookupGuard);
            harmony.Patch(AccessTools.Method(typeof(NMerchantRoom), "AfterRoomIsLoaded"),
                postfix: new HarmonyMethod(typeof(LanExpandedLobby), nameof(LayoutMerchantRoom)));
            harmony.Patch(AccessTools.Method(typeof(NTreasureRoomRelicCollection), "InitializeRelics"),
                prefix: new HarmonyMethod(typeof(LanExpandedLobby), nameof(ExpandTreasureRoom)),
                postfix: new HarmonyMethod(typeof(LanExpandedLobby), nameof(LinkExpandedRelicRows)));
            Enabled = true;
        }
        catch
        {
            harmony.UnpatchAll(PatchId);
            throw;
        }
    }

    private static void PatchRequired(Harmony harmony, MethodInfo? target, Type type, string method, HarmonyMethod transpiler)
    {
        if (target is null) throw new MissingMethodException(type.FullName, method);
        harmony.Patch(target, transpiler: transpiler);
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
                if (fieldIndex < 0 || fieldIndex >= code.Count || code[fieldIndex].operand is not FieldInfo field
                    || field.DeclaringType != typeof(StartRunLobbyPlayer) || field.Name != "slotId") continue;
            }
            else
            {
                if (call.Name != (writer ? nameof(PacketWriter.WriteList) : nameof(PacketReader.ReadList))
                    || code[i - 1].opcode != OpCodes.Ldc_I4_3 || !call.IsGenericMethod
                    || call.GetGenericArguments()[0] != typeof(StartRunLobbyPlayer)) continue;
            }
            code[i - 1].opcode = OpCodes.Ldc_I4;
            code[i - 1].operand = seat ? SeatWireBits : RosterCountWireBits;
            count++;
        }
        if (count != 1) throw new InvalidOperationException($"Unexpected wire format in {__originalMethod} ({count} matches).");
        return code;
    }

    private static IEnumerable<CodeInstruction> ExpandCombatTarget(IEnumerable<CodeInstruction> instructions,
        MethodBase __originalMethod)
    {
        var code = instructions.ToList();
        bool writer = __originalMethod.Name == "Serialize";
        MethodInfo io = writer
            ? AccessTools.Method(typeof(PacketWriter), nameof(PacketWriter.WriteUInt), new[] { typeof(uint), typeof(int) })
            : AccessTools.Method(typeof(PacketReader), nameof(PacketReader.ReadUInt), new[] { typeof(int) });
        FieldInfo? target = __originalMethod.DeclaringType == typeof(NetPlayCardAction)
            ? AccessTools.DeclaredField(typeof(NetPlayCardAction), "targetId")
            : __originalMethod.DeclaringType == typeof(NetUsePotionAction)
                ? AccessTools.DeclaredField(typeof(NetUsePotionAction), "targetId")
                : null;
        if (target?.FieldType != typeof(uint?))
            throw new MissingFieldException(__originalMethod.DeclaringType?.FullName, "targetId");

        int count = 0;
        for (int i = 3; i < code.Count; ++i)
        {
            if (!code[i].Calls(io) || code[i - 1].opcode != OpCodes.Ldc_I4_6) continue;
            if (writer)
            {
                if (code[i - 3].opcode != OpCodes.Ldflda || !Equals(code[i - 3].operand, target)
                    || code[i - 2].operand is not MethodInfo unwrap || unwrap.DeclaringType != typeof(uint?)
                    || unwrap.Name != nameof(Nullable<uint>.GetValueOrDefault)) continue;
            }
            else if (i + 2 >= code.Count || code[i + 1].opcode != OpCodes.Newobj || code[i + 1].operand is not ConstructorInfo ctor
                || ctor.DeclaringType != typeof(uint?)
                || code[i + 2].opcode != OpCodes.Stfld || !Equals(code[i + 2].operand, target)) continue;

            // A long encounter can exhaust six bits even after earlier creatures have died.
            code[i - 1].opcode = OpCodes.Ldc_I4;
            code[i - 1].operand = CombatTargetWireBits;
            count++;
        }
        if (count != 1)
            throw new InvalidOperationException($"Unexpected targetId wire format in {__originalMethod} ({count} matches).");
        return code;
    }

    internal static bool IsRegisteredHost(INetGameService? service) => service is not null && Hosts.TryGetValue(service, out _);

    internal static void RegisterHost(NetHostGameService host) => Hosts.GetOrCreateValue(host);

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
        // The native method fills Characters, initializes its hitboxes and
        // hooks the player's synchronized choices. Only add slots it needs.
        if (index == 0 && RestState.GetValue(room) is IRunState state && state.Players.Count > slots.Count)
        {
            var template = slots[^1];
            var parent = template.GetParent();
            while (slots.Count < state.Players.Count)
            {
                var slot = new Control
                {
                    Name = $"LanConnectRestSeat{slots.Count + 1}",
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                    AnchorLeft = template.AnchorLeft,
                    AnchorTop = template.AnchorTop,
                    AnchorRight = template.AnchorRight,
                    AnchorBottom = template.AnchorBottom,
                    GrowHorizontal = template.GrowHorizontal,
                    GrowVertical = template.GrowVertical,
                    Scale = template.Scale
                };
                parent.AddChild(slot);
                slots.Add(slot);
            }
        }
        return slots[index];
    }

    private sealed record MerchantOriginalScale(Vector2 Value);
    private static readonly ConditionalWeakTable<NMerchantCharacter, MerchantOriginalScale> MerchantScales = new();

    private static bool GuardRestSiteCharacterLookup(NRestSiteRoom __instance, ulong playerId)
    {
        return __instance.Characters.Any(c => c?.Player?.NetId == playerId);
    }

    private static void LayoutRestSite(NRestSiteRoom __instance)
    {
        if (__instance.Characters.Count <= LanLargeRoomLayout.VanillaParty
            || RestSlots.GetValue(__instance) is not List<Control> slots) return;
        LanLargeRoomLayout.LayoutRest(__instance, slots);
    }

    private static void LayoutMerchantRoom(NMerchantRoom __instance)
    {
        var visuals = __instance.PlayerVisuals;
        if (visuals is null || visuals.Count <= LanLargeRoomLayout.VanillaParty) return;
        var baseScales = visuals.Select(visual => GodotObject.IsInstanceValid(visual)
            ? MerchantScales.GetValue(visual, key => new MerchantOriginalScale(key.Scale)).Value
            : Vector2.One).ToArray();
        LanLargeRoomLayout.LayoutMerchant(visuals, baseScales);
    }

    private static void ExpandTreasureRoom(NTreasureRoomRelicCollection __instance)
    {
        if (RunManager.Instance.TreasureRoomRelicSynchronizer.CurrentRelics?.Count is not int count || count == 0) return;
        _ = EnsureTreasureLayout((List<Control>)ChestLayouts.GetValue(__instance)!, count);
    }

    internal static Control? EnsureTreasureLayout(List<Control> layouts, int count)
    {
        if (count <= 0 || layouts.Count == 0) return null;
        Control? prior = count <= layouts.Count ? layouts[count - 1] : null;
        // Never replace a vanilla layout or a previously materialized one.
        if (prior is not null && !prior.Name.ToString().StartsWith("LanConnectRelicsPlaceholder", StringComparison.Ordinal))
            return prior;

        // Use the last authored layout, matching v0.1.47's visual template.
        NTreasureRoomRelicHolder? holderTemplate = null;
        Control? parent = null;
        for (int i = layouts.Count - 1; i >= 0; i--)
        {
            var candidate = layouts[i];
            if (candidate.Name.ToString().StartsWith("LanConnectRelics", StringComparison.Ordinal)) continue;
            holderTemplate = candidate.GetChildren().OfType<NTreasureRoomRelicHolder>().FirstOrDefault();
            if (holderTemplate is not null && candidate.GetParent() is Control owner)
            {
                parent = owner;
                break;
            }
        }
        if (parent is null || holderTemplate is null) return null;
        // Native code indexes layouts by relic count - 1. Pad unused intermediate
        // indices with lightweight placeholders and only duplicate holders for count.
        while (layouts.Count < count - 1)
        {
            var placeholder = new Control
            {
                Name = $"LanConnectRelicsPlaceholder{layouts.Count + 1}",
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Visible = false
            };
            parent.AddChild(placeholder);
            layouts.Add(placeholder);
        }
        var built = BuildRelicLayout(parent, holderTemplate, count);
        if (count <= layouts.Count)
        {
            layouts[count - 1] = built;
            parent.RemoveChild(prior!);
            prior!.QueueFree();
        }
        else
        {
            layouts.Add(built);
        }
        return built;
    }

    private static Control BuildRelicLayout(Control parent, NTreasureRoomRelicHolder template, int count)
    {
        var layout = new Control
        {
            Name = $"LanConnectRelics{count}",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false
        };
        parent.AddChild(layout);
        layout.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        Vector2 rawSize = GodotObject.IsInstanceValid(template) ? template.Size : Vector2.Zero;
        Vector2 minSize = GodotObject.IsInstanceValid(template) ? template.GetCombinedMinimumSize() : Vector2.Zero;
        var resolved = EasyTierHudText.ResolvePositiveSize(rawSize.X, rawSize.Y, minSize.X, minSize.Y, 128f, 128f);
        Vector2 templateSize = new(resolved.Width, resolved.Height);
        var holders = new List<NTreasureRoomRelicHolder>(count);
        for (int i = 0; i < count; i++)
        {
            // Keep the scripted scene, but let vanilla InitializeRelics own
            // relic binding, click handling, votes and release callbacks.
            var holder = (NTreasureRoomRelicHolder)template.Duplicate(14);
            layout.AddChild(holder);
            holder.SetAnchorsPreset(Control.LayoutPreset.TopLeft);
            holders.Add(holder);
        }

        void Layout()
        {
            if (!GodotObject.IsInstanceValid(layout)) return;
            Vector2 size = layout.Size;
            if (size.X <= 0 || size.Y <= 0) size = new Vector2(900, 580);
            var seats = LanLargeRoomLayout.RelicSeats(count, size);
            for (int i = 0; i < seats.Length && i < holders.Count; i++)
            {
                var holder = holders[i];
                if (!GodotObject.IsInstanceValid(holder)) continue;
                var cell = seats[i].Bounds;
                holder.Size = templateSize;
                holder.PivotOffset = holder.Size / 2f;
                holder.Scale = Vector2.One * LanLargeRoomLayout.FitScale(cell.Size * .87f, holder.Size, .90f);
                holder.Position = cell.GetCenter() - holder.PivotOffset;
            }
        }

        Layout();
        layout.Resized += Layout;
        return layout;
    }

    private static void LinkExpandedRelicRows(NTreasureRoomRelicCollection __instance)
    {
        var holders = __instance.HoldersInUse;
        if (holders.Count == 0 || !GodotObject.IsInstanceValid(holders[0]) || holders[0].GetParent() is not Control layout
            || !GodotObject.IsInstanceValid(layout)
            || !layout.Name.ToString().StartsWith("LanConnectRelics", StringComparison.Ordinal))
            return;

        var seats = LanLargeRoomLayout.RelicSeats(holders.Count, new Vector2(900, 580));
        for (int i = 0; i < seats.Length; i++)
        {
            var holder = holders[i];
            if (!GodotObject.IsInstanceValid(holder)) continue;
            int up = LanLargeRoomLayout.Neighbor(seats, i, -1);
            int down = LanLargeRoomLayout.Neighbor(seats, i, 1);
            holder.FocusNeighborTop = up != i && GodotObject.IsInstanceValid(holders[up]) ? holders[up].GetPath() : new NodePath();
            holder.FocusNeighborBottom = down != i && GodotObject.IsInstanceValid(holders[down]) ? holders[down].GetPath() : new NodePath();
            holder.FocusNeighborLeft = i > 0 && seats[i - 1].Row == seats[i].Row && GodotObject.IsInstanceValid(holders[i - 1]) ? holders[i - 1].GetPath() : new NodePath();
            holder.FocusNeighborRight = i + 1 < seats.Length && seats[i + 1].Row == seats[i].Row && GodotObject.IsInstanceValid(holders[i + 1]) ? holders[i + 1].GetPath() : new NodePath();
        }
    }
}
