using System.Buffers.Binary;
using ManagedProof;
int tests=0;
void Check(bool ok,string label) { if (!ok) throw new InvalidOperationException(label); tests++; Console.WriteLine("PASS "+label); }
byte[] Frame(ulong i)
{
    byte[] f=new byte[16];
    BinaryPrimitives.WriteUInt32LittleEndian(f,PacketRepair.Game);
    BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(4),i);
    f[12]=26;
    return f;
}
var aId=Guid.NewGuid(); var bId=Guid.NewGuid();
var a=new SteamBackupPipe(12,aId,bId); var b=new SteamBackupPipe(11,bId,aId);
long now=1_000;
var af=a.Probe(now)!;var bf=b.Probe(now)!;
Check(!a.Ready(now) && !a.Offer(Frame(1),now),"cold Steam path does not accept game frames for sending");
Check(b.Receive(44,af,now).Reply is null,"different Steam sender cannot prove room membership");
Check(new SteamBackupPipe(11,bId,Guid.NewGuid()).Receive(11,af,now).Reply is null,"wrong room incarnation rejected");
var ba=b.Receive(11,af,now).Reply!; var ab=a.Receive(12,bf,now).Reply!;
Check(!a.Ready(now) && !b.Ready(now),"receiving a challenge alone is not readiness");
a.Receive(12,ba,now+32);b.Receive(11,ab,now+32);
Check(a.Ready(now+32) && b.Ready(now+32),"mutual nonce acknowledgements enable the path");
a.Receive(12,ba,now+2500);
Check(!a.Ready(now+3800),"replayed old ack does not keep path alive");
now+=5_000;
af=a.Probe(now)!;bf=b.Probe(now)!;
a.Receive(12,b.Receive(11,af,now).Reply!,now);
b.Receive(11,a.Receive(12,bf,now).Reply!,now);
for (ulong i=1;i<=20;i++)Check(a.Offer(Frame(i),now),"queue test frame "+i);
var frames=new List<byte[]>();
int total=a.Pump(now,64,data=>{frames.Add(data);return true;});
Check(total==24,"20 original game frames produce exactly 24 Steam sends");
var seen=new HashSet<ulong>();
int delivered=0, dup=0;
foreach (var wire in frames)
{
    byte[] received=b.Receive(11,wire,now).Frame!;
    if (seen.Add(PacketRepair.Number(received))) delivered++;
    else dup++;
}
Check(delivered==20 && dup==4,"repeat copies preserve the original game sequence");
Check(a.Offer(Frame(21),now) && a.Pump(now+350,32,_=>true)==0,"stale send queue entries expire");
int filled=0; for(ulong i=100;i<300;i++) if(a.Offer(Frame(i),now)) filled++;
Check(filled==48,"queue strictly bounded under backpressure");
var stale=frames[0];
a.Close(); b.Close();
Check(!a.Offer(Frame(500),now) && b.Receive(11,stale,now).Frame is null,"detached bindings cannot enqueue or deliver packets");
Check(new SteamBackupPipe(11,Guid.NewGuid(),aId).Receive(11,stale,now).Frame is null,"previous room data cannot reach a new binding");
foreach(long rtt in new[] { 950L,1_500L,1_800L })
{
    var outPipe=new SteamBackupPipe(22,aId,bId);var inPipe=new SteamBackupPipe(21,bId,aId);
    var due=new Queue<(long At,byte[] Packet)>();
    bool steady=false;
    for(long t=0;t<8_000;t+=25)
    {
        if(outPipe.Probe(t) is {} frame)due.Enqueue((t+rtt,inPipe.Receive(21,frame,t).Reply!));
        while(due.TryPeek(out var later) && later.At<=t)outPipe.Receive(22,due.Dequeue().Packet,t);
        steady |= outPipe.Ready(t);
    }
    Check(steady==(rtt<1_800),$"Steam probe at {rtt} ms uses retained challenges and expires at the bounded deadline");
}
// Reproduce a full 16-player room: keep every guest's actual spare-send
// queue backlogged across a full rotation. Late peers must get a fair share;
// meanwhile probes must still visit all 15 peers after the cap is reached.
const int guests = 15;
var pipes = Enumerable.Range(0, guests).Select(_ =>
{
    var outgoing = new SteamBackupPipe(12, aId, bId);
    var incoming = new SteamBackupPipe(11, bId, aId);
    byte[] challenge = outgoing.Probe(now)!;
    outgoing.Receive(12, incoming.Receive(11, challenge, now).Reply!, now);
    return outgoing;
}).ToArray();
var served = new int[guests];
var visited = new int[guests];
int cursor = 0;
bool capHeld = true, exhaustedWasVisited = false;
for (int tick = 0; tick < guests; tick++)
{
    int sentThisTick = 0;
    for (int i = 0; i < guests; i++)
        for (ulong n = 1; n <= 48; n++)
            pipes[i].Offer(Frame(n + 100UL * (ulong)tick), now + tick);
    SteamBackupSendBudget.Pump(guests, ref cursor, (index, allowance) =>
    {
        visited[index]++;
        exhaustedWasVisited |= allowance < 2;
        int sent = pipes[index].Pump(now + tick, allowance, _ => true);
        capHeld &= sent <= SteamBackupSendBudget.PerPeer;
        served[index] += sent;
        sentThisTick += sent;
        return sent;
    });
    capHeld &= sentThisTick <= SteamBackupSendBudget.Total;
}
Check(capHeld && served.All(n => n > 0) && served.Max() - served.Min() <= 4,
    "full room spare send budget is fairly rotated, within per-peer and total caps");
Check(exhaustedWasVisited && visited.All(n => n == guests),
    "all spare peers get a probe opportunity even when no game data budget remains");
cursor = int.MaxValue;
var shrunken = new List<int>();
SteamBackupSendBudget.Pump(2, ref cursor, (index, _) => { shrunken.Add(index); return 0; });
Check(shrunken.SequenceEqual(new[] { 1, 0 }) && cursor == 0,
    "a smaller roster safely normalizes the round robin cursor");
SteamBackupSendBudget.Pump(0, ref cursor, (_, _) => throw new InvalidOperationException());
Check(cursor == 0, "an empty roster does not invoke the Steam send callback");
var schedule=new SteamPollCadence();
Check(schedule.RefreshIdentity(1,0) && !schedule.RefreshIdentity(249,11) && schedule.RefreshIdentity(251,11),
    "Steam identity lookup cached for at most 250ms");
var small=schedule.ReadBuffer(20);
Check(small.Length==32 && ReferenceEquals(small,schedule.ReadBuffer(20)),"normal Steam receive uses a reusable exact-sized array");
schedule.Read(20,0,32);
Check(schedule.ReadBuffer(31).Length==0 && schedule.ReadBuffer(32).Length==32,"empty channel backs off for 12ms");
schedule.Read(32,32,32);
Check(schedule.ReadBuffer(33).Length==96,"a full receive batch restores throughput");
Check(schedule.ReadBuffer(33).Length==96 && !ReferenceEquals(small,schedule.ReadBuffer(33)), "busy batch has a separate exact-sized array");
schedule.Reset();
Check(schedule.ReadBuffer(0).Length==32 && schedule.RefreshIdentity(0,11),"session change resets cached poll state");
var order=new List<int>();
for(int i=0;i<3;i++)
    SteamBackupSendBudget.Pump(3,ref cursor,(peer,_)=>{order.Add(peer);return 1;},()=>true);
Check(order.SequenceEqual(new[]{0,1,2}),"slow IPC resumes with the first unserved peer on the next tick");
var dupOut = new SteamBackupPipe(32, aId, bId);
var dupIn = new SteamBackupPipe(31, bId, aId);
dupOut.Receive(32, dupIn.Receive(31, dupOut.Probe(now)!, now).Reply!, now);
Check(dupOut.Offer(Frame(5), now) && dupOut.Offer(Frame(6), now), "queue duplicate-copy and follow-up frames");
int sendAttempts = 0;
int partialSent = dupOut.Pump(now, 8, _ => ++sendAttempts == 1);
Check(sendAttempts == 2 && partialSent == 1, "failed duplicate copy stops pump without consuming extra send slot");
Console.WriteLine($"CHECKS={tests}");

namespace ManagedProof
{
    // This pure codec test avoids the socket layer. The separate native
    // ManagedNatFixture exercises the real shared BondTransport receiver.
    internal static class PacketRepair
    {
        internal const uint Game=0x53425433;
        internal static ulong Number(byte[] frame)=>BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(4));
    }
}
