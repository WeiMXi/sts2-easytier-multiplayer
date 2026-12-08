using State = Sts2LanConnect.Scripts.EasyTierRunRecoveryState;
using Change = Sts2LanConnect.Scripts.EasyTierRunRecoveryState.Change;

var guest = new State(10_000);
Check(guest.Sample(10_000, 500) == (Change.None, 0), "lobby heartbeat time doesn't carry silence into a new run");
Check(guest.GamePacketAge(10_000) == -1, "absent game packet stays unknown");
Check(guest.Sample(12_499, 500) == (Change.None, 2499), "short jitter does not show a disconnect warning");
Check(guest.Sample(12_500, 500) == (Change.Waiting, 2500), "missing round-trip heartbeats start waiting");
guest.ObserveGamePacket(12_840);
Check(guest.Sample(12_900, null) == (Change.None, 2900) && guest.GamePacketAge(12_900) == 60 && guest.Waiting,
    "one-way inbound traffic alone does not signal recovery");
Check(guest.Sample(13_000, 13_001).Change == Change.None && guest.Waiting, "future sample ignored");
Check(guest.Sample(13_200, 10_200).Change == Change.None && guest.Waiting, "late stale heartbeat doesn't clear wait");
Check(guest.Sample(14_000, 13_890) == (Change.Recovered, 3690) && !guest.Waiting, "valid new round trip recovers");
Check(guest.Sample(14_050, 13_890).Change == Change.None, "recovery does not repeat");
Check(guest.Sample(16_390, 13_890).Change == Change.Waiting, "renewed outage warns again");

var guest2 = new State(13_000);
Check(guest2.Sample(13_100, 13_075) == (Change.None, 25), "each peer has isolated monotonic state");
Check(State.GuestTimeoutMinMs > State.NativeGuestTimeoutMinMs && State.GuestTimeoutMaxMs >= State.GuestTimeoutMinMs,
    "grace raises the minimum without reducing or exceeding the upper timeout");

var wait = new Sts2LanConnect.Scripts.EasyTierGuestRecoveryWait();
Check(wait.ShouldCheck(10_000) && !wait.ShouldCheck(10_999) && wait.ShouldCheck(11_000),
    "guest reads existing heartbeat at most once per second");
Check(wait.ShouldCheck(17_000) && !wait.ShouldCheck(17_001),
    "an elapsed frame deadline does not cause catch-up checks");
Check(wait.ElapsedSeconds(17_000) is null && !wait.CanCancel(17_000, null),
    "no cancellation outside a recovery wait");
wait.SetWaiting(true, 18_000);
wait.SetWaiting(true, 20_000);
Check(wait.ElapsedSeconds(20_000) == 2 && wait.SecondsUntilCancel(20_000) == 3,
    "ongoing checks do not reset elapsed display or the 5-second cancel gate");
Check(!wait.CanCancel(22_999, 17_000) && wait.SecondsUntilCancel(22_999) == 1,
    "before the full five seconds, leave remains disabled");
Check(wait.CanCancel(23_000, 17_000) && !wait.CanCancel(23_000, 22_900),
    "the five-second gate permits leaving only if no fresh native round trip arrived");
wait.SetWaiting(false, 23_000);
Check(!wait.CanCancel(30_000, null), "recovery closes a previously available cancellation");
wait.SetWaiting(true, 30_000);
Check(!wait.CanCancel(34_999, null) && wait.CanCancel(35_000, null), "another outage gets its own five-second gate");
wait.Clear();
Check(wait.ShouldCheck(35_000) && wait.ElapsedSeconds(35_000) is null,
    "re-binding or Quick SL discards the old polling and cancellation eligibility");

static void Check(bool pass, string text)
{
    if (!pass) throw new Exception(text);
    Console.WriteLine("PASS " + text);
}
