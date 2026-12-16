using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanConnect.Scripts;

public partial class Probe : Godot.Node
{
    public override async void _Ready()
    {
        try
        {
            string game = Path.GetFullPath(Environment.GetEnvironmentVariable("FIX_GAME_DATA")!);
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                string dll = Path.Combine(game, name.Name + ".dll");
                return File.Exists(dll) ? ctx.LoadFromAssemblyPath(dll) : null;
            };
            await Run();
            GetTree().Quit();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            GetTree().Quit(1);
        }
    }

static async Task Run()
{
    const ulong host = 1, original = ulong.MaxValue-9, other = 912;
    const uint action = 17;
    Player MakePlayer(ulong netId)
    {
        var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
        typeof(Player).GetField("<NetId>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(player, netId);
        return player;
    }
    int passed = 0;
    void Check(bool pass, string label)
    {
        if (!pass) throw new InvalidOperationException("FAIL " + label);
        passed++;
        Console.WriteLine("PASS " + label);
    }

    var one = MakePlayer(original);
    var two = MakePlayer(other);
    var roster = new Roster([MakePlayer(host), one, two]);
    var net = DispatchProxy.Create<INetGameService, NativeChoiceService>();
    var link = (NativeChoiceService)(object)net;
    var native = new PlayerChoiceSynchronizer(net, roster);
    Check(link.Handle is not null, "real PlayerChoiceSynchronizer registers its network receiver");
    uint idOne = native.ReserveChoiceId(one), idTwo = native.ReserveChoiceId(two);
    Check(idOne == 0 && idTwo == 0, "first native choice ID zero is valid and scoped per seat");
    var waiter = native.WaitForRemoteChoice(one, idOne);
    Check(!waiter.IsCompleted, "real WaitForRemoteChoice is awaiting returning member, no default option");
    Check(CombatJoinPendingChoice.TryReadSingle(native, out ulong seat, out uint choice, out Task? source)
        && seat == original && choice == idOne && source is { IsCompleted: false },
        "extract exact pending owner and native task without choosing");

    var expected = new CombatJoinPendingChoice.Key(original, action, idOne);
    Check(!expected.Matches(other, action, idOne) && !expected.Matches(original, action+1, idOne) &&
        !expected.Matches(original, action, idOne+1), "wrong seat/action/choice id cannot restore selector");
    Check(expected.Matches(original, action, idOne), "authentic original seat/action/choice tuple matches");

    // The fixture stands in for the transport boundary: only authenticated
    // sender id (not a field in the packet) reaches the real registered handler.
    var result = PlayerChoiceResult.FromIndex(3).ToNetData();
    void DeliverIfAuthorized(ulong identity, uint choiceId)
    {
        if (expected.Matches(identity, action, choiceId))
            link.Handle!(new PlayerChoiceMessage { choiceId = choiceId, result = result }, identity);
    }
    DeliverIfAuthorized(other, idOne);
    DeliverIfAuthorized(original, idOne+1);
    Check(!waiter.IsCompleted, "wrong sender/choice does not complete native waiter");

    var another = native.WaitForRemoteChoice(two, idTwo);
    Check(!CombatJoinPendingChoice.TryReadSingle(native, out _, out _, out _) &&
        !waiter.IsCompleted && !another.IsCompleted, "two simultaneous native selectors fail closed");
    link.Handle!(new PlayerChoiceMessage { choiceId = idTwo, result = result }, other);
    Check((await another.WaitAsync(TimeSpan.FromSeconds(2))).AsIndex() == 3 && !waiter.IsCompleted,
        "actual native dispatch uses sender with choice id, not same numbered choice from another player");
    Check(CombatJoinPendingChoice.TryReadSingle(native, out seat, out choice, out var sameSource) &&
        ReferenceEquals(source, sameSource), "old waiter remains exact after other player's choice");

    DeliverIfAuthorized(original, idOne);
    Check((await waiter.WaitAsync(TimeSpan.FromSeconds(2))).AsIndex() == 3,
        "matching player-supplied result completes actual native WaitForRemoteChoice");
    Check(!CombatJoinPendingChoice.TryReadSingle(native, out _, out _, out _), "finished wait cannot be reused as pending");

    var actionQueue = new ActionQueueSet(roster.Players);
    var executor = new ActionExecutor(actionQueue);
    uint next = native.ReserveChoiceId(one);
    var later = native.WaitForRemoteChoice(one, next);
    executor.Pause();
    Check(executor.IsPaused && !later.IsCompleted, "native pause preserves the already-pending remote choice");
    executor.Unpause();
    Check(!executor.IsPaused && !later.IsCompleted, "native unpause does not pick for the player");
    link.Handle!(new PlayerChoiceMessage { choiceId = next, result = result }, original);
    Check((await later.WaitAsync(TimeSpan.FromSeconds(2))).AsIndex() == 3, "player resolves choice after native pause/unpause");
    // Exercise the installed observation hooks on an actual queued native
    // GameAction, not just the read-only native pending list.
    Check(CombatJoinPendingChoice.Install(), "native selector hooks installed for this build");
    var manager = RunManager.Instance;
    void SetManager(string name, object? value) =>
        typeof(RunManager).GetField($"<{name}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, value);
    RunState generation = (RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState));
    SetManager("State",generation); SetManager("NetService",net);
    SetManager("ActionQueueSet",actionQueue); SetManager("ActionExecutor",executor);
    SetManager("PlayerChoiceSynchronizer",native);
    var actionObject = new QueuedChoiceAction(one,native);
    actionQueue.EnqueueWithoutSynchronizing(actionObject);
    await actionObject.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(CombatJoinPendingChoice.TryCapture(manager, original, out var pin) &&
        pin is not null && pin.Id.Matches(original, actionObject.Id!.Value, actionObject.Choice) &&
        pin.StillWaiting(manager), "native hooks bind the actual pending waiter to its exact queued action");
    Check(!pin!.CanReceive(manager, other, actionObject.Choice) &&
        !pin.CanReceive(manager, original, actionObject.Choice+1), "gate rejects nonowner or wrong choice before native dispatch");
    SetManager("State",(RunState)RuntimeHelpers.GetUninitializedObject(typeof(RunState)));
    Check(!pin.StillWaiting(manager), "same numeric tuple cannot reattach after replacing run generation");
    SetManager("State",generation);
    pin.Cancel();
    Check(!pin.StillWaiting(manager) && !actionObject.Approved.Task.IsCompleted,
        "cancelling staged recovery invalidates only its pin, not the ongoing native choice");
    Check(CombatJoinPendingChoice.TryCapture(manager, original, out var retry) &&
        retry!.CanReceive(manager, original, actionObject.Choice), "a fresh, approved restore can retry the same still-pending choice");
    link.Handle!(new PlayerChoiceMessage { choiceId = actionObject.Choice, result = result }, original);
    Check((await actionObject.Approved.Task.WaitAsync(TimeSpan.FromSeconds(2))) == 3 &&
        !retry!.StillWaiting(manager), "authentic choice crosses the real native waiter once and retires the pin");
    native.Dispose();
    Check(link.Handle is null, "native cleanup unregisters choice handler");

    // Real local native selector sequence: reserve the ID while the replay
    // action executes; enter a choice; only then expose the exact action.
    link.Kind = NetGameType.Client; link.LocalId = original;
    var local = new PlayerChoiceSynchronizer(net,roster);
    var localQueue = new ActionQueueSet(roster.Players);
    var localExecutor = new ActionExecutor(localQueue);
    SetManager("PlayerChoiceSynchronizer",local); SetManager("ActionQueueSet",localQueue);
    SetManager("ActionExecutor",localExecutor);
    localExecutor.Unpause();
    var localAction = new QueuedLocalAction(one,local);
    localQueue.EnqueueWithoutSynchronizing(localAction);
    await localAction.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var localKey = new CombatJoinPendingChoice.Key(original,localAction.Id!.Value,localAction.Choice);
    Check(CombatJoinPendingChoice.TryFindLocal(manager,localKey,out var localFound) && ReferenceEquals(localAction,localFound),
        "guest gate proves actual local native reserve + selector in the replay action");
    Check(!CombatJoinPendingChoice.TryFindLocal(manager,localKey with { Seat=other },out _) &&
        !CombatJoinPendingChoice.TryFindLocal(manager,localKey with { ActionId=localKey.ActionId+1 },out _) &&
        !CombatJoinPendingChoice.TryFindLocal(manager,localKey with { ChoiceId=localKey.ChoiceId+1 },out _),
        "guest gate rejects any different local seat, replay action or choice");
    Check(link.SentChoices==0 && !localAction.Complete.Task.IsCompleted,
        "revealing proof does not synthesize a native result");
    local.SyncLocalChoice(one,localAction.Choice,PlayerChoiceResult.FromIndex(2));
    Check(link.SentChoices==1 && !CombatJoinPendingChoice.TryFindLocal(manager,localKey,out _),
        "publishing the natural local choice retires selector proof without duplicate sends");
    localAction.Complete.TrySetResult();
    local.Dispose();
    Console.WriteLine($"{passed}/{passed} checks.");
}

}

public sealed class Roster(IReadOnlyList<Player> players) : IPlayerCollection
{
    public IReadOnlyList<Player> Players => players;
    public Player? GetPlayer(ulong netId) => players.FirstOrDefault(p => p.NetId == netId);
    public int GetPlayerSlotIndex(Player player) => players.ToList().IndexOf(player);
}
public class NativeChoiceService : DispatchProxy
{
    public MessageHandlerDelegate<PlayerChoiceMessage>? Handle;
    public NetGameType Kind=NetGameType.Host;
    public ulong LocalId=1;
    public int SentChoices;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "RegisterMessageHandler":
                Handle = (MessageHandlerDelegate<PlayerChoiceMessage>)args![0]!;
                return null;
            case "UnregisterMessageHandler": Handle = null; return null;
            case "SendMessage": if (args![0] is PlayerChoiceMessage) SentChoices++; return null;
            case "get_Type": return Kind;
            case "get_NetId": return LocalId;
            case "get_IsConnected": return true;
            default: throw new NotSupportedException(method?.Name);
        }
    }
}

public sealed class QueuedChoiceAction(Player chooser, PlayerChoiceSynchronizer sync) : GameAction
{
    public override ulong OwnerId => chooser.NetId;
    public override GameActionType ActionType => GameActionType.Any;
    internal uint Choice;
    internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<int?> Approved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task ExecuteAction()
    {
        var context = new GameActionPlayerChoiceContext(this);
        await context.SignalPlayerChoiceBegun(chooser, PlayerChoiceOptions.None);
        Choice = sync.ReserveChoiceId(chooser);
        var waiting = sync.WaitForRemoteChoice(chooser, Choice);
        Entered.TrySetResult();
        Approved.TrySetResult((await waiting).AsIndex());
    }
    public override INetAction ToNetAction() => throw new NotSupportedException("fixture only");
}

public sealed class QueuedLocalAction(Player chooser, PlayerChoiceSynchronizer sync) : GameAction
{
    public override ulong OwnerId => chooser.NetId;
    public override GameActionType ActionType => GameActionType.Any;
    internal uint Choice;
    internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task ExecuteAction()
    {
        var context = new GameActionPlayerChoiceContext(this);
        Choice = sync.ReserveChoiceId(chooser);
        await context.SignalPlayerChoiceBegun(chooser, PlayerChoiceOptions.None);
        Entered.TrySetResult();
        await Complete.Task;
    }
    public override INetAction ToNetAction() => throw new NotSupportedException("fixture only");
}
