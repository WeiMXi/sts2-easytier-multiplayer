using Sts2LanConnect.Scripts;

int passed = 0;
void Check(bool value, string name)
{
    if (!value) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
    passed++;
}

const ulong alice = 76561197960265755, bob = 76561197960265766, oldSeat = 492, otherSeat = 493;
var recovery = new AutoRejoinPlan(oldSeat, "run", 100);
Check(!recovery.Due(3099) && recovery.Due(3100), "initial menu transition delay");
Check(!recovery.Start(3100, alice, oldSeat) && !recovery.BindHost(0), "no implicit host");
Check(recovery.BindHost(alice) && recovery.BindHost(alice) && !recovery.BindHost(bob), "pin one host");
Check(!recovery.Start(3100, bob, oldSeat) && !recovery.Start(3100, alice, otherSeat), "reject wrong host or seat");
recovery.Retry(3100, mapPending: true);
Check(!recovery.Due(5599) && recovery.Due(5600) && recovery.Attempts == 0, "map wait spends no join attempts");
Check(recovery.Start(5600, alice, oldSeat) && !recovery.Start(5601, alice, oldSeat), "one join at a time");
recovery.Retry(6000);
Check(!recovery.Start(13999, alice, oldSeat) && recovery.Start(14000, alice, oldSeat), "back off after failure");
recovery.Retry(15000);
Check(recovery.Start(31000, alice, oldSeat) && !recovery.Expired(31001), "let final join finish");
recovery.Retry(32000);
Check(recovery.Expired(32000) && !recovery.Due(70000), "no fourth join");
var timeout = new AutoRejoinPlan(oldSeat, "run", 500);
timeout.BindHost(alice);
timeout.Retry(150000, true);
Check(timeout.Due(240499) && !timeout.Start(240500, alice, oldSeat), "waiting never extends recovery lifetime");
var invalid = new AutoRejoinPlan(1, "run", 0);
Check(invalid.BindHost(alice) && !invalid.Start(3000, alice, 1), "cannot take the host seat");
var run = new LiveRejoinAdmission();
var otherRun = new LiveRejoinAdmission();
Check(!run.TryIssue(0, oldSeat, 0, out _), "missing authenticated account rejected");
Check(!run.TryIssue(alice, 1, 0, out _), "host seat rejected");
Check(!run.TryConsume(oldSeat, null, 0, out _), "room admission without proof rejected");
Check(run.TryIssue(alice, oldSeat, 100, out var ticket) && LiveRejoinAdmission.IsToken(ticket), "host can issue typed short-lived proof");
Check(run.TryIssue(alice, oldSeat, 110, out var repeated) && repeated == ticket, "same owner request is idempotent without extending expiry");
Check(!run.TryIssue(bob, oldSeat, 120, out _), "second account cannot replace original seat grant");
Check(!run.TryIssue(alice, otherSeat, 120, out _), "account cannot hold two seats");
Check(!run.TryConsume(otherSeat, ticket, 125, out _), "wrong connection seat cannot consume proof");
Check(!otherRun.TryConsume(oldSeat, ticket, 125, out _), "grant rejected by independent room/run authority");
Check(!run.TryConsume(oldSeat, ticket + " ", 126, out _) && !run.TryConsume(oldSeat, ticket.Replace('=', '?'), 127, out _), "malformed admission text rejected");
Check(!run.TryConsume(oldSeat, "a" + (ticket[0]=='a' ? "b" : "a") + ticket[2..], 130, out _), "tampered proof rejected");
Check(run.TryConsume(oldSeat, ticket, 150, out var account) && account == alice, "only exact seat gets true Valve identity");
Check(!run.TryConsume(oldSeat, ticket, 151, out _), "replay rejected");
Check(run.TryIssue(alice, oldSeat, 200, out var next) && next != ticket, "later rejoin has new proof");
Check(run.TryIssue(alice, oldSeat, 200+LiveRejoinAdmission.LifetimeMs-1, out repeated) && next == repeated, "grant can be resent right before original expiry");
Check(!run.TryConsume(oldSeat, next, 200+LiveRejoinAdmission.LifetimeMs, out _), "expiration boundary remains fixed");
Check(run.TryIssue(alice, oldSeat, 50_000, out var stale) && stale != next, "expired seat grant is replaceable");
run.Clear();
Check(!run.TryConsume(oldSeat, stale, 50_001, out _), "detaching run revokes outstanding grant");
for (ulong i = 0; i < 15; i++)
    if (!run.TryIssue(alice+i, 90+i, 55_000, out _)) throw new Exception("Capacity too small.");
Check(!run.TryIssue(alice+15, 105, 55_000, out _), "maximum fifteen guest grants");
Check(run.TryIssue(alice, 90, 90_000, out var race), "expiry releases bounds");
int wins = 0;
Parallel.For(0, 64, _ => { if (run.TryConsume(90, race, 90_001, out ulong actual) && actual == alice) Interlocked.Increment(ref wins); });
Check(wins == 1, "exactly one simultaneous consume");

var proven = new LiveRejoinVerifiedSeats();
Check(!proven.TryResolve(alice, null, out _), "no proof means no authorized seat; no trust in claimed ID");
Check(proven.TryResolve(alice, oldSeat, out ulong mapped) && mapped == oldSeat, "host-confirmed stored binding accepted");
proven.Observe(alice, oldSeat);
Check(proven.TryResolve(alice, null, out mapped) && mapped == oldSeat, "verified Steam account can claim original seat on a new device");
Check(proven.TryResolve(alice, oldSeat, out mapped) && mapped == oldSeat, "consistent evidence accepted");
Check(!proven.TryResolve(alice, otherSeat, out _), "same account with conflicting live and stored seats denied");
Check(!proven.TryResolve(bob, oldSeat, out _), "stored claimant denied when Valve proved a different occupant");
proven.Observe(bob, oldSeat);
Check(!proven.TryResolve(alice, oldSeat, out _) && !proven.TryResolve(bob, oldSeat, out _), "two proven accounts on one seat deny both");
proven.Clear();
Check(!proven.TryResolve(alice, null, out _), "verified evidence does not leave current run");
proven.Observe(alice, oldSeat);
proven.Observe(alice, otherSeat);
Check(!proven.TryResolve(alice, otherSeat, out _), "one account with two live seats cannot retake either");
proven.Clear();
proven.Observe(alice, oldSeat);
proven.Observe(bob, otherSeat);
proven.KeepOnlySeats(new HashSet<ulong>{ oldSeat });
Check(proven.TryResolve(alice, null, out _) && !proven.TryResolve(bob, null, out _), "pre-run identities are filtered against the actual roster");

const string roomName = "spirea7d", roomSecret = "d45e3a521420756a1c6e7a7d5e3b8c99", relay = "tcp:a";
string marker = LiveRejoinAdmission.RoomMarker(roomName, roomSecret, relay);
Check(marker.Length == 32 && marker != roomSecret && !marker.Contains(roomName, StringComparison.Ordinal), "Steam presence contains only a 128-bit room index, not the code");
Check(marker == LiveRejoinAdmission.RoomMarker(roomName, roomSecret, relay), "known room lookups deterministic");
Check(marker != LiveRejoinAdmission.RoomMarker(roomName+"x", roomSecret, relay) &&
      marker != LiveRejoinAdmission.RoomMarker(roomName, roomSecret+"x", relay) &&
      marker != LiveRejoinAdmission.RoomMarker(roomName, roomSecret, relay+"x"), "marker bound to exact room name, secret and relay");
// A caller can sample time before another thread issues a newer grant.
var reordered = new LiveRejoinAdmission();
Check(reordered.TryIssue(alice,oldSeat,200,out var newer) &&
    reordered.TryIssue(bob,otherSeat,199,out _) &&
    !reordered.TryIssue(alice,oldSeat,198,out _) &&
    !reordered.TryConsume(oldSeat,newer,199,out _) &&
    reordered.TryConsume(oldSeat,newer,201,out var owner251) && owner251==alice,
    "late callbacks cannot erase or consume a newer seat grant");
for(int cycle=0;cycle<100;cycle++)
{
    var grants = new LiveRejoinAdmission();
    var proofs = new string[15];
    Parallel.For(0,15,i=>{
        if(!grants.TryIssue(alice+(ulong)i,oldSeat+(ulong)i,1000,out proofs[i]))
            throw new Exception("Full room grant failed");
    });
    var seatWins = new int[15];
    Parallel.For(0,60,j=>{
        int i=j%15;
        if(grants.TryConsume(oldSeat+(ulong)i,proofs[i],1001,out var id))
        {
            if(id!=alice+(ulong)i) throw new Exception("Wrong owner");
            Interlocked.Increment(ref seatWins[i]);
        }
    });
    if(seatWins.Any(x=>x!=1)) throw new Exception($"Grant contention failed in cycle {cycle}");
}
Check(true,"100 full-room rejoin cycles, exactly one winner per seat");

var assets = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int pumps = 0;
var normal = new LiveRejoinLoad(Environment.TickCount64 + 5000, () => true, () =>
{
    if (++pumps == 2) assets.SetResult();
});
await normal.WaitAsync(assets.Task);
await normal.WaitAsync(Task.CompletedTask);
Check(pumps == 2 && !normal.Unfinished, "keep networking alive while native assets load");

var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var bounded = new LiveRejoinLoad(Environment.TickCount64 + 80, () => true, () => { });
bool ready = false;
async Task RestoreMap()
{
    await bounded.WaitAsync(stuck.Task);
    ready = true;
}
var restore = RestoreMap();
Check(await Task.WhenAny(restore, Task.Delay(3000)) == restore, "stalled map cannot hold the join open");
try { await restore; throw new Exception("Expected snapshot timeout"); }
catch (TimeoutException) { }
stuck.SetResult();
Check(bounded.Unfinished && !ready, "late map completion cannot send Ready");
try { await bounded.WaitAsync(Task.CompletedTask); throw new Exception("Expected expired deadline"); }
catch (TimeoutException) { Check(true, "another load step does not reset the snapshot deadline"); }

bool connected = true;
var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var dropped = new LiveRejoinLoad(Environment.TickCount64 + 5000, () => connected, () => connected = false);
try { await dropped.WaitAsync(disconnected.Task); throw new Exception("Expected disconnect"); }
catch (OperationCanceledException) { Check(dropped.Unfinished, "stop on disconnect even when the native task never completes"); }
disconnected.SetException(new InvalidOperationException("late native fault"));
var rejected = new LiveRejoinLoad(Environment.TickCount64 + 5000, () => false, () => { });
try { await rejected.WaitAsync(Task.CompletedTask); throw new Exception("Expected rejection"); }
catch (OperationCanceledException) { Check(!rejected.Unfinished, "recheck ownership even on synchronous success"); }
var failure = new InvalidOperationException("asset failure");
try { await normal.WaitAsync(Task.FromException(failure)); throw new Exception("Expected load failure"); }
catch (InvalidOperationException ex) { Check(ex == failure && !normal.Unfinished, "preserve the native load exception"); }

var menu = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var cleanup = LiveRejoinLoad.ReturnToMenuAsync(menu.Task);
Check(await Task.WhenAny(cleanup, Task.Delay(LiveRejoinLoad.MenuTimeoutMs + 3000)) == cleanup,
    "stalled menu transition cannot hold the curtain open");
try { await cleanup; throw new Exception("Expected menu timeout"); }
catch (TimeoutException) { menu.SetResult(); }
Console.WriteLine($"{passed}/{passed} checks.");
