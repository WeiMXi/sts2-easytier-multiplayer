using Sts2LanConnect.Scripts;
using static Sts2LanConnect.Scripts.EasyTierResumeAutoPolicy.Result;
int assertions=0;
void Check(bool condition,string label)
{
    if(!condition) throw new Exception(label);
    Console.WriteLine("PASS "+label);
    assertions++;
}
bool Open(ulong seat)=>seat is 17 or 23;
bool IsAssigned(ulong _)=>false;
Check(EasyTierResumeAutoPolicy.Decide(true,17,Open,IsAssigned)==Auto,"enabled automatically recognizes only verified original seat");
Check(EasyTierResumeAutoPolicy.Decide(false,17,Open,IsAssigned)==ConfirmOriginal,"disabled asks for confirmation of original seat only");
Check(EasyTierResumeAutoPolicy.Decide(true,null,Open,IsAssigned)==VerifyManually,"unknown original records do not auto-assign");
Check(EasyTierResumeAutoPolicy.Decide(true,0,Open,IsAssigned)==VerifyManually,"invalid claims cannot auto-assign");
Check(EasyTierResumeAutoPolicy.Decide(true,18,Open,IsAssigned)==Unavailable,"occupied or absent original seat cannot fall through to a different one");
Check(EasyTierResumeAutoPolicy.Decide(true,17,Open,_=>true)==Unavailable,"prior manual transfer prevents original auto reclaim");
Check(EasyTierResumeAutoPolicy.Decide(false,17,Open,_=>true)==Unavailable,"disabled gate also refuses a prior transfer");

const ulong originalAccount=76561198000000010;
const ulong otherAccount=76561198000000011;
var evidence=new LiveRejoinVerifiedSeats();
evidence.Observe(originalAccount,17);
evidence.Observe(otherAccount,18);
Check(evidence.Snapshot(new HashSet<ulong>{1,17}).SequenceEqual(new[]{(originalAccount,17UL)}),
    "only connections in the original save roster become evidence");
evidence.Observe(otherAccount,17);
Check(evidence.Snapshot(new HashSet<ulong>{1,17,18}).Length==0,"ambiguous account or seat does not become origin evidence");

var liveEvidence = new LiveRejoinVerifiedSeats();
liveEvidence.Observe(originalAccount,17);
Check(EasyTierResumeAutoPolicy.TryResolveLive(liveEvidence,originalAccount,null,null,_=>false,out ulong live)
    && live==17,"live Steam proof reclaims the exact unassigned seat");
Check(!EasyTierResumeAutoPolicy.TryResolveLive(liveEvidence,originalAccount,null,null,id=>id==17,out _),
    "old live proof cannot bypass an explicit transfer");
Check(!EasyTierResumeAutoPolicy.TryResolveLive(new(),originalAccount,null,17,id=>id==17,out _),
    "persisted original proof cannot bypass an explicit transfer");
Check(EasyTierResumeAutoPolicy.TryResolveLive(liveEvidence,otherAccount,17,null,id=>id==17,out ulong replacement)
    && replacement==17,"explicit recipient keeps seat even if old live proof is stale");
Check(!EasyTierResumeAutoPolicy.TryResolveLive(liveEvidence,otherAccount,null,null,_=>false,out _),
    "unknown authenticated account gets no live fallback");
Check(!EasyTierResumeAutoPolicy.TryResolveLive(liveEvidence,0,17,null,_=>true,out _),
    "unauthenticated account cannot use even a matching assignment");
Check(EasyTierResumeAutoPolicy.TryResolveLive(new(),originalAccount,null,17,_=>false,out ulong cold)
    && cold==17,"same original account can claim unassigned seat without in-memory proof");
Check(!EasyTierResumeAutoPolicy.TryResolveLive(liveEvidence,originalAccount,null,23,_=>false,out _),
    "conflicting original proof does not guess");

string root=Path.Combine(Path.GetTempPath(),"spirelink-resume-original-"+Guid.NewGuid().ToString("N"));
try
{
    var originals=new EasyTierResumeSeats(root,"verified-original-seats-v1.json");
    var binding=new EasyTierResumeSeats(root);
    Check(originals.TryBind("same-save",originalAccount,17),"verified origin persists without altering manual bindings");
    Check(binding.Find("same-save",originalAccount)==null && !binding.IsAssigned("same-save",17),
        "recording provenance does not itself claim an empty seat");
    var readAfterRestart=new EasyTierResumeSeats(root,"verified-original-seats-v1.json");
    Check(readAfterRestart.Find("same-save",originalAccount)==17,"host restart and same Steam account retains exact seat");
    Check(readAfterRestart.Find("same-save",otherAccount)==null,"different Steam account cannot take the verified original path");
    Check(readAfterRestart.Find("another-save",originalAccount)==null,"provenance does not cross save scopes");
    Check(!readAfterRestart.TryBind("same-save",otherAccount,17),"later proof cannot replace an established original owner");
    Check(binding.TryBind("same-save",otherAccount,17),"explicitly confirmed takeover remains independent");
    Check(EasyTierResumeAutoPolicy.Decide(true,readAfterRestart.Find("same-save",originalAccount),Open,
        id=>binding.IsAssigned("same-save",id))==Unavailable,"origin proof cannot bypass an explicit transfer");
}
finally { if(Directory.Exists(root)) Directory.Delete(root,true); }
Console.WriteLine($"{assertions}/{assertions} original-seat checks.");
