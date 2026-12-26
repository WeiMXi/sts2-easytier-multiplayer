using System.Reflection;
using System.Runtime.Loader;

string data = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx,n) =>
{
    string file = Path.Combine(data,n.Name + ".dll");
    return File.Exists(file) ? ctx.LoadFromAssemblyPath(file) : null;
};
var game = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(data,"sts2.dll"));
var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
var message = mod.GetType("Sts2LanConnect.Scripts.RunNetworkAwardsMessage",true)!;
var row = mod.GetType("Sts2LanConnect.Scripts.RunNetworkAwardRow",true)!;
var writer = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter",true)!;
var reader = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader",true)!;
object Input(int rows, bool duplicate = false, uint givenLoss = 50)
{
    object packet = Activator.CreateInstance(message,true)!;
    var array = Array.CreateInstance(row,rows);
    for (int i=0; i<rows; i++)
        array.SetValue(Activator.CreateInstance(row,[duplicate ? 1ul : (ulong)(i+1),2500u,givenLoss,2u,1u,2440ul,150u]),i);
    message.GetField("Rows",flags)!.SetValue(packet,array);
    message.GetField("Key",flags)!.SetValue(packet,51ul);
    message.GetField("Serial",flags)!.SetValue(packet,52ul);
    return packet;
}
(object Packet,int Bytes) RoundTrip(object input, int? prefix = null)
{
    var packetType = input.GetType();
    object wr = Activator.CreateInstance(writer)!;
    object rd = Activator.CreateInstance(reader)!;
    packetType.GetMethod("Serialize")!.Invoke(input,[wr]);
    int size = (int)writer.GetProperty("BytePosition")!.GetValue(wr)!;
    var bufferMember = writer.GetMember("Buffer",flags).Single();
    var buffer = (byte[])(bufferMember is PropertyInfo prop ? prop.GetValue(wr) : ((FieldInfo)bufferMember).GetValue(wr))!;
    reader.GetMethod("Reset",flags)!.Invoke(rd,[buffer[..(prefix ?? size)]]);
    object output = Activator.CreateInstance(packetType,true)!;
    packetType.GetMethod("Deserialize")!.Invoke(output,[rd]);
    return (output,size);
}

void Check(bool pass,string name)
{
    if (!pass) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}
bool Valid(object packet) => (bool)message.GetField("Valid",flags)!.GetValue(packet)!;
var sample = Input(15);
var (decoded,bytes) = RoundTrip(sample);
Check(Valid(decoded) && bytes == 17 + 15*36, "native bounded 15-member packet");
Check(((Array)message.GetField("Rows",flags)!.GetValue(decoded)!).Length == 15,"row count round trips");
Check((ulong)message.GetField("Serial",flags)!.GetValue(decoded)! == 52,"sequence round trips");
Check(!(bool)message.GetProperty("ShouldBroadcast")!.GetValue(sample)! &&
    !(bool)message.GetProperty("ShouldBuffer")!.GetValue(sample)! &&
    message.GetProperty("Mode")!.GetValue(sample)!.ToString() == "Reliable","reliable, not automatically broadcast or buffered");
Check(!Valid(RoundTrip(Input(16)).Packet),"oversize rejected");
Check(!Valid(RoundTrip(Input(2,true)).Packet),"duplicate participant rejected");
Check(!Valid(RoundTrip(Input(1,false,10001)).Packet),"out-of-range loss rejected");

// Exercise the guest's real ranking and local filter after native serialization.
void CheckLocalDisconnects(uint[] counts, ulong localId, string title, string value)
{
    var packet = Input(counts.Length);
    var entries = (Array)message.GetField("Rows",flags)!.GetValue(packet)!;
    for (int i=0; i<counts.Length; i++)
        entries.SetValue(Activator.CreateInstance(row,[(ulong)(i+2),2500u,0u,uint.MaxValue,counts[i],2440ul,150u]),i);
    var result = RoundTrip(packet).Packet;
    Check(Valid(result),"disconnect totals round trip");
    const BindingFlags methods = BindingFlags.NonPublic | BindingFlags.Static;
    Type ModType(string name) => mod.GetType("Sts2LanConnect.Scripts."+name,true)!;
    var ranked = ModType("RunNetworkAwardRanking").GetMethod("Rank",methods)!.Invoke(null,
        [message.GetField("Rows",flags)!.GetValue(result),(Func<ulong,string>)(id=>id.ToString())]);
    var local = (Array)ModType("RunNetworkAwards").GetMethod("SelectForPlayer",methods)!.Invoke(null,[ranked,localId])!;
    var badge = local.Cast<object>().Single();
    var kind = badge.GetType().GetProperty("Award")!.GetValue(badge);
    Check((string)ModType("RunNetworkAwardCatalog").GetMethod("Title",methods)!.Invoke(null,[kind])! == title &&
        (string)badge.GetType().GetProperty("Value")!.GetValue(badge)! == value,
        $"local summary shows {title} {value} for returning member {localId}");
}
CheckLocalDisconnects([1],2,"飞行模式","1 次");
CheckLocalDisconnects([1,2],2,"掉线记录","1 次");
CheckLocalDisconnects([1,2],3,"飞行模式","2 次");

void CheckPrefixes(object packet)
{
    var type = packet.GetType();
    var valid = type.GetField("Valid",flags)!;
    var (full,size) = RoundTrip(packet);
    Check((bool)valid.GetValue(full)!,type.Name+" complete packet accepted");
    for(int length=0; length<size; length++)
        if((bool)valid.GetValue(RoundTrip(packet,length).Packet)!)
            throw new InvalidOperationException($"{type.Name} accepted {length}/{size} bytes");
    Check(true,$"{type.Name} rejected all {size} truncated prefixes");
}
CheckPrefixes(sample);
var topology = mod.GetType("Sts2LanConnect.Scripts.RoomTopologyMessage",true)!;
var snapshot = Activator.CreateInstance(topology,true)!;
topology.GetField("Sequence",flags)!.SetValue(snapshot,1ul);
topology.GetField("HostStrategy",flags)!.SetValue(snapshot,"智能");
void SetSingle(string field, object[] values)
{
    var member = topology.GetField(field,flags)!;
    var element = member.FieldType.GetElementType()!;
    var array = Array.CreateInstance(element,1);
    array.SetValue(Activator.CreateInstance(element,values),0);
    member.SetValue(snapshot,array);
}
SetSingle("Relays",[1u,"上海",(ushort)42]);
SetSingle("Players",[2ul,1u,false,(ushort)50,(ushort)200,"智能"]);
CheckPrefixes(snapshot);
