using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Read the local simulation only. The host's optional proxy policy and
// action queue are deliberately independent of this view.
internal static class TeamInspect
{
    internal readonly record struct Peer(ulong Id, string Name);
    internal readonly record struct View(string Potions, string Slots, string Hand, string Cards);

    internal static bool Chinese =>
        LocManager.Instance?.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ?? true;

    private static RunState? CurrentRun()
    {
        if (SpectatorSession.IsBusy ||
            RunManager.Instance is not { IsInProgress: true, IsCleaningUp: false, HasRunEnded: false } manager ||
            manager.NetService is not (NetHostGameService or NetClientGameService) || !manager.NetService.IsConnected ||
            manager.DebugOnlyGetState() is not { Players.Count: > 1 } run ||
            run.GetPlayer(manager.NetService.NetId) == null)
            return null;
        return run;
    }

    internal static bool Available => CurrentRun() != null;

    internal static List<Peer> Roster()
    {
        if (CurrentRun() is not { } run) return [];
        ulong self = RunManager.Instance.NetService.NetId;
        List<Peer> peers = new(run.Players.Count - 1);
        foreach (Player player in run.Players)
            if (player.NetId != self)
                peers.Add(new Peer(player.NetId, LanPlayerProfileRegistry.Resolve(player.NetId)));
        return peers;
    }

    internal static View Read(ulong id)
    {
        bool zh = Chinese;
        var manager = RunManager.Instance;
        if (CurrentRun() is not { } run || id == manager.NetService.NetId ||
            run.GetPlayer(id) is not { } player || manager.IsChangingRooms)
            return Notice(zh ? "等待对局同步…" : "Waiting for run sync…");
        if (manager.RunLobby?.Players.Any(p => p.id == id) != true)
            return Notice(zh ? "队友已离线，等待重连…" : "Teammate offline. Waiting for reconnect…");

        var slots = player.PotionSlots;
        int filled = slots.Count(p => p != null);
        string potions = $"{(zh ? "药水" : "Potions")}  {filled}/{slots.Count}";
        string slotText = slots.Count == 0 ? (zh ? "无药水栏" : "No slots") :
            string.Join("    ", slots.Select((p, i) => $"{i + 1} · {(p == null ? (zh ? "空" : "Empty") : PotionName(p))}"));
        string hand = zh ? "手牌" : "Hand";
        if (CombatManager.Instance is not { IsInProgress: true } combat ||
            !ReferenceEquals(combat.DebugOnlyGetState()?.RunState, run) ||
            player.PlayerCombatState?.Hand?.Cards is not { } cards)
            return new(potions, slotText, hand, zh ? "战斗中可查看手牌" : "Available during combat");
        string energy = zh ? "能量" : "Energy";
        string header = $"{hand}  {cards.Count}    ·    {energy}  {player.PlayerCombatState.Energy}";
        string cardText = cards.Count == 0 ? (zh ? "手牌为空" : "Empty hand") :
            string.Join("    ", cards.Select(CardLabel));
        return new(potions, slotText, header, cardText);
    }

    internal static View Notice(string text) => new("", text, "", "");

    private static string PotionName(PotionModel potion)
    {
        try { return potion.Title.GetFormattedText(); }
        catch (Exception) { return potion.Id.Entry; }
    }

    private static string CardLabel(CardModel card)
    {
        string title;
        try { title = card.Title ?? card.Id.Entry; }
        catch (Exception) { title = card.Id.Entry; }
        // A modded cost hook can be unavailable while a card leaves the hand.
        try
        {
            var cost = card.EnergyCost;
            if (cost.CostsX) return $"[X] {title}";
            int value = cost.GetResolved();
            return value < 0 ? title : $"[{value}] {title}";
        }
        catch (Exception) { return title; }
    }
}
