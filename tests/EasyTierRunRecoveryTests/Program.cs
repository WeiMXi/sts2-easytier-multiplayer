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

static void Check(bool pass, string text)
{
    if (!pass) throw new Exception(text);
    Console.WriteLine("PASS " + text);
}
