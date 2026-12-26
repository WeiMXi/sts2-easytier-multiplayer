using Sts2LanConnect.Scripts;
const uint none = RunNetworkAwardRow.Missing;
const ulong noBytes = RunNetworkAwardRow.BytesMissing;
int checks = 0;
void Check(bool pass, string name) { if (!pass) throw new InvalidOperationException(name); checks++; Console.WriteLine("PASS " + name); }

var distribution = new SortedDictionary<int,int> { [1] = 1, [30] = 38, [999] = 1 };
Check(RunNetworkAwardCounter.TrimmedMean(distribution,40) == 30, "40 samples discard exactly one on each end");
var fractional = new SortedDictionary<int,int> { [10] = 1, [20] = 1, [90] = 1 };
Check(Math.Abs(RunNetworkAwardCounter.TrimmedMean(fractional,3) - 112.5/2.85) < 1e-9, "three samples trim partial tail weights");
Check(double.IsNaN(RunNetworkAwardCounter.TrimmedMean([],0)), "empty latency sample is unknown");

var c = new RunNetworkAwardCounter(true);
var a = new object();
var b = new object();
c.Sample(null,null); c.Sample(double.NaN,double.PositiveInfinity);
Check(c.Result(1,true) == new RunNetworkAwardRow(1,none,none,none,none,noBytes,none), "missing is not zero");
for (int n=0; n<3; n++) c.Sample(25.24,0);
c.Path(a,100,20,2); c.Path(a,145,21,2);
c.Path(b,10,0,null); c.Path(b,15,1,1);
Check(c.Result(1,true) == new RunNetworkAwardRow(1,2524,0,2,0,50,167), "fractional RTT, true zero loss, traffic deltas, route reset and known hops");
Check(c.Result(1,false).Disconnects == none, "absent peer cannot win full attendance");
c.Left(false);
Check(c.Result(1,true).Disconnects == none, "intentional exit does not count and forfeits attendance");
c.Left(true);
Check(c.Result(1,true).Disconnects == 1, "an observed unexpected disconnect counts");

RunNetworkAwardRow[] rows = [
    new(1,2000,100,2,0,100,100), new(2,4000,200,3,1,300,200),
    new(3,3000,50,1,2,200,150), new(4,none,none,none,none,noBytes,none)];
var award = RunNetworkAwardRanking.Rank(rows,id=>id.ToString());
Check(award.Length == 12, "ranked awards and one personal disconnect record");
Check(award.Single(x=>x.Award == RunNetworkAward.DisconnectRecord) is { PlayerId:2, Value:"1 次" },
    "a returning guest below the maximum still sees their own total");
Check(award.All(x=>x.PlayerId < 4), "missing participant not ranked");
Check(award.Single(x=>x.Award == RunNetworkAward.MostDisconnects).PlayerId == 3, "most disconnects measured not absent");
Check(award.Single(x=>x.Award == RunNetworkAward.Fastest).Value == "20 ms", "latency formatted");
Check(award.Single(x=>x.Award == RunNetworkAward.LeastLoss).Value == "0.5%", "loss formatted without treating unknown as zero");
var tied = RunNetworkAwardRanking.Rank([rows[0],rows[0] with { Id=4 }],id=>id.ToString());
Check(tied.Count(x=>x.Award==RunNetworkAward.PerfectAttendance) == 2 && tied.All(x=>x.Award is RunNetworkAward.MostSwitches or RunNetworkAward.PerfectAttendance), "ties do not invent best/worst distinction");
var steady = new RunNetworkAwardCounter(true);
steady.Path(a,1,5,2);
Check(steady.Result(1,true).Switches == none, "first observation is not evidence of a steady path");
steady.Path(a,2,5,2);
Check(steady.Result(1,true).Switches == 0 && steady.Result(1,false).Switches == none, "continuous zero switches known only for a present member");
var noSwitch = RunNetworkAwardRanking.Rank([steady.Result(1,true),rows[3]], id=>id.ToString());
Check(noSwitch.Single().Award == RunNetworkAward.NoSwitches && noSwitch.Single().PlayerId == 1, "zero observed changes wins independently of comparison");
steady.MissedPath();
Check(steady.Result(1,true).Switches == none, "a missing path sample forfeits the zero-switch award");
var late = new RunNetworkAwardCounter(false);
late.Path(a,1,0,2); late.Path(a,2,0,2);
Check(late.Result(1,true).Switches == none, "late join cannot be credited for the whole game");
var restarted = new RunNetworkAwardCounter(true);
restarted.Path(a,1,0,2); restarted.Path(a,2,0,2); restarted.Path(b,1,0,2); restarted.Path(b,2,0,2);
Check(restarted.Result(1,true).Switches == none, "transport restart forfeits zero switches");
restarted.Path(b,3,1,2);
Check(restarted.Result(1,true).Switches == 1, "known positive switch count survives transport restart");
var dropout = new RunNetworkAwardCounter(true);
dropout.Path(a,1,0,2); dropout.Path(a,2,0,2); dropout.Left(true);
Check(dropout.Result(1,true).Switches == none, "a disconnected member is not assumed steady after rejoin");
dropout.Path(b,1,0,1);
for (int n=0; n<3; n++) dropout.Sample(30,0);
var solo = RunNetworkAwardRanking.Rank([dropout.Result(7,true)],id=>id.ToString());
Check(solo.Single() is { Award:RunNetworkAward.MostDisconnects, PlayerId:7, Value:"1 次" },
    "host plus one returning guest displays one disconnect and no attendance award");
dropout.Left(true);
dropout.Path(new object(),0,0,2);
var twice = dropout.Result(7,true);
Check(RunNetworkAwardRanking.Rank([twice],id=>id.ToString()).Single().Value=="2 次",
    "second rejoin keeps the cumulative disconnect count");
var sharedLead = RunNetworkAwardRanking.Rank([twice,twice with { Id=8 }],id=>id.ToString());
Check(sharedLead.Length==2 && sharedLead.All(x=>x.Award==RunNetworkAward.MostDisconnects && x.Value=="2 次"),
    "tied leaders receive one disconnect badge each");
var voluntary = new RunNetworkAwardCounter(true);
for (int n=0; n<3; n++) voluntary.Sample(30,0);
voluntary.Left(false);
Check(RunNetworkAwardRanking.Rank([voluntary.Result(7,true)],id=>id.ToString()).Length==0,
    "voluntary departure and return grants neither a disconnect nor attendance");
var interrupted = new RunNetworkAwardCounter(true);
interrupted.Path(a,1,0,2); interrupted.Path(a,2,0,2); interrupted.Path(a,3,0,2,1);
Check(interrupted.Result(1,true).Switches == none, "brief route outage between samples forfeits zero-switch certainty");
Console.WriteLine($"CHECKS={checks}");

namespace Sts2LanConnect.Scripts
{
    internal static class EasyTierHudPeer
    {
        internal static string FormatBytes(double value) => $"{value} B";
    }
}
