using System.Security.Cryptography;
using Sts2LanConnect.Scripts;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
int n=0;
void Check(bool good,string label) { if(!good)throw new InvalidOperationException(label); n++;Console.WriteLine("PASS "+label); }
InPlaceReloadFrame Wire(InPlaceReloadStep step,int value,byte[]? bytes=null,ulong ticket=77,int truncate=0)
{
    var x=new InPlaceReloadFrame{Ticket=ticket,Step=step,OffsetOrSize=value,Bytes=bytes??[]};
    var writer=new PacketWriter{WarnOnGrow=false};x.Serialize(writer);
    var reader=new PacketReader();reader.Reset(writer.Buffer[..(((writer.BitPosition+7)/8)-truncate)]);
    var y=new InPlaceReloadFrame();y.Deserialize(reader);return y;
}
var quiet=new ReloadQuietWindow();
Check(!quiet.Ready(0,true) && !quiet.Ready(100,true) && !quiet.Ready(120,false),"late play before commit resets idle interval");
Check(!quiet.Ready(145,true) && !quiet.Ready(269,true) && quiet.Ready(270,true),"commit waits for settled actions and save");
Check(!quiet.Ready(290,false) && !quiet.Ready(400,true),"subsequent action cannot inherit a quiet interval");
byte[] sample=Enumerable.Range(0,3015).Select(i=>(byte)i).ToArray();
var offer=Wire(InPlaceReloadStep.Offer,sample.Length,SHA256.HashData(sample));
Check(offer.Valid && offer.Ticket==77 && offer.OffsetOrSize==sample.Length,"native offer and digest encoding");
var assembly=new InPlaceCheckpointBuffer(offer.OffsetOrSize,offer.Bytes);
for(int i=0;i<sample.Length;i+=InPlaceReloadFrame.SliceSize) {
    var packet=Wire(InPlaceReloadStep.Slice,i,sample[i..Math.Min(i+InPlaceReloadFrame.SliceSize,sample.Length)]);
    Check(packet.Valid && assembly.Add(packet.OffsetOrSize,packet.Bytes),"one correctly ordered native ENet chunk");
}
Check(assembly.Complete&&assembly.Checkpoint().SequenceEqual(sample),"exact authoritative byte reconstruction");
Check(!Wire(InPlaceReloadStep.Offer,InPlaceReloadFrame.Capacity+1,new byte[32]).Valid,"oversize checkpoint rejected");
Check(!Wire(InPlaceReloadStep.Slice,0,new byte[1025]).Valid,"oversize chunk rejected");
Check(!Wire(InPlaceReloadStep.Offer,123,new byte[32],0).Valid,"zero ticket rejected");
Check(!Wire(InPlaceReloadStep.Prepared,0,[1]).Valid,"barrier cannot carry extra data");
Check(!Wire(InPlaceReloadStep.Slice,0,new byte[20],truncate:1).Valid,"truncated payload rejected before read");
Check(!Wire((InPlaceReloadStep)50,0).Valid,"unknown phase rejected");
var mismatch=new InPlaceCheckpointBuffer(10,new byte[32]);
Check(!mismatch.Add(1,new byte[10]) && mismatch.Add(0,new byte[10]) && !mismatch.Add(0,new byte[10]),"duplicate or out-of-order slice rejected");
bool refused=false;
try { _=mismatch.Checkpoint(); } catch(InvalidDataException) { refused=true; }
Check(refused,"mismatched contents never become a save");
Check(!offer.ShouldBroadcast&&!offer.ShouldBuffer&&offer.Mode.ToString()=="Reliable","control uses reliable unicast without native broadcast/buffer");
Check(Enumerable.Range(1,15).All(cut => !Wire(InPlaceReloadStep.Commit,0,truncate:cut).Valid),
    "reload rejects every incomplete control header");
foreach (var (step,length) in new[] {
    (LiveRejoinStep.Ready,0), (LiveRejoinStep.Claim,32), (LiveRejoinStep.Claim,33),
    (LiveRejoinStep.Snapshot,29), (LiveRejoinStep.Snapshot,89) })
{
    var frame = new LiveRejoinFrame { Step=step, Attempt=42, Data=sample[..length] };
    var writer = new PacketWriter { WarnOnGrow=false };
    writer.WriteByte(5,3);
    frame.Serialize(writer);
    int size=(writer.BitPosition+7)/8;
    var decoded=new LiveRejoinFrame();
    for(int count=size;count>=1;count--)
    {
        var reader=new PacketReader();
        reader.Reset(writer.Buffer[..count]);
        reader.ReadByte(3);
        decoded.Deserialize(reader);
        if(count==size)
            Check(decoded.Valid && decoded.Step==step && decoded.Attempt==42 && decoded.Data.SequenceEqual(frame.Data),
                $"unaligned rejoin {step} length {length}");
        else if(decoded.Valid || decoded.Data.Length!=0)
            throw new InvalidOperationException($"Accepted {count}/{size} bytes for {step}");
    }
    Check(!decoded.Valid, $"rejoin {step} length {length} rejects all truncated prefixes on reuse");
}
var source251 = new Random(251);
for(int round=0;round<100;round++)
{
    int size=round==99 ? InPlaceReloadFrame.Capacity : source251.Next(1,32769);
    var bytes251=new byte[size];
    source251.NextBytes(bytes251);
    var buffer251=new InPlaceCheckpointBuffer(size,SHA256.HashData(bytes251));
    for(int offset=0;offset<size;)
    {
        int take=Math.Min(size-offset,source251.Next(1,InPlaceReloadFrame.SliceSize+1));
        var part=Wire(InPlaceReloadStep.Slice,offset,bytes251[offset..(offset+take)]);
        if(!part.Valid || !buffer251.Add(part.OffsetOrSize,part.Bytes) || buffer251.Add(part.OffsetOrSize,part.Bytes))
            throw new Exception($"Invalid slice handling at round {round}");
        offset+=take;
    }
    if(!buffer251.Checkpoint().SequenceEqual(bytes251)) throw new Exception("Checkpoint mismatch");
}
Check(true,"100 randomized checkpoint round trips including capacity and duplicate slices");
Console.WriteLine($"CHECKS={n}");
