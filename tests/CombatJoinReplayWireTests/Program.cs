using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

if(args.Length!=2)throw new ArgumentException("Usage: game assembly directory, staged mod DLL");
string assemblies=Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving+=(_,name)=>
{
    string dll=Path.Combine(assemblies,name.Name+".dll");
    return File.Exists(dll)?AssemblyLoadContext.Default.LoadFromAssemblyPath(dll):null;
};
var mod=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
Run(mod);

static void Run(Assembly mod)
{
    const BindingFlags binding=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
    Type T(string name)=>mod.GetType("Sts2LanConnect.Scripts."+name,true)!;
    Type f=T("CombatJoinReplayFrame"), step=T("CombatJoinReplayStep"), transfer=T("CombatJoinReplayTransfer"),
        pack=T("CombatJoinReplayEnvelope"), cursor=T("LiveRejoinNativeGuest").GetNestedType("Cursor",binding)!;
    object Make(Type t,params object?[] args)=>Activator.CreateInstance(t,binding,null,args,null)!;
    object? Call(Type t,string name,object? instance,params object?[] args)=>t.GetMethod(name,binding)!.Invoke(instance,args);
    void Set(object t,string n,object v)=>t.GetType().GetField(n,binding)!.SetValue(t,v);
    object Prop(object t,string n)=>t.GetType().GetProperty(n,binding)!.GetValue(t)!;
    byte[] Bytes(int n)=>Enumerable.Range(0,n).Select(i=>(byte)((i*89+13)%243)).ToArray();
    int tests=0;
    void Check(bool yes,string label)
    { if(!yes)throw new InvalidOperationException(label); tests++; Console.WriteLine("PASS "+label); }
    bool Refuses(Action a)
    { try { a();return false; } catch(TargetInvocationException e) when(e.InnerException is InvalidDataException) {return true;} }
    object Frame(string k,ulong ticket,int offset,byte[] data,int truncate=0)
    {
        object frame=Make(f);
        Set(frame,"Step",Enum.Parse(step,k)); Set(frame,"Attempt",ticket);
        Set(frame,"Position",offset); Set(frame,"Data",data);
        var sw=new PacketWriter{WarnOnGrow=false};
        Call(f,"Serialize",frame,sw);
        var r=new PacketReader(); r.Reset(sw.Buffer[..((sw.BitPosition+7)/8-truncate)]);
        object decoded=Make(f);
        Call(f,"Deserialize",decoded,r);
        return decoded;
    }
    object value=Make(cursor,11u,12u,13u,new uint[]{7,8},9,23,24);
    byte[] replay=Bytes(3100), state=SHA256.HashData(Bytes(300));
    object original=Make(pack,replay,value,state);
    var encoded=(byte[])Call(pack,"Encode",original)!;
    var decoded=Call(pack,"Decode",null,encoded)!;
    Check(((byte[])Prop(decoded,"Replay")).SequenceEqual(replay),"exact replay bytes survive encode/decode");
    Check(((byte[])Prop(decoded,"StateDigest")).SequenceEqual(state),"state fingerprint survives encode/decode");
    var restored=Prop(decoded,"Cursor");
    Check((uint)Prop(restored,"NextActionId")==11 && (uint)Prop(restored,"NextHookId")==12
        && (uint)Prop(restored,"NextChecksumId")==13 && ((uint[])Prop(restored,"ChoiceIds")).SequenceEqual(new uint[]{7,8})
        && (int)Prop(restored,"CurrentRoomId")==23,"action, hook, checksum, choice and room cursors preserved");
    var attempt=Make(transfer,99UL);
    bool Add(object to,object packet)=>(bool)Call(transfer,"Add",to,packet)!;
    bool Complete(object to)=>(bool)Prop(to,"Complete");
    object head=Frame("Offer",99,encoded.Length,SHA256.HashData(encoded));
    Check(!(bool)Prop(head,"ShouldBroadcast") && !(bool)Prop(head,"ShouldBuffer") &&
        Prop(head,"Mode").ToString()=="Reliable","chunks use reliable unicast");
    Check(!Add(attempt,Frame("Offer",22,encoded.Length,SHA256.HashData(encoded))) && !Complete(attempt),
        "foreign-attempt header never allocates");
    Check(Add(attempt,head) && !Complete(attempt),"authentic offer opens incomplete transfer");
    for(int i=0;i<encoded.Length;i+=1024)
        Check(Add(attempt,Frame("Chunk",99,i,encoded[i..Math.Min(i+1024,encoded.Length)])),"native packet roundtrip and exact next offset");
    Check(Complete(attempt) && ((byte[])Prop(Call(transfer,"Finish",attempt)!,"Replay")).SequenceEqual(replay),
        "all chunks must match the complete authoritative SHA-256");
    var duplicates=Make(transfer,99UL);
    Add(duplicates,head);
    Check(!Add(duplicates,head) && Refuses(()=>Call(transfer,"Finish",duplicates)),"duplicate offers poison only that attempt");
    var gaps=Make(transfer,99UL);
    Add(gaps,head);
    Check(!Add(gaps,Frame("Chunk",99,10,encoded[..50])) &&
        !Add(gaps,Frame("Chunk",99,0,encoded[..50])),"out of order frames cannot be spliced");
    var tampered=Make(transfer,99UL);
    Add(tampered,head);
    var bad=encoded.ToArray();bad[^1]^=7;
    for(int i=0;i<bad.Length;i+=1024)Check(Add(tampered,Frame("Chunk",99,i,bad[i..Math.Min(i+1024,bad.Length)])),"tampered test frame is structurally valid");
    Check(Complete(tampered)&&Refuses(()=>Call(transfer,"Finish",tampered)),"bit flip rejected before native replay decode");
    Check(Enumerable.Range(0,15).All(size =>
        !(bool)f.GetField("Valid",binding)!.GetValue(Frame("Chunk",99,0,Bytes(1),truncate:16-size))!),
        "native replay rejects every incomplete header");
    var truncated=Frame("Chunk",99,0,Bytes(80),truncate:1);
    Check(!(bool)f.GetField("Valid",binding)!.GetValue(truncated)!,"truncated native chunk rejected before payload read");
    Check(Refuses(()=>Call(pack,"Decode",null,encoded[..^1])) &&
        Refuses(()=>Call(pack,"Decode",null,encoded.Concat(new byte[]{7}).ToArray())),
        "truncation and trailing bytes fail envelope decode");
    var large=Make(cursor,11u,12u,13u,new uint[16],9,23,24);
    for(int seats=2; seats<=16; seats++)
    {
        var choices=Enumerable.Range(1,seats).Select(i=>(uint)(100+i)).ToArray();
        var snapshot=Make(cursor,11u,12u,13u,choices,9,23,24);
        var wire=(byte[])Call(pack,"Encode",Make(pack,Bytes(1),snapshot,state))!;
        for(int cut=0;cut<wire.Length;cut++)
            if(!Refuses(()=>Call(pack,"Decode",null,wire[..cut])))
                throw new Exception($"Accepted partial replay for {seats} seats at {cut}");
        var roundtrip=Call(pack,"Decode",null,wire)!;
        Check(((uint[])Prop(Prop(roundtrip,"Cursor"),"ChoiceIds")).SequenceEqual(choices) &&
            ((byte[])Prop(roundtrip,"StateDigest")).SequenceEqual(state),
            $"all {seats} choice cursors and digest preserved, all partial headers refused");
    }
    // Interleave fifteen independent catch-up streams, abandoning one midway.
    var streams=Enumerable.Range(0,15).Select(i=>Make(transfer,(ulong)(200+i))).ToArray();
    for(int i=0;i<streams.Length;i++)
        if(!Add(streams[i],Frame("Offer",(ulong)(200+i),encoded.Length,SHA256.HashData(encoded))))
            throw new Exception("Offer rejected");
    for(int offset=0;offset<encoded.Length;offset+=1024)
    for(int i=0;i<streams.Length;i++)
    {
        if(i==7 && offset>0) continue;
        var piece=encoded[offset..Math.Min(encoded.Length,offset+1024)];
        if(!Add(streams[i],Frame("Chunk",(ulong)(200+i),offset,piece)))
            throw new Exception("Interleaved transfer failed");
    }
    Check(!Complete(streams[7]) && Refuses(()=>Call(transfer,"Finish",streams[7])) &&
        streams.Where((_,i)=>i!=7).All(s=>Complete(s) &&
            ((byte[])Prop(Call(transfer,"Finish",s)!,"StateDigest")).SequenceEqual(state)),
        "one interrupted transfer leaves fourteen other state digests intact");
    var biggest=Make(pack,Bytes(768*1024),large,state);
    var bigBytes=(byte[])Call(pack,"Encode",biggest)!;
    Check(((byte[])Prop(Call(pack,"Decode",null,bigBytes)!,"Replay")).Length==768*1024,"maximum replay and 16-seat cursor fit together");
    var key=T("CombatJoinPendingChoice").GetNestedType("Key",binding)!;
    object waiting=Make(pack,replay,value,state);
    pack.GetProperty("Pending",binding)!.SetValue(waiting,Make(key,2UL,10U,7U));
    var chooseBytes=(byte[])Call(pack,"Encode",waiting)!;
    object reloaded=Call(pack,"Decode",null,chooseBytes)!;
    object restoredChoice=Prop(reloaded,"Pending");
    Check((ulong)Prop(restoredChoice,"Seat")==2 &&
        (uint)Prop(restoredChoice,"ActionId")==10 && (uint)Prop(restoredChoice,"ChoiceId")==7,
        "exact pending choice owner, action and ID survive the native transfer");
    pack.GetProperty("Pending",binding)!.SetValue(waiting,Make(key,1UL,10U,7U));
    Check(Refuses(()=>Call(pack,"Encode",waiting)),"host seat cannot be encoded as an absent choice owner");
    pack.GetProperty("Pending",binding)!.SetValue(waiting,Make(key,2UL,11U,7U));
    Check(Refuses(()=>Call(pack,"Encode",waiting)),"pending action at a future unassigned cursor refused");
    var oversize=Make(pack,Bytes(768*1024+1),large,state);
    Check(Refuses(()=>Call(pack,"Encode",oversize)),"too-large replay refused without writing data");
    Console.WriteLine($"{tests}/{tests} combat catch-up wire checks.");
}
