using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// For an already-completed local choice only, route the stock card command
// into its existing replay/remote branch. The original coroutine still
// reserves a choice ID, enters/ends the wait and applies the native result.
// The final unanswered choice must take the unmodified local branch.
internal sealed class CombatJoinReplayChoices : IDisposable
{
    private static bool installed;
    private static CombatJoinReplayChoices? current;
    private readonly RunManager manager;
    private readonly INetClientGameService service;
    private readonly PlayerChoiceSynchronizer sync;
    private readonly HashSet<uint> expected=[];
    private readonly HashSet<uint> routed=[];
    private readonly HashSet<uint> read=[];
    private uint? latest;

    internal static bool Supports(NetPlayerChoiceResult choice) =>
        choice.type is PlayerChoiceType.CombatCard or PlayerChoiceType.CanonicalCard or PlayerChoiceType.DeckCard;

    internal static bool Install()
    {
        if(installed)return true;
        var reserve=AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer),nameof(PlayerChoiceSynchronizer.ReserveChoiceId),[typeof(Player)]);
        var branch=AccessTools.DeclaredMethod(typeof(CardSelectCmd),"ShouldSelectLocalCard",[typeof(Player)]);
        if(reserve is null || branch?.ReturnType!=typeof(bool))return false;
        const string name="sts2_lan_connect.combat_rejoin.historical_choices";
        var h=new Harmony(name);
        try
        {
            h.Patch(reserve,postfix:new HarmonyMethod(typeof(CombatJoinReplayChoices),nameof(Reserved)));
            h.Patch(branch,postfix:new HarmonyMethod(typeof(CombatJoinReplayChoices),nameof(ChoosePath)));
            return installed=true;
        }
        catch(Exception e)
        {
            h.UnpatchAll(name);
            MegaCrit.Sts2.Core.Logging.Log.Warn("Historical combat choices unavailable: "+e.GetType().Name);
            return false;
        }
    }

    internal CombatJoinReplayChoices(RunManager manager,INetClientGameService service,CombatReplay replay)
    {
        if(current is not null || !Install() || !ReferenceEquals(manager.NetService,service))
            throw new InvalidOperationException("The historical choice adapter is not available.");
        this.manager=manager; this.service=service;
        sync=manager.PlayerChoiceSynchronizer;
        foreach(var e in replay.events)
            if(e.eventType==CombatReplayEventType.PlayerChoice && e.playerId==service.NetId &&
                (e.choiceId is not uint id || e.playerChoiceResult is not {} answer || !Supports(answer) || !expected.Add(id)))
                throw new InvalidOperationException("Ambiguous or unsupported historical hand choice.");
        current=this;
    }

    private static void Reserved(PlayerChoiceSynchronizer __instance,Player __0,uint __result)
    {
        if(current is { } s && ReferenceEquals(__instance,s.sync) && __0.NetId==s.service.NetId &&
            ReferenceEquals(s.manager.NetService,s.service))
            s.latest=__result;
    }

    private static void ChoosePath(Player __0,ref bool __result)
    {
        if(__result && current is { } s && __0.NetId==s.service.NetId &&
            ReferenceEquals(s.manager.NetService,s.service) &&
            s.latest is uint id && s.expected.Contains(id) && !s.read.Contains(id))
        {
            s.routed.Add(id);
            __result=false;
        }
    }

    internal bool IsRouted(uint id)=>routed.Contains(id) && !read.Contains(id);
    internal bool MarkRead(uint id)=>routed.Contains(id) && read.Add(id);
    internal bool AllRead=>read.SetEquals(expected);

    public void Dispose()
    {
        if(ReferenceEquals(this,current))current=null;
    }
}
