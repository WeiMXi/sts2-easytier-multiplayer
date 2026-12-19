using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2LanConnect.Scripts;

public sealed class LanTaxCurseCard : CardModel
{
    private const string HoverTipPatchId = "sts2_lan_connect.tax_curse_hover_tip";
    private static bool _locSubscribed;
    private static bool _hoverPatchInstalled;
    private int _remainingTax = LanLoanBook.TaxStep;

    public LanTaxCurseCard()
        : base(-1, CardType.Curse, CardRarity.Curse, TargetType.None, shouldShowInCardLibrary: false)
    {
    }

    [SavedProperty(SerializationCondition.AlwaysSave)]
    public int RemainingTax
    {
        get => _remainingTax;
        set => _remainingTax = Math.Max(0, value);
    }

    public override int MaxUpgradeLevel => 0;

    public override bool CanBeGeneratedInCombat => false;

    public override bool CanBeGeneratedByModifiers => false;

    public override bool HasTurnEndInHandEffect => true;

    public override CardPoolModel Pool => ModelDb.CardPool<CurseCardPool>();

    public override string PortraitPath =>
        ModelDb.Contains(typeof(Debt)) ? ModelDb.Card<Debt>().PortraitPath : base.PortraitPath;

    public override IEnumerable<CardKeyword> CanonicalKeywords => [CardKeyword.Unplayable, CardKeyword.Eternal];

    internal static void Install()
    {
        // Do NOT call ModelDb.Inject here: Entry.Init runs during ExecuteVeryEarly before
        // ModelDb.Init, which automatically discovers and instantiates all mod AbstractModel
        // subtypes. Injecting early causes ModelDb.Init to throw DuplicateModelException.
        InstallLocalization();
        InstallHoverTipPatch();
    }

    internal static void EnsureLocalizationInstalled()
    {
        if (_locSubscribed) return;
        InstallLocalization();
    }

    private static void InstallHoverTipPatch()
    {
        if (_hoverPatchInstalled) return;
        var getter = AccessTools.PropertyGetter(typeof(CardModel), nameof(CardModel.HoverTips));
        if (getter is null) return;

        var harmony = new Harmony(HoverTipPatchId);
        try
        {
            harmony.Patch(getter, postfix: new HarmonyMethod(typeof(LanTaxCurseCard), nameof(PatchHoverTips)));
            _hoverPatchInstalled = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll(HoverTipPatchId);
            Log.Warn($"sts2_lan_connect could not patch LanTaxCurseCard hover tip: {ex.GetType().Name}");
        }
    }

    private static void PatchHoverTips(CardModel __instance, ref IEnumerable<IHoverTip> __result)
    {
        if (__instance is not LanTaxCurseCard || __result is null) return;
        __result = ReplaceEternalHoverTip(__result);
    }

    private static IEnumerable<IHoverTip> ReplaceEternalHoverTip(IEnumerable<IHoverTip> original)
    {
        string? eternalId = null;
        try { eternalId = HoverTipFactory.FromKeyword(CardKeyword.Eternal).Id; }
        catch (Exception) { eternalId = null; }

        string entry = ModelDb.GetEntry(typeof(LanTaxCurseCard));
        foreach (IHoverTip tip in original)
        {
            if (eternalId != null && tip.Id == eternalId)
            {
                IHoverTip replaced = tip;
                try
                {
                    Texture2D? icon = tip is HoverTip ht ? ht.Icon : null;
                    replaced = new HoverTip(
                        new LocString("cards", $"{entry}.eternal_title"),
                        new LocString("cards", $"{entry}.eternal_desc"),
                        icon);
                }
                catch (Exception)
                {
                    replaced = tip;
                }
                yield return replaced;
            }
            else
            {
                yield return tip;
            }
        }
    }

    internal static bool EnsureRegistered()
    {
        try
        {
            if (ModelDb.Contains(typeof(LanTaxCurseCard)))
                return true;
            // Only inject as a fallback after ModelDb.Init has already populated base models.
            if (!ModelDb.Contains(typeof(Debt)))
                return false;
            ModelDb.Inject(typeof(LanTaxCurseCard));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect could not register LanTaxCurseCard yet: {ex.GetType().Name}");
            return false;
        }
    }

    internal static void InstallLocalization()
    {
        try
        {
            LocManager? manager = LocManager.Instance;
            if (manager == null) return;
            if (!_locSubscribed)
            {
                manager.SubscribeToLocaleChange(ApplyLocalization);
                _locSubscribed = true;
            }
            ApplyLocalization();
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect could not apply LanTaxCurseCard localization: {ex.GetType().Name}");
        }
    }

    private static void ApplyLocalization()
    {
        LocManager? manager = LocManager.Instance;
        if (manager == null) return;
        LocTable? table = manager.GetTable("cards");
        if (table == null) return;

        string entry = ModelDb.GetEntry(typeof(LanTaxCurseCard));
        bool isChinese = (manager.Language ?? string.Empty).StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        table.MergeWith(new Dictionary<string, string>
        {
            [$"{entry}.title"] = isChinese ? "税务" : "Tax",
            [$"{entry}.description"] = isChinese
                ? "不能被打出。永恒。\n回合结束时，若这张牌在你的手牌中，失去 {TaxStep} 金币。\n剩余待缴税额：{RemainingTax} 金币。\n收齐后从手牌和牌组中永久移除。"
                : "Unplayable. Eternal.\nAt the end of your turn, if this is in your hand, lose {TaxStep} Gold.\nRemaining tax: {RemainingTax} Gold.\nPermanently removed when fully paid.",
            [$"{entry}.eternal_title"] = isChinese ? "永恒" : "Eternal",
            [$"{entry}.eternal_desc"] = isChinese ? "没人可以逃税。" : "Nobody can evade taxes."
        });
    }

    protected override void AddExtraArgsToDescription(LocString description)
    {
        base.AddExtraArgsToDescription(description);
        description.Add("TaxStep", (decimal)LanLoanBook.TaxStep);
        description.Add("RemainingTax", (decimal)_remainingTax);
    }

    protected override async Task OnTurnEndInHand(PlayerChoiceContext choiceContext)
    {
        int remaining = RemainingTax;
        if (remaining <= 0)
        {
            await RemoveFromHandAndDeckAsync();
            return;
        }

        LanTaxDeductionOutcome outcome = LanLoanBook.CalculateTurnTaxDeduction(remaining, Owner.Gold);
        int nextRemaining = remaining;
        if (outcome.Paid > 0)
        {
            int goldBefore = Owner.Gold;
            await PlayerCmd.LoseGold(outcome.Paid, Owner, GoldLossType.Lost);
            int actualPaid = Math.Clamp(goldBefore - Owner.Gold, 0, outcome.Paid);
            if (actualPaid > 0)
            {
                nextRemaining = Math.Max(0, remaining - actualPaid);
                ApplyRemainingTax(nextRemaining);
            }
        }

        if (nextRemaining <= 0)
            await RemoveFromHandAndDeckAsync();
    }

    private void ApplyRemainingTax(int nextRemaining)
    {
        RemainingTax = nextRemaining;
        if (DeckVersion is LanTaxCurseCard deckCard && !ReferenceEquals(deckCard, this))
            deckCard.RemainingTax = nextRemaining;
    }

    private async Task RemoveFromHandAndDeckAsync()
    {
        if (DeckVersion is { } deckCard && !deckCard.HasBeenRemovedFromState)
        {
            CardCmd.RemoveKeyword(deckCard, CardKeyword.Eternal);
            await CardPileCmd.RemoveFromDeck(deckCard, showPreview: false);
        }
        if (!HasBeenRemovedFromState)
        {
            CardCmd.RemoveKeyword(this, CardKeyword.Eternal);
            await CardPileCmd.RemoveFromCombat(this, skipVisuals: false);
        }
    }
}
